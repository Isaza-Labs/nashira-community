using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Workflow;

namespace nashira_backend.Services.Worker.Handlers;

// Runs CLI commands on an inventory device over SSH.
//
// A thin adapter, not a port: Nashira already owns the hard parts — the Python
// netmiko runner (ISshCommandRunner), the destructive-command policy, host-key
// pinning. This wires those to a workflow step and adds the one thing the agent
// path did not need: enforcing the run's environment against the device's allow
// trio, which is why the environment travels on SnippetRequest.
//
// Input keys follow workflow.v1 snippets/SPEC.md, canonical and alias alike:
//   commands (C) / command (A: one string)
//   device (C: inventory name or IP) / host (A: IP, resolved to an inventory
//     device — never an ad-hoc connection; no match is `not_found`)
//   credential (C: credential NAME, overrides the device's own — Admin, or an
//     Operator-assignable scoped credential; the scope is enforced at send time)
//   username, password, private_key, key_passphrase, enable_secret / enable —
//     secret material is accepted only as a ${secret:credential:…} reference,
//     resolved right before the wire. A plain value is refused: it is not portable,
//     it would land in the stored input snapshot, and the credential store exists so
//     it never has to be typed into a workflow. Every referenced credential must be
//     active and its allowed hosts (CredentialScope) must cover the device's address,
//     checked before anything is resolved; references to sources with no host scope
//     (secret, integration, ai_provider, session) are refused. Supplying a username
//     and material in the payload therefore never skips the scope check (NOCA Phase 0).
//   setup_commands — run before `commands`, and held to the same SSH command policy.
//   use_structured (C) / structured (A), stop_on_error, port, timeout_seconds,
//     device_type
//
// NonReversible by default — snippets/SPEC.md fixes `ssh` at `non_reversible`, and a
// handler floor is the one direction a snippet may not walk back (execution/SPEC.md
// §2). A `show` is a read, but the handler cannot prove that from the command text
// alone, and the cost of guessing wrong is a config push sitting in a rollback plan
// that promises a reversal nobody can perform. The price of the safe reading is that
// an ssh step is never auto-retried and never counted reversible.
public sealed partial class SshSnippetHandler : ISnippetHandler
{
    // The shape of a reference, in any case as the resolver's grammar reads it (SecretResolver: "${SECRET:…}" is the
    // marker it resolves): a mixed-case reference reaches the checks below (SecretResolver.IsSecretReference, the
    // credential source, the allowed hosts) instead of being refused here as a plain value.
    [GeneratedRegex(@"^\s*\$\{secret:[^}]+\}\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretReference();

    private readonly AppDbContext _db;
    private readonly ISecretProtector _protector;
    private readonly ISecretResolver _secrets;
    private readonly ISshCommandRunner _runner;
    private readonly ISshCommandPolicy _policy;
    private readonly ICurrentUser _user;
    private readonly ILogger<SshSnippetHandler> _logger;

    public SshSnippetHandler(
        AppDbContext db, ISecretProtector protector, ISecretResolver secrets, ISshCommandRunner runner,
        ISshCommandPolicy policy, ICurrentUser user, ILogger<SshSnippetHandler> logger)
    {
        _db = db;
        _protector = protector;
        _secrets = secrets;
        _runner = runner;
        _policy = policy;
        _user = user;
        _logger = logger;
    }

    public string Type => Data.Models.Snippet.TypeSsh;
    public IdempotencyKind DefaultIdempotency => IdempotencyKind.NonReversible;

    public async Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct)
    {
        var input = request.Input;
        var deviceRef = Str(input, "device");
        var hostRef = Str(input, "host");
        if (string.IsNullOrWhiteSpace(deviceRef) && string.IsNullOrWhiteSpace(hostRef))
            return SnippetResult.Fail("ssh needs a `device` (inventory name or IP) or a `host` (IP)", "bad_input");

        var commands = Commands(input);
        if (commands.Count == 0)
            return SnippetResult.Fail("ssh needs a non-empty `commands` array (or a `command`)", "bad_input");

        // setup_commands reach the device exactly like commands do (only their output is discarded), so they are
        // held to the same policy: a destructive command cannot be slipped in as "setup".
        var setupCommands = StringList(input, "setup_commands");
        var policy = _policy.Evaluate(setupCommands is null ? commands : [.. setupCommands, .. commands]);
        if (!policy.Allowed)
            return SnippetResult.Fail(
                "blocked by SSH command policy — destructive command(s) not permitted: " +
                string.Join(", ", policy.Blocked), PolicyBlockedCode);

        // Naming a stored credential is using stored secret material: Admin only, as
        // in SecretResolver, unless an Admin made that credential assignable and gave
        // it a scope (DeviceTrustPolicy R4). A name that does not exist and one the
        // caller may not use get the same refusal, so the answer does not say whether
        // the name exists. The device's own linked credential needs no such check
        // here — linking it is itself governed by DeviceTrustPolicy. Either way the
        // scope check below applies before anything is decrypted.
        var namedCredential = Str(input, "credential");
        if (!string.IsNullOrWhiteSpace(namedCredential) && !DeviceTrustPolicy.IsAdmin(_user))
        {
            var namedRow = await _db.Credentials.AsNoTracking().FirstOrDefaultAsync(
                c => c.IsActive && c.Name == namedCredential, ct);
            if (DeviceTrustPolicy.StepCredentialRefusal(_user, namedCredential, namedRow) is { } credentialRefusal)
            {
                _logger.LogWarning("workflow.ssh.credential_override_refused");
                return SnippetResult.Fail(credentialRefusal, SecretResolver.AccessDeniedCode);
            }
        }

        // `device` matches by name or IP; `host` is an address and matches by IP
        // only. Either way the target must be in inventory — the environment gate
        // and the host-key pin live on the device row, and a workflow must not be
        // able to reach a machine that has neither.
        Device? device;
        if (!string.IsNullOrWhiteSpace(deviceRef))
        {
            device = await _db.Devices.FirstOrDefaultAsync(
                d => d.IsActive && (d.DeviceName == deviceRef || d.IpAddress == deviceRef), ct);
            if (device is null)
                return SnippetResult.Fail($"device '{deviceRef}' is not in inventory", "not_found");
        }
        else
        {
            var ip = hostRef!.Trim();
            device = await _db.Devices.FirstOrDefaultAsync(d => d.IsActive && d.IpAddress == ip, ct);
            if (device is null)
                return SnippetResult.Fail(
                    $"host '{ip}' does not match any inventory device by IP — register it first", "not_found");
        }

        // The promotion-stage gate. Unlike the agent path, a workflow step always
        // has an environment, so this always applies.
        if (DeviceEnvironmentPolicy.Refusal(device, request.Environment) is { } refusal)
        {
            _logger.LogWarning("workflow.ssh.environment_refused device={Device} environment={Environment}",
                device.DeviceName, request.Environment);
            return SnippetResult.Fail(refusal, "environment_denied");
        }

        // Secret material from the payload. Only ${secret:credential:…} references are
        // accepted. Two passes: every reference present is checked first — its form, its
        // source (a stored credential), the caller's authority, and that the credential it
        // names may be sent to this device's address — and only once ALL of them pass is
        // any of them resolved. So a refused reference fails the step before anything is
        // decrypted, wherever it sits in the payload. The values are resolved here and
        // nowhere else.
        string? username = Str(input, "username");
        string? password = null, privateKey = null, keyPassphrase = null, enableSecret = null;
        // A username that came from a stored credential reference is masked out of the output like the material
        // (from 4 characters: a shorter one would mask ordinary words); a literal one stays readable.
        string? referencedUsername = null;
        try
        {
            var references = new List<(string Key, CheckedReference Reference)>();
            foreach (var (key, marker) in PayloadReferences(input, username))
                references.Add((key, await CheckReferenceAsync(key, marker, device, ct)));

            foreach (var (key, reference) in references)
            {
                var value = await ResolveCheckedAsync(key, reference, ct);
                switch (key)
                {
                    case "username": username = referencedUsername = value; break;
                    case "password": password = value; break;
                    case "private_key": privateKey = value; break;
                    case "key_passphrase": keyPassphrase = value; break;
                    default: enableSecret = value; break; // enable_secret, or its `enable` alias
                }
            }
        }
        catch (SecretInputException ex)
        {
            return SnippetResult.Fail(ex.Message, ex.Code);
        }

        // The credential: named in the payload, else the device's own. Skipped
        // when the payload supplied both the username and the material — every
        // credential those came from was already scope-checked above.
        var payloadHasMaterial = !string.IsNullOrEmpty(password) || !string.IsNullOrEmpty(privateKey);
        Credential? credential = null;
        if (!(payloadHasMaterial && !string.IsNullOrWhiteSpace(username)))
        {
            var credentialName = Str(input, "credential");
            if (!string.IsNullOrWhiteSpace(credentialName))
            {
                credential = await _db.Credentials.FirstOrDefaultAsync(
                    c => c.IsActive && c.Name == credentialName, ct);
                if (credential is null)
                    return SnippetResult.Fail($"no credential named '{credentialName}'", "not_found");
            }
            else
            {
                if (device.CredentialId is null)
                    return SnippetResult.Fail($"device '{device.DeviceName}' has no credential assigned", "no_credential");
                credential = await _db.Credentials.FirstOrDefaultAsync(
                    c => c.IsActive && c.CredentialId == device.CredentialId, ct);
                if (credential is null)
                    return SnippetResult.Fail($"the credential for '{device.DeviceName}' is missing or inactive", "no_credential");
            }

            // The credential's scope, checked against the address it is about to be
            // sent to, before anything is decrypted. Applies to the named credential
            // and the device's own alike, and to a credential used only for its
            // username: that is still this credential being presented to the device.
            if (!CredentialScope.Permits(credential, device.IpAddress))
            {
                _logger.LogWarning("workflow.ssh.credential_out_of_scope device={Device} credential={Credential}",
                    device.DeviceName, credential.Name);
                return SnippetResult.Fail(
                    CredentialScope.OutOfScopeMessage(credential.Name, device.DeviceName), CredentialScope.OutOfScopeCode);
            }

            if (credential.AuthMethod is not (Credential.AuthMethodPassword or Credential.AuthMethodKey))
                return SnippetResult.Fail(
                    $"credential '{credential.Name}' is '{credential.AuthMethod}' — device SSH needs 'password' or 'key'",
                    "bad_credential");

            if (string.IsNullOrWhiteSpace(username)) username = credential.Username;
            if (string.IsNullOrWhiteSpace(username))
                return SnippetResult.Fail($"credential '{credential.Name}' has no username", "bad_credential");

            if (!payloadHasMaterial)
            {
                try
                {
                    if (credential.AuthMethod == Credential.AuthMethodKey)
                    {
                        privateKey = _protector.Decrypt(credential.EncryptedPrivateKey);
                        if (string.IsNullOrEmpty(privateKey))
                            return SnippetResult.Fail($"credential '{credential.Name}' is key-based but has no key", "bad_credential");
                        keyPassphrase ??= _protector.Decrypt(credential.EncryptedKeyPassphrase);
                    }
                    else
                    {
                        password = _protector.Decrypt(credential.EncryptedPassword);
                        if (string.IsNullOrEmpty(password))
                            return SnippetResult.Fail($"credential '{credential.Name}' has no password", "bad_credential");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "workflow.ssh.decrypt_failed credential={Credential}", credential.Name);
                    return SnippetResult.Fail("failed to decrypt the device credential", "decrypt_failed");
                }
            }
        }

        if (enableSecret is null && Bool(input, "enable", false)) enableSecret = password;

        string[] material =
        [
            .. new[] { password, privateKey, keyPassphrase, enableSecret }.OfType<string>(),
            .. referencedUsername is { Length: >= 4 } ? new[] { referencedUsername } : [],
        ];
        var result = await RunAsync(input, device, commands, setupCommands, username!, password, privateKey, keyPassphrase,
            enableSecret, material, usernameIsMaterial: referencedUsername is { Length: >= 4 } && string.Equals(username, referencedUsername, StringComparison.Ordinal),
            ct);
        // The material this session presented, masked out of everything the step reports: a device that echoes its
        // login must not put a decrypted credential into the run record (NOCA Phase 0). A step that resolved a
        // payload reference is withheld whole by the node executor as well. Only string values are masked: the
        // output's property names (`error`, `results`, `stdout`, …) are the step's contract, read by name downstream,
        // and must survive a password that happens to collide with one. The status identifiers this backend writes
        // (error_kind, device, …: SshRunOutcome.ControlledFields) are kept too, so `error_kind` always matches the
        // step's ErrorCode; device output, command echoes and error text are what is masked. The one-line summaries in
        // Error and Logs were masked whole inside RunAsync, before a line was picked and cut (Summarize): a value cut
        // at the 200-character mark is no longer one this exact-value mask can find.
        // Inside a command's `parsed` output the property names are the device's too (a "<password> : failed" line parses
        // into a property named by the password), so there names are masked like values; and a result in which a name
        // still holds the material after that is withheld (failed, output replaced), never delivered.
        if (material.Length == 0) return result;
        var output = result.Output.ValueKind == JsonValueKind.Undefined
            ? result.Output
            : SecretRedactor.RedactSshEnvelope(result.Output, material, SshRunOutcome.ControlledFields);
        if (output is null)
        {
            _logger.LogWarning("workflow.ssh.output_withheld device={Device}", device.DeviceName);
            return new SnippetResult
            {
                Success = false,
                Change = result.Change,
                Retryable = false,
                ErrorCode = OutputWithheldCode,
                Output = JsonSerializer.SerializeToElement(new
                {
                    device = device.DeviceName,
                    host = device.IpAddress,
                    error = OutputWithheldMessage,
                    error_kind = OutputWithheldCode,
                }),
                Error = OutputWithheldMessage,
                Logs = SecretRedactor.Redact(result.Logs, material),
            };
        }
        return new SnippetResult
        {
            Success = result.Success,
            Change = result.Change,
            Retryable = result.Retryable,
            ErrorCode = result.ErrorCode,
            Output = output.Value,
            Error = SecretRedactor.Redact(result.Error, material) ?? string.Empty,
            Logs = SecretRedactor.Redact(result.Logs, material),
        };
    }

    private async Task<SnippetResult> RunAsync(JsonElement input, Device device, List<string> commands,
        List<string>? setupCommands, string username, string? password, string? privateKey, string? keyPassphrase,
        string? enableSecret, IReadOnlyCollection<string> material, bool usernameIsMaterial, CancellationToken ct)
    {

        var outcome = await _runner.RunAsync(new SshRunRequest
        {
            Host = device.IpAddress,
            Port = Int(input, "port", 22),
            Username = username,
            Password = password,
            PrivateKey = privateKey,
            KeyPassphrase = keyPassphrase,
            EnableSecret = enableSecret,
            DeviceType = Str(input, "device_type")
                ?? (string.IsNullOrWhiteSpace(device.Platform) ? null : device.Platform),
            Commands = commands,
            StopOnError = Bool(input, "stop_on_error", true),
            UseStructured = Bool(input, "use_structured", Bool(input, "structured", true)),
            TimeoutSeconds = Int(input, "timeout_seconds", 30),
            // These five were accepted as known keys and then dropped here, so a node
            // that set them ran as if it had not. The one that hurts is the prompt
            // pair: without `read_until_pattern` (or `use_timing`) a step cannot get
            // past `configure terminal` on a device whose prompt changes in config mode.
            SetupCommands = setupCommands,
            UseTiming = Bool(input, "use_timing", false),
            ReadUntilPattern = Str(input, "read_until_pattern"),
            PreserveAnsi = Bool(input, "preserve_ansi", false),
            DirectExec = NullableBool(input, "direct_exec"),
            ExpectedFingerprint = device.ExpectedSshHostKeyFingerprint,
            PythonEnvironmentId = device.PythonEnvironmentId,
            UsernameIsMaterial = usernameIsMaterial,
        }, ct);

        if (!outcome.Ok || outcome.Result is null)
        {
            _logger.LogWarning("workflow.ssh.failed device={Device} kind={Kind}",
                device.DeviceName, outcome.ErrorKind);
            return new SnippetResult
            {
                Success = false,
                // The commands live on the NODE, not on this snippet, so the same snippet
                // runs `show version` on one node and `configure terminal` on another. This
                // handler sees text going over a channel and output coming back; it cannot
                // tell which of those two it just did. The node declares (D1).
                Change = StepChange.AuthorDecides,
                Output = JsonSerializer.SerializeToElement(new
                {
                    device = device.DeviceName,
                    host = device.IpAddress,
                    error = outcome.Error ?? "SSH execution failed",
                    error_kind = outcome.ErrorKind,
                    python_environment = outcome.PythonEnvironment,
                    ssh_env_fallback = outcome.SshEnvFallback,
                    ssh_env_fallback_error = outcome.SshEnvFallbackError,
                }),
                Error = outcome.Error ?? "SSH execution failed",
                ErrorCode = outcome.ErrorKind ?? "ssh_failed",
                // A transport failure may be transient; a rejected key will not fix
                // itself on a retry.
                Retryable = outcome.ErrorKind is not ("auth_failed" or "host_key_mismatch"),
            };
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
            parsed = r.Parsed,
        }).ToList();

        var allOk = rows.All(r => r.ok);
        var failedRows = rows.Where(r => !r.ok).ToList();
        return new SnippetResult
        {
            Success = allOk,
                // The commands live on the NODE, not on this snippet, so the same snippet
                // runs `show version` on one node and `configure terminal` on another. This
                // handler sees text going over a channel and output coming back; it cannot
                // tell which of those two it just did. The node declares (D1).
                Change = StepChange.AuthorDecides,
            Output = JsonSerializer.SerializeToElement(new
            {
                device = device.DeviceName,
                host = device.IpAddress,
                device_type = result.DeviceType,
                host_key_fingerprint = result.HostKeyFingerprint,
                results = rows,
                // The contract's portable pair beside `results`: every command's
                // output in order, and an exit code a CLI session does not have.
                stdout = string.Join("\n", rows.Select(r => r.output ?? string.Empty)),
                exit_code = (int?)null,
                // Which Python spoke to the device, and whether that was the automatic
                // retry under the SSH fallback environment after paramiko refused the
                // device's host key algorithm (the original error is kept beside it).
                python_environment = outcome.PythonEnvironment,
                ssh_env_fallback = outcome.SshEnvFallback,
                ssh_env_fallback_error = outcome.SshEnvFallbackError,
            }),
            // "one or more commands failed" sent the reader into the payload to find
            // out which one and why, on a step whose whole point is the commands. Name
            // the first failure and say how many followed it.
            Error = allOk
                ? string.Empty
                : $"`{failedRows[0].command}` failed on {device.DeviceName}: "
                  + $"{Summarize(failedRows[0].error ?? failedRows[0].output, material)}"
                  + (failedRows.Count > 1 ? $" (and {failedRows.Count - 1} more command(s))" : string.Empty),
            ErrorCode = allOk ? null : "command_failed",
            Logs = $"{device.DeviceName} ({device.IpAddress}, {result.DeviceType}): "
                   + $"ran {rows.Count} command(s), {failedRows.Count} failed, "
                   + $"{rows.Sum(r => r.elapsed_ms)}ms total, python environment {outcome.PythonEnvironment}"
                   + (outcome.SshEnvFallback
                       ? $" (SSH fallback after: {Summarize(outcome.SshEnvFallbackError, material)})"
                       : string.Empty),
        };
    }

