using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Tools.Handlers;
using nashira_backend.Services.Net;
using nashira_backend.Services.Workflow;
using WorkflowEntity = nashira_backend.Data.Models.Workflow;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// device_ping is autonomous, so it must not be a general-purpose port probe. Only active inventory
// devices are checked (by name, or by an address that normalizes to the device's address), the device's
// address is judged by the egress address policy (private allowed, loopback/link-local/metadata refused),
// the run's environment is enforced inside a workflow run, and every refusal happens before a socket is
// opened, with one fixed message.
public sealed class DevicePingHardeningTests : IDisposable
{
    private readonly string _dbName = $"device-ping-{Guid.NewGuid()}";
    private readonly AppDbContext _db;
    private readonly List<IPEndPoint> _connects = [];
    private readonly WorkflowExecutionScope _scope = new();

    public DevicePingHardeningTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);
        Add("core-sw", "10.0.0.5");
        Add("loop-dev", "127.0.0.1");
        Add("meta-dev", "169.254.169.254");
        Add("old-sw", "10.0.0.9", active: false);
        Add("named-sw", "sw.example.test");
        Add("rebind-sw", "rebind.example.test");
        Add("prod-only", "10.0.0.11", draft: false, qa: false, production: true);
        Add("v6-sw", "2001:db8::5");
        Add("ula-sw", "fd00::5");
        Add("ula-fc-sw", "fc00::10");
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private void Add(string name, string address, bool active = true, bool draft = true, bool qa = true, bool production = false) =>
        _db.Devices.Add(new Device
        {
            DeviceId = Guid.NewGuid(), DeviceName = name, IpAddress = address, IsActive = active,
            AllowDraft = draft, AllowQa = qa, AllowProduction = production,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

    private DevicePingHandler Handler() => new(_db, new HardeningTestUser(), _scope, NullLogger<DevicePingHandler>.Instance,
        new FakeResolver(), (endpoint, _) =>
        {
            _connects.Add(endpoint);
            return Task.CompletedTask;
        });

    private async Task<JsonElement> Ping(string device) =>
        await Handler().ExecuteAsync(JsonSerializer.SerializeToElement(new { device }), default);

    [Theory]
    [InlineData("127.0.0.2")]          // loopback, not in inventory (127.0.0.1 is, as loop-dev)
    [InlineData("::1")]                // loopback, not in inventory
    [InlineData("169.254.169.253")]    // link-local, not in inventory (169.254.169.254 is, as meta-dev)
    [InlineData("10.0.0.99")]          // private, not in inventory
    [InlineData("fd12:3456::1")]       // IPv6 unique-local, not in inventory
    [InlineData("192.168.1.20")]
    [InlineData("203.0.113.7")]        // public, not in inventory
    [InlineData("10.0.0.9")]           // an inactive device's address
    [InlineData("no-such-device")]
    [InlineData("old-sw")]             // an inactive device's name
    public async Task Targets_outside_the_active_inventory_are_refused_before_any_socket(string target)
    {
        var result = await Ping(target);

        Assert.Equal(DevicePingHandler.RefusedMessage, result.GetProperty("error").GetString());
        Assert.False(result.TryGetProperty("reachable", out _));
        Assert.Empty(_connects);
    }

    [Theory]
    [InlineData("loop-dev")]
    [InlineData("127.0.0.1")]
    [InlineData("meta-dev")]
    [InlineData("169.254.169.254")]
    [InlineData("rebind-sw")]          // one of its answers is loopback
    [InlineData("ula-sw")]             // IPv6 unique-local (fc00::/7), in inventory
    [InlineData("fd00::5")]
    [InlineData("fd00:0000::0005")]    // the same address, another spelling
    [InlineData("ula-fc-sw")]
    [InlineData("fc00::10")]
    public async Task Inventory_devices_at_refused_addresses_get_the_same_fixed_refusal(string target)
    {
        // The literal 127.0.0.1 and 169.254.169.254 do match inventory devices here; the address policy
        // still refuses them, with the same message as a target that is not in inventory at all.
        var result = await Ping(target);

        Assert.Equal(DevicePingHandler.RefusedMessage, result.GetProperty("error").GetString());
        Assert.Empty(_connects);
    }

    [Theory]
    [InlineData("core-sw")]
    [InlineData("10.0.0.5")]
    [InlineData("::ffff:10.0.0.5")]    // the same address, normalized
    public async Task An_active_inventory_device_is_checked_by_name_or_by_its_address(string target)
    {
        var result = await Ping(target);

        Assert.False(result.TryGetProperty("error", out _));
        Assert.True(result.GetProperty("reachable").GetBoolean());
        Assert.Equal("core-sw", result.GetProperty("device").GetString());
        Assert.Equal("inventory", result.GetProperty("resolved_from").GetString());
        var endpoint = Assert.Single(_connects);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), endpoint.Address);
        Assert.Equal(22, endpoint.Port);
    }

    [Fact]
    public async Task An_ipv6_device_matches_its_address_in_any_spelling()
    {
        var result = await Ping("2001:0db8:0000:0000:0000:0000:0000:0005");
        Assert.Equal("v6-sw", result.GetProperty("device").GetString());
        Assert.Equal(IPAddress.Parse("2001:db8::5"), Assert.Single(_connects).Address);
    }

    [Fact]
    public async Task A_device_addressed_by_name_connects_to_the_judged_answer()
    {
        var result = await Ping("named-sw");

        Assert.True(result.GetProperty("reachable").GetBoolean());
        Assert.Equal(IPAddress.Parse("10.0.0.7"), Assert.Single(_connects).Address);
    }

    [Fact]
    public async Task Inside_a_workflow_run_the_device_must_allow_the_environment()
    {
        using (_scope.Enter(WorkflowEntity.EnvDraft))
        {
            var refused = await Ping("prod-only");
            Assert.Equal("environment_denied", refused.GetProperty("error_code").GetString());
            // Fixed text: neither the device's name nor the environments it allows.
            Assert.Equal(DevicePingHandler.EnvironmentRefusedMessage, refused.GetProperty("error").GetString());
            Assert.DoesNotContain("prod-only", refused.GetRawText());
            Assert.DoesNotContain("production", refused.GetProperty("error").GetString());
            Assert.Empty(_connects);
        }
        using (_scope.Enter(WorkflowEntity.EnvProduction))
        {
            var allowed = await Ping("prod-only");
            Assert.True(allowed.GetProperty("reachable").GetBoolean());
        }
        Assert.Single(_connects);
    }

    [Fact]
    public async Task An_unreachable_device_reports_reachable_false()
    {
        var handler = new DevicePingHandler(_db, new HardeningTestUser(), _scope, NullLogger<DevicePingHandler>.Instance,
            new FakeResolver(), (_, _) => throw new System.Net.Sockets.SocketException(10061));
        var result = await handler.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "core-sw" }), default);
        Assert.False(result.GetProperty("reachable").GetBoolean());
    }

    [Fact]
    public async Task An_inventory_edit_between_the_match_and_the_load_cannot_redirect_the_check()
    {
        // The literal matches core-sw by its address; before the device is loaded again, its address is
        // changed to another private address. The address policy would allow that one (private ranges are
        // allowed), so only the re-check that the final row still matches the literal keeps it from connecting.
        var handler = Handler();
        handler.AfterCandidateMatch = async () =>
        {
            await using var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(_dbName).Options);
            var device = await other.Devices.SingleAsync(d => d.DeviceName == "core-sw");
            device.IpAddress = "10.0.0.77";
            await other.SaveChangesAsync();
        };

        var result = await handler.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "::ffff:10.0.0.5" }), default);

        Assert.Equal(DevicePingHandler.RefusedMessage, result.GetProperty("error").GetString());
        Assert.Empty(_connects);
    }

    [Fact]
    public void The_description_and_schema_say_inventory_only()
    {
        var handler = Handler();
        Assert.Contains("inventory", handler.Description);
        Assert.Contains("refused", handler.Description);
        Assert.Contains("not in inventory are refused",
            handler.ParametersSchema.GetProperty("properties").GetProperty("device").GetProperty("description").GetString());
    }

    private sealed class FakeResolver : IEgressResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(host switch
        {
            "sw.example.test" => new[] { IPAddress.Parse("10.0.0.7") },
            "rebind.example.test" => new[] { IPAddress.Parse("10.0.0.8"), IPAddress.Loopback },
            _ => throw new System.Net.Sockets.SocketException(11001),
        });
    }
}
