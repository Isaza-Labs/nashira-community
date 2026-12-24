using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Python;
using nashira_backend.Services.Workflow;

namespace nashira_backend.Services.Worker.Handlers;

// Executes an Ansible playbook — FlowWeaver's `ansible_playbook`, with Nashira's
// targeting. The playbook YAML lives on the snippet row (`code`), like
// python_snippet scripts.
//
// Targets, per workflow.v1 snippets/SPEC.md:
//   hosts   (C) — an array of inventory device names (or IPs), or the string `all`
//   device  (A) — one inventory device, name or IP, exactly like the ssh snippet
//   host    (A) — an IP, resolved to an inventory device by IP exactly like the ssh
//                 snippet's `host` — never an ad-hoc target (no match is `not_found`)
//   targets (A) — same as `hosts`
// Every target is an inventory device and gets the run's environment gate (the same
// allow trio the ssh snippet enforces) and its credential's password — refused
// outright when the run's user is not an Admin (the playbook can read the password it
// is handed; DeviceTrustPolicy R5), and when the credential's allowed hosts do not
// cover the device's address (an unscoped credential covers none: CredentialScope
// fails closed).
//
// Host keys are verified, never skipped (NOCA Phase 0): every target needs a pinned
// host-key fingerprint, the key the device presents is matched against that pin
// before the play starts, and only the matching key is written to the run's own
// known_hosts, with ANSIBLE_HOST_KEY_CHECKING=True. A device with no pin, or one
// presenting another key, fails the step (`host_key_unverified`) before
// ansible-playbook runs. Payload keys named `ansible_*` are refused: as extra-vars
// they would override the inventory (`ansible_host`, `ansible_ssh_common_args`, …).
// The key is read with the device's own SSH stack (its Python environment, and the SSH
// fallback environment when paramiko refuses its host key algorithm), as the SSH runner
// that pinned it would. The inventory is keyed by address, so two distinct devices
// sharing one address cannot both be targets (`duplicate_target_address`, before
// anything starts).
//
// One deadline (the step's timeout) covers the whole execution: host-key verification,
// the play's exit and the end of its output all share it (ChildProcessExit). On that
// timeout, and on the caller's cancellation, the ansible-playbook process tree — and any
// descendant still holding its output — is killed and its exit awaited before the run's
// temp dir (owner-only, 0700) is removed; a cancellation is rethrown, a timeout is the
// step's `timeout` failure.
//
// The child process does not inherit the backend's environment: it gets an explicit
// allowlist (ChildEnvironment) and an isolated HOME/TMPDIR inside the run's temp dir,
// so the Data Protection keyring path, ConnectionStrings__*, ASPNETCORE_*, NASHIRA_*
// and any other host secret never reach the playbook.
// `hosts: all` means the run's target devices, which this handler is not handed —
// it fails with `not_supported` and says so rather than guessing.
//
// The inventory written for the run lists every host, and each host's password as its
// own `ansible_password` host variable — the variable the ssh and paramiko connection
// plugins read it from (they have no environment binding for it: ANSIBLE_SSH_PASS was
// silently ignored). The file is owner-only (0600) in the run's owner-only (0700) temp
// dir and deleted with it; a password is never on the command line, and a host with no
// credential gets none. The whole resolved input travels as --extra-vars so playbooks
// read runtime parameters via `{{ key }}` lookups.
// Key-based auth is not wired — matches the FlowWeaver handler's scope.
//
// Linux only: Windows returns a clear error rather than crashing on a missing
// `ansible-playbook` binary.
public sealed class AnsiblePlaybookSnippetHandler : ISnippetHandler
{
    private readonly AppDbContext _db;
    private readonly ISecretProtector _protector;
    private readonly ICurrentUser _user;
    private readonly ILogger<AnsiblePlaybookSnippetHandler> _logger;
    private readonly IPythonEnvironmentResolver? _environments;
    private readonly ISshHostKeyScanner _hostKeys;

    /// <summary>Where each run's temp dir is created. Settable so tests can observe the dir's lifecycle.</summary>
    internal string TempRoot { get; init; } = Path.GetTempPath();

    /// <summary>The lower bound of the step's timeout, in seconds. Settable so tests need not wait it out.</summary>
    internal int MinimumTimeoutSeconds { get; init; } = 10;

    /// <summary>How long the play's output may stay open after it exited (a descendant holding it). Settable for tests.</summary>
    internal TimeSpan OutputGrace { get; init; } = ChildProcessExit.DefaultOutputGrace;

    /// <summary>How the play's processes are signalled when they must be stopped. Settable so tests can make a kill fail.</summary>
    internal ChildProcessExit.Killer ProcessKiller { get; init; } = ChildProcessExit.Killer.Default;

    /// <summary>How the run's temp dir is removed once its play is gone. Settable so tests can make the removal fail.</summary>
    internal Action<string> DeleteDirectory { get; init; } = RemoveDirectory;

    internal static readonly Action<string> RemoveDirectory = path => Directory.Delete(path, recursive: true);

