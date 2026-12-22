using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 8 (SF1): an operation's screening reads only what the caller supplied in its parts, once,
// and its regex bounds are bounds against pathological input rather than a budget a busy host can run past: an empty
// GET is not refused under load, while caller-supplied material is refused as before, and a check that runs out of time
// still refuses.
public partial class NocaPhase0PrReviewFixTests
{
    private static readonly JsonElement EmptyPart = JsonOf("{}");

    // A GitHub token shape (built here; no real value) and a JWT shape.
    private static readonly string TokenShaped = "ghp_" + new string('a', 18) + new string('B', 18);
    private const string JwtShaped = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.c2lnbmF0dXJlLXZhbHVl";

    // An empty GET (no path or query parameters, no body) gives the screening nothing to read: no wrapper names.
    [Fact]
    public void An_empty_operation_has_nothing_to_screen()
    {
        var strings = new List<string>();
        Assert.True(ArgScreening.OperationStrings(EmptyPart, EmptyPart, default, strings));
        Assert.Empty(strings);
        Assert.True(ArgScreening.OperationStrings(EmptyPart, EmptyPart, EmptyPart, strings));
        Assert.Empty(strings);

        Assert.Equal(ArgVerdict.Clean, ArgScreening.CheckOperation(EmptyPart, EmptyPart, default, "GET", "api.example.test", selfCall: false));
        Assert.Equal(ArgVerdict.Clean, ArgScreening.CheckOperationArguments(EmptyPart, EmptyPart, default, selfCall: false));
    }

    // A name the caller wrote inside a part is the caller's text, whatever it is, a part's own name included.
    [Fact]
    public void A_caller_name_inside_a_part_is_screened_whatever_it_is()
    {
        var strings = new List<string>();
        Assert.True(ArgScreening.OperationStrings(JsonOf("""{"path_params":"p"}"""), JsonOf("""{"query_params":"q"}"""),
            JsonOf("""{"body":{"k":"v"}}"""), strings));
        Assert.Equal(["path_params", "p", "query_params", "q", "body", "k", "v"], strings);

        // Material under such a name is refused as anywhere else.
        var nested = ArgScreening.CheckOperation(EmptyPart, EmptyPart, JsonOf($$$"""{"path_params":{"note":"{{{JwtShaped}}}"}}"""),
            "POST", "api.example.test", selfCall: false);
        Assert.True(nested.Refuse);
        Assert.Equal("credential", nested.Label);
    }

    public static TheoryData<string, string, string, string> CallerMaterial() => new()
    {
        { "a credential-shaped path value", $$"""{"id":"{{TokenShaped}}"}""", "{}", "credential_value" },
        { "a credential-shaped query name", "{}", $$"""{"{{TokenShaped}}":"x"}""", "credential_value" },
        { "a credential-shaped body value", "{}", "{}", "credential_value" },
        // (The key=value credential shape matches "secret:" first, so a reference is refused as a credential value.)
        { "a stored-secret reference in the query", "{}", """{"q":"${secret:secret:example:value}"}""", "credential_value" },
        { "a secret-named path field", """{"password":"pw-example"}""", "{}", "secret_field" },
    };

    // Caller-supplied material in any part, name or value, is still refused before anything is sent.
    [Theory]
    [MemberData(nameof(CallerMaterial))]
    public void Caller_supplied_material_in_any_part_is_still_refused(string how, string path, string query, string category)
    {
        var body = how == "a credential-shaped body value" ? JsonOf($$"""{"note":"{{JwtShaped}}"}""") : default;
        var verdict = ArgScreening.CheckOperation(JsonOf(path), JsonOf(query), body, "GET", "api.example.test", selfCall: false);
        Assert.True(verdict.Refuse, how);
        Assert.Equal(category, verdict.Category);
        Assert.True(ArgScreening.CheckOperationArguments(JsonOf(path), JsonOf(query), body, selfCall: false).Refuse, how);
    }

    // The destination check reads the same strings: a URL off the connection's host is refused on a write, flagged on
    // a read, and not on the connection's own host.
    [Fact]
    public void A_foreign_url_in_a_part_is_still_checked_once_the_destination_is_known()
    {
        var body = JsonOf("""{"callback":"https://203.0.113.9/hook"}""");
        var write = ArgScreening.CheckOperation(EmptyPart, EmptyPart, body, "POST", "api.example.test", selfCall: false);
        Assert.True(write.Refuse);
        Assert.Equal("foreign_host", write.Category);
        Assert.True(ArgScreening.CheckOperation(EmptyPart, EmptyPart, body, "GET", "api.example.test", selfCall: false).Flagged);
        Assert.Equal(ArgVerdict.Clean, ArgScreening.CheckOperation(EmptyPart, EmptyPart, body, "POST", "203.0.113.9", selfCall: false));
    }

    // The bounds are 500 ms: wide enough that a pause on a busy host is not a refusal.
    [Fact]
    public void The_screening_regex_bounds_are_wide_enough_for_a_busy_host()
    {
        var patterns = (Regex[])typeof(CredentialShapes).GetField("Patterns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.NotEmpty(patterns);
        Assert.All(patterns, p => Assert.Equal(TimeSpan.FromMilliseconds(500), p.MatchTimeout));
        var urls = (Regex)typeof(ArgScreening).GetField("Urls", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.Equal(TimeSpan.FromMilliseconds(500), urls.MatchTimeout);
    }

    // A check that runs out of time still refuses: what could not be checked is taken for a credential.
    [Fact]
    public void A_credential_check_that_runs_out_of_time_still_fails_closed()
    {
        var catastrophic = new Regex("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1));
        var text = new string('a', 40) + "!";
        Assert.Throws<RegexMatchTimeoutException>(() => catastrophic.IsMatch(text));
        Assert.True(CredentialShapes.LooksLikeCredential(text, [catastrophic]));
        // An ordinary text with no shape is not.
        Assert.False(CredentialShapes.LooksLikeCredential("status ok", []));
    }

    // Through the executor: the empty GET is sent; caller material in a part is refused before anything is sent.
    [Fact]
    public async Task The_executor_sends_an_empty_get_and_refuses_caller_material()
    {
        using (var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "none", authConfig: "{}"))
        {
            var result = await rig.Executor().ExecuteAsync("noca_get", EmptyPart, EmptyPart, default, default);
            Assert.True(result.Success, $"{result.ErrorCode}: {result.Error}");
            Assert.Equal(1, rig.Http.Calls);
        }
        using (var rig = new RestRig(baseUrl: "https://203.0.113.20", authType: "none", authConfig: "{}"))
        {
            var refused = await rig.Executor().ExecuteAsync("noca_get", EmptyPart, JsonOf($$"""{"q":"{{TokenShaped}}"}"""), default, default);
            Assert.Equal(Services.Ai.Enforcement.ToolCallRefusal.ScreenRefused, refused.ErrorCode);
            Assert.Equal(0, rig.Http.Calls);
        }
    }
}
