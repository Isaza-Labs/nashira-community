using System.Text.Json;

namespace nashira_backend.Services.Ssh;

// Input handed to the Python netmiko runner. Credentials are already decrypted;
// this object is serialized to the runner's snake_case stdin contract.
public sealed class SshRunRequest
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string Username { get; init; }
    public string? Password { get; init; }
    public string? PrivateKey { get; init; }
    public string? KeyPassphrase { get; init; }
    public string? EnableSecret { get; init; }
    public string? DeviceType { get; init; }
    public required IReadOnlyList<string> Commands { get; init; }
    public bool StopOnError { get; init; } = true;
    public int TimeoutSeconds { get; init; } = 30;
    public bool UseStructured { get; init; }
    public bool PreserveAnsi { get; init; }
    public bool? DirectExec { get; init; }
    // Prompt handling, for sessions where "wait for the exec prompt to come back" is the
    // wrong rule. The commonest case is configuration mode: after `configure terminal`
    // the prompt is `host(config)#`, the runner is still waiting for `host#`, and the
    // command times out although the device accepted it.
    //   SetupCommands    — run first, output discarded (paging off, CLI mode).
    //   UseTiming        — read by delay instead of by prompt match.
    //   ReadUntilPattern — the regex that ends a command's output, e.g. `[>#]\s*$`.
    public IReadOnlyList<string>? SetupCommands { get; init; }
    public bool UseTiming { get; init; }
    public string? ReadUntilPattern { get; init; }
    public string? ExpectedFingerprint { get; init; }

    // The Python environment to run the runner under (Device.PythonEnvironmentId); null
    // is the image's python3. Not part of the runner's stdin contract — it decides which
    // interpreter is spawned, so it is never serialized.
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? PythonEnvironmentId { get; init; }

    // The login was resolved from a payload reference (the ssh step's `username` reference), so it is material like
    // the password: the runner masks it (4 characters or more) out of the error text it logs before any handler sees
    // the outcome. Not part of the runner's stdin contract.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsernameIsMaterial { get; init; }
}

// One command's result inside SshRunResult.Results (runner snake_case output).
public sealed class SshCommandResult
{
    public string? Command { get; init; }
    public string? Output { get; init; }
    public string? OutputRaw { get; init; }
    public JsonElement? Parsed { get; init; }
    public string? ParserUsed { get; init; }
    public string? TemplateName { get; init; }
    public int ElapsedMs { get; init; }
    public bool Ok { get; init; }
    public string? Error { get; init; }
}

// Parsed stdout of a successful (exit 0) runner invocation.
public sealed class SshRunResult
{
    public List<SshCommandResult> Results { get; init; } = [];
    public string? DeviceType { get; init; }
    public string? DeviceTypeResolvedFrom { get; init; }
    public string? Vendor { get; init; }
    public string? HostKeyFingerprint { get; init; }
    public string? DeviceTypeFallback { get; init; }
}

// Outcome of a runner call: either a parsed result, or a classified failure.
// ErrorKind mirrors the runner's exit-code taxonomy (auth_failed, connect_timeout,
// host_key_mismatch, ...) plus C#-side kinds (timeout, runner_unavailable).
public sealed class SshRunOutcome
{
    /// <summary>
    /// The top-level fields of an SSH result envelope (the ssh step's output, <c>device_connect</c>'s result) that the
    /// backend writes itself — identifiers and classifications from the inventory, the runner's exit-code taxonomy or
    /// this process, never text a device or the runner sent back. Secret redaction leaves their values as they are
    /// (<see cref="Ai.Secrets.SecretRedactor.RedactValues"/>), so a credential that happens to equal one (a password
    /// "auth_failed") cannot make <c>error_kind</c> disagree with the step's error code. Everything else — command
    /// echoes, device output, parsed output, the runner's error text — is redacted.
    /// </summary>
    public static readonly IReadOnlySet<string> ControlledFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "error_kind", "status", "ok", "exit_code", "device", "host", "device_type", "device_type_fallback",
        "host_key_fingerprint", "python_environment", "ssh_env_fallback",
    };

    public bool Ok { get; private init; }
    public int ExitCode { get; private init; } = -1;
    public string ErrorKind { get; private init; } = "ok";
    public string? Error { get; private init; }
    public SshRunResult? Result { get; private init; }

    public static SshRunOutcome Success(SshRunResult result) =>
        new() { Ok = true, ErrorKind = "ok", Result = result };

    public static SshRunOutcome Fail(string kind, string error, int exitCode = -1) =>
        new() { Ok = false, ErrorKind = kind, Error = error, ExitCode = exitCode };

    // Which Python ran the runner: an environment's name, or "system" for the image's
    // python3. Reported on every outcome so a reader of the step or chat answer can tell
    // which paramiko spoke to the device.
    public string PythonEnvironment { get; private init; } = Data.Models.PythonEnvironment.SystemName;

    // True when the first attempt failed with paramiko's incompatible-host-key error and
    // this outcome is the retry under the SSH fallback environment.
    public bool SshEnvFallback { get; private init; }

    // The first attempt's error, when SshEnvFallback is true.
    public string? SshEnvFallbackError { get; private init; }

    public SshRunOutcome WithEnvironment(string environment, string? fallbackFrom = null) => new()
    {
        Ok = Ok,
        ExitCode = ExitCode,
        ErrorKind = ErrorKind,
        Error = Error,
        Result = Result,
        PythonEnvironment = environment,
        SshEnvFallback = fallbackFrom is not null,
        SshEnvFallbackError = fallbackFrom,
    };
}
