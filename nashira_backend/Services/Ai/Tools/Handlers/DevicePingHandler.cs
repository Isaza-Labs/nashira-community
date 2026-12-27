using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Net;
using nashira_backend.Services.Workflow;
using DeviceEntity = nashira_backend.Data.Models.Device;

namespace nashira_backend.Services.Ai.Tools.Handlers;

// TCP reachability check on SSH port 22, for devices in the inventory only. No side effects, so it
// stays autonomous; that is exactly why it may not be a general-purpose port probe.
//
// The target is an active inventory device, named by its device name or by its address (an IP
// literal matches only an active device whose address is the same IP once both are normalized, so
// 198.51.100.1, ::ffff:198.51.100.1 and the shorthand forms IPAddress.Parse accepts all compare as one
// address). Anything else is refused with one fixed message, before any socket is opened, so the
// tool cannot be used to map which addresses answer.
//
// The device's address is then judged by EgressAddressPolicy (private ranges allowed, since that is
// where devices live; loopback, link-local, the metadata address and the other always-refused ranges
// refused), a host name is resolved once and the connection goes to the judged address, and inside a
// workflow run the run's environment must be one the device allows (DeviceEnvironmentPolicy), the
// same gate device_connect applies.
public sealed class DevicePingHandler : IToolHandler
{
    private const int SshPort = 22;

    // One message for every refusal that is about the target (not in inventory, inactive, refused
    // address, unresolvable name): naming the reason would tell the caller which addresses exist.
    public const string RefusedMessage =
        "device_ping only checks active inventory devices; pass the name (or the address) of a device in inventory";

    // The environment refusal keeps its structured code (environment_denied, final) but not the device's
    // name or the environments it allows; those go to the log.
    public const string EnvironmentRefusedMessage =
        "device_ping may not reach this device from this workflow run's environment";

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "device":{"type":"string","description":"Name of an active inventory device, or the IP address of one. Addresses that are not in inventory are refused."}
        },"required":["device"],"additionalProperties":false}
        """).RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly WorkflowExecutionScope _execScope;
    private readonly ILogger<DevicePingHandler> _logger;
    private readonly IEgressResolver _resolver;
    private readonly Func<IPEndPoint, CancellationToken, Task> _connect;

    public DevicePingHandler(AppDbContext db, ICurrentUser user, WorkflowExecutionScope execScope, ILogger<DevicePingHandler> logger)
        : this(db, user, execScope, logger, new DnsEgressResolver(), ConnectTcpAsync)
    {
    }

    // Tests replace the resolver and the connector, so they can prove no socket is opened on a refusal.
    internal DevicePingHandler(
        AppDbContext db, ICurrentUser user, WorkflowExecutionScope execScope, ILogger<DevicePingHandler> logger,
        IEgressResolver resolver, Func<IPEndPoint, CancellationToken, Task> connect)
    {
        _db = db;
        _user = user;
        _execScope = execScope;
        _logger = logger;
        _resolver = resolver;
        _connect = connect;
    }

    // Tests only: runs between the address match and the final load of the device, so an inventory edit can
    // be made in exactly that window.
    internal Func<Task>? AfterCandidateMatch { get; set; }

    public string Name => "device_ping";
    public string Description =>
        "Checks TCP reachability of an inventory device on SSH port 22. Pass the device name (or the IP " +
        "address of a device that is in inventory); addresses that are not in inventory are refused. " +
        "Returns reachable + latency_ms.";
    public JsonElement ParametersSchema => Schema;

    public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
    {
        if (!args.TryGetProperty("device", out var dEl) || dEl.ValueKind != JsonValueKind.String)
            return Err("device is required");

        var input = dEl.GetString()!.Trim();
        if (input.Length == 0) return Err("device is required");

        var device = await FindDeviceAsync(input, ct);
        if (device is null)
        {
            _logger.LogInformation("device.ping.refused reason=not_in_inventory");
            return Err(RefusedMessage);
        }

        // Inside a workflow run, the run's environment must be one the device allows (as device_connect).
        if (DeviceEnvironmentPolicy.Refusal(device, _execScope.Environment) is { } refusal)
        {
            _logger.LogWarning("device.environment.refused device={Device} environment={Environment} detail={Detail}",
                device.DeviceName, _execScope.Environment, refusal);
            return JsonSerializer.SerializeToElement(new
            {
                error = EnvironmentRefusedMessage,
                error_code = Worker.Handlers.SshSnippetHandler.EnvironmentDeniedCode,
            });
        }

        var target = await JudgeAddressAsync(device.IpAddress, ct);
        if (target is null)
        {
            _logger.LogWarning("device.ping.refused device={Device} reason=address_policy", device.DeviceName);
            return Err(RefusedMessage);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        var sw = Stopwatch.StartNew();
        bool reachable;
        try
        {
            await _connect(new IPEndPoint(target, SshPort), cts.Token);
            reachable = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            reachable = false;
        }
        sw.Stop();

        return JsonSerializer.SerializeToElement(new
        {
            device = device.DeviceName,
            ip = device.IpAddress,
            resolved_from = "inventory",
            port = SshPort,
            reachable,
            latency_ms = (int)sw.ElapsedMilliseconds,
        });
    }

    // An IP literal matches an active device whose address is that same IP (normalized); anything else is
    // matched by device name. The exact-text lookup runs first; the normalized comparison reads only the
    // addresses of active devices.
    private async Task<DeviceEntity?> FindDeviceAsync(string input, CancellationToken ct)
    {
        if (!IPAddress.TryParse(input, out var literal))
            return await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.IsActive && d.DeviceName == input, ct);

        var wanted = Normalize(literal);
        var exact = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.IsActive && d.IpAddress == input, ct);
        if (exact is not null) return exact;

        var candidates = await _db.Devices.AsNoTracking()
            .Where(d => d.IsActive)
            .Select(d => new { d.DeviceId, d.IpAddress })
            .ToListAsync(ct);
        var match = candidates.FirstOrDefault(c => SameAddress(c.IpAddress, wanted));
        if (match is null) return null;
        if (AfterCandidateMatch is { } hook) await hook();
        // Loaded again, and the address checked again on the row that is used: an inventory edit between the
        // two reads must not change where the check goes.
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.DeviceId == match.DeviceId && d.IsActive, ct);
        return device is not null && SameAddress(device.IpAddress, wanted) ? device : null;
    }

    private static bool SameAddress(string? stored, IPAddress wanted) =>
        IPAddress.TryParse((stored ?? string.Empty).Trim(), out var parsed) && Normalize(parsed).Equals(wanted);

    // The address the socket will go to, or null when the policy refuses it. A literal is judged as it is; a
    // host name is resolved once, every answer is judged (one refused answer refuses the name), and the
    // first judged answer is the one connected to, so no second lookup can change it.
    private async Task<IPAddress?> JudgeAddressAsync(string? address, CancellationToken ct)
    {
        var text = (address ?? string.Empty).Trim();
        if (text.Length == 0) return null;

        IPAddress[] answers;
        if (IPAddress.TryParse(text, out var literal))
        {
            answers = [literal];
        }
        else
        {
            try { answers = await _resolver.ResolveAsync(text, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        }
        if (answers is null || answers.Length == 0) return null;

        foreach (var answer in answers)
            if (EgressAddressPolicy.DenyReason(answer, allowPrivate: true, out _) is not null) return null;
        return Normalize(answers[0]);
    }

    internal static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static async Task ConnectTcpAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        using var tcp = new TcpClient(endpoint.AddressFamily);
        await tcp.ConnectAsync(endpoint, ct);
    }

    private static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });
}