    private sealed class SecretInputException(string message, string code) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>The code (and fixed text) of a session whose output still held its credential after masking.</summary>
    public const string OutputWithheldCode = "output_withheld";

    /// <summary>A command the SSH command policy refuses (destructive, with destructive commands not enabled).</summary>
    public const string PolicyBlockedCode = "policy_blocked";
    public const string OutputWithheldMessage =
        "The device output was withheld: it echoed the session's credential in a way that could not be masked.";

    /// <summary>The code for a payload reference to a secret source that has no host scope.</summary>
    public const string UnscopedSecretSourceCode = "secret_source_refused";

    /// <summary>A stored device credential that could not be decrypted (fixed text; nothing connected).</summary>
    public const string DecryptFailedCode = "decrypt_failed";

    /// <summary>A device the run's environment may not reach (DeviceEnvironmentPolicy; nothing connected).</summary>
    public const string EnvironmentDeniedCode = "environment_denied";

    // The payload's secret references, in order, each in an accepted form (no lookup yet). A secret-bearing key
    // holds a ${secret:credential:…} reference or nothing — a plain value is refused: store it as a credential.
    // `username` is not secret material, so a plain value is fine, but a reference there presents that credential
    // to the device and is checked like any other. `enable` is enable_secret's alias when it is a string (a boolean
    // means "use the password").
    private static List<(string Key, string Marker)> PayloadReferences(JsonElement input, string? username)
    {
        var found = new List<(string Key, string Marker)>();
        if (!string.IsNullOrEmpty(username) && SecretReference().IsMatch(username))
            found.Add(("username", username.Trim()));

        var keys = new List<string> { "password", "private_key", "key_passphrase", "enable_secret" };
        if (string.IsNullOrEmpty(Str(input, "enable_secret")) && input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("enable", out var en) && en.ValueKind == JsonValueKind.String)
            keys.Add("enable");

        foreach (var key in keys)
        {
            var raw = Str(input, key);
            if (string.IsNullOrEmpty(raw)) continue;
            if (!SecretReference().IsMatch(raw))
                throw new SecretInputException(
                    $"`{key}` must be a ${{secret:credential:<name>:<field>}} reference, not a plain value — store it as a "
                    + "credential whose allowed hosts cover this device",
                    "bad_input");
            found.Add((key, raw.Trim()));
        }
        return found;
    }

