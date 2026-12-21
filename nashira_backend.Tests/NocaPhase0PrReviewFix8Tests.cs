using System.Net;
using System.Text;
using System.Text.Json;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Security;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker.Handlers;
using static nashira_backend.Tests.NocaPhase0;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 3 follow-up: a secret resolved into a base URL's query arrives as the one parameter value
// it is, and a self-API base URL's /api is dropped from its path only; IOS abbreviations of destructive verbs count only
// in command position; a response that does not decode is withheld, never thrown, keeping its HTTP outcome; an ssh step
// accepts a mixed-case credential reference as the resolver does.
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ a secret in a base URL's query round-trips ═══

    // Each base URL's query, decoded, is exactly these parameters in this order: the referenced value whole (its "+",
    // "&", "=", "%", space and "/" are not read as more parameters or decoded into others), then the call's own.
    public static TheoryData<string, bool, string, string[]> BaseUrlQueries() => new()
    {
        { "https://203.0.113.20/v1?key=${secret:secret:noca-url-canary:value}", false, "{}", ["key", UrlCanary] },
        { "https://203.0.113.20/v1?a=1&key=${secret:secret:noca-url-canary:value}&b=2", false, "{}", ["a", "1", "key", UrlCanary, "b", "2"] },
        { "https://203.0.113.20/v1/?key=${secret:secret:noca-url-canary:value}", false, """{"q":"x+y&z"}""", ["key", UrlCanary, "q", "x+y&z"] },
        { "https://203.0.113.30/v1?key=${secret:secret:noca-url-canary:value}", true, "{}", ["key", UrlCanary] },
        { "https://203.0.113.20/v1?key=${secret:secret:noca-canary:value}", false, "{}", ["key", Canary] },
    };

    [Theory]
    [MemberData(nameof(BaseUrlQueries))]
    public async Task Rest_a_secret_in_the_base_url_query_arrives_as_one_whole_parameter(
        string baseUrl, bool linked, string query, string[] expected)
    {
        using var rig = linked
            ? new RestRig(linkedAuthMethod: Credential.AuthMethodToken, linkedBaseUrl: baseUrl, linkedMaterial: "noca-linked-token")
            : new RestRig(baseUrl: baseUrl, authType: "none", authConfig: "{}");

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf(query), default, default);

        Assert.True(result.Success, result.Error);
        var sent = rig.Http.LastRequestUri!;
        Assert.Equal("/v1/echo", sent.AbsolutePath);
        Assert.Equal(Pairs(expected), QueryPairs(sent));
        // And the echo of it is masked, as before.
        AssertNoCanary(result.Body.GetRawText(), "the response body");
        AssertNoCanary(JsonSerializer.Serialize(result.Headers), "the response headers");
    }

    // The URL substitution encodes a value only in the query: before the "?" (host, path) it is written as resolved, as
    // the plain substitution writes it everywhere; a marker left unresolved stays literal; what is recorded is the value.
    [Fact]
    public async Task Url_substitution_encodes_only_values_in_the_query()
    {
        using var rig = new RestRig();
        const string Ref = "${secret:secret:noca-url-canary:value}";
        const string Missing = "${secret:secret:noca-missing:value}";
        var template = "https://203.0.113.20/p/" + Ref + "?k=" + Ref + "&m=" + Missing;

        var recorded = new List<string>();
        var url = await SecretResolver.SubstituteUrlRecordingAsync(rig.Secrets, template, false, recorded, default);

        Assert.Equal("https://203.0.113.20/p/" + UrlCanary + "?k=" + Uri.EscapeDataString(UrlCanary) + "&m=" + Missing, url);
        Assert.Equal([UrlCanary, UrlCanary], recorded);

        var plainRecorded = new List<string>();
        var plain = await SecretResolver.SubstituteRecordingAsync(rig.Secrets, template, false, plainRecorded, default);
        Assert.Equal("https://203.0.113.20/p/" + UrlCanary + "?k=" + UrlCanary + "&m=" + Missing, plain);
    }

    // A self-API base URL's trailing /api is dropped from its path; its query is kept, whatever it holds.
    [Theory]
    [InlineData("https://nashira.internal/api?x=1", "https://nashira.internal?x=1")]
    [InlineData("https://nashira.internal/api/?x=1", "https://nashira.internal?x=1")]
    [InlineData("https://nashira.internal/nashira/API?x=1&y=2", "https://nashira.internal/nashira?x=1&y=2")]
    [InlineData("https://nashira.internal/api#top", "https://nashira.internal#top")]
    [InlineData("https://nashira.internal/v1?path=/api", "https://nashira.internal/v1?path=/api")]
    [InlineData("https://nashira.internal?next=/api", "https://nashira.internal?next=/api")]
    [InlineData("https://nashira.internal/api", "https://nashira.internal")]
    public void A_self_api_base_url_drops_api_from_its_path_and_keeps_its_query(string input, string expected) =>
        Assert.Equal(expected, RestOperationExecutor.StripTrailingApiSegment(input));

    // On the wire: a self-call whose base URL is this backend's /api with a query reaches the operation's path (not
    // /api/echo), with the query's parameters whole, a resolved reference's included.
    public static TheoryData<string, string[]> SelfApiQueries() => new()
    {
        { RestOperationExecutor.DefaultSelfBaseUrl + "/api?x=1", ["x", "1"] },
        { RestOperationExecutor.DefaultSelfBaseUrl + "/api/?x=1&y=a%2Bb", ["x", "1", "y", "a+b"] },
        { RestOperationExecutor.DefaultSelfBaseUrl + "/api?key=${secret:secret:noca-url-canary:value}", ["key", UrlCanary] },
    };

    [Theory]
    [MemberData(nameof(SelfApiQueries))]
    public async Task Rest_a_self_api_base_url_with_a_query_reaches_the_operation_path(string baseUrl, string[] expected)
    {
        using var rig = new RestRig(baseUrl: baseUrl, authType: "none", authConfig: "{}");

        var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

        Assert.True(result.Success, result.Error);
        var sent = rig.Http.LastRequestUri!;
        Assert.Equal("/echo", sent.AbsolutePath);
        Assert.Equal(Pairs(expected), QueryPairs(sent));
    }

    private static List<KeyValuePair<string, string>> Pairs(string[] flat) =>
        Enumerable.Range(0, flat.Length / 2).Select(i => KeyValuePair.Create(flat[2 * i], flat[2 * i + 1])).ToList();

    // ═══ IOS abbreviations count only in command position ═══

    // Reads whose arguments, file names or pipe-filter patterns look like an abbreviated destructive verb.
    private static readonly string[] AbbreviationLikeReads =
    [
        "show logging | include RELO",
        "show logging | include relo",
        "show run | section relo",
        "show logging | include wr er",
        "show logging | begin del",
        "show logging | exclude era",
        "show file systems | include form",
        "dir flash:relo.txt",
        "dir flash:/del",
        "dir flash:form",
        "more flash:era.cfg",
        "show archive log config all | include wri era",
        "do dir flash:relo.txt",
    ];

    // Abbreviations in command position: at a line's start, after an inline separator, behind do/run/sudo.
    private static readonly string[] AbbreviationCommands =
    [
        "relo",
        "  RELO in 5",
        "show version; relo",
        "show clock & del flash:vlan.dat",
        "show clock && era startup-config",
        "show version\nwr er",
        "show logging | include x\nform flash:",
        "do relo",
        "sudo dele /force flash:vlan.dat",
        "show version $(relo)",
    ];

    [Fact]
    public void Ssh_policy_reads_abbreviation_like_arguments_and_filters_as_reads()
    {
        var policy = RealSshPolicy();
        foreach (var command in AbbreviationLikeReads)
            Assert.True(policy.Classify(command) == SshCommandPolicy.Read, command);
        Assert.True(policy.Evaluate(AbbreviationLikeReads).Allowed);

        foreach (var command in AbbreviationCommands)
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, command);
            Assert.False(policy.Evaluate([command]).Allowed, command);
        }
        // A full destructive word stays destructive anywhere, a pipe filter's pattern included (unchanged).
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify("show logging | include reload"));
    }

    [Fact]
    public async Task Ssh_step_runs_abbreviation_like_reads_and_refuses_abbreviated_commands()
    {
        using (var rig = new DeviceRig())
        {
            var (handler, runner) = rig.Ssh();
            var step = await handler.ExecuteAsync(
                Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = AbbreviationLikeReads })), default);
            Assert.True(step.Success, step.Error);
            Assert.Equal(1, runner.Calls);
        }
        foreach (var command in AbbreviationCommands)
        {
            using var rig = new DeviceRig();
            var (handler, runner) = rig.Ssh();
            var step = await handler.ExecuteAsync(
                Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = new[] { command } })), default);
            Assert.False(step.Success, command);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, runner.Calls);
        }
    }

    // ═══ a response that does not decode is withheld, keeping its HTTP outcome ═══

    // An escaped unpaired surrogate (which the parser accepts and decoding refuses) in a property name, and in a string
    // value; each body also echoes the request's authorization.
    private static string MalformedName(string? auth) => "{\"\\ud800x\":\"ok\",\"echo\":\"" + auth + "\"}";
    private static string MalformedValue(string? auth) => "{\"v\":\"a\\udc00b\",\"echo\":\"" + auth + "\"}";
    private static string MalformedNameCut(string? auth) =>
        "{\"echo\":\"" + auth + "\",\"\\ud800\":\"x\",\"pad\":\"" + new string('x', ResultScreening.MaxResultChars) + "\"}";
    private static string MalformedValueCut(string? auth) =>
        "{\"echo\":\"" + auth + "\",\"v\":\"\\udc00\",\"pad\":\"" + new string('x', ResultScreening.MaxResultChars) + "\"}";

    private static IEnumerable<(string How, Func<string?, string> Reply, bool Cut)> MalformedReplies()
    {
        yield return ("a lone surrogate escape in a name", MalformedName, false);
        yield return ("a lone surrogate escape in a value", MalformedValue, false);
        yield return ("a lone surrogate escape in a name, cut", MalformedNameCut, true);
        yield return ("a lone surrogate escape in a value, cut", MalformedValueCut, true);
    }

    [Fact]
    public async Task Integration_action_withholds_an_undecodable_response_and_keeps_its_http_outcome()
    {
        foreach (var (how, reply, cut) in MalformedReplies())
        {
            // The precondition: the full fixture parses, and reading it decoded is what fails.
            if (!cut)
            {
                using var doc = JsonDocument.Parse(reply("Bearer " + Canary));
                Assert.False(ArgScreening.Decodes(doc.RootElement), how);
            }
            foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.InternalServerError })
            {
                var run = await RunIntegrationActionAsync(reply, status: status);

                var ok = status == HttpStatusCode.OK;
                Assert.True(run.Result.Success == ok, $"{how} ({status}): {run.Result.Error}");
                Assert.Equal(ok ? null : "http_500", run.Result.ErrorCode);
                var output = run.Result.Output;
                Assert.Equal((int)status, output.GetProperty("status_code").GetInt32());
                Assert.True(ArgScreening.Decodes(output), $"{how} ({status}): the step output decodes");
                AssertNoCanaryStart(output.GetRawText(), $"the integration_action output ({how}, {status})");
                if (!cut)
                    Assert.Equal(RestOperationExecutor.UndecodableWithheld, output.GetProperty("body").GetProperty("withheld").GetString());
                Assert.True(run.Tainted);
            }
        }
    }

    [Fact]
    public async Task Rest_withholds_an_undecodable_response_and_keeps_its_http_outcome()
    {
        foreach (var (how, reply, cut) in MalformedReplies())
        {
            using var rig = new RestRig();
            rig.Http.Reply = reply;

            var result = await rig.Executor().ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);

            Assert.True(result.Success, $"{how}: {result.Error}");
            Assert.Equal(200, result.StatusCode);
            Assert.Equal(cut, result.Truncated);
            Assert.True(ArgScreening.Decodes(result.Body), $"{how}: the body decodes");
            AssertNoCanary(result.Body.GetRawText(), $"the response body ({how})");
            if (!cut)
                Assert.Equal(RestOperationExecutor.UndecodableWithheld, result.Body.GetProperty("withheld").GetString());
        }
    }

    // The boundary on its own: a parsed body that does not decode, and a cut body's text holding an unpaired surrogate
    // (built here: theory data would turn it into U+FFFD), come back as a body that decodes, never an exception.
    [Fact]
    public void Response_boundary_never_throws_on_undecodable_text()
    {
        string[] secrets = [Canary];
        foreach (var raw in new[] { MalformedName(Canary), MalformedValue(Canary), "[\"\\udbff\"]", "{\"a\":{\"\\udfff\":1}}" })
        {
            using var doc = JsonDocument.Parse(raw);
            var body = RestOperationExecutor.RedactedBody(doc.RootElement, secrets);
            Assert.Equal(RestOperationExecutor.UndecodableWithheld, body.GetProperty("withheld").GetString());
        }
        foreach (var kept in new[] { "a" + (char)0xD800 + "b", ((char)0xDC00).ToString(), "ok" + (char)0xDBFF })
        {
            var body = RestOperationExecutor.RedactedBody(RestOperationExecutor.CutBody(kept), secrets);
            Assert.True(ArgScreening.Decodes(body), "the cut body decodes");
        }
        // The control: a decodable body is masked, not withheld.
        var clean = RestOperationExecutor.RedactedBody(JsonOf("{\"echo\":\"" + Canary + "\"}"), secrets);
        Assert.Equal(SecretRedactor.Mask, clean.GetProperty("echo").GetString());
    }

    // ═══ an ssh step accepts a mixed-case credential reference ═══

    [Theory]
    [InlineData("${secret:credential:noca-cred:username}", "${secret:credential:noca-cred:password}")]
    [InlineData("${SECRET:credential:noca-cred:username}", "${SECRET:credential:noca-cred:password}")]
    [InlineData("${Secret:Credential:noca-cred:Username}", "${Secret:CREDENTIAL:noca-cred:PASSWORD}")]
    [InlineData("literal-login", "${sEcReT:credential:noca-cred:Password}")]
    public async Task Ssh_step_resolves_a_mixed_case_credential_reference(string username, string password)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new
        {
            device = "edge-1", command = "show version", username, password,
        })), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(Canary, runner.Last!.Password);
        Assert.Equal(username.StartsWith("${", StringComparison.Ordinal) ? "noca-user" : username, runner.Last.Username);
    }

    // A mixed-case reference reaches the same checks as a lowercase one: another source than a credential, a username
    // naming a password, and a plain value are refused as before, with nothing run.
    [Theory]
    [InlineData("u", "${SECRET:secret:noca-canary:value}", SshSnippetHandler.UnscopedSecretSourceCode)]
    [InlineData("${SECRET:credential:noca-cred:PASSWORD}", "${secret:credential:noca-cred:password}", "bad_input")]
    [InlineData("u", "${SECRET:credential:noca-unscoped:password}", CredentialScope.OutOfScopeCode)]
    [InlineData("u", "Plain-Value-Not-A-Reference", "bad_input")]
    public async Task Ssh_step_checks_a_mixed_case_reference_like_a_lowercase_one(string username, string password, string code)
    {
        using var rig = new DeviceRig();
        var (handler, runner) = rig.Ssh();

        var result = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new
        {
            device = "edge-1", command = "show version", username, password,
        })), default);

        Assert.False(result.Success);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(0, runner.Calls);
    }
}
