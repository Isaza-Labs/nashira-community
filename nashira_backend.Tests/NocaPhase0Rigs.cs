using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Ai.Specs;
using nashira_backend.Services.Auth;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Security;
using nashira_backend.Services.Settings;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Trace;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Worker.Python;
using IntegrationEntity = nashira_backend.Data.Models.Integration;

namespace nashira_backend.Tests;

// Shared fixtures for the NOCA Phase 0 regression and canary-invariant suites. Every address is from the
// RFC 5737 documentation ranges; every name is a test name.
internal static class NocaPhase0
{
    // The sentinel stored in the credential and secret stores. It must never be seen anywhere a model, a log
    // reader or a child process could read it.
    public const string Canary = "NOCA-CANARY-7f3c1e9a2b5d";

    public const string InScopeIp = "198.51.100.10";
    public const string OutOfScopeIp = "203.0.113.10";
    public const string UnscopedIp = "198.51.100.20";
    public const string Scope = "198.51.100.0/24";

    public static JsonElement JsonOf(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    // The canary with characters a URL escapes, for secrets placed in a URL; contains Canary itself.
    public const string UrlCanary = "a b/" + Canary + "+c&d=e%f";

    // A key-authenticated credential's material: distinct synthetic values for its stored password, private key and
    // key passphrase, so each one's masking is checked on its own (none is a substring of another, or of Canary).
    public const string KeyAuthPasswordSentinel = "NOCA-KEYAUTH-PASSWORD-3e81c0d7";
    public const string KeyAuthPrivateKeySentinel = "NOCA-KEYAUTH-PRIVATEKEY-7c04d1e9";
    public const string KeyAuthPassphraseSentinel = "NOCA-KEYAUTH-PASSPHRASE-a95b2f64";
    public const string KeyAuthPrivateKey =
        "-----BEGIN OPENSSH PRIVATE KEY-----\n" + KeyAuthPrivateKeySentinel + "\n-----END OPENSSH PRIVATE KEY-----";

    /// <summary>
    /// The request's query as sent, split into its parameters in order, each name and value percent-decoded (a "+" is
    /// a plus sign, as a URI component reads it): two parameters where one was sent are told apart.
    /// </summary>
    public static List<KeyValuePair<string, string>> QueryPairs(Uri uri) =>
        uri.Query.TrimStart('?') is { Length: > 0 } query
            ? query.Split('&').Select(p => p.IndexOf('=') is var eq and >= 0
                ? KeyValuePair.Create(Uri.UnescapeDataString(p[..eq]), Uri.UnescapeDataString(p[(eq + 1)..]))
                : KeyValuePair.Create(Uri.UnescapeDataString(p), string.Empty)).ToList()
            : [];

    public static void AssertNoCanary(string? text, string where) =>
        Assert.False((text ?? string.Empty).Contains(Canary, StringComparison.Ordinal), $"the canary leaked into {where}: {text}");

    public static SecretResolver Resolver(AppDbContext db, ISecretProtector protector, ICurrentUser user, ITraceLogger trace) =>
        new(db, protector, user, new HttpContextAccessor { HttpContext = null },
            new JwtTokenService(Options.Create(new JwtOptions
            {
                Issuer = "nashira", Audience = "nashira", AccessTokenMinutes = 15,
                Key = "test-signing-key-that-is-long-enough-for-hmac-256",
            }), NullLogger<JwtTokenService>.Instance),
            trace, NullLogger<SecretResolver>.Instance);

    public static SshCommandPolicy RealSshPolicy()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase($"noca-ssh-policy-{Guid.NewGuid()}"));
        var sp = services.BuildServiceProvider();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Ssh:AllowDestructiveCommands"] = "false" })
            .Build();
        var settings = new AppSettingsProvider(sp.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<AppSettingsProvider>.Instance);
        return new SshCommandPolicy(settings);
    }

    // UTF-8 "encryption" that counts decryptions: a refused send must not have decrypted anything.
    internal sealed class Protector : ISecretProtector
    {
        public int Decrypts;

        /// <summary>Run before each decryption: lets a test change the store between two steps of one resolution.</summary>
        public Action? OnDecrypt;

        public byte[]? Encrypt(string? plaintext) => plaintext is null ? null : Encoding.UTF8.GetBytes(plaintext);
        public string? Decrypt(byte[]? ciphertext)
        {
            OnDecrypt?.Invoke();
            Decrypts++;
            return ciphertext is null ? null : Encoding.UTF8.GetString(ciphertext);
        }
    }

    // Keeps every trace event (metadata serialized) so a test can prove what was recorded.
    internal sealed class CapturingTrace : ITraceLogger
    {
        public readonly List<string> Events = [];

        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null)
        {
            lock (Events) Events.Add($"{category} {action} {JsonSerializer.Serialize(metadata)} {error}");
        }

        public ITraceScope Begin(string category, string action, object? metadata = null)
        {
            Event(category, action, metadata);
            return new Scope(this, category, action);
        }

        public string All()
        {
            lock (Events) return string.Join("\n", Events);
        }

        private sealed class Scope(CapturingTrace owner, string category, string action) : ITraceScope
        {
            public void Complete(object? metadata = null) => owner.Event(category, action + ".complete", metadata);
            public void Fail(string error, object? metadata = null) => owner.Event(category, action + ".fail", metadata, error);
            public void Dispose() { }
        }
    }

    // Keeps every formatted log line (and exception message) any category writes.
    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public readonly List<string> Lines = [];
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        public ILogger<T> For<T>() => new LoggerFactory([this]).CreateLogger<T>();

        public string All()
        {
            lock (Lines) return string.Join("\n", Lines);
        }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines) owner.Lines.Add(formatter(state, exception) + " " + exception?.Message);
            }
        }
    }

    // ─── REST: a spec authenticated with the stored canary, and an upstream that echoes the request ───

    internal sealed class RestRig : IDisposable
    {
        public const string Api = "noca-api";

        // The built-in workflow API's definition writes, as na_workflows.yaml declares them.
        public static readonly ApiOperation[] WorkflowOperations =
        [
            new() { OperationId = "workflows_create", Api = "na_workflows", Method = "POST", Path = "/api/workflows" },
            new() { OperationId = "workflows_update", Api = "na_workflows", Method = "PUT", Path = "/api/workflows/{id}" },
            new() { OperationId = "workflows_simulate", Api = "na_workflows", Method = "POST", Path = "/api/workflows/{id}/simulate" },
        ];

        private readonly ApiOperation[] _operations;
        private readonly bool _realIntegrationAuth;

        public AppDbContext Db { get; } = new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"noca-rest-{Guid.NewGuid()}").Options);
        public EchoHttp Http { get; } = new();
        public Protector Protector { get; } = new();
        public CapturingTrace Trace { get; } = new();
        public CapturingLoggerProvider Logs { get; } = new();
        public HardeningTestUser User { get; } = new("admin");
        public SecretResolver Secrets { get; }

        /// <param name="baseUrl">Null: the spec describes this backend (the na_* self-call case).</param>
        /// <param name="api">The spec's api name; <paramref name="operations"/> its operations (default: noca_post / noca_get).</param>
        /// <param name="linkedAuthMethod">
        /// Not null: the spec is linked to a legacy integration (base URL and authentication inherited from it), whose
        /// linked credential of this auth method (token, api_key or password) carries the canary; the integration's
        /// credential is applied by the production <see cref="IntegrationAuthApplier"/>.
        /// </param>
        /// <param name="linkedApiKeyHeader">The linked api_key credential's header name, as an administrator set it.</param>
        /// <param name="linkedBaseUrl">The linked integration's base URL, as an administrator set it.</param>
        /// <param name="linkedMaterial">The linked credential's secret (the canary unless a test needs it elsewhere).</param>
        public RestRig(string? baseUrl = "https://203.0.113.20", string authType = "bearer",
            string authConfig = """{"value":"${secret:secret:noca-canary:value}"}""", string api = Api,
            ApiOperation[]? operations = null, string? linkedAuthMethod = null, string linkedApiKeyHeader = "X-API-Key",
            string linkedBaseUrl = "https://203.0.113.30", string linkedMaterial = Canary)
        {
            _operations = operations ??
            [
                new() { OperationId = "noca_post", Api = api, Method = "POST", Path = "/echo/{id}" },
                new() { OperationId = "noca_get", Api = api, Method = "GET", Path = "/echo" },
            ];
            _realIntegrationAuth = linkedAuthMethod is not null;
            Guid? integrationId = null;
            if (linkedAuthMethod is not null)
            {
                var credentialId = Guid.NewGuid();
                var oauth = linkedAuthMethod == Credential.AuthMethodOAuth2;
                Db.Credentials.Add(new Credential
                {
                    CredentialId = credentialId, Name = "noca-integration-cred", AuthMethod = linkedAuthMethod,
                    Username = "noca-user", IsActive = true,
                    EncryptedPassword = linkedAuthMethod == Credential.AuthMethodPassword ? Encoding.UTF8.GetBytes(linkedMaterial) : null,
                    EncryptedToken = linkedAuthMethod == Credential.AuthMethodPassword || oauth ? null : Encoding.UTF8.GetBytes(linkedMaterial),
                    ApiKeyHeader = linkedAuthMethod == Credential.AuthMethodApiKey ? linkedApiKeyHeader : null,
                    // OAuth client credentials: the client secret is the stored material; the access token the grant
                    // returns (OAuthToken, from the fixture's token service) is what the request carries.
                    ClientId = oauth ? "noca-client" : null,
                    EncryptedClientSecret = oauth ? Encoding.UTF8.GetBytes(linkedMaterial) : null,
                    TokenUrl = oauth ? "https://203.0.113.31/token" : null,
                });
                integrationId = Guid.NewGuid();
                Db.Integrations.Add(new IntegrationEntity
                {
                    IntegrationId = integrationId.Value, Name = "noca-legacy", Slug = "noca-legacy", Type = "generic",
                    BaseUrl = linkedBaseUrl, AuthCredentialId = credentialId, IsActive = true, Enabled = true,
                    Origin = ConnectionOrigin.Legacy,
                });
                baseUrl = null;
                authType = "none";
                authConfig = "{}";
            }

            Db.Secrets.Add(new Secret
            {
                SecretId = Guid.NewGuid(), Name = "noca-canary", EncryptedValue = Encoding.UTF8.GetBytes(Canary),
            });
            // The canary with characters a URL escapes (space, slash, plus, ampersand, equals, percent).
            Db.Secrets.Add(new Secret
            {
                SecretId = Guid.NewGuid(), Name = "noca-url-canary", EncryptedValue = Encoding.UTF8.GetBytes(UrlCanary),
            });
            Db.Credentials.Add(new Credential
            {
                CredentialId = Guid.NewGuid(), Name = "noca-cred", AuthMethod = Credential.AuthMethodPassword,
                Username = "noca-user", EncryptedPassword = Encoding.UTF8.GetBytes(Canary), IsActive = true,
                AllowedHosts = "203.0.113.20",
            });
            Db.AiApiSpecs.Add(new AiApiSpec
            {
                AiApiSpecId = Guid.NewGuid(), Api = api, Content = "openapi: 3.0.0", OperationCount = _operations.Length,
                BaseUrl = baseUrl, AuthType = authType, AuthConfig = authConfig, IsActive = true, IntegrationId = integrationId,
            });
            Db.SaveChanges();
            Secrets = Resolver(Db, Protector, User, Trace);
        }

        /// <param name="secrets">The resolver the executor (and the integration's auth applier) uses; the rig's own by default.</param>
        /// <param name="selfBaseUrl">The configured Ai:SelfBaseUrl; unset (the default address) when null.</param>
        public RestOperationExecutor Executor(ISecretResolver? secrets = null, string? selfBaseUrl = null) => new(
            Db, new Index(_operations), secrets ?? Secrets, new RedirectRefusalMappingTests.AllowAllGuard(), User, Http,
            _realIntegrationAuth
                ? new IntegrationAuthApplier(secrets ?? Secrets, OAuth, Db, Protector, User, Logs.For<IntegrationAuthApplier>())
                : new RedirectRefusalMappingTests.NoAuth(),
            new ConfigurationBuilder().AddInMemoryCollection(selfBaseUrl is null ? [] :
                [KeyValuePair.Create<string, string?>(RestOperationExecutor.SelfBaseUrlKey, selfBaseUrl)]).Build(),
            Logs.For<RestOperationExecutor>());

        public void Dispose() => Db.Dispose();

        /// <summary>
        /// The access token the fixture's OAuth grant returns (an integration linked to an oauth2 credential): the
        /// value the request's Bearer header carries. Only an oauth2-linked rig asks for one; any other grant throws.
        /// </summary>
        public const string OAuthToken = "noca-oauth-access-" + Canary;

        public FixedOAuth OAuth { get; } = new();

        internal sealed class FixedOAuth : IIntegrationOAuthTokenService
        {
            public int Grants;
            public Task<string> GetAccessTokenAsync(IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller,
                CancellationToken ct)
            {
                if (auth.Method != IntegrationAuthConfig.MethodOAuthClientCredentials)
                    throw new InvalidOperationException("no OAuth grant is expected for a non-OAuth integration");
                Interlocked.Increment(ref Grants);
                return Task.FromResult(OAuthToken);
            }
            public void Invalidate(Guid integrationId) { }
        }

        private sealed class Index(ApiOperation[] ops) : IApiSpecIndex
        {
            private readonly ApiOperation[] _ops = ops;
            public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
            public IReadOnlyList<ApiOperation> All() => _ops;
            public IReadOnlyList<ApiOperation> Search(string keyword, string? api = null, string? method = null) => _ops;
            public ApiOperation? GetByOperationId(string operationId) => _ops.FirstOrDefault(o => o.OperationId == operationId);
        }
    }

    // A resolver whose answer changes on every resolution (a secret rotated between two reads): each marker becomes
    // `<prefix>-r<n>`, n counting every resolution. Masking that depended on a second resolution would mask another
    // value than the one sent.
    internal sealed class RotatingResolver(string prefix) : ISecretResolver
    {
        public int Resolutions;

        public Task<string?> ResolveAsync(string source, string idOrName, string field, CancellationToken ct) =>
            Task.FromResult<string?>(Next());

        public Task<string> SubstituteAsync(string template, CancellationToken ct) => SubstituteAsync(template, false, ct);

        public Task<string> SubstituteAsync(string template, bool allowSessionRefs, CancellationToken ct)
        {
            foreach (var reference in SecretResolver.References(template))
            {
                var at = template.IndexOf(reference.Raw, StringComparison.Ordinal);
                template = template[..at] + Next() + template[(at + reference.Raw.Length)..];
            }
            return Task.FromResult(template);
        }

        private string Next() => $"{prefix}-r{Interlocked.Increment(ref Resolutions)}";
    }

    /// <summary>An upstream reply naming the Basic login it was sent (a "whoami"): the username alone, and in text.</summary>
    public static string WhoAmI(string? authorization)
    {
        var user = authorization is { } a && a.StartsWith("Basic ", StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(a["Basic ".Length..])).Split(':')[0]
            : "anonymous";
        return JsonSerializer.Serialize(new { whoami = user, greeting = $"signed in as {user}" });
    }

    // An upstream that answers with everything it was sent: the request line, the body, every header (and a Basic
    // credential decoded), in the body and in a response header. The worst case for "the secret was only sent".
    internal sealed class EchoHttp : IHttpClientFactory
    {
        public int Calls;
        public string? LastAuthorization;
        public string? LastBody;
        public string? LastUri;
        public Uri? LastRequestUri;
        public Dictionary<string, string> LastHeaders = [];
        public HttpStatusCode Status = HttpStatusCode.OK;
        /// <summary>When set, the raw JSON response body, given the request's Authorization header (instead of the echo).</summary>
        public Func<string?, string>? Reply;
        /// <summary>The media type the reply is sent as.</summary>
        public string ReplyMediaType = "application/json";
        /// <summary>
        /// When set, the response headers, given the request's headers, INSTEAD of the echo headers: a test can make the
        /// headers carry only an encoded form of what was sent, so their masking is told apart from the plain echo's.
        /// </summary>
        public Func<IReadOnlyDictionary<string, string>, IEnumerable<KeyValuePair<string, string>>>? ReplyHeaders;

        public HttpClient CreateClient(string name) => new(new Transport(this));

        private sealed class Transport(EchoHttp owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.Calls);
                owner.LastAuthorization = request.Headers.Authorization?.ToString();
                owner.LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
                owner.LastUri = request.RequestUri?.ToString();
                owner.LastRequestUri = request.RequestUri;
                string? decoded = null;
                if (request.Headers.Authorization is { Scheme: "Basic", Parameter: { } p })
                    decoded = Encoding.UTF8.GetString(Convert.FromBase64String(p));
                var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value));
                owner.LastHeaders = headers;
                var body = owner.Reply is { } reply ? reply(owner.LastAuthorization) : JsonSerializer.Serialize(new
                {
                    echo_auth = owner.LastAuthorization,
                    echo_basic_decoded = decoded,
                    echo_body = owner.LastBody,
                    echo_uri = owner.LastUri,
                    echo_headers = headers,
                    note = $"you sent {owner.LastAuthorization}",
                });
                var response = new HttpResponseMessage(owner.Status)
                {
                    Content = new StringContent(body, Encoding.UTF8, owner.ReplyMediaType),
                };
                if (owner.ReplyHeaders is { } replyHeaders)
                {
                    foreach (var (name, value) in replyHeaders(headers)) response.Headers.TryAddWithoutValidation(name, value);
                    return response;
                }
                response.Headers.TryAddWithoutValidation("X-Echo-Auth", owner.LastAuthorization ?? "none");
                // The request line and every request header, back in response headers too.
                response.Headers.TryAddWithoutValidation("X-Echo-Uri", request.RequestUri?.AbsoluteUri ?? "none");
                response.Headers.TryAddWithoutValidation("X-Echo-Uri-Text", owner.LastUri ?? "none");
                response.Headers.TryAddWithoutValidation("X-Echo-Headers",
                    string.Join("; ", headers.Select(h => $"{h.Key}={h.Value}")));
                return response;
            }
        }
    }

    // ─── SSH / device_connect / Ansible: inventory with one scoped, one out-of-scope and one unscoped device ───

    internal sealed class DeviceRig : IDisposable
    {
        public const string Pin = "SHA256:noca-pin-placeholder";

        private readonly string _name = $"noca-devices-{Guid.NewGuid()}";
        private readonly List<AppDbContext> _opened = [];
        public Protector Protector { get; } = new();
        public CapturingTrace Trace { get; } = new();
        public CapturingLoggerProvider Logs { get; } = new();

        /// <summary>The in-scope credential every device but unscoped-1 is linked to.</summary>
        public Guid ScopedCredentialId { get; } = Guid.NewGuid();

        /// <param name="scopedPassword">The scoped credential's material (password, and key and passphrase unless given).</param>
        /// <param name="scopedUsername">The scoped credential's username.</param>
        /// <param name="scopedAuthMethod">The scoped credential's auth method (password unless given).</param>
        /// <param name="scopedPrivateKey">The scoped credential's private key (<paramref name="scopedPassword"/> unless given).</param>
        /// <param name="scopedKeyPassphrase">The scoped credential's key passphrase (<paramref name="scopedPassword"/> unless given).</param>
        public DeviceRig(string? edgePin = Pin, string scopedPassword = Canary, string scopedUsername = "noca-user",
            string scopedAuthMethod = Credential.AuthMethodPassword, string? scopedPrivateKey = null, string? scopedKeyPassphrase = null)
        {
            using var db = Db();
            var scoped = ScopedCredentialId;
            var unscoped = Guid.NewGuid();
            db.Credentials.AddRange(
                new Credential
                {
                    CredentialId = scoped, Name = "noca-cred", AuthMethod = scopedAuthMethod,
                    Username = scopedUsername, EncryptedPassword = Protector.Encrypt(scopedPassword),
                    EncryptedPrivateKey = Protector.Encrypt(scopedPrivateKey ?? scopedPassword),
                    EncryptedKeyPassphrase = Protector.Encrypt(scopedKeyPassphrase ?? scopedPassword),
                    IsActive = true, AllowedHosts = Scope,
                },
                new Credential
                {
                    CredentialId = unscoped, Name = "noca-unscoped", AuthMethod = Credential.AuthMethodPassword,
                    Username = "noca-user", EncryptedPassword = Protector.Encrypt(Canary), IsActive = true,
                });
            db.Secrets.Add(new Secret
            {
                SecretId = Guid.NewGuid(), Name = "noca-canary", EncryptedValue = Protector.Encrypt(Canary)!,
            });
            db.Devices.AddRange(
                new Device
                {
                    DeviceId = Guid.NewGuid(), DeviceName = "edge-1", IpAddress = InScopeIp, Platform = "cisco_ios",
                    CredentialId = scoped, ExpectedSshHostKeyFingerprint = edgePin, AllowDraft = true, IsActive = true,
                },
                new Device
                {
                    DeviceId = Guid.NewGuid(), DeviceName = "outside-1", IpAddress = OutOfScopeIp, Platform = "cisco_ios",
                    CredentialId = scoped, ExpectedSshHostKeyFingerprint = Pin, AllowDraft = true, IsActive = true,
                },
                new Device
                {
                    DeviceId = Guid.NewGuid(), DeviceName = "unscoped-1", IpAddress = UnscopedIp, Platform = "cisco_ios",
                    CredentialId = unscoped, ExpectedSshHostKeyFingerprint = Pin, AllowDraft = true, IsActive = true,
                });
            db.SaveChanges();
        }

        /// <summary>One more active device linked to the scoped credential.</summary>
        public void AddDevice(string name, string ip, string? pin, Guid? pythonEnvironmentId = null)
        {
            using var db = Db();
            db.Devices.Add(new Device
            {
                DeviceId = Guid.NewGuid(), DeviceName = name, IpAddress = ip, Platform = "cisco_ios",
                CredentialId = ScopedCredentialId, ExpectedSshHostKeyFingerprint = pin, AllowDraft = true, IsActive = true,
                PythonEnvironmentId = pythonEnvironmentId,
            });
            db.SaveChanges();
        }

        public AppDbContext Db()
        {
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_name).Options);
            _opened.Add(db);
            return db;
        }

        public (SshSnippetHandler Handler, EchoRunner Runner) Ssh(string role = "admin")
        {
            var runner = new EchoRunner();
            var db = Db();
            var user = new HardeningTestUser(role);
            return (new SshSnippetHandler(db, Protector, Resolver(db, Protector, user, Trace), runner, RealSshPolicy(),
                user, Logs.For<SshSnippetHandler>()), runner);
        }

        public (Services.Ai.Tools.Handlers.DeviceConnectHandler Tool, EchoRunner Runner) DeviceConnect(string role = "admin")
        {
            var runner = new EchoRunner();
            return (new Services.Ai.Tools.Handlers.DeviceConnectHandler(Db(), new HardeningTestUser(role), Protector, runner,
                RealSshPolicy(), new Services.Workflow.WorkflowExecutionScope(),
                Logs.For<Services.Ai.Tools.Handlers.DeviceConnectHandler>()), runner);
        }

        public AnsiblePlaybookSnippetHandler Ansible(ISshHostKeyScanner? scanner = null, string role = "admin",
            IPythonEnvironmentResolver? environments = null, string? tempRoot = null, int minimumTimeoutSeconds = 10,
            TimeSpan? outputGrace = null, Services.Worker.ChildProcessExit.Killer? killer = null,
            Action<string>? deleteDirectory = null) =>
            new(Db(), Protector, new HardeningTestUser(role), Logs.For<AnsiblePlaybookSnippetHandler>(), environments,
                hostKeys: scanner ?? new FixedScanner([]))
            {
                TempRoot = tempRoot ?? Path.GetTempPath(),
                MinimumTimeoutSeconds = minimumTimeoutSeconds,
                OutputGrace = outputGrace ?? Services.Worker.ChildProcessExit.DefaultOutputGrace,
                ProcessKiller = killer ?? Services.Worker.ChildProcessExit.Killer.Default,
                DeleteDirectory = deleteDirectory ?? AnsiblePlaybookSnippetHandler.RemoveDirectory,
            };

        public void Dispose()
        {
            foreach (var db in _opened) db.Dispose();
        }
    }

    // A device that echoes back everything it was given, password, private key and key passphrase included: the worst
    // case for output. With
    // `FailWith` set, the runner fails instead (an auth failure, a timeout, …) and its error echoes the same material,
    // the worst case for the failure path.
    internal sealed class EchoRunner : ISshCommandRunner
    {
        public int Calls;
        public SshRunRequest? Last;
        public string? FailWith;

        /// <summary>
        /// Set: the session completes, but the row of the command named <see cref="FailingCommand"/> is unsuccessful,
        /// with this error text (null: no error, only <see cref="FailingOutput"/>) built from the request — a device
        /// that rejected one command and echoed something with it.
        /// </summary>
        public string? FailingCommand;
        public Func<SshRunRequest, string?>? FailingError;
        public Func<SshRunRequest, string?>? FailingOutput;

        /// <summary>Set: a completed session that was the SSH-fallback retry, after a first attempt failing with this text.</summary>
        public Func<SshRunRequest, string>? FallbackFrom;

        public Task<SshRunOutcome> RunAsync(SshRunRequest request, CancellationToken ct)
        {
            Calls++;
            Last = request;
            var echo = $"login as {request.Username} with {request.Password} key {request.PrivateKey} enable {request.EnableSecret}"
                + $" passphrase {request.KeyPassphrase}";
            if (FailWith is not null)
                return Task.FromResult(SshRunOutcome.Fail(FailWith, $"{FailWith}: device refused {echo}", 5)
                    .WithEnvironment("system", fallbackFrom: $"first attempt: {echo}"));
            var outcome = SshRunOutcome.Success(new SshRunResult
            {
                DeviceType = "cisco_ios",
                Results = request.Commands
                    .Select(c => c == FailingCommand
                        ? new SshCommandResult
                        {
                            Command = c, Ok = false, ElapsedMs = 1,
                            Error = FailingError?.Invoke(request), Output = FailingOutput?.Invoke(request) ?? string.Empty,
                        }
                        : new SshCommandResult { Command = c, Output = echo, Ok = true, ElapsedMs = 1 })
                    .ToList(),
            });
            return Task.FromResult(FallbackFrom is null ? outcome : outcome.WithEnvironment("system", fallbackFrom: FallbackFrom(request)));
        }
    }

    internal sealed class FixedScanner(IReadOnlyList<SshHostKey> keys, Exception? error = null) : ISshHostKeyScanner
    {
        public int Scans;
        public readonly List<Guid?> Environments = [];
        public Task<IReadOnlyList<SshHostKey>> ScanAsync(string host, int port, Guid? pythonEnvironmentId, CancellationToken ct)
        {
            Interlocked.Increment(ref Scans);
            lock (Environments) Environments.Add(pythonEnvironmentId);
            if (error is not null) throw error;
            return Task.FromResult(keys);
        }
    }

    // A target that takes `delay` to answer the key exchange (and honours cancellation while it does).
    internal sealed class SlowScanner(TimeSpan delay, IReadOnlyList<SshHostKey> keys) : ISshHostKeyScanner
    {
        public int Scans;
        public async Task<IReadOnlyList<SshHostKey>> ScanAsync(string host, int port, Guid? pythonEnvironmentId, CancellationToken ct)
        {
            Interlocked.Increment(ref Scans);
            await Task.Delay(delay, ct);
            return keys;
        }
    }

    // Python environments by id, and an optional SSH fallback; anything else is unavailable.
    internal sealed class FakeEnvironments : IPythonEnvironmentResolver
    {
        public readonly Dictionary<Guid, ResolvedPythonEnvironment> Ready = [];
        public ResolvedPythonEnvironment? Fallback;

        public Task<ResolvedPythonEnvironment> ResolveAsync(Guid environmentId, CancellationToken ct) =>
            Ready.TryGetValue(environmentId, out var env)
                ? Task.FromResult(env)
                : throw new PythonEnvironmentUnavailableException($"Python environment {environmentId} is not ready");

        public Task<ResolvedPythonEnvironment?> FindSshFallbackAsync(CancellationToken ct) => Task.FromResult(Fallback);

        /// <summary>An environment whose interpreter (and bin dir) is <paramref name="binDir"/>.</summary>
        public ResolvedPythonEnvironment Add(string name, string binDir, string interpreter = "python3")
        {
            var env = new ResolvedPythonEnvironment(Guid.NewGuid(), name, binDir, Path.Combine(binDir, interpreter), binDir);
            Ready[env.Id] = env;
            return env;
        }
    }

    // A scratch directory of tiny executables (/bin/sh scripts) standing in for python3 and ansible-playbook, so a
    // test drives a real child process deterministically. Removed with the test.
    internal sealed class StubDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"noca-stubs-{Guid.NewGuid():N}");

        public StubDir() => Directory.CreateDirectory(Root);

        public string PathOf(string name) => Path.Combine(Root, name);

        /// <summary>Writes <paramref name="name"/> as an executable sh script (or a non-executable file).</summary>
        public string Script(string name, string body, bool executable = true)
        {
            var path = PathOf(name);
            File.WriteAllText(path, "#!/bin/sh\n" + body.Replace("\r\n", "\n") + "\n");
            File.SetUnixFileMode(path, executable
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                  | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return path;
        }

        public string Dir(string name)
        {
            var path = PathOf(name);
            Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>The lines a stub appended to <paramref name="name"/>, none when it never ran.</summary>
        public string[] Lines(string name) =>
            File.Exists(PathOf(name)) ? File.ReadAllLines(PathOf(name)) : [];

        /// <summary>Waits for a stub to write its pid to <paramref name="name"/>.</summary>
        public async Task<int> PidAsync(string name)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(PathOf(name)) && int.TryParse((await File.ReadAllTextAsync(PathOf(name))).Trim(), out var pid))
                    return pid;
                await Task.Delay(20);
            }
            throw new TimeoutException($"the stub never wrote {name}");
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>Whether process <paramref name="pid"/> is gone (or a zombie awaiting its reaper): it runs no more.</summary>
    public static bool ProcessGone(int pid)
    {
        var stat = $"/proc/{pid}/stat";
        if (!File.Exists(stat)) return true;
        try
        {
            var text = File.ReadAllText(stat);
            var state = text[(text.LastIndexOf(')') + 2)..].Split(' ')[0];
            return state is "Z" or "X";
        }
        catch (IOException)
        {
            return true;
        }
    }

    // A host key with a known fingerprint: random bytes stand in for the key blob (fingerprints hash the blob).
    public static SshHostKey NewHostKey()
    {
        var blob = new byte[64];
        Random.Shared.NextBytes(blob);
        return new SshHostKey("ssh-ed25519", Convert.ToBase64String(blob));
    }

    public static Services.Worker.SnippetRequest Step(string type, string json, string? code = null,
        Guid? pythonEnvironmentId = null, int timeoutSeconds = 60) => new()
    {
        NodeId = "n1", WorkflowId = Guid.Empty, SnippetId = Guid.NewGuid(), SnippetType = type,
        Input = JsonOf(json), Environment = "draft", Code = code, PythonEnvironmentId = pythonEnvironmentId,
        TimeoutSeconds = timeoutSeconds,
    };
}

// Tests that change process-wide state (environment variables every child process inherits) run alone: no other
// test runs while they do, so none starts a child that would inherit their values, nor reads them half-set.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "ProcessEnv";
}

// A test that needs a Linux host (a real child process, the Linux-only ansible_playbook step). Elsewhere it is
// reported as skipped, with the reason, instead of returning early and counting as a pass.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NocaLinuxFactAttribute : FactAttribute
{
    public NocaLinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/env") || !File.Exists("/bin/sh"))
            Skip = "Needs a Linux host with /usr/bin/env and /bin/sh; this host is not one.";
    }
}

// The same, for a theory.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NocaLinuxTheoryAttribute : TheoryAttribute
{
    public NocaLinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/env") || !File.Exists("/bin/sh"))
            Skip = "Needs a Linux host with /usr/bin/env and /bin/sh; this host is not one.";
    }
}