    // A payload reference that passed every check: the credential row it names (permitted for the device) and the
    // field. Nothing has been decrypted to produce it.
    private sealed record CheckedReference(string Marker, Guid CredentialId, string Field);

    // The check half of the one path a payload reference is resolved by. The reference must
    // name a stored credential (the only source with allowed hosts); the caller must be an
    // Admin; the active row it names must permit this device's address. The refusal names
    // the credential reference and the device, never the scope.
    private async Task<CheckedReference> CheckReferenceAsync(string key, string marker, Device device, CancellationToken ct)
    {
        var reference = SecretResolver.IsSecretReference(marker) ? SecretResolver.References(marker).FirstOrDefault() : null;
        if (reference is null)
            throw new SecretInputException($"`{key}` must be a single ${{secret:credential:<name>:<field>}} reference", "bad_input");

        if (!string.Equals(reference.Source.Trim(), "credential", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("workflow.ssh.secret_source_refused device={Device} key={Key}", device.DeviceName, key);
            throw new SecretInputException(
                $"`{key}` may only reference a stored credential (${{secret:credential:<name>:<field>}}): a credential's "
                + "allowed hosts decide where it may be sent, and other secret sources have none",
                UnscopedSecretSourceCode);
        }

        // Stored material is Admin-only (SecretResolver decides the same way). Refused before the lookup, so a
        // non-Admin learns nothing about which credentials exist or where they are allowed.
        if (!DeviceTrustPolicy.IsAdmin(_user))
        {
            _logger.LogWarning("workflow.ssh.payload_reference_refused device={Device} key={Key}", device.DeviceName, key);
            throw new SecretInputException(SecretAccessPolicy.DeniedMessage, SecretResolver.AccessDeniedCode);
        }

        var idOrName = reference.IdOrName.Trim();
        Guid.TryParse(idOrName, out var id);
        var active = _db.Credentials.AsNoTracking().Where(c => c.IsActive);
        var row = id != Guid.Empty
            ? await active.FirstOrDefaultAsync(c => c.CredentialId == id, ct)
            : await active.FirstOrDefaultAsync(c => c.Name == idOrName, ct);
        if (row is null)
            throw new SecretInputException($"`{key}` references a secret that does not resolve: {marker}",
                "secret_unresolved");

        if (!CredentialScope.Permits(row, device.IpAddress))
        {
            _logger.LogWarning("workflow.ssh.credential_out_of_scope device={Device} credential={Credential} key={Key}",
                device.DeviceName, row.Name, key);
            throw new SecretInputException(
                CredentialScope.OutOfScopeMessage(row.Name, device.DeviceName), CredentialScope.OutOfScopeCode);
        }

        // The field, checked on the row as stored — without decrypting anything: one the credential has no such field
        // for, or holds nothing in, fails here, so no reference in the payload is resolved before every one is known
        // to resolve. `username` presents a login name, never secret material: a reference there names the username
        // field and nothing else (a password resolved into `username` would be sent, logged and echoed as a name).
        var field = reference.Field.Trim();
        if (string.Equals(key, "username", StringComparison.Ordinal)
            && !string.Equals(field, "username", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("workflow.ssh.username_reference_refused device={Device}", device.DeviceName);
            throw new SecretInputException(
                "`username` may only reference a credential's username field (${secret:credential:<name>:username})",
                "bad_input");
        }
        if (!StoredFieldPresent(row, field))
            throw new SecretInputException($"`{key}` references a secret that does not resolve: {marker}",
                "secret_unresolved");

        return new CheckedReference(marker, row.CredentialId, field);
    }

    // Whether the credential carries something in the field a reference names, read from the stored (encrypted) columns
    // without decrypting them. The names are SecretResolver's credential fields; any other name resolves to nothing.
    internal static bool StoredFieldPresent(Credential row, string field) => field.ToLowerInvariant() switch
    {
        "username" => !string.IsNullOrEmpty(row.Username),
        "password" => row.EncryptedPassword is { Length: > 0 },
        "private_key" or "privatekey" => row.EncryptedPrivateKey is { Length: > 0 },
        "passphrase" or "key_passphrase" => row.EncryptedKeyPassphrase is { Length: > 0 },
        "token" or "api_key" or "apikey" => row.EncryptedToken is { Length: > 0 },
        "client_secret" or "clientsecret" => row.EncryptedClientSecret is { Length: > 0 },
        "client_id" or "clientid" => !string.IsNullOrEmpty(row.ClientId),
        _ => false,
    };

    // The resolve half: the value is read by the checked row's id, so the row that was checked is the row that is
    // read. The reference must resolve, too — an unresolved marker sent as a password is a guaranteed auth failure
    // with a misleading cause.
    private async Task<string> ResolveCheckedAsync(string key, CheckedReference reference, CancellationToken ct)
    {
        var canonical = $"${{secret:credential:{reference.CredentialId}:{reference.Field}}}";
        var resolved = await _secrets.SubstituteAsync(canonical, ct);
        if (resolved.Contains("${secret:", StringComparison.OrdinalIgnoreCase))
            throw new SecretInputException($"`{key}` references a secret that does not resolve: {reference.Marker}",
                "secret_unresolved");
        return resolved;
    }

    // Device output is unbounded and a failure line is usually the first thing in it.
    // Enough to recognise the failure without putting a screen of banner text in the
    // step's error column — the full text is in the output payload.
    // The session's credential material is masked in the COMPLETE text first (NOCA Phase 0): only then is a line
    // picked and cut, so a value that straddles the cut, or sits on a later line that becomes the first after
    // trimming, is already the mask and no fragment of it survives the truncation.
    internal static string Summarize(string? text, IReadOnlyCollection<string> material)
    {
        if (string.IsNullOrWhiteSpace(text)) return "no output";
        text = SecretRedactor.Redact(text, material) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return "no output";
        var line = text.ReplaceLineEndings(Environment.NewLine)
                       .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                       .Select(l => l.Trim())
                       .FirstOrDefault(l => l.Length > 0)
                   ?? text.Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    // Trust-on-first-use, same as the agent path: pin what we saw so later
    // connects are verified against it.
    private async Task PinHostKeyOnFirstSeenAsync(Device device, SshRunResult result, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(device.ExpectedSshHostKeyFingerprint)
            || string.IsNullOrEmpty(result.HostKeyFingerprint))
            return;

        device.ExpectedSshHostKeyFingerprint = result.HostKeyFingerprint;
        device.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("workflow.ssh.host_key_pinned device={Device}", device.DeviceName);
    }

    // `commands` (array or lone string) or `command` (one string). Public so a
    // caller normalising a node can reuse the rule.
    internal static List<string> Commands(JsonElement input)
    {
        var list = new List<string>();
        if (input.ValueKind != JsonValueKind.Object) return list;
        if (!input.TryGetProperty("commands", out var c) && !input.TryGetProperty("command", out c)) return list;

        // Accept a lone string too: a one-command step should not need an array.
        if (c.ValueKind == JsonValueKind.String)
        {
            var single = c.GetString();
            if (!string.IsNullOrWhiteSpace(single)) list.Add(single!);
            return list;
        }
        if (c.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in c.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String) continue;
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
        }
        return list;
    }

    // A list of non-blank strings, or null when the key is absent or holds none — null
    // keeps the key out of the runner request instead of sending an empty array.
    private static List<string>? StringList(JsonElement e, string k)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<string>();
        foreach (var el in v.EnumerateArray())
            if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                list.Add(el.GetString()!);
        return list.Count == 0 ? null : list;
    }

    // Unset means "let the runner decide", which is different from false.
    private static bool? NullableBool(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static string? Str(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int Int(JsonElement e, string k, int def) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : def;

    private static bool Bool(JsonElement e, string k, bool def) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;
}