    /// <summary>
    /// What the play receives as <c>--extra-vars</c>: the whole resolved payload, so a
    /// playbook reads any runtime parameter the node supplied through an ordinary
    /// <c>{{ key }}</c> lookup.
    /// </summary>
    /// <remarks>
    /// Extracted from the run path so it can be observed without a Linux host and an
    /// `ansible-playbook` binary. It is the only part of this handler the interchange
    /// contract can assert: the payload the play is handed is what a portable workflow
    /// depends on, and it is invisible in the step's output — a run that passed the wrong
    /// variables and a run that passed the right ones look identical afterwards.
    ///
    /// The oracle does exactly this too (`AnsibleHandler.cs`, `input.GetRawText()`), which
    /// is why the contract describes the wide behaviour rather than the narrow one an
    /// earlier draft asserted.
    /// </remarks>
    public static string ExtraVarsJson(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object ? input.GetRawText() : "{}";

    public AnsiblePlaybookSnippetHandler(
        AppDbContext db, ISecretProtector protector, ICurrentUser user,
        ILogger<AnsiblePlaybookSnippetHandler> logger, IPythonEnvironmentResolver? environments = null,
        ISshHostKeyScanner? hostKeys = null)
    {
        _db = db;
        _protector = protector;
        _user = user;
        _logger = logger;
        _environments = environments;
        _hostKeys = hostKeys ?? new ParamikoHostKeyScanner();
    }

    public string Type => Data.Models.Snippet.TypeAnsiblePlaybook;

    // Playbooks mutate device state with no automatic compensation.
    public IdempotencyKind DefaultIdempotency => IdempotencyKind.NonReversible;

    // One line of the inventory the run is given. `HostKeyFingerprint` is the device's pin; `Device` its name;
    // `PythonEnvironmentId` the device's own Python environment (the SSH stack its host key is read with).
    internal sealed record Target(string Host, string? Username, string? Password,
        string? HostKeyFingerprint = null, string? Device = null, Guid? PythonEnvironmentId = null);

    /// <summary>The code for a target whose host key could not be verified against its pin.</summary>
    public const string HostKeyUnverifiedCode = "host_key_unverified";

    /// <summary>The code for targets the inventory could not tell apart: two distinct devices on one address.</summary>
    public const string DuplicateTargetAddressCode = "duplicate_target_address";

    /// <summary>A target's stored password could not be decrypted: the step fails before anything is scanned or started.</summary>
    public const string DecryptFailedCode = "decrypt_failed";

    public async Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return SnippetResult.Fail(
                "ansible_playbook only runs on Linux (container deployment)", "unsupported_platform");

        var input = request.Input;

        // Playbook source: the snippet body first, an inline override second.
        var playbook = request.Code;
        if (string.IsNullOrWhiteSpace(playbook)) playbook = Str(input, "playbook");
        if (string.IsNullOrWhiteSpace(playbook))
            return SnippetResult.Fail(
                "the snippet has no playbook — put the YAML in the snippet's `code`", "bad_input");

        var timeoutSec = Math.Clamp(request.TimeoutSeconds <= 0 ? 600 : request.TimeoutSeconds, MinimumTimeoutSeconds, 3600);

        // One deadline for the whole execution: verifying every target's host key (one scan per target) and the play
        // itself share the step's timeout, so a run with many slow targets cannot exceed it.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            return await ExecuteWithinDeadlineAsync(request, playbook!, timeoutSec, deadline.Token, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            _logger.LogWarning("workflow.ansible.timeout seconds={Seconds}", timeoutSec);
            return TimedOut(timeoutSec);
        }
    }

    private static SnippetResult TimedOut(int timeoutSec) =>
        SnippetResult.Fail($"ansible-playbook timed out after {timeoutSec}s", "timeout", retryable: true);

    // Everything after the step's deadline started: `deadline` is cancelled by the timeout or by the caller (`ct`).
    private async Task<SnippetResult> ExecuteWithinDeadlineAsync(
        SnippetRequest request, string playbook, int timeoutSec, CancellationToken deadline, CancellationToken ct)
    {
        var input = request.Input;

        var tmpDir = Path.Combine(TempRoot, $"na-ansible-{Guid.NewGuid():N}");
        // The play's ssh is pointed at the run's known_hosts by path (KnownHostsOption): a temp root it cannot be given
        // literally would point it somewhere else, so the step stops here, before any environment or credential is
        // resolved, host key scanned, file written or process started.
        if (!KnownHostsPathSupported(tmpDir))
            return SnippetResult.Fail(
                "the temp directory's path holds characters the play's ssh would expand (${…} or a control character); "
                + "the play was not started", UnsupportedTempPathCode);

        // The snippet's Python environment, when it names one: ansible-playbook is then
        // the environment's own (ansible-core installed into it), so a playbook can pin
        // the Ansible and collection dependencies it was written against. Resolved before
        // any credential is decrypted.
        ResolvedPythonEnvironment? environment = null;
        if (request.PythonEnvironmentId is { } environmentId)
        {
            if (_environments is null)
                return SnippetResult.Fail("Python environments are not available in this process",
                    PythonEnvironmentUnavailableException.Code);
            try
            {
                environment = await _environments.ResolveAsync(environmentId, deadline);
            }
            catch (PythonEnvironmentUnavailableException ex)
            {
                return SnippetResult.Fail(ex.Message, PythonEnvironmentUnavailableException.Code);
            }
            if (!File.Exists(Path.Combine(environment.BinDir, "ansible-playbook")))
                return SnippetResult.Fail(
                    $"Python environment '{environment.Name}' has no ansible-playbook — add ansible-core "
                    + "to its requirements, or clear the snippet's environment to use the image's",
                    PythonEnvironmentUnavailableException.Code);
        }

        var (targets, failure) = await ResolveTargetsAsync(input, request.Environment, deadline);
        if (failure is not null) return failure;

        // A login the inventory cannot carry exactly is refused before any scan, file or process: Ansible would
        // otherwise try another value (or fail to read the inventory) and report what it made of it.
        if (InventoryRefusal(targets) is { } unrepresentable)
        {
            _logger.LogWarning("workflow.ansible.credential_not_representable");
            return unrepresentable;
        }

        // Every target's host key, matched against its pin before anything is written or started.
        var (knownHosts, hostKeyFailure) = await VerifiedKnownHostsAsync(targets, deadline);
        if (hostKeyFailure is not null) return hostKeyFailure;

        var extraVarsJson = ExtraVarsJson(input);

        CreatePrivateDirectory(tmpDir);
        var playbookFile = Path.Combine(tmpDir, "playbook.yml");
        var inventoryFile = Path.Combine(tmpDir, "inventory.yml");
        var extraVarsFile = Path.Combine(tmpDir, "extra-vars.json");
        // False only while a started child may still be running: the temp dir is never removed from under it.
        var childGone = true;

        try
        {
            await File.WriteAllTextAsync(playbookFile, playbook, deadline);
            var layout = await PrepareRunDirectoryAsync(tmpDir, knownHosts, deadline);

            // Every host's password goes into the inventory as its own host variable — never on the command line
            // or in the environment — in a file created owner-only before anything is written to it.
            await WritePrivateFileAsync(inventoryFile, Inventory(targets), deadline);
            // The step's resolved inputs reach the play from an owner-only file (`--extra-vars @file`), not on the
            // command line, where any local user could read them in ps or /proc/<pid>/cmdline.
            await WritePrivateFileAsync(extraVarsFile, extraVarsJson, deadline);
            // What the play's output is masked for: each host's password and the username that came with it from the
            // stored credential (every Target username does: ResolveTargetsAsync takes both from the credential),
            // in every form Ansible renders text in (PasswordForms). Values under 4 characters are not masked inside
            // other text (RedactPasswords). The step's own status fields are not touched: host, hosts and the
            // stats keys are the targets' addresses, written from the targets, and ok / changed / exit_code are not
            // text, so a username that happens to equal an address fragment or a recap key costs no field and no count.
            var masked = targets.SelectMany(t => new[] { t.Password, t.Username })
                .Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.Ordinal).ToList();

            var psi = StartInfo(
                environment is null ? "ansible-playbook" : Path.Combine(environment.BinDir, "ansible-playbook"),
                ["-i", inventoryFile, playbookFile, "--extra-vars", "@" + extraVarsFile, "-l", "targets"],
                tmpDir,
                ChildEnvironment(Environment.GetEnvironmentVariables(), layout, environment?.BinDir,
                    environment?.Directory));

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            childGone = false;

            // The play's exit and the end of its output share the deadline: a descendant left holding an inherited
            // pipe cannot keep the step waiting past it. On the deadline and the caller's cancellation alike, the play
            // and everything it spawned are stopped before the finally below removes its working directory — and a
            // kill that did not take leaves the directory where it is.
            var run = await ChildProcessExit.RunAsync(proc, deadline, OutputGrace, ProcessKiller);
            childGone = run.Gone;
            // A kill that did not take (or could not be confirmed), finished run or not: the finally keeps the dir.
            if (!run.Gone) _logger.LogError("workflow.ansible.kill_incomplete");
            if (!run.Finished)
            {
                ct.ThrowIfCancellationRequested();
                _logger.LogWarning("workflow.ansible.timeout seconds={Seconds}", timeoutSec);
                return TimedOut(timeoutSec);
            }

            // The recap's counts are read from the play's own output: masking first would turn a password or username
            // that is also a recap key (`changed`, `failed`) into `[redacted]=2` and lose the count. Only the counts
            // come from the raw text; every text the step returns or records — the recap line included — is masked.
            var success = proc.ExitCode == 0;
            // Keyed by address: distinct targets never share one (ResolveTargetsAsync refuses that).
            var recaps = targets.ToDictionary(t => t.Host,
                t => ParsePlayRecap(run.Stdout, t.Host) is { } recap
                    ? recap with { Raw = RedactPasswords(recap.Raw, masked) }
                    : null);
            var stdout = RedactPasswords(run.Stdout, masked);
            var stderr = RedactPasswords(run.Stderr, masked);
            var firstHost = targets[0].Host;

            return new SnippetResult
            {
                Success = success,
                // Ansible reports it: every play recap carries a `changed=` count, and the
                // output below already aggregates them. A playbook that ran and changed
                // nothing is the case this whole signal exists to tell apart, and here it is
                // measured rather than assumed from the handler's tier.
                Change = recaps.Values.Any(r => r is { Changed: > 0 })
                    ? StepChange.Changed
                    : StepChange.Unchanged,
                Output = JsonSerializer.SerializeToElement(new
                {
                    // The contract's portable quartet.
                    ok = success,
                    changed = recaps.Values.Any(r => r is { Changed: > 0 }),
                    stdout,
                    stats = recaps.ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
                    exit_code = proc.ExitCode,
                    host = firstHost,
                    hosts = targets.Select(t => t.Host).ToList(),
                    // The PLAY RECAP line for the first target, so downstream steps can
                    // condition on ok/changed/failed without parsing full stdout.
                    recap = recaps[firstHost] is { } r ? new { raw = r.Raw } : null,
                }),
                Logs = $"exit={proc.ExitCode}\n--- stdout ---\n{stdout}\n--- stderr ---\n{stderr}",
                Error = success ? string.Empty : $"exit code {proc.ExitCode}: {stderr}".Trim(),
                ErrorCode = success ? null : "playbook_failed",
            };
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _logger.LogError(ex, "workflow.ansible.binary_missing");
            return SnippetResult.Fail(
                "ansible-playbook is not installed in the worker image", "binary_missing");
        }
        finally
        {
            if (childGone)
            {
                // The directory holds the inventory with the passwords: a deletion that failed is reported (fixed text,
                // the directory and the exception's type — never a file's contents), unlike a clean removal, and
                // unlike the intentional retention below.
                try { DeleteDirectory(tmpDir); }
                catch (Exception ex)
                {
                    _logger.LogError("workflow.ansible.temp_cleanup_failed temp_dir={Dir} error={ErrorType}",
                        tmpDir, ex.GetType().Name);
                }
            }
            else
            {
                // A child that did not exit after being killed may still be reading the playbook or inventory: its
                // directory is left (owner-only) rather than pulled from under it, and said so.
                _logger.LogError("workflow.ansible.child_still_running temp_dir_kept={Dir}", tmpDir);
            }
        }
    }

    // The run's temp dir, created owner-only (0700): it holds the inventory (with the passwords), the known_hosts
    // and the child's HOME and TMPDIR.
    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // Every target of the run, or the step's failure. Every target is an inventory
    // device: it gets the environment gate and then its linked credential — whose
    // scope must cover the device's address before anything is decrypted: an
    // out-of-scope (or unscoped) credential fails the step rather than letting the play
    // run without it. `host` is resolved to an inventory device by IP, never used as a
    // literal. Internal so the gate is testable without a Linux worker.
    internal async Task<(List<Target> Targets, SnippetResult? Failure)> ResolveTargetsAsync(
        JsonElement input, string? environment, CancellationToken ct)
    {
        var targets = new List<Target>();

        // Extra-vars outrank the inventory: a payload key like `ansible_host` would send the play (and the
        // device's password) to an address no scope check ever saw.
        if (ConnectionOverrideKeys(input) is { Count: > 0 } overrides)
            return (targets, SnippetResult.Fail(
                $"payload keys {string.Join(", ", overrides.Select(k => "`" + k + "`"))} are refused: `ansible_*` "
                + "variables would override the inventory's connection settings", "bad_input"));

        var (deviceRefs, all) = HostRefs(input);
        if (all)
            return (targets, SnippetResult.Fail(
                "`hosts: all` (the run's target devices) is not supported by this build — list the device names",
                "not_supported"));

        var lookups = deviceRefs.Select(r => (Ref: r, ByIpOnly: false)).ToList();
        // `host` is an address and matches an inventory device by IP only, like the ssh snippet's `host`.
        var hostRef = Str(input, "host")?.Trim();
        if (!string.IsNullOrWhiteSpace(hostRef)) lookups.Add((hostRef!, true));

        // The active devices' addresses, read the first time a reference is looked up by address (below).
        List<AddressRow>? addresses = null;
        foreach (var (deviceRef, byIpOnly) in lookups)
        {
            // A name names one device. An address can be shared by several active devices (inventory allows it), and
            // picking one of them would be a guess about where the play — and a password — goes: refused instead.
            var device = byIpOnly
                ? null
                : await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.IsActive && d.DeviceName == deviceRef, ct);
            if (device is null)
            {
                // Matched as one destination is matched everywhere else in this step (SameAddress): 2001:db8::1 and
                // 2001:0db8::1, or 192.0.2.1 and ::ffff:192.0.2.1, are one address, so neither the lookup nor the
                // ambiguity check can be passed by spelling it differently. Compared in memory (a canonical IP
                // comparison has no SQL form) over the active devices' ids, names and addresses, read once for this
                // resolution and reused for every address target; the one device chosen is then read whole.
                addresses ??= await _db.Devices.AsNoTracking()
                    .Where(d => d.IsActive)
                    .Select(d => new AddressRow(d.DeviceId, d.DeviceName, d.IpAddress))
                    .ToListAsync(ct);
                var matches = addresses
                    .Where(d => SameAddress(d.IpAddress, deviceRef))
                    .OrderBy(d => d.DeviceName, StringComparer.Ordinal)
                    .Take(2)
                    .ToList();
                if (matches.Count > 1)
                {
                    _logger.LogWarning("workflow.ansible.ambiguous_address devices={First},{Second}",
                        matches[0].DeviceName, matches[1].DeviceName);
                    return (targets, SnippetResult.Fail(
                        $"'{deviceRef}' is the address of more than one inventory device ('{matches[0].DeviceName}', "
                        + $"'{matches[1].DeviceName}', …) — name the device instead", DuplicateTargetAddressCode));
                }
                if (matches.Count == 1)
                {
                    // Still the device the address matched when its full record is read: active, and at that address
                    // (deactivated or readdressed since the projection was read, it is not found rather than used).
                    var id = matches[0].DeviceId;
                    var row = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.DeviceId == id && d.IsActive, ct);
                    device = row is not null && SameAddress(row.IpAddress, deviceRef) ? row : null;
                }
            }
            if (device is null)
                return (targets, byIpOnly
                    ? SnippetResult.Fail(
                        $"host '{deviceRef}' does not match any inventory device by IP — register it first", "not_found")
                    : SnippetResult.Fail($"device '{deviceRef}' is not in inventory", "not_found"));
            // The same device named twice (by name and by `host`) is one target.
            if (targets.Any(t => string.Equals(t.Device, device.DeviceName, StringComparison.Ordinal))) continue;
            // Two distinct devices on one address: the inventory, the host-key line and the play recap are all keyed
            // by address, so the run could not tell them apart (nor whose credential reached which). Refused before
            // this device's credential is read and before anything starts.
            if (targets.FirstOrDefault(t => SameAddress(t.Host, device.IpAddress)) is { } sameAddress)
            {
                _logger.LogWarning("workflow.ansible.duplicate_target_address devices={First},{Second}",
                    sameAddress.Device, device.DeviceName);
                return (targets, SnippetResult.Fail(
                    $"devices '{sameAddress.Device}' and '{device.DeviceName}' share the address {device.IpAddress}; one "
                    + "run cannot target both — list only one of them", DuplicateTargetAddressCode));
            }

            if (DeviceEnvironmentPolicy.Refusal(device, environment) is { } refusal)
            {
                _logger.LogWarning(
                    "workflow.ansible.environment_refused device={Device} environment={Environment}",
                    device.DeviceName, environment);
                return (targets, SnippetResult.Fail(refusal, "environment_denied"));
            }

            string? username = null, password = null;
            if (device.CredentialId is { } credId)
            {
                var credential = await _db.Credentials.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.IsActive && c.CredentialId == credId, ct);
                // Admin first, before the scope: a non-Admin learns nothing about scopes.
                // No OperatorAssignable delegation (unlike the ssh step): the playbook
                // can read the password it is handed. See DeviceTrustPolicy R5.
                if (DeviceTrustPolicy.PlaybookCredentialRefusal(_user, credential, device.DeviceName) is { } denied)
                {
                    _logger.LogWarning(
                        "workflow.ansible.credential_access_denied device={Device}", device.DeviceName);
                    return (targets, SnippetResult.Fail(denied, SecretResolver.AccessDeniedCode));
                }
                if (credential is not null && !CredentialScope.Permits(credential, device.IpAddress))
                {
                    _logger.LogWarning(
                        "workflow.ansible.credential_out_of_scope device={Device} credential={Credential}",
                        device.DeviceName, credential.Name);
                    return (targets, SnippetResult.Fail(
                        CredentialScope.OutOfScopeMessage(credential.Name, device.DeviceName),
                        CredentialScope.OutOfScopeCode));
                }
                if (DeviceTrustPolicy.HandsPasswordToPlaybook(credential))
                {
                    username = credential!.Username;
                    // Fail closed, as the ssh step does: a password that could not be decrypted is not "no password"
                    // (the play would run with none and report an authentication failure for a stored secret it
                    // never tried).
                    try
                    {
                        password = _protector.Decrypt(credential.EncryptedPassword);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "workflow.ansible.decrypt_failed credential={Credential}", credential.Name);
                        return (targets, SnippetResult.Fail("failed to decrypt the device credential", DecryptFailedCode));
                    }
                    if (password is null && credential.EncryptedPassword is { Length: > 0 })
                    {
                        _logger.LogError("workflow.ansible.decrypt_failed credential={Credential}", credential.Name);
                        return (targets, SnippetResult.Fail("failed to decrypt the device credential", DecryptFailedCode));
                    }
                }
            }
            targets.Add(new Target(device.IpAddress, username, password, device.ExpectedSshHostKeyFingerprint,
                device.DeviceName, device.PythonEnvironmentId));
        }

        if (targets.Count == 0)
            return (targets, SnippetResult.Fail(
                "cannot resolve a target — give `hosts` (inventory names), `device` (inventory name or IP) or `host` "
                + "(an inventory device's IP)",
                "bad_input"));

        return (targets, null);
    }

    // Top-level payload keys that would reach the play as connection variables.
    internal static List<string> ConnectionOverrideKeys(JsonElement input) =>
        input.ValueKind != JsonValueKind.Object
            ? []
            : input.EnumerateObject().Select(p => p.Name)
                .Where(n => n.TrimStart().StartsWith("ansible_", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .ToList();

    /// <summary>
    /// The known_hosts text for the run: for every target, the key it presents, only when it matches the device's
    /// pinned fingerprint. A target with no pin, or presenting no key that matches, fails the step: the play would
    /// otherwise have to trust whatever answered at that address. <paramref name="ct"/> is the step's deadline: a
    /// cancellation (the step's timeout or the caller's) ends the scans and propagates.
    /// </summary>
    internal async Task<(string KnownHosts, SnippetResult? Failure)> VerifiedKnownHostsAsync(
        IReadOnlyList<Target> targets, CancellationToken ct)
    {
        var lines = new StringBuilder();
        foreach (var target in targets)
        {
            var name = target.Device ?? target.Host;
            if (string.IsNullOrWhiteSpace(target.HostKeyFingerprint))
            {
                _logger.LogWarning("workflow.ansible.host_key_unpinned device={Device}", name);
                return (string.Empty, SnippetResult.Fail(
                    $"device '{name}' has no pinned SSH host key, so an Ansible run cannot verify it — connect to it once "
                    + "with an ssh step or device_connect (which pins the key it sees), or have an Admin set the pin",
                    HostKeyUnverifiedCode));
            }
            IReadOnlyList<SshHostKey> presented;
            try
            {
                presented = await _hostKeys.ScanAsync(target.Host, 22, target.PythonEnvironmentId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("workflow.ansible.host_key_scan_failed device={Device} error={Error}", name, ex.GetType().Name);
                presented = [];
            }
            var matching = presented.Where(k => SshHostKeyPins.Matches(target.HostKeyFingerprint, k.Fingerprint)).ToList();
            if (matching.Count == 0)
            {
                _logger.LogWarning("workflow.ansible.host_key_unverified device={Device} presented={Count}", name, presented.Count);
                return (string.Empty, SnippetResult.Fail(
                    $"device '{name}' did not present the SSH host key it is pinned to (or could not be reached to "
                    + "check it); the play was not started", HostKeyUnverifiedCode));
            }
            foreach (var key in matching) lines.Append(target.Host).Append(' ').Append(key.KeyType).Append(' ').Append(key.KeyBase64).Append('\n');
        }
        return (lines.ToString(), null);
    }

    /// <summary>
    /// Whether two inventory addresses are one destination: compared as IP addresses where both parse (so
    /// <c>2001:db8::1</c> and <c>2001:0db8:0:0::1</c>, or <c>10.0.0.1</c> and <c>::ffff:10.0.0.1</c>, are one), else as
    /// text without case or surrounding space. An IPv6 zone (scope id) is part of the destination: <c>fe80::1%eth0</c>
    /// and <c>fe80::1%eth1</c> are the same address on two links, so two different zones are two destinations. Zones are
    /// one when they name the same interface index (as the platform resolves them) or, unresolved, are the same number or
    /// the same name. An address written without a zone cannot be told apart from the same address with one, so the two
    /// count as one destination (the run refuses rather than guesses).
    /// </summary>
    private sealed record AddressRow(Guid DeviceId, string DeviceName, string IpAddress);

    internal static bool SameAddress(string? a, string? b)
    {
        if (a is null || b is null) return a == b;
        var x = a.Trim();
        var y = b.Trim();
        if (TryParseAddress(x, out var ipX, out var zoneX, out var scopeX) && TryParseAddress(y, out var ipY, out var zoneY, out var scopeY))
            return Canonical(ipX).Equals(Canonical(ipY)) && SameZone(zoneX, scopeX, zoneY, scopeY);
        return string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

        // The address without its zone, the zone as written, and the interface index the platform resolves it to (0 when
        // it does not).
        static bool TryParseAddress(string text, out System.Net.IPAddress ip, out string zone, out long scope)
        {
            var bare = text.StartsWith('[') && text.EndsWith(']') ? text[1..^1] : text;
            var percent = bare.IndexOf('%');
            zone = percent < 0 ? string.Empty : bare[(percent + 1)..];
            scope = 0;
            if (!System.Net.IPAddress.TryParse(percent < 0 ? bare : bare[..percent], out ip!)) return false;
            if (zone.Length == 0) return true;
            if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return false;
            if (System.Net.IPAddress.TryParse(bare, out var withZone)) scope = withZone.ScopeId;
            return true;
        }

        // The address bytes alone: IPv4-mapped IPv6 as the IPv4 address; the zone is compared by SameZone.
        static System.Net.IPAddress Canonical(System.Net.IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        static bool SameZone(string zoneX, long scopeX, string zoneY, long scopeY)
        {
            if (zoneX.Length == 0 || zoneY.Length == 0) return true;
            if (scopeX != 0 && scopeY != 0) return scopeX == scopeY;
            if (uint.TryParse(zoneX, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var nx)
                && uint.TryParse(zoneY, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ny))
                return nx == ny;
            return string.Equals(zoneX, zoneY, StringComparison.Ordinal);
        }
    }

    /// <summary>Paths inside the run's temp dir that stand in for the host's own.</summary>
    internal sealed record RunLayout(string Root, string Home, string Temp, string KnownHostsFile, string ConfigFile);

    // An isolated HOME (with the verified known_hosts) and TMPDIR inside the run's temp dir, and an ansible.cfg that
    // turns host key checking on for every connection plugin. Deleted with the temp dir.
    internal static async Task<RunLayout> PrepareRunDirectoryAsync(string root, string knownHosts, CancellationToken ct)
    {
        var home = Path.Combine(root, "home");
        var ssh = Path.Combine(home, ".ssh");
        var temp = Path.Combine(root, "tmp");
        // Owner-only all the way down, whatever the root's own mode (the handler creates it 0700 too).
        CreatePrivateDirectory(root);
        CreatePrivateDirectory(home);
        CreatePrivateDirectory(ssh);
        CreatePrivateDirectory(temp);
        CreatePrivateDirectory(Path.Combine(temp, "ansible-local"));
        var knownHostsFile = Path.Combine(ssh, "known_hosts");
        await File.WriteAllTextAsync(knownHostsFile, knownHosts, ct);
        var config = Path.Combine(root, "ansible.cfg");
        await File.WriteAllTextAsync(config,
            "[defaults]\nhost_key_checking = True\n\n"
            // The run's inventory is YAML, read by the yaml plugin alone: a file it cannot parse fails the play
            // rather than falling through to the INI parser (or running against an empty inventory).
            + "[inventory]\nenable_plugins = yaml\nunparsed_is_failed = True\n\n"
            + "[paramiko_connection]\nhost_key_auto_add = False\nrecord_host_keys = False\n\n"
            // No OpenSSH connection multiplexing: Ansible's default ssh_args (ControlMaster=auto, ControlPersist=60s)
            // leave a background master process per host that outlives the play, its process-tree kill and the
            // removal of the run's temp dir. -F /dev/null: no user or system ssh_config reaches the run either.
            + "[ssh_connection]\n" + "ssh_args = " + SshArgs + "\n", ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ssh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(knownHostsFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return new RunLayout(root, home, temp, knownHostsFile, config);
    }

    /// <summary>
    /// The UserKnownHostsFile option as ANSIBLE_SSH_COMMON_ARGS carries it through both of its parsers. Ansible's ssh
    /// plugin splits the variable with Python's <c>shlex.split</c>, so the whole option is single-quoted for it (a
    /// <c>'</c> in the path written <c>'"'"'</c>); OpenSSH then splits the option's value into words itself (two spaces
    /// become one separator, a space before <c>#</c> starts a comment, and several words are several files), so the path
    /// is double-quoted for it, with <c>\</c> and <c>"</c> escaped, and <c>%</c> written <c>%%</c> (the option expands
    /// %-tokens). What OpenSSH cannot be told to take literally (a <c>${…}</c>, which it expands from the environment,
    /// and control characters) is refused before the run starts (<see cref="KnownHostsPathSupported"/>).
    /// </summary>
    internal static string KnownHostsOption(string path)
    {
        var forOpenSsh = "UserKnownHostsFile=\""
            + path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
                .Replace("%", "%%", StringComparison.Ordinal)
            + "\"";
        return "'" + forOpenSsh.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    /// <summary>Whether <see cref="KnownHostsOption"/> can carry the path literally (no <c>${</c>, no control characters).</summary>
    internal static bool KnownHostsPathSupported(string path) =>
        !path.Contains("${", StringComparison.Ordinal) && !path.Any(char.IsControl);

    /// <summary>The code for a temp directory whose path the play's ssh could not be given literally.</summary>
    public const string UnsupportedTempPathCode = "unsupported_temp_path";

    /// <summary>The OpenSSH options every ssh the play starts gets (ansible.cfg and ANSIBLE_SSH_ARGS): no multiplexing.</summary>
    internal const string SshArgs = "-F /dev/null -o ControlMaster=no -o ControlPersist=no";

    // Host variables the child may inherit as they are: what a process needs to find binaries and decode text.
    // Everything else of the backend's environment (ConnectionStrings__*, ASPNETCORE_*, NASHIRA_*, the Data
    // Protection keyring path, provider keys, …) is dropped.
    internal static readonly string[] InheritedVariables = ["PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ"];

    private const string DefaultPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>
    /// The complete environment of the ansible-playbook process: the inherited allowlist, an isolated HOME/TMPDIR,
    /// Ansible's temp dirs and host key checking ON against the run's own known_hosts. Nothing else — no password:
    /// those are in the inventory (<see cref="Inventory"/>).
    /// </summary>
    internal static Dictionary<string, string> ChildEnvironment(
        System.Collections.IDictionary hostEnvironment, RunLayout layout, string? environmentBinDir,
        string? environmentDirectory)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in InheritedVariables)
            if (hostEnvironment[name] is string value && value.Length > 0)
                env[name] = value;

        env.TryAdd("PATH", DefaultPath);
        // ansible-core refuses to start under a non-UTF-8 locale.
        env.TryAdd("LANG", "C.UTF-8");
        if (environmentBinDir is not null)
        {
            // ansible-playbook spawns its sibling tools and its interpreter by name;
            // the environment's bin dir first makes those the environment's too.
            env["PATH"] = environmentBinDir + Path.PathSeparator + env["PATH"];
            if (environmentDirectory is not null) env["VIRTUAL_ENV"] = environmentDirectory;
        }

        env["HOME"] = layout.Home;
        env["TMPDIR"] = layout.Temp;
        env["ANSIBLE_CONFIG"] = layout.ConfigFile;
        env["ANSIBLE_LOCAL_TEMP"] = Path.Combine(layout.Temp, "ansible-local");
        env["ANSIBLE_REMOTE_TEMP"] = "~/.ansible/tmp";
        env["ANSIBLE_HOST_KEY_CHECKING"] = "True";
        env["ANSIBLE_PARAMIKO_HOST_KEY_AUTO_ADD"] = "False";
        env["ANSIBLE_PARAMIKO_RECORD_HOST_KEYS"] = "False";
        // The environment wins over ansible.cfg, so the no-multiplexing options are set here as well.
        env["ANSIBLE_SSH_ARGS"] = SshArgs;
        env["ANSIBLE_SSH_COMMON_ARGS"] =
            $"-o StrictHostKeyChecking=yes -o {KnownHostsOption(layout.KnownHostsFile)} -o GlobalKnownHostsFile=/dev/null";
        env["ANSIBLE_STDOUT_CALLBACK"] = "default";
        return env;
    }

    /// <summary>The process to start, with its environment replaced (not merged) by <paramref name="environment"/>.</summary>
    internal static ProcessStartInfo StartInfo(
        string fileName, IEnumerable<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        // ProcessStartInfo starts from a copy of this process's environment: clear it, then add only what was chosen.
        psi.Environment.Clear();
        foreach (var (k, v) in environment) psi.Environment[k] = v;
        return psi;
    }

    /// <summary>
    /// The run's YAML inventory: every target in the <c>targets</c> group, with its own <c>ansible_user</c> and
    /// <c>ansible_password</c> host variables — what Ansible's ssh and paramiko connection plugins read the login from
    /// (with the ssh plugin the password then reaches ssh through sshpass's file descriptor, not the command line). A
    /// password is per host, so a target without a credential (a device with none) is never handed another device's
    /// password, shared or not.
    /// </summary>
    /// <remarks>
    /// Every value reaches the connection plugin exactly as stored. Each is a double-quoted YAML scalar, so the parser
    /// never resolves it to another type (<c>1_000</c>, <c>1e6</c>, <c>0x1234</c>, <c>None</c>, <c>true</c> and
    /// <c>1:20</c> stay strings) and quotes, backslashes, <c>#</c> and <c>key=value</c> text stay part of it. Each is
    /// also tagged <c>!unsafe</c>, so Ansible never templates it (<c>a{{ 2 }}b</c> stays as written). A value a
    /// one-line double-quoted scalar cannot carry exactly (see <see cref="IsInventoryRepresentable"/>) throws here;
    /// the run refuses such a target before anything is written (<see cref="InventoryRefusal"/>).
    /// </remarks>
    internal static string Inventory(IReadOnlyList<Target> targets)
    {
        var inventory = new StringBuilder();
        inventory.Append("targets:\n  hosts:\n");
        foreach (var t in targets)
        {
            var user = string.IsNullOrWhiteSpace(t.Username) ? null : t.Username;
            var password = string.IsNullOrEmpty(t.Password) ? null : t.Password;
            inventory.Append("    ").Append(YamlString(t.Host)).Append(':');
            if (user is null && password is null)
            {
                inventory.Append(" {}\n");
                continue;
            }
            inventory.Append('\n');
            if (user is not null)
                inventory.Append("      ansible_user: !unsafe ").Append(YamlString(user)).Append('\n');
            if (password is not null)
                inventory.Append("      ansible_password: !unsafe ").Append(YamlString(password)).Append('\n');
        }
        return inventory.ToString();
    }

    /// <summary>The code for a target whose login the inventory cannot carry exactly.</summary>
    public const string CredentialNotRepresentableCode = "credential_not_representable";

    /// <summary>
    /// The step's failure when any target's address, username or password cannot be written to the inventory exactly
    /// as it is, or a username is one OpenSSH would not log in with as stored (<see cref="IsSshUsernameSupported"/>);
    /// otherwise null. The message is fixed: it never repeats the value (or any part of it).
    /// </summary>
    internal static SnippetResult? InventoryRefusal(IReadOnlyList<Target> targets)
    {
        if (!targets.All(t => IsInventoryRepresentable(t.Host)
                              && (t.Username is null || IsInventoryRepresentable(t.Username))
                              && (t.Password is null || IsInventoryRepresentable(t.Password))))
            return SnippetResult.Fail(
                "a target device's credential has a username or password with a control character, line break or "
                + "other character the play's inventory cannot carry exactly — change the credential and retry",
                CredentialNotRepresentableCode);
        // A username the inventory carries, but OpenSSH (the ssh connection plugin's transport) would not log in with
        // as stored. The inventory leaves out a blank username (Inventory), so there is nothing to check for one.
        if (!targets.All(t => string.IsNullOrWhiteSpace(t.Username) || IsSshUsernameSupported(t.Username)))
            return SnippetResult.Fail(
                "a target device's credential has a username OpenSSH cannot log in with as stored (whitespace, a "
                + "leading '-', or one of ' ` \" \\ ; & < > | ( ) { } $ %) — change the credential and retry",
                CredentialNotRepresentableCode);
        return null;
    }

    // Characters OpenSSH's ssh refuses in a remote username, or that the ssh connection plugin's `-o User="…"` cannot
    // carry: quotes and the backslash break (or are consumed by) OpenSSH's own argument quoting; the rest are the shell
    // metacharacters ssh rejects ("remote username contains invalid characters", OpenSSH 8.9p1 with the CVE-2023-51385
    // fix and 9.6p1 alike); `%` is a token-expansion character in ssh's configuration, kept out so the login does not
    // depend on whether the image's OpenSSH expands tokens in User.
    private const string SshUsernameRefused = "'`\"\\;&<>|(){}$%";

    /// <summary>
    /// Whether the ssh connection plugin's default transport (OpenSSH, given <c>-o User="&lt;username&gt;"</c>) logs in
    /// as exactly <paramref name="username"/>. Refused: whitespace (ssh rejects a space before '-', and a login with
    /// spaces is not portable), a leading '-', and <see cref="SshUsernameRefused"/>. Kept: letters (non-ASCII too),
    /// digits and <c>. _ - @ # + = , : / ~ ! ? * [ ] ^</c> — a DOMAIN-qualified login is written <c>user@domain</c>.
    /// Checked by evaluating OpenSSH's configuration offline (<c>ssh -G</c>) in the tests.
    /// </summary>
    internal static bool IsSshUsernameSupported(string username)
    {
        if (username.Length == 0 || username[0] == '-') return false;
        foreach (var c in username)
            if (char.IsWhiteSpace(c) || SshUsernameRefused.Contains(c)) return false;
        return true;
    }

    /// <summary>
    /// Whether <paramref name="value"/> survives a one-line double-quoted YAML scalar exactly. Refused: C0 and C1
    /// control characters (tab, line feed and carriage return included) and DEL, the Unicode line and paragraph
    /// separators (YAML 1.1 line breaks), the byte-order mark, U+FFFE/U+FFFF, and an unpaired surrogate — characters
    /// YAML folds, strips or rejects, or that no SSH login carries as typed.
    /// </summary>
    internal static bool IsInventoryRepresentable(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { i++; continue; }
                return false;
            }
            if (char.IsLowSurrogate(c)) return false;
            int code = c;
            if (code < 0x20 || code is >= 0x7F and <= 0x9F || code is 0x2028 or 0x2029 or 0xFEFF or 0xFFFE or 0xFFFF)
                return false;
        }
        return true;
    }

    // A double-quoted YAML scalar: `\` and `"` are the only characters it escapes; everything else is literal.
    private static string YamlString(string value)
    {
        if (!IsInventoryRepresentable(value))
            throw new ArgumentException("the value cannot be written to the inventory exactly", nameof(value));
        var quoted = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            if (c is '\\' or '"') quoted.Append('\\');
            quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }

    // `content` in a new file that is owner-only (0600) from the moment it exists, so no other user can open it in
    // between (an existing file at that path is replaced). Windows has no such mode: there it is a plain file.
    internal static async Task WritePrivateFileAsync(string path, string content, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content.AsMemory(), ct);
    }

    public const string Redacted = "[redacted]";

    /// <summary>
    /// <paramref name="text"/> with every occurrence of each password (and each stored-credential username: the
    /// handler passes both) replaced by <c>[redacted]</c>, in each
    /// representation the play's output renders it in (<see cref="PasswordForms"/>): one left-to-right pass, longest
    /// match first, so a password containing another is not left half-visible. Passwords shorter than 4 characters
    /// are skipped: replacing them would shred the output.
    /// </summary>
    /// <remarks>
    /// Defence in depth against accidental disclosure (a verbose module, a failed task
    /// echoing its arguments). It does not stop a playbook that sets out to leak the
    /// value: base64, splitting or reversing it gets through. That is what the Admin
    /// requirement in <see cref="DeviceTrustPolicy.PlaybookCredentialRefusal"/> is for.
    /// </remarks>
    internal static string RedactPasswords(string? text, IEnumerable<string?> passwords)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var forms = passwords
            .Where(p => p is { Length: >= 4 })
            .Distinct(StringComparer.Ordinal)
            .SelectMany(p => PasswordForms(p!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return forms.Count == 0 ? text : SecretRedactor.Redact(text, forms) ?? string.Empty;
    }

    /// <summary>
    /// The ways the play's output can spell <paramref name="password"/>: as it is; as the body of a JSON string the way
    /// Ansible's callbacks write results (Python's <c>json.dumps</c>: quotes, backslashes and control characters
    /// escaped, non-ASCII as it is or, with <c>ensure_ascii</c>, as <c>\uXXXX</c>); as the body of a Python <c>repr</c>
    /// (a module's arguments in a traceback or a <c>msg</c>, in either quote style); single-quoted for YAML and for a
    /// shell (<c>'</c> doubled, and <c>'"'"'</c>); and each of those once more inside a JSON string (a result whose
    /// text is itself JSON or a repr).
    /// </summary>
    internal static IReadOnlyList<string> PasswordForms(string password)
    {
        var first = new List<string>
        {
            password,
            JsonBody(password, asciiOnly: false),
            JsonBody(password, asciiOnly: true),
            PythonReprBody(password, '\''),
            PythonReprBody(password, '"'),
            password.Replace("'", "''", StringComparison.Ordinal),
            password.Replace("'", "'\"'\"'", StringComparison.Ordinal),
        };
        var forms = new List<string>(first);
        foreach (var form in first)
        {
            forms.Add(JsonBody(form, asciiOnly: false));
            forms.Add(JsonBody(form, asciiOnly: true));
        }
        return forms.Distinct(StringComparer.Ordinal).ToList();
    }

    // The body of a JSON string as Python's json.dumps writes it: `"` and `\` escaped, \n \r \t \b \f by name, other
    // C0 controls as \u00XX; with ensure_ascii (asciiOnly) every non-ASCII UTF-16 unit as \uXXXX too.
    private static string JsonBody(string value, bool asciiOnly)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20 || (asciiOnly && c > 0x7E)) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    // The body of Python's repr() of a str quoted with `quote`: the backslash and that quote escaped, \t \n \r by name,
    // and what Python does not print as is (controls, format and private-use characters, separators other than the
    // space, unassigned code points) as \xXX, \uXXXX or \UXXXXXXXX.
    private static string PythonReprBody(string value, char quote)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var rune in value.EnumerateRunes())
        {
            var v = rune.Value;
            if (v == '\\' || v == quote) sb.Append('\\').Append((char)v);
            else if (v == '\t') sb.Append("\\t");
            else if (v == '\n') sb.Append("\\n");
            else if (v == '\r') sb.Append("\\r");
            else if (v == ' ' || (v < 0x7F && v >= 0x20)) sb.Append((char)v);
            else if (!PythonPrintable(rune))
                sb.Append(v < 0x100 ? $"\\x{v:x2}" : v < 0x10000 ? $"\\u{v:x4}" : $"\\U{v:x8}");
            else sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    private static bool PythonPrintable(System.Text.Rune rune) =>
        System.Text.Rune.GetUnicodeCategory(rune) is not (System.Globalization.UnicodeCategory.Control
            or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Surrogate
            or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
            or System.Globalization.UnicodeCategory.SpaceSeparator);

    // The inventory references the payload names, and whether it asked for `all`.
    // `hosts` (canonical) and `targets` (alias) take an array or a lone string;
    // `device` (alias) one string. Internal so the rule is testable without a
    // Linux worker.
    internal static (List<string> Refs, bool All) HostRefs(JsonElement input)
    {
        var refs = new List<string>();
        var all = false;
        if (input.ValueKind != JsonValueKind.Object) return (refs, all);

        foreach (var key in new[] { "hosts", "targets" })
        {
            if (!input.TryGetProperty(key, out var el)) continue;
            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString()?.Trim();
                if (string.Equals(s, "all", StringComparison.OrdinalIgnoreCase)) all = true;
                else if (!string.IsNullOrWhiteSpace(s)) refs.Add(s!);
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var s = item.GetString()?.Trim();
                    if (string.Equals(s, "all", StringComparison.OrdinalIgnoreCase)) all = true;
                    else if (!string.IsNullOrWhiteSpace(s)) refs.Add(s!);
                }
            }
        }

        var device = Str(input, "device")?.Trim();
        if (!string.IsNullOrWhiteSpace(device)) refs.Add(device!);

        return (refs.Distinct(StringComparer.Ordinal).ToList(), all);
    }

    internal sealed record PlayRecap(string Raw, int Ok, int Changed, int Unreachable, int Failed);

    // A PLAY RECAP line is `<host> : ok=N changed=N …` (the host padded with spaces to a column). The line belongs to
    // `host` only when it starts with the whole address followed by that delimiter — optional whitespace, a colon,
    // whitespace, `ok=` — so an address's own colons (IPv6: 2001:db8::1) are part of it, and neither 198.51.100.1
    // vs 198.51.100.10 nor 2001:db8::1 vs 2001:db8::10 can claim each other's line.
    internal static PlayRecap? ParsePlayRecap(string stdout, string host)
    {
        var recapLine = new System.Text.RegularExpressions.Regex(
            "^" + System.Text.RegularExpressions.Regex.Escape(host) + @"\s*:\s+ok=",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            var match = recapLine.Match(trimmed);
            if (!match.Success) continue;
            // The counts are read after the delimiter only: nothing in the host field can be taken for one.
            var counts = trimmed[(match.Length - "ok=".Length)..];
            return new PlayRecap(trimmed, Count(counts, "ok="), Count(counts, "changed="),
                Count(counts, "unreachable="), Count(counts, "failed="));
        }
        return null;
    }

    private static int Count(string recap, string key)
    {
        var i = recap.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return 0;
        var start = i + key.Length;
        var end = start;
        while (end < recap.Length && char.IsDigit(recap[end])) end++;
        return int.TryParse(recap[start..end], out var n) ? n : 0;
    }

    private static string? Str(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
