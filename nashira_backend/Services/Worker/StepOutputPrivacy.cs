using System.Text.Json;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Secrets;

namespace nashira_backend.Services.Worker;

public static class StepOutputPrivacy
{
    public const string Redacted = "[redacted]";

    // Codes the host itself decides, before or instead of running any snippet or
    // integration code: the authorization decision on stored secrets, the refusal to use
    // a credential outside its allowed hosts (decided before anything is sent), the policy
    // refusals made before a command, playbook or script runs, and the Python sandbox
    // gates. They name a fixed condition and carry no payload, so keeping
    // them lets the caller tell "denied" or "sandbox not configured" from a generic
    // withheld failure. Anything else, including every code a handler builds from
    // a script, a remote response or a status line, is replaced with
    // `output_redacted`. Matching is exact and case-sensitive. The hub gate's refusals, the egress
    // refusals and the refusal to call an MCP server with no usable authorization are host decisions
    // too, and come from the gate's own list (ToolCallRefusal.HostCodes), not a copy of it.
    private static readonly HashSet<string> HostCodes = new(StringComparer.Ordinal)
    {
        SecretResolver.AccessDeniedCode,
        Security.CredentialScope.OutOfScopeCode,
        // The policy refusals, written as literals by their emitters: a destructive command the
        // SSH command policy blocks (SshSnippetHandler); a device the run's environment may not
        // reach (SshSnippetHandler, AnsiblePlaybookSnippetHandler); dynamic import machinery and an
        // import not on the module allowlist (PythonSnippetHandler). Each is decided before
        // anything runs; its message names commands, devices or modules and stays withheld.
        "policy_blocked",
        "environment_denied",
        // NOCA Phase 0. An ssh step payload reference to a secret source with no host scope
        // (SshSnippetHandler): every payload reference is checked in a first pass and none is
        // resolved until all have passed, so this is decided before anything is decrypted.
        // Three Ansible target refusals (AnsiblePlaybookSnippetHandler), decided before anything is
        // written to disk or the playbook is started: two distinct devices on one address, decided
        // while the targets are resolved (before the second device's credential is read); a target
        // credential whose username or password the inventory cannot carry exactly (a control
        // character, a line break), decided once the targets are resolved and before any host-key
        // scan, with a fixed message that names no value; and a target whose presented host key
        // does not match its pin, decided after the targets' credentials were read, while their
        // host keys are checked.
        "secret_source_refused",
        "duplicate_target_address",
        "host_key_unverified",
        "credential_not_representable",
        // A stored device password that could not be decrypted (SshSnippetHandler, AnsiblePlaybookSnippetHandler):
        // decided before anything connects or starts, with a fixed message. And a session whose output still held
        // its credential after masking (SshSnippetHandler): the output is replaced by a fixed message.
        "decrypt_failed",
        "output_withheld",
        // An Ansible run whose temp dir path the play's ssh could not be given literally (a ${…} or a control
        // character; AnsiblePlaybookSnippetHandler.KnownHostsPathSupported): decided before anything is written or
        // started, with a fixed message that names no path.
        "unsupported_temp_path",
        "dynamic_import",
        "module_denied",
        "unsandboxed_admin_required",
        "sandbox_not_configured",
        "sandbox_invalid",
        "runtime_unavailable",
        // The stored edits of the built-in skills could not be read: decided by the host before the
        // skill is served, with a fixed message that names nothing of the database.
        Ai.Skills.SkillPromptLoader.UnavailableCode,
        // The Git policy refusals (GitService), decided by the host before anything connects, is written or is
        // staged: a remote configuration that does not match the registered URL, an unusable linked credential, a
        // path naming .git or using pathspec syntax, and a path through a link in the working tree. Fixed messages.
        nashira_backend.Services.Git.GitService.RemoteRefusedCode,
        nashira_backend.Services.Git.GitService.CredentialUnavailableCode,
        nashira_backend.Services.Git.GitService.PathRefusedCode,
        nashira_backend.Services.Git.GitService.SymlinkRefusedCode,
    };

    // Never expose the payload's shape, property names, scalar values, logs or
    // error text: all can encode a secret. Keep only host-controlled status.
    public static SnippetResult Withhold(SnippetResult result) => new()
    {
        Success = result.Success,
        Change = result.Change,
        Retryable = result.Retryable,
        ErrorCode = result.Success ? null
            : result.ErrorCode is { } code && (HostCodes.Contains(code) || ToolCallRefusal.HostCodes.Contains(code)) ? code : "output_redacted",
        Output = JsonSerializer.SerializeToElement(Redacted),
        Logs = Redacted,
        Error = result.Success ? string.Empty : Redacted,
    };

    public static bool TryRead(JsonElement input, out bool redact)
    {
        redact = false;
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("redact_output", out var flag)) return true;
        if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        redact = flag.GetBoolean();
        return true;
    }
}
