using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration.Modules;
using nashira_backend.Controllers;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Errors;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Modules;
using nashira_backend.Services.Navigation;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests.Security.Integrations;

// The three permission PUTs through the MVC pipeline the application runs (routing, authorization, model
// binding and [ApiController] validation, the same conventions and filters, the domain error handler),
// built in process: no socket, no port. Bad list input gets one answer, in the usual error shape.
public class PermissionRoutesHttpTests
{
    private const string Required = "permissions (an array) is required";

    private sealed class Only(params Type[] controllers) : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) => controllers.Contains(typeInfo.AsType());
    }

    private sealed class AdminScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "test")), "test")));
    }

    private sealed record Host(RequestDelegate Pipeline, IServiceProvider Services);

    private static Host Build(AppDbContext db, ICurrentUser admin)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new DiagnosticListener("permission-routes"));
        services.AddSingleton<DiagnosticSource>(sp => sp.GetRequiredService<DiagnosticListener>());
        // As Program.cs configures the HTTP surface.
        services.AddControllers(options =>
            {
                options.Conventions.Add(new ModuleControllerConvention());
                options.Filters.Add<ModuleAvailabilityFilter>();
                options.Filters.Add<AuditMutationFilter>();
            })
            .AddApplicationPart(typeof(PermissionsController).Assembly)
            .ConfigureApplicationPartManager(m =>
            {
                foreach (var p in m.FeatureProviders.OfType<ControllerFeatureProvider>().ToList()) m.FeatureProviders.Remove(p);
                m.FeatureProviders.Add(new Only(typeof(PermissionsController), typeof(NavigationPermissionsController)));
            });
        services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, AdminScheme>("test", _ => { });
        services.AddAuthorization(options =>
        {
            options.AddPolicy("Admin", p => p.RequireRole("admin"));
            options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        });
        services.AddProblemDetails();
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.AddExceptionHandler<UniqueViolationExceptionHandler>();
        services.AddExceptionHandler<UnhandledExceptionHandler>();
        services.AddSingleton(ModuleSelection.Parse(null));
        services.AddSingleton(db);
        services.AddSingleton(admin);
        services.AddSingleton(Kit.Audit(db, admin));
        services.AddScoped<IPermissionCatalog>(_ => new PermissionCatalog(db, admin));
        services.AddScoped(_ => new NavigationPermissionService(db));
        var provider = services.BuildServiceProvider();

        var app = new ApplicationBuilder(provider);
        app.UseExceptionHandler();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(e => e.MapControllers());
        return new Host(app.Build(), provider);
    }

    private static async Task<(int Status, string ContentType, string Body)> PutAsync(Host host, string path, string body)
    {
        using var scope = host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Method = "PUT";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        var response = new MemoryStream();
        context.Response.Body = response;
        await host.Pipeline(context);
        return (context.Response.StatusCode, context.Response.ContentType ?? string.Empty, Encoding.UTF8.GetString(response.ToArray()));
    }

    private static async Task<(AppDbContext Db, Guid Target)> WorldAsync()
    {
        var db = Kit.NewDb();
        var target = Guid.NewGuid();
        db.Users.Add(new User { UserId = target, Username = "target", Email = "t@example.test", PasswordHash = "x", IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.Integrations.Add(new Integration
        {
            IntegrationId = Guid.NewGuid(), Name = "Shared Billing", Slug = "shared-billing", Type = "generic", BaseUrl = "https://billing.example.test",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy, Visibility = ConnectionVisibility.Shared,
        });
        db.UserToolPermissions.Add(new UserToolPermission { UserToolPermissionId = Guid.NewGuid(), UserId = target, ToolDomain = "integration:shared-billing", CanRead = true, IsActive = true });
        db.NavigationPermissions.Add(new NavigationPermission { NavigationPermissionId = Guid.NewGuid(), Role = "operator", PageKey = "/integrations", Visible = false, IsActive = true });
        await db.SaveChangesAsync();
        return (db, target);
    }

    // Everything a refused request could have changed, and the audit trail.
    private static async Task<string> StateAsync(AppDbContext db)
    {
        db.ChangeTracker.Clear();
        var tools = await db.UserToolPermissions.OrderBy(p => p.UserToolPermissionId)
            .Select(p => new { p.UserToolPermissionId, p.UserId, p.ToolDomain, p.CanRead, p.CanWrite, p.CanExecute, p.IsActive }).ToListAsync();
        var navigation = await db.NavigationPermissions.OrderBy(p => p.NavigationPermissionId)
            .Select(p => new { p.NavigationPermissionId, p.Role, p.UserId, p.PageKey, p.Visible, p.IsActive }).ToListAsync();
        return JsonSerializer.Serialize(new { tools, navigation, audit = await db.AuditEvents.CountAsync() });
    }

    public static IEnumerable<object[]> BadLists()
    {
        string[] routes = ["tools-existing", "tools-nobody", "navigation-role", "navigation-unknown-role", "navigation-user-existing", "navigation-user-nobody"];
        string[] bodies = ["{\"permissions\":null}", "", "null"];
        foreach (var route in routes)
            foreach (var body in bodies)
                yield return [route, body];
    }

    private static string Path(string route, Guid target) => route switch
    {
        "tools-existing" => $"/api/permissions/users/{target}",
        "tools-nobody" => $"/api/permissions/users/{Guid.NewGuid()}",
        "navigation-role" => "/api/navigation-permissions/roles/operator",
        // A role that does not exist: the list is checked first, so the answer is the same.
        "navigation-unknown-role" => "/api/navigation-permissions/roles/no-such-role",
        "navigation-user-existing" => $"/api/navigation-permissions/users/{target}",
        "navigation-user-nobody" => $"/api/navigation-permissions/users/{Guid.NewGuid()}",
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    [Theory]
    [MemberData(nameof(BadLists))]
    public async Task A_missing_or_null_list_is_one_400_in_the_usual_error_shape_and_changes_nothing(string route, string body)
    {
        var (db, target) = await WorldAsync();
        await using var _db = db;
        var host = Build(db, Kit.NewUser("admin"));
        var before = await StateAsync(db);

        var (status, contentType, text) = await PutAsync(host, Path(route, target), body);

        var shown = $"{status} {contentType} {text}";
        Assert.True(status == 400, shown);
        Assert.True(contentType.StartsWith("application/problem+json", StringComparison.Ordinal), shown);
        // Exactly the domain error envelope: nothing else (no trace id, no field map, no stack).
        var expected = JsonSerializer.Serialize(new
        {
            type = "https://httpstatuses.io/400", title = "validation_error", status = 400, detail = Required, error = Required, code = "validation_error",
        });
        Assert.True(expected == text, shown);
        Assert.Equal(before, await StateAsync(db));
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("navigation-role")]
    [InlineData("navigation-user")]
    public async Task An_empty_object_still_changes_nothing(string route)
    {
        var (db, target) = await WorldAsync();
        await using var _db = db;
        var host = Build(db, Kit.NewUser("admin"));
        var before = await StateAsync(db);
        var path = route switch
        {
            "tools" => Path("tools-existing", target),
            "navigation-role" => Path("navigation-role", target),
            _ => Path("navigation-user-existing", target),
        };

        var (status, _, text) = await PutAsync(host, path, "{}");

        Assert.True(status == 200, $"{status} {text}");
        var rows = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(JsonValueKind.Array, rows.ValueKind);
        // The rows and their values are as they were; only the self-audit of the (empty) change may be new.
        var after = JsonSerializer.Deserialize<JsonElement>(await StateAsync(db));
        var then = JsonSerializer.Deserialize<JsonElement>(before);
        Assert.Equal(then.GetProperty("tools").GetRawText(), after.GetProperty("tools").GetRawText());
        Assert.Equal(then.GetProperty("navigation").GetRawText(), after.GetProperty("navigation").GetRawText());
        if (route == "tools")
            Assert.True(rows.EnumerateArray().Single(r => r.GetProperty("tool_domain").GetString() == "integration:shared-billing").GetProperty("can_read").GetBoolean());
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("navigation-role")]
    [InlineData("navigation-user")]
    public async Task A_valid_list_still_saves(string route)
    {
        var (db, target) = await WorldAsync();
        await using var _db = db;
        var host = Build(db, Kit.NewUser("admin"));
        var (path, body) = route switch
        {
            "tools" => (Path("tools-existing", target), """{"permissions":[{"tool_domain":"integration:shared-billing","can_read":false,"can_write":true}]}"""),
            "navigation-role" => (Path("navigation-role", target), """{"permissions":[{"page_key":"/integrations","visible":true}]}"""),
            _ => (Path("navigation-user-existing", target), """{"permissions":[{"page_key":"/integrations","visible":true}]}"""),
        };

        var (status, _, text) = await PutAsync(host, path, body);

        Assert.True(status == 200, $"{status} {text}");
        db.ChangeTracker.Clear();
        if (route == "tools")
        {
            var row = await db.UserToolPermissions.SingleAsync(p => p.UserId == target && p.IsActive);
            Assert.Equal((false, true, false), (row.CanRead, row.CanWrite, row.CanExecute));
        }
        else if (route == "navigation-role")
            Assert.True((await db.NavigationPermissions.SingleAsync(p => p.Role == "operator" && p.UserId == null && p.IsActive)).Visible);
        else
            Assert.True((await db.NavigationPermissions.SingleAsync(p => p.UserId == target && p.IsActive)).Visible);
        Assert.True(await db.AuditEvents.AnyAsync());
    }
}
