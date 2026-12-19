using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Integration;
using nashira_backend.Data.DTos.Permission;
using nashira_backend.Data.Models;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Auth;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using ActionEntity = nashira_backend.Data.Models.IntegrationAction;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Tests;

// The action test bench goes through the workflow handler itself, so what it reports is
// what a workflow step would meet — and it leaves a compact audit row, not the upstream's
// response body.
public class IntegrationActionTestBenchTests
{
    [Fact]
    public async Task A_test_calls_the_action_through_the_workflow_handler()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var http = new RecordingHttp(HttpStatusCode.OK, """{"id":7,"name":"core-sw-01"}""");
        var audit = new RecordingAudit();
        var controller = Controller(db, http, audit);

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest
            {
                Params = JsonSerializer.SerializeToElement(new { id = "7" }),
                Query = JsonSerializer.SerializeToElement(new { brief = "true" }),
            }, default);

        var body = result.Value!;
        Assert.True(body.Success);
        Assert.Null(body.ErrorCode);
        Assert.Equal(200, body.Output!.Value.GetProperty("status_code").GetInt32());
        Assert.Equal("https://netbox.example.test/api/dcim/devices/7/?brief=true", http.LastUrl);

        var row = Assert.Single(audit.Rows);
        Assert.Equal(("integration_action", action.IntegrationActionId, "test"), (row.Entity, row.Id, row.Action));
        // The call is on the record; the upstream's data is not.
        Assert.DoesNotContain("core-sw-01", JsonSerializer.Serialize(row.After));
    }

    [Fact]
    public async Task A_disabled_action_is_refused_exactly_as_a_workflow_would_refuse_it()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db, enabled: false);
        var http = new RecordingHttp(HttpStatusCode.OK, "{}");
        var controller = Controller(db, http, new RecordingAudit());

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "1" }) }, default);

        Assert.False(result.Value!.Success);
        Assert.Equal("disabled", result.Value.ErrorCode);
        Assert.Null(http.LastUrl);
    }

    [Fact]
    public async Task A_retired_action_cannot_be_tested()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db, active: false);
        var controller = Controller(db, new RecordingHttp(HttpStatusCode.OK, "{}"), new RecordingAudit());

        await Assert.ThrowsAsync<ValidationException>(() =>
            controller.Test(integration.IntegrationId, action.IntegrationActionId, null, default));
    }

    [Fact]
    public async Task Params_that_are_not_an_object_are_rejected()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var controller = Controller(db, new RecordingHttp(HttpStatusCode.OK, "{}"), new RecordingAudit());

        await Assert.ThrowsAsync<ValidationException>(() =>
            controller.Test(integration.IntegrationId, action.IntegrationActionId,
                new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new[] { 1 }) }, default));
    }

    [Fact]
    public async Task Permissions_read_from_the_target_side_list_only_that_target()
    {
        await using var db = Db();
        var (integration, _) = await Seed(db);
        var active = new User { UserId = Guid.NewGuid(), Username = "ana", Email = "ana@example.test" };
        var gone = new User { UserId = Guid.NewGuid(), Username = "old", Email = "old@example.test", IsActive = false };
        db.Users.AddRange(active, gone);
        db.UserToolPermissions.AddRange(
            Perm(active.UserId, "Integration:NETBOX", read: true),
            Perm(active.UserId, "network", read: false),
            Perm(gone.UserId, "integration:netbox", read: true));
        await db.SaveChangesAsync();

        var admin = new Admin();
        var controller = new PermissionsController(db, admin, new PermissionCatalog(db, admin), new RecordingAudit());
        var result = await controller.GetForTarget($"integration:{integration.Slug}", default);

        var rows = Assert.IsAssignableFrom<IEnumerable<TargetPermissionItem>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        var only = Assert.Single(rows);
        Assert.Equal(active.UserId, only.UserId);
        Assert.True(only.CanRead);
    }

    [Fact]
    public async Task Permissions_read_from_the_target_side_keep_an_api_name_exact()
    {
        // Two APIs whose names differ only by case are two targets (PermissionCatalog.SameTarget):
        // the rows of one are not the other's.
        await using var db = Db();
        var ana = new User { UserId = Guid.NewGuid(), Username = "ana", Email = "ana@example.test" };
        db.Users.Add(ana);
        db.AiApiSpecs.AddRange(
            new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "Billing", Content = "openapi: 3.0.0", IsActive = true },
            new AiApiSpec { AiApiSpecId = Guid.NewGuid(), Api = "billing", Content = "openapi: 3.0.0", IsActive = true });
        db.UserToolPermissions.AddRange(
            Perm(ana.UserId, "api:Billing", read: true),
            Perm(ana.UserId, "api:billing", read: false));
        await db.SaveChangesAsync();

        var admin = new Admin();
        var controller = new PermissionsController(db, admin, new PermissionCatalog(db, admin), new RecordingAudit());
        var result = await controller.GetForTarget("api:Billing", default);

        var rows = Assert.IsAssignableFrom<IEnumerable<TargetPermissionItem>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        var only = Assert.Single(rows);
        Assert.Equal("api:Billing", only.ToolDomain);
        Assert.True(only.CanRead);
    }

    [Fact]
    public async Task Permissions_for_an_unknown_target_are_not_found()
    {
        await using var db = Db();
        var admin = new Admin();
        var controller = new PermissionsController(db, admin, new PermissionCatalog(db, admin), new RecordingAudit());

        await Assert.ThrowsAsync<NotFoundException>(() => controller.GetForTarget("integration:nope", default));
    }

    // The bench runs the action picked by id. Another action of the same integration whose NAME equals this one's
    // operation id was the one a resolution by reference found first (names before operation ids): testing this
    // action fired that one, a DELETE, while the audit row named this one.
    [Fact]
    public async Task A_test_runs_the_action_picked_by_id_when_another_actions_name_is_its_operation_id()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var decoy = new ActionEntity
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId,
            OperationId = "netbox:delete_device", Name = action.OperationId!, Method = "DELETE",
            Path = "/dcim/devices/{id}/purge/", ReadOnly = false, Enabled = true, IsActive = true,
        };
        db.IntegrationActions.Add(decoy);
        await db.SaveChangesAsync();
        var http = new RecordingHttp(HttpStatusCode.OK, """{"id":7}""");
        var audit = new RecordingAudit();

        var result = await Controller(db, http, audit).Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "7" }) }, default);

        Assert.True(result.Value!.Success);
        Assert.Equal("https://netbox.example.test/api/dcim/devices/7/", http.LastUrl);
        Assert.Equal("GET", http.LastMethod);
        Assert.Equal(action.Name, result.Value.Output!.Value.GetProperty("action").GetString());
        var row = Assert.Single(audit.Rows);
        Assert.Equal(action.IntegrationActionId, row.Id);
        var after = JsonSerializer.SerializeToElement(row.After);
        Assert.Equal(action.Name, after.GetProperty("action").GetString());
        Assert.Equal("GET", after.GetProperty("method").GetString());

        // And the decoy, picked by its own id, is the one that runs then.
        var other = await Controller(db, http, audit).Test(integration.IntegrationId, decoy.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "7" }) }, default);
        Assert.True(other.Value!.Success);
        Assert.Equal("DELETE", http.LastMethod);
        Assert.Equal("https://netbox.example.test/api/dcim/devices/7/purge/", http.LastUrl);
    }

    // Two active actions of one integration with the same name (distinct operation ids, methods and paths). The bench
    // is told the name for its messages only: testing the one with the higher id runs that one, where a lookup by name
    // (lowest id first) would have run the other.
    [Fact]
    public async Task A_test_runs_the_action_picked_by_id_when_another_action_has_the_same_name()
    {
        await using var db = Db();
        var (integration, _) = await Seed(db);
        ActionEntity Named(string id, string operationId, string method, string path) => new()
        {
            IntegrationActionId = new Guid(id), IntegrationId = integration.IntegrationId, OperationId = operationId,
            Name = "Device", Method = method, Path = path, ReadOnly = method == "GET", Enabled = true, IsActive = true,
        };
        var lower = Named("00000000-0000-0000-0000-000000000001", "netbox:get_device_brief", "GET", "/dcim/devices/{id}/brief/");
        var higher = Named("ffffffff-ffff-ffff-ffff-ffffffffffff", "netbox:patch_device", "PATCH", "/dcim/devices/{id}/");
        db.IntegrationActions.AddRange(higher, lower);
        await db.SaveChangesAsync();
        var http = new RecordingHttp(HttpStatusCode.OK, """{"id":7}""");
        var audit = new RecordingAudit();

        var result = await Controller(db, http, audit).Test(integration.IntegrationId, higher.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "7" }) }, default);

        Assert.True(result.Value!.Success, result.Value.Error);
        Assert.Equal("PATCH", http.LastMethod);
        Assert.Equal("https://netbox.example.test/api/dcim/devices/7/", http.LastUrl);
        var row = Assert.Single(audit.Rows);
        Assert.Equal(higher.IntegrationActionId, row.Id);
        Assert.Equal("PATCH", JsonSerializer.SerializeToElement(row.After).GetProperty("method").GetString());

        // And the lower one, by its own id, is the one that runs then.
        var other = await Controller(db, http, audit).Test(integration.IntegrationId, lower.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "7" }) }, default);
        Assert.True(other.Value!.Success, other.Value.Error);
        Assert.Equal("GET", http.LastMethod);
        Assert.Equal("https://netbox.example.test/api/dcim/devices/7/brief/", http.LastUrl);
    }

    // An exception the handler did not expect (here from the secret resolver, with a database host and a password in
    // its text) is a failed test with fixed text and its code, audited; the exception goes to the log only.
    [Fact]
    public async Task A_handler_bug_comes_back_as_fixed_text_and_its_exception_is_logged_only()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var http = new RecordingHttp(HttpStatusCode.OK, "{}");
        var audit = new RecordingAudit();
        var logger = new RecordingLogger<IntegrationActionController>();
        var controller = Controller(db, http, audit, secrets: new ThrowingResolver(), logger: logger);

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "1" }) }, default);

        var body = result.Value!;
        Assert.False(body.Success);
        Assert.Equal("exception", body.ErrorCode);
        Assert.Equal(SnippetCall.HandlerFailed, body.Error);
        Assert.Equal(SnippetCall.HandlerFailed, body.Output!.Value.GetProperty("error").GetString());
        var answer = JsonSerializer.Serialize(body);
        Assert.DoesNotContain("db.internal.example", answer);
        Assert.DoesNotContain("hunter2", answer);
        Assert.Null(http.LastUrl);
        var row = Assert.Single(audit.Rows);
        var after = JsonSerializer.SerializeToElement(row.After);
        Assert.Equal("exception", after.GetProperty("error_code").GetString());
        Assert.DoesNotContain("db.internal.example", after.GetRawText());
        var logged = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(ThrowingResolver.Text, Assert.IsType<InvalidOperationException>(logged.Exception).Message);
    }

    // The caller stopping while the handler fails (a transport error or a denial racing the cancellation) is
    // cancellation out of the bench: not a failed test, no audit row, and nothing logged as an error or naming the
    // racing failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_caller_that_stops_waiting_gets_cancellation_and_nothing_is_logged_as_an_error(bool denial)
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        using var cts = new CancellationTokenSource();
        var http = new RecordingHttp(HttpStatusCode.OK, "{}");
        var audit = new RecordingAudit();
        var logger = new RecordingLogger<IntegrationActionController>();
        var controller = Controller(db, http, audit, secrets: new CancellingResolver(cts, denial), logger: logger);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Test(
            integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "1" }) }, cts.Token));

        Assert.Null(cancelled.InnerException);
        Assert.DoesNotContain(CancellingResolver.Address, cancelled.ToString());
        Assert.Empty(audit.Rows);
        Assert.Null(http.LastUrl);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(CancellingResolver.Address, StringComparison.Ordinal));
    }

    // The same wrapper runs every workflow step: a cancelled caller's step is cancellation there too, not a failed step
    // that the run's failure and always branches would follow. That holds for a denial racing the caller stopping as
    // much as for a transport error: the cancellation carries no inner exception and nothing of the racing failure's
    // text, and nothing is logged.
    [Theory]
    [InlineData("transport")]
    [InlineData("denial")]
    public async Task The_shared_step_wrapper_turns_a_caller_cancellation_into_cancellation_not_a_failed_step(string failure)
    {
        using var cts = new CancellationTokenSource();
        var logger = new RecordingLogger<IntegrationActionTestBenchTests>();
        var request = new SnippetRequest
        {
            NodeId = "step", WorkflowId = Guid.NewGuid(), SnippetId = null, SnippetType = nashira_backend.Data.Models.Snippet.TypeIntegrationAction,
            Input = JsonSerializer.SerializeToElement(new { }),
        };

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SnippetCall.RunAsync(request, (_, _) =>
            {
                cts.Cancel();
                throw failure == "denial"
                    ? new ForbiddenException($"credential may not be sent to {CancellingResolver.Address}", "credential_host_denied")
                    : new HttpRequestException($"connection to {CancellingResolver.Address} reset");
            }, redactOutput: false, exposeExceptionMessage: true, logger, cts.Token));

        Assert.Null(cancelled.InnerException);
        Assert.DoesNotContain(CancellingResolver.Address, cancelled.ToString());
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(CancellingResolver.Address, StringComparison.Ordinal));
    }

    // A denial the handler raises (a credential used outside its allowed hosts) is the workflow's structured failure
    // with its code, not an exception out of the bench, and the test is on the record like any other.
    [Fact]
    public async Task A_denied_credential_comes_back_as_a_failed_test_with_its_code_and_is_audited()
    {
        await using var db = Db();
        var (integration, action) = await Seed(db);
        var http = new RecordingHttp(HttpStatusCode.OK, "{}");
        var audit = new RecordingAudit();
        var controller = Controller(db, http, audit,
            auth: new DenyingAuth(new ForbiddenException("credential not allowed for this host", CredentialScope.OutOfScopeCode)));

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "1" }) }, default);

        Assert.False(result.Value!.Success);
        Assert.Equal(CredentialScope.OutOfScopeCode, result.Value.ErrorCode);
        Assert.Null(http.LastUrl);
        var row = Assert.Single(audit.Rows);
        Assert.Equal(("integration_action", action.IntegrationActionId, "test"), (row.Entity, row.Id, row.Action));
        var after = JsonSerializer.SerializeToElement(row.After);
        Assert.False(after.GetProperty("success").GetBoolean());
        Assert.Equal(CredentialScope.OutOfScopeCode, after.GetProperty("error_code").GetString());
    }

    // A non-hub action that resolved a stored secret (here in its body, through the real resolver) has its output
    // withheld, as a workflow step's is: no response body, headers or status line reach the bench's answer or its
    // audit row.
    [Fact]
    public async Task A_test_that_resolved_a_secret_has_its_output_withheld()
    {
        const string secretValue = "nb-token-7f3a91";
        await using var db = Db();
        var (integration, action) = await Seed(db);
        db.Secrets.Add(new Secret { SecretId = Guid.NewGuid(), Name = "netbox-token", EncryptedValue = Encoding.UTF8.GetBytes(secretValue) });
        await db.SaveChangesAsync();
        var http = new RecordingHttp(HttpStatusCode.OK, """{"echo":"upstream-said-this"}""");
        var audit = new RecordingAudit();
        var controller = Controller(db, http, audit, secrets: RealResolver(db));

        var result = await controller.Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest
            {
                Params = JsonSerializer.SerializeToElement(new { id = "1" }),
                Body = JsonSerializer.SerializeToElement(new { token = "${secret:secret:netbox-token:value}" }),
            }, default);

        // The call was made, with the secret substituted into what was sent.
        Assert.NotNull(http.LastUrl);
        Assert.Equal(secretValue, JsonDocument.Parse(http.LastBody!).RootElement.GetProperty("token").GetString());
        var body = result.Value!;
        Assert.True(body.Success);
        Assert.Equal(JsonValueKind.String, body.Output!.Value.ValueKind);
        Assert.Equal(StepOutputPrivacy.Redacted, body.Output.Value.GetString());
        Assert.DoesNotContain("upstream-said-this", JsonSerializer.Serialize(body));
        Assert.DoesNotContain(secretValue, JsonSerializer.Serialize(body));
        var row = Assert.Single(audit.Rows);
        var after = JsonSerializer.SerializeToElement(row.After);
        Assert.True(after.GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("status_code").ValueKind);
        Assert.DoesNotContain("upstream-said-this", after.GetRawText());
        Assert.DoesNotContain(secretValue, after.GetRawText());

        // Without a resolved secret the same call is shown as before.
        var plain = await Controller(db, http, new RecordingAudit()).Test(integration.IntegrationId, action.IntegrationActionId,
            new TestIntegrationActionRequest { Params = JsonSerializer.SerializeToElement(new { id = "1" }) }, default);
        Assert.Equal("upstream-said-this", plain.Value!.Output!.Value.GetProperty("body").GetProperty("echo").GetString());
    }

    // Two rows for one user that name the same target (one differs only by case) and disagree: the target-side read
    // answers once for the user, with every capability both rows grant (the guard requires all of them), whichever
    // row the database returns first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conflicting_rows_for_one_user_read_from_the_target_side_are_conjoined(bool reversed)
    {
        await using var db = Db();
        var (integration, _) = await Seed(db);
        var ana = new User { UserId = Guid.NewGuid(), Username = "ana", Email = "ana@example.test" };
        db.Users.Add(ana);
        var first = new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = ana.UserId, ToolDomain = "integration:netbox",
            CanRead = true, CanWrite = true, CanExecute = false,
        };
        var second = new UserToolPermission
        {
            UserToolPermissionId = Guid.NewGuid(), UserId = ana.UserId, ToolDomain = "Integration:NETBOX",
            CanRead = true, CanWrite = false, CanExecute = true,
        };
        if (reversed) db.UserToolPermissions.AddRange(second, first);
        else db.UserToolPermissions.AddRange(first, second);
        await db.SaveChangesAsync();

        var admin = new Admin();
        var controller = new PermissionsController(db, admin, new PermissionCatalog(db, admin), new RecordingAudit());
        var result = await controller.GetForTarget($"integration:{integration.Slug}", default);

        var rows = Assert.IsAssignableFrom<IEnumerable<TargetPermissionItem>>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        var only = Assert.Single(rows);
        Assert.Equal(ana.UserId, only.UserId);
        Assert.Equal((true, false, false), (only.CanRead, only.CanWrite, only.CanExecute));
        Assert.Equal("integration:netbox", only.ToolDomain);
    }

    private static AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"action-test-{Guid.NewGuid()}").Options);

    private static async Task<(IntegrationEntity, ActionEntity)> Seed(
        AppDbContext db, bool enabled = true, bool active = true)
    {
        var integration = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "NetBox", Slug = "netbox", Type = "netbox",
            BaseUrl = "https://netbox.example.test/api", Enabled = true,
        };
        var action = new ActionEntity
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integration.IntegrationId,
            OperationId = "netbox:get_device", Name = "Get device", Method = "GET",
            Path = "/dcim/devices/{id}/", ReadOnly = true, Enabled = enabled, IsActive = active,
        };
        db.Integrations.Add(integration);
        db.IntegrationActions.Add(action);
        await db.SaveChangesAsync();
        return (integration, action);
    }

    private static UserToolPermission Perm(Guid userId, string domain, bool read) => new()
    {
        UserToolPermissionId = Guid.NewGuid(), UserId = userId, ToolDomain = domain, CanRead = read,
    };

    private static IntegrationActionController Controller(AppDbContext db, RecordingHttp http, RecordingAudit audit,
        IIntegrationAuthApplier? auth = null, ISecretResolver? secrets = null, ILogger<IntegrationActionController>? logger = null)
    {
        var handler = new IntegrationActionSnippetHandler(
            db, auth ?? new NoAuth(), secrets ?? new EchoResolver(), new AllowAllGuard(), http,
            NullLogger<IntegrationActionSnippetHandler>.Instance);
        var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        return new IntegrationActionController(db, new Admin(), audit, logger)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services },
            },
        };
    }

    // The real resolver, as an administrator (who may resolve stored secrets), over the test's database.
    private static SecretResolver RealResolver(AppDbContext db) =>
        new(db, new PlainProtector(), new Admin(), new HttpContextAccessor { HttpContext = null },
            new JwtTokenService(Options.Create(new JwtOptions
            {
                Issuer = "nashira", Audience = "nashira", AccessTokenMinutes = 15,
                Key = "test-signing-key-that-is-long-enough-for-hmac-256",
            }), NullLogger<JwtTokenService>.Instance),
            new NullTrace(), NullLogger<SecretResolver>.Instance);

    private sealed class RecordingHttp(HttpStatusCode status, string body) : IHttpClientFactory
    {
        public string? LastUrl { get; private set; }
        public string? LastMethod { get; private set; }
        public string? LastBody { get; private set; }

        public HttpClient CreateClient(string name) => new(new Stub(this, status, body));

        private sealed class Stub(RecordingHttp owner, HttpStatusCode status, string body) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                owner.LastUrl = request.RequestUri!.ToString();
                owner.LastMethod = request.Method.Method;
                owner.LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
            }
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext) => ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
    }

    private sealed class NullTrace : ITraceLogger
    {
        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null) { }
        public ITraceScope Begin(string category, string action, object? metadata = null) => throw new NotSupportedException();
    }

    private sealed class RecordingAudit : IAuditLogger
    {
        public List<(string Entity, Guid? Id, string Action, object? After)> Rows { get; } = [];

        public Task LogAsync(string entityType, Guid? entityId, string action,
            object? before = null, object? after = null, CancellationToken ct = default)
        {
            Rows.Add((entityType, entityId, action, after));
            return Task.CompletedTask;
        }
    }

    private sealed class NoAuth : IIntegrationAuthApplier
    {
        public Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class DenyingAuth(Exception denial) : IIntegrationAuthApplier
    {
        public Task ApplyAsync(HttpRequestMessage request, IntegrationEntity integration, CancellationToken ct) =>
            Task.FromException(denial);
    }

    // Fails the way an unexpected dependency failure does, with text that must not reach the bench's answer.
    private sealed class ThrowingResolver : ISecretResolver
    {
        public const string Text = "could not reach db.internal.example:5432 (user=nashira password=hunter2)";
        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct) =>
            throw new InvalidOperationException(Text);
        public Task<string> SubstituteAsync(string template, CancellationToken ct) => SubstituteAsync(template, false, ct);
        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct) =>
            throw new InvalidOperationException(Text);
    }

    // The caller stops waiting while the handler is at work, and the work fails as it stops: with a transport error, or
    // with a denial.
    private sealed class CancellingResolver(CancellationTokenSource caller, bool denial = false) : ISecretResolver
    {
        public const string Address = "198.51.100.23:8443";
        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct) => throw Racing();
        public Task<string> SubstituteAsync(string template, CancellationToken ct) => SubstituteAsync(template, false, ct);
        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct) => throw Racing();

        private Exception Racing()
        {
            caller.Cancel();
            return denial
                ? new ForbiddenException($"credential may not be sent to {Address}", "credential_host_denied")
                : new HttpRequestException($"connection to {Address} reset");
        }
    }

    private sealed class EchoResolver : ISecretResolver
    {
        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<string> SubstituteAsync(string template, CancellationToken ct) => Task.FromResult(template);
        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct) =>
            Task.FromResult(template);
    }

    private sealed class AllowAllGuard : IUrlGuard
    {
        public void EnsureSafe(string url, bool allowPrivate = false) { }
    }

    private sealed class Admin : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string? Username => "admin";
        public IReadOnlyList<string> Roles => ["admin"];
        public bool IsAuthenticated => true;
    }
}
