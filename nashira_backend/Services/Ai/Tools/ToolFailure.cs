using System.Text.Json;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Net;

namespace nashira_backend.Services.Ai.Tools;

// Shapes a handler's failure for the dispatcher. A handler that turns a DomainException into an
// `{error}` result loses the exception's code, and the dispatcher can only tell a failure that no
// change of arguments can fix (a denied secret lookup, a refused redirect, an outbound failure that
// could not be classified) from an ordinary one by that code. Those come back as `error_code`, which
// the dispatcher treats as final. Every other failure keeps the plain `{error}` shape, so
// corrections still apply to it.
public static class ToolFailure
{
    // The one list of final codes. Both this class and the dispatcher read it, so what a handler
    // reports as final and what the dispatcher refuses to correct and re-run cannot drift apart.
    // Running such a call again would repeat the original request or the denied lookup.
    private static readonly HashSet<string> FinalCodes = new(StringComparer.Ordinal)
    {
        SecretResolver.AccessDeniedCode,
        RedirectRefusedException.Code,
        RedirectSearch.IncompleteCode,
        EgressRefusedException.Code,
        // An OAuth MCP server with no usable token: only an administrator can fix it, and the call was not sent.
        Mcp.McpAuthUnavailableException.FailureCode,
        // An ambiguous reference: another spelling cannot pick one of the connections, so it is not retried.
        Enforcement.ConnectionVisibilityFilters.AmbiguousCode,
        // Arguments refused by screening (secret material, a secret reference, a write-only field, a foreign URL): a
        // corrected call would be built from the very arguments that were refused, so it is not retried, and the
        // refused arguments are never handed to self-correction.
        Enforcement.ToolCallRefusal.ScreenRefused,
        // A credential whose allowed hosts do not cover the device: only an administrator can change the scope.
        Security.CredentialScope.OutOfScopeCode,
        // A device command the SSH command policy refuses: only an administrator's setting changes that answer.
        Worker.Handlers.SshSnippetHandler.PolicyBlockedCode,
        // A device session whose output was withheld (it still held credential material after masking): the commands
        // already ran on the device, so a retry would run them again.
        Worker.Handlers.SshSnippetHandler.OutputWithheldCode,
        // A device credential that could not be decrypted, and a device the run's environment may not reach: no other
        // arguments change either answer (the key ring, the device's settings), and nothing was sent to the device.
        Worker.Handlers.SshSnippetHandler.DecryptFailedCode,
        Worker.Handlers.SshSnippetHandler.EnvironmentDeniedCode,
        // The stored edits of the built-in skills could not be read (load_skill): a database failure, which no
        // other arguments fix, answered with a fixed message.
        Skills.SkillPromptLoader.UnavailableCode,
        // Git policy refusals. A repository whose remote configuration does not match its registered URL, or whose
        // linked credential is unusable, is fixed only by an administrator. A path refused for naming .git or
        // using pathspec syntax, or for passing through a link in the working tree, is not retried with other
        // arguments: a corrected call would write or stage a different file than the one asked for.
        nashira_backend.Services.Git.GitService.RemoteRefusedCode,
        nashira_backend.Services.Git.GitService.CredentialUnavailableCode,
        nashira_backend.Services.Git.GitService.SymlinkRefusedCode,
        nashira_backend.Services.Git.GitService.PathRefusedCode,
    };

    public static bool IsFinalCode(string? code) => code is not null && FinalCodes.Contains(code);

    public static bool IsFinal(DomainException error) => IsFinalCode(error.Code);

    public static JsonElement From(DomainException error) => IsFinal(error)
        ? JsonSerializer.SerializeToElement(new { error = error.Message, error_code = error.Code })
        : JsonSerializer.SerializeToElement(new { error = error.Message });
}
