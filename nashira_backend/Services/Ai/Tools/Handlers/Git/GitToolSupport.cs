using System.Text.Json;
using nashira_backend.Exceptions;

namespace nashira_backend.Services.Ai.Tools.Handlers.Git;

// Shared argument parsing + result shaping for the git tool handlers.
internal static class GitToolSupport
{
    public static Guid RepoId(JsonElement args) =>
        args.TryGetProperty("repository_id", out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g)
            ? g
            : throw new ValidationException("repository_id is required (uuid)");

    public static string? Str(JsonElement a, string k) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int Int(JsonElement a, string k, int def) =>
        a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;

    public static JsonElement Ok(object value) => JsonSerializer.SerializeToElement(value);

    // The result of a Git operation as a tool result. An operation that did not succeed (a refused path or
    // link, a merge with conflicts, a missing branch) is a failure: it carries `error`, which is how the
    // dispatcher tells a failed call from a successful one (and audits it as such), plus what the operation
    // reported. A refusal whose code no change of arguments can fix also carries `error_code`, so it is final
    // (see ToolFailure).
    public static JsonElement Op(nashira_backend.Data.DTos.Git.GitOpResult result)
    {
        if (result.Ok) return Ok(result);
        var message = string.IsNullOrWhiteSpace(result.Message) ? "the Git operation did not succeed" : result.Message;
        var body = new Dictionary<string, object?>
        {
            ["error"] = message,
            ["ok"] = false,
            ["message"] = result.Message,
        };
        if (result.Branch is not null) body["branch"] = result.Branch;
        if (result.CommitSha is not null) body["commit_sha"] = result.CommitSha;
        if (result.Code is not null) body["code"] = result.Code;
        if (ToolFailure.IsFinalCode(result.Code)) body["error_code"] = result.Code;
        return JsonSerializer.SerializeToElement(body);
    }

    public static JsonElement Err(string message) => JsonSerializer.SerializeToElement(new { error = message });

    // Keeps the code of a failure no correction can fix (see ToolFailure).
    public static JsonElement Err(DomainException error) => ToolFailure.From(error);
}
