using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Workflow;

namespace nashira_backend.Services.Ai.Tools.Handlers;

// Runs CLI commands on a registered device over SSH via the Python netmiko runner.
// Inventory-only: the device must exist with an assigned credential — the agent
// cannot supply ad-hoc hosts or credentials. Classified execute / single_confirm.
public sealed class DeviceConnectHandler : IToolHandler
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "device":{"type":"string","description":"Device name (from inventory) or its IP address"},
          "commands":{"type":"array","items":{"type":"string"},"minItems":1,"description":"CLI commands to run, in order"},
          "enable":{"type":"boolean","default":false,"description":"Enter enable/privileged mode before running"},
          "structured":{"type":"boolean","default":true,"description":"Parse output into records via TextFSM when available"},
          "stop_on_error":{"type":"boolean","default":true,"description":"Stop after the first failing command"}
        },"required":["device","commands"],"additionalProperties":false}
        """).RootElement.Clone();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly ISecretProtector _protector;
    private readonly ISshCommandRunner _runner;
    private readonly ISshCommandPolicy _policy;
    private readonly WorkflowExecutionScope _execScope;
    private readonly ILogger<DeviceConnectHandler> _logger;

    public DeviceConnectHandler(
        AppDbContext db,
        ICurrentUser user,
        ISecretProtector protector,
        ISshCommandRunner runner,
        ISshCommandPolicy policy,
        WorkflowExecutionScope execScope,
        ILogger<DeviceConnectHandler> logger)
    {
        _db = db;
        _user = user;
        _protector = protector;
        _runner = runner;
        _policy = policy;
        _execScope = execScope;
        _logger = logger;
    }

    public string Name => "device_connect";
    public string Description =>
        "Runs one or more CLI commands on a registered device over SSH (netmiko) and returns " +
        "their output. The device must exist in inventory with a credential assigned. Prefer " +
        "read-only 'show'/'display' commands; configuration changes are higher risk.";
    public JsonElement ParametersSchema => Schema;

    public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
    {
        if (!args.TryGetProperty("device", out var dEl) || dEl.ValueKind != JsonValueKind.String)
            return Err("device is required");
        var deviceRef = dEl.GetString()!.Trim();

        var commands = ReadCommands(args);
        if (commands.Count == 0)
            return Err("commands must be a non-empty array of strings");

        var policy = _policy.Evaluate(commands);
        // Coded and final (ToolFailure): only an administrator's setting changes the answer, so the call is neither
        // corrected nor run again.
        if (!policy.Allowed)
            return JsonSerializer.SerializeToElement(new
            {
                error = "blocked by SSH command policy — destructive command(s) not permitted: " +
                    $"{string.Join(", ", policy.Blocked)}. An admin must enable Ssh:AllowDestructiveCommands to run these.",
                error_code = Worker.Handlers.SshSnippetHandler.PolicyBlockedCode,
            });

        var enable = Bool(args, "enable", false);
        var structured = Bool(args, "structured", true);
        var stopOnError = Bool(args, "stop_on_error", true);

        var device = await _db.Devices.FirstOrDefaultAsync(
            d => d.IsActive
                 && (d.DeviceName == deviceRef || d.IpAddress == deviceRef), ct);
        if (device is null)
            return Err($"device '{deviceRef}' is not in inventory; SSH requires a registered device with a credential");

        // Inside a workflow run, the run's environment must be one the device allows.
        // Outside one (agent chat, direct API) Environment is null and nothing is
        // enforced — this gate is about which promotion stage may reach the box, not
        // about who may reach it, which is what RBAC already covers.
        if (DeviceEnvironmentPolicy.Refusal(device, _execScope.Environment) is { } refusal)
        {
            _logger.LogWarning("device.environment.refused device={Device} environment={Environment}",
                device.DeviceName, _execScope.Environment);
            // Coded and final (ToolFailure): only the device's settings change the answer, so it is not corrected.
            return Coded(refusal, Worker.Handlers.SshSnippetHandler.EnvironmentDeniedCode);
        }

        if (device.CredentialId is null)
            return Err($"device '{device.DeviceName}' has no credential assigned");

        var credential = await _db.Credentials.FirstOrDefaultAsync(
            c => c.IsActive && c.CredentialId == device.CredentialId, ct);
        if (credential is null)
            return Err($"the credential for device '{device.DeviceName}' was not found or is inactive");
        // The credential's scope, checked against the address it is about to be sent
        // to, before anything is decrypted (CredentialScope).
        if (!CredentialScope.Permits(credential, device.IpAddress))
        {
            _logger.LogWarning("ssh.credential.out_of_scope device={Device} credential={Cred}",
                device.DeviceName, credential.Name);
            return JsonSerializer.SerializeToElement(new
            {
                error = CredentialScope.OutOfScopeMessage(credential.Name, device.DeviceName),
                error_kind = CredentialScope.OutOfScopeCode,
                // Final (ToolFailure): the dispatcher neither corrects nor re-runs it.
                error_code = CredentialScope.OutOfScopeCode,
            });
        }
        // SSH understands password/key material only — a token/api_key/oauth2
        // credential can't open a device session, so fail with the reason instead
        // of a confusing decrypt/login error.
        if (credential.AuthMethod is not (Credential.AuthMethodPassword or Credential.AuthMethodKey))
            return Err(
                $"credential '{credential.Name}' is a '{credential.AuthMethod}' credential — device SSH needs auth_method 'password' or 'key'");
        if (string.IsNullOrWhiteSpace(credential.Username))
            return Err($"credential '{credential.Name}' has no username");

        string? password = null, privateKey = null, keyPassphrase = null;
        try
        {
            if (credential.AuthMethod == Credential.AuthMethodKey)
            {
                privateKey = _protector.Decrypt(credential.EncryptedPrivateKey);
                if (string.IsNullOrEmpty(privateKey))
                    return Err($"credential '{credential.Name}' is key-based but has no private key");
                keyPassphrase = _protector.Decrypt(credential.EncryptedKeyPassphrase);
            }
            else
            {
                password = _protector.Decrypt(credential.EncryptedPassword);
                if (string.IsNullOrEmpty(password))
                    return Err($"credential '{credential.Name}' has no password");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ssh.credential.decrypt_failed credential={Cred}", credential.Name);
            // Coded and final (ToolFailure): a key-ring problem no other arguments fix; nothing connected.
            return Coded("failed to decrypt the device credential", Worker.Handlers.SshSnippetHandler.DecryptFailedCode);
        }

        var request = new SshRunRequest
        {
            Host = device.IpAddress,
            Username = credential.Username!,
            Password = password,
            PrivateKey = privateKey,
            KeyPassphrase = keyPassphrase,
            // No dedicated enable-secret field yet; reuse the login password when enable is requested.
            EnableSecret = enable ? password : null,
            DeviceType = string.IsNullOrWhiteSpace(device.Platform) ? null : device.Platform,
            Commands = commands,
            StopOnError = stopOnError,
            UseStructured = structured,
            ExpectedFingerprint = device.ExpectedSshHostKeyFingerprint,
            PythonEnvironmentId = device.PythonEnvironmentId,
        };

        var outcome = await _runner.RunAsync(request, ct);
        // The material this session presented, masked out of whatever the device (or the runner's error) sends back:
        // a device that echoes its login must not hand the decrypted credential to the model (NOCA Phase 0). Values
        // only: the property names are this tool's result contract (the dispatcher reads `error` to know the call
        // failed), so a short password that collides with one must not rename it. And untrusted values only: the
        // status identifiers this backend writes (error_kind, device, …: SshRunOutcome.ControlledFields) are kept, so
        // a password "auth_failed" cannot rewrite the failure's classification.
        // Inside a command's `parsed` output the names are the device's too, so there they are masked like values; a
        // result in which a name still holds the material after that is withheld (SecretRedactor.RedactSshEnvelope).
        string[] material = [.. new[] { password, privateKey, keyPassphrase }.OfType<string>()];
        if (!outcome.Ok || outcome.Result is null)
        {
            _logger.LogWarning("ssh.exec.failed device={Device} kind={Kind}", device.DeviceName, outcome.ErrorKind);
            return Masked(JsonSerializer.SerializeToElement(new
            {
                error = outcome.Error ?? "SSH execution failed",
                error_kind = outcome.ErrorKind,
                device = device.DeviceName,
                host = device.IpAddress,
                python_environment = outcome.PythonEnvironment,
                ssh_env_fallback = outcome.SshEnvFallback,
                ssh_env_fallback_error = outcome.SshEnvFallbackError,
            }));
        }

        var result = outcome.Result;
        await PinHostKeyOnFirstSeenAsync(device, result, ct);

        var rows = result.Results.Select(r => new
        {
            command = r.Command,
            ok = r.Ok,
            output = r.Output,
            error = r.Error,
            elapsed_ms = r.ElapsedMs,
            parsed = structured ? r.Parsed : null,
        });

        return Masked(JsonSerializer.SerializeToElement(new
        {
            device = device.DeviceName,
            host = device.IpAddress,
            device_type = result.DeviceType,
            device_type_fallback = result.DeviceTypeFallback,
            host_key_fingerprint = result.HostKeyFingerprint,
            results = rows,
            // Which Python ran the session, and whether it was the automatic retry under
            // the SSH fallback environment (paramiko 5 dropped `ssh-rsa`).
            python_environment = outcome.PythonEnvironment,
            ssh_env_fallback = outcome.SshEnvFallback,
            ssh_env_fallback_error = outcome.SshEnvFallbackError,
        }));

        JsonElement Masked(JsonElement envelope)
        {
            if (material.Length == 0) return envelope;
            if (SecretRedactor.RedactSshEnvelope(envelope, material, SshRunOutcome.ControlledFields) is { } masked) return masked;
            _logger.LogWarning("ssh.exec.output_withheld device={Device}", device.DeviceName);
            return JsonSerializer.SerializeToElement(new
            {
                error = Worker.Handlers.SshSnippetHandler.OutputWithheldMessage,
                error_kind = Worker.Handlers.SshSnippetHandler.OutputWithheldCode,
                // Final (ToolFailure): the commands already ran, so running them again would repeat them on the device.
                error_code = Worker.Handlers.SshSnippetHandler.OutputWithheldCode,
                device = device.DeviceName,
                host = device.IpAddress,
            });
        }
    }

    // Trust-on-first-use: pin the SSH host key the first time we see it so later
    // connects are verified against it (the runner enforces the pin server-side).
    private async Task PinHostKeyOnFirstSeenAsync(Device device, SshRunResult result, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(device.ExpectedSshHostKeyFingerprint)
            || string.IsNullOrEmpty(result.HostKeyFingerprint))
            return;

        device.ExpectedSshHostKeyFingerprint = result.HostKeyFingerprint;
        device.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("ssh.host_key.first_seen device={Device} fingerprint={Fp}",
            device.DeviceName, result.HostKeyFingerprint);
    }

    private static List<string> ReadCommands(JsonElement args)
    {
        var list = new List<string>();
        if (args.TryGetProperty("commands", out var c) && c.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in c.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String) continue;
                var s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
            }
        }
        return list;
    }

    private static bool Bool(JsonElement a, string k, bool def) =>
        a.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : def;

    private static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });

    private static JsonElement Coded(string message, string code) =>
        JsonSerializer.SerializeToElement(new { error = message, error_code = code });
}
