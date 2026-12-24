using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Enforcement;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.RestExecutor;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Engine;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Integration;
using nashira_backend.Services.Ssh;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Workflow;
using static nashira_backend.Tests.NocaPhase0;
using IntegrationEntity = nashira_backend.Data.Models.Integration;
using Kit = nashira_backend.Tests.Security.Integrations.EnforcementTestKit;

namespace nashira_backend.Tests;

// NOCA Phase 0, PR review round 5: the cut-back reads a long run of letters in linear time, so ordinary text is not
// withheld under load (SF1); an OAuth token is cached per caller audience (SF2); a self-API base URL's /api is dropped
// from its path only, never from a host named "api" (SF3); the SSH policy reads trailing-whitespace continuations,
// quoted wrapper arguments, wrapper flags, redirections and path-qualified commands (SF4); the permission catalog
// decides ownership as ConnectionAccess does (SF5; the navigation route is in NocaPhase0HostedSelfApiTests); per-device
// and OAuth-grant failures keep the documented codes and retry eligibility (SF6).
public partial class NocaPhase0PrReviewFixTests
{
    // ═══ R5-SF1. the cut-back is linear in a long run of letters ═══

    // The pattern the linear scan replaced, with a generous timeout: what it found is what the scan must find.
    private static readonly Regex OldOpenAuthority = new(@"[A-Za-z][A-Za-z0-9+.\-]*://[^/\s?#]*\z", RegexOptions.None, TimeSpan.FromSeconds(30));

    [Fact]
    public void Open_authority_scan_finds_what_the_pattern_found()
    {
        string[] cases =
        [
            "", "://", "a://", "1a://host", "x https://user:pa", "see https://host/path", "https://host?x", "https://host#f",
            "http://a https://b", "ftp+ssh.x-y://u@h", "-https://h", "text 9://h", "a://b c", "https://h/x https://u:p",
            "a\u00e9b://h", "plain words", "x://y://z", "https:/", "abc://\t", "abc://\u2003h",
        ];
        foreach (var c in cases)
            Assert.True(Expected(c) == TruncatedText.OpenAuthorityStart(c), $"'{c}'");
        var random = new Random(20261221);
        const string alphabet = "ab1+.-:/?# \tZ";
        for (var n = 0; n < 5_000; n++)
        {
            var text = new string(Enumerable.Range(0, random.Next(0, 24)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            Assert.True(Expected(text) == TruncatedText.OpenAuthorityStart(text), $"'{text}'");
        }

        static int Expected(string s) => OldOpenAuthority.Match(s) is { Success: true } m ? m.Index : -1;
    }

    // Ordinary text with a long unbroken run of letters (8,000 characters at the text cap, 100,000 at the read cap) is
    // cut back, not withheld: once, alone, and again and again while every core is busy. The pattern this replaced took
    // about 120 ms on 8,000 letters (and ran per cut-back round) against a 200 ms timeout, so a loaded machine withheld it.
    [Theory]
    [InlineData(8_000)]
    [InlineData(100_000)]
    public void A_long_run_of_letters_is_cut_back_not_withheld_under_load(int cap)
    {
        foreach (var fill in new[] { 'l', 'a', 'Z', '9' })
        {
            var text = ("upstream says you sent [redacted] " + new string(fill, cap) + " [redacted] ordinary words follow")[..cap];
            var tail = " " + string.Concat(Enumerable.Repeat("and then some ordinary words ", 20));
            var kept = TruncatedText.SafePrefix(text);
            Assert.NotNull(kept);
            Assert.StartsWith("upstream says you sent [redacted] ", kept);

            var words = ("upstream says " + new string(fill, cap - 100) + tail)[..cap];
            Assert.Contains(new string(fill, cap - 200), RestOperationExecutor.CutBack(words, ["Bearer secret-value", "secret-value"]));
        }

        // The load: dedicated threads (not pool tasks that may never be scheduled), each signalling once it spins and
        // stopping on the signal or after a fixed deadline, so the workload is bounded whatever happens to the test.
        // The measured loop starts only after every one is running, and their shared count shows they ran through it.
        var workers = Math.Clamp(Environment.ProcessorCount * 2, 2, 32);
        using var started = new CountdownEvent(workers);
        using var stop = new ManualResetEventSlim();
        long spins = 0;
        var deadline = Stopwatch.StartNew();
        var threads = Enumerable.Range(0, workers).Select(_ => new Thread(() =>
        {
            started.Signal();
            while (!stop.IsSet && deadline.Elapsed < TimeSpan.FromSeconds(30))
                for (var k = 0; k < 10_000; k++) Interlocked.Increment(ref spins);
        }) { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)), "the load threads did not start");
            var loaded = ("upstream says " + new string('l', cap - 100) + " " + string.Concat(Enumerable.Repeat("ordinary words ", 20)))[..cap];
            var before = Interlocked.Read(ref spins);
            var sw = Stopwatch.StartNew();
            for (var round = 0; round < 10; round++)
            {
                var kept = RestOperationExecutor.CutBack(loaded, ["Bearer secret-value", "secret-value"]);
                // What is kept every time: the text up to the word the cut went through, the whole run of letters in it.
                Assert.NotNull(kept);
                Assert.StartsWith("upstream says " + new string('l', cap - 100) + " ", kept);
                Assert.True(kept!.Length >= cap - 20, $"round {round}: only {kept.Length} of {cap} characters kept");
                Assert.True(loaded.StartsWith(kept, StringComparison.Ordinal), $"round {round}: the kept text is not a prefix");
            }
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed}");
            Assert.True(Interlocked.Read(ref spins) > before, "the load threads were not running during the measured loop");
        }
        finally
        {
            stop.Set();
            threads.ForEach(t => t.Join(TimeSpan.FromSeconds(35)));
        }
    }

    // A URL whose authority the cut left open is still dropped (a user:password@ could follow).
    [Theory]
    [InlineData("see https://user:pa", "see ")]
    [InlineData("go to ftp://host:", "go to ")]
    [InlineData("done https://host/path ok", "done https://host/path ")]
    public void An_open_authority_is_still_cut_back(string text, string expected) =>
        Assert.Equal(expected, TruncatedText.SafePrefix(text));

    // The integration_action text body of the R4-SF5 case, with an 8,000-character run of one letter: shown up to the
    // run, masked, and marked as cut, every time.
    [Fact]
    public async Task Integration_action_keeps_a_long_run_of_one_letter_in_a_cut_text_body()
    {
        for (var round = 0; round < 5; round++)
        {
            var run = await RunIntegrationActionAsync(auth =>
                "upstream says you sent " + auth + " " + new string('l', 7_950) + " " + auth + " ordinary words after it", "text/plain");

            var text = run.Result.Output.GetProperty("body").GetProperty("text").GetString()!;
            AssertNoCanary(text, "the cut text body");
            Assert.EndsWith(RestOperationExecutor.TruncatedMarker, text);
            Assert.Contains(new string('l', 7_900), text);
            Assert.Contains(SecretRedactor.Mask, text);
        }
    }

    // ═══ R5-SF2. an OAuth token is cached per caller audience ═══

    private sealed class CountingTokenEndpoint : IHttpClientFactory
    {
        public readonly List<string> Sent = [];

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(CountingTokenEndpoint owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var basic = request.Headers.Authorization is { Scheme: "Basic", Parameter: { } p }
                    ? Encoding.UTF8.GetString(Convert.FromBase64String(p)) : string.Empty;
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
                int n;
                lock (owner.Sent)
                {
                    owner.Sent.Add(basic + "\n" + Uri.UnescapeDataString(body));
                    n = owner.Sent.Count;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"access_token":"token-{{n}}","token_type":"Bearer","expires_in":3600}""", Encoding.UTF8, "application/json"),
                };
            }
        }
    }

    // The client secret is a reference to Alice's owner-only hub integration. Alice warms the cache; Alice acting for
    // others and another administrator must each get a grant of their own (resolved as they may resolve it: the
    // reference stays unresolved for both), never her cached token. Alice again is served from the cache, and
    // Invalidate drops every audience's entry.
    [Fact]
    public async Task A_warm_oauth_token_is_not_served_to_another_caller_or_to_a_run_acting_for_others()
    {
        var alice = Guid.NewGuid();
        var personal = Guid.NewGuid();
        var dbName = $"noca-oauth-cache-{Guid.NewGuid()}";
        var protector = new Protector();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<MutableCurrentUser>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<MutableCurrentUser>());
        services.AddScoped<ISecretResolver>(sp =>
            Resolver(sp.GetRequiredService<AppDbContext>(), protector, sp.GetRequiredService<MutableCurrentUser>(), new CapturingTrace()));
        await using var root = services.BuildServiceProvider();
        using (var seed = root.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Integrations.Add(new IntegrationEntity
            {
                IntegrationId = personal, Name = "personal", Slug = "personal", Type = "generic", BaseUrl = "https://203.0.113.53",
                IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = alice, Visibility = ConnectionVisibility.OwnerOnly,
                AuthConfig = JsonSerializer.Serialize(new { client_secret = Canary }),
            });
            await db.SaveChangesAsync();
        }
        var endpoint = new CountingTokenEndpoint();
        var tokens = new IntegrationOAuthTokenService(root.GetRequiredService<IServiceScopeFactory>(),
            new Security.Integrations.PermissiveGuard(), endpoint, NullLogger<IntegrationOAuthTokenService>.Instance);
        var called = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "shared-api", Slug = "shared-api", Type = "generic", BaseUrl = "https://203.0.113.54",
            VerifySsl = true,
        };
        var auth = new IntegrationAuthConfig
        {
            Method = IntegrationAuthConfig.MethodOAuthClientCredentials, TokenUrl = "https://203.0.113.55/token", ClientId = "cid",
            ClientSecret = $"${{secret:integration:{personal}:client_secret}}",
        };
        static MutableCurrentUser Caller(Guid id, bool actsForOthers = false)
        {
            var user = new MutableCurrentUser();
            user.Bind(id, "caller", ["admin"]);
            if (actsForOthers) user.MarkActingForOthers();
            return user;
        }

        var owner = await tokens.GetAccessTokenAsync(called, auth, Caller(alice), default);
        var tainted = await tokens.GetAccessTokenAsync(called, auth, Caller(alice, actsForOthers: true), default);
        var otherAdmin = await tokens.GetAccessTokenAsync(called, auth, Caller(Guid.NewGuid()), default);
        var ownerAgain = await tokens.GetAccessTokenAsync(called, auth, Caller(alice), default);

        Assert.Equal("token-1", owner);
        Assert.Equal("token-2", tainted);
        Assert.Equal("token-3", otherAdmin);
        Assert.Equal("token-1", ownerAgain);
        Assert.Equal(3, endpoint.Sent.Count);
        // Only Alice's own grant read her personal integration's secret.
        Assert.Contains(Canary, endpoint.Sent[0]);
        Assert.DoesNotContain(Canary, endpoint.Sent[1]);
        Assert.DoesNotContain(Canary, endpoint.Sent[2]);

        tokens.Invalidate(called.IntegrationId);
        Assert.Equal("token-4", await tokens.GetAccessTokenAsync(called, auth, Caller(alice), default));
        Assert.Equal("token-5", await tokens.GetAccessTokenAsync(called, auth, Caller(alice, actsForOthers: true), default));

        // Literal settings grant the same token whoever asks: shared between callers, but never with a run acting for
        // others, which always has an entry of its own.
        var literal = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "literal-api", Slug = "literal-api", Type = "generic", BaseUrl = "https://203.0.113.54",
            VerifySsl = true,
        };
        var literalAuth = new IntegrationAuthConfig
        {
            Method = IntegrationAuthConfig.MethodOAuthClientCredentials, TokenUrl = "https://203.0.113.55/token", ClientId = "cid", ClientSecret = "literal",
        };
        Assert.Equal("token-6", await tokens.GetAccessTokenAsync(literal, literalAuth, Caller(alice), default));
        Assert.Equal("token-6", await tokens.GetAccessTokenAsync(literal, literalAuth, Caller(Guid.NewGuid()), default));
        Assert.Equal("token-7", await tokens.GetAccessTokenAsync(literal, literalAuth, Caller(alice, actsForOthers: true), default));
        Assert.Equal(7, endpoint.Sent.Count);
    }

    // Expired entries do not accumulate: each audience's entry is swept once it expires (on the next grant, or when its
    // own caller finds it expired), unexpired ones stay, and concurrent cold calls for one audience still make one grant.
    [Fact]
    public async Task Expired_oauth_cache_partitions_are_swept_and_concurrent_grants_stay_single()
    {
        var alice = Guid.NewGuid();
        var personal = Guid.NewGuid();
        var dbName = $"noca-oauth-evict-{Guid.NewGuid()}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<MutableCurrentUser>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<MutableCurrentUser>());
        services.AddScoped<ISecretResolver>(sp =>
            Resolver(sp.GetRequiredService<AppDbContext>(), new Protector(), sp.GetRequiredService<MutableCurrentUser>(), new CapturingTrace()));
        await using var root = services.BuildServiceProvider();
        var endpoint = new CountingTokenEndpoint();
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var tokens = new IntegrationOAuthTokenService(root.GetRequiredService<IServiceScopeFactory>(),
            new Security.Integrations.PermissiveGuard(), endpoint, NullLogger<IntegrationOAuthTokenService>.Instance) { UtcNow = () => now };
        var called = new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "shared-api", Slug = "shared-api", Type = "generic", BaseUrl = "https://203.0.113.54",
            VerifySsl = true,
        };
        // A stored-secret reference: every caller gets an entry of its own (expires_in 3600, so 3540 s with the margin).
        var auth = new IntegrationAuthConfig
        {
            Method = IntegrationAuthConfig.MethodOAuthClientCredentials, TokenUrl = "https://203.0.113.55/token", ClientId = "cid",
            ClientSecret = $"${{secret:integration:{personal}:client_secret}}",
        };
        static MutableCurrentUser Caller(Guid id, bool actsForOthers = false)
        {
            var user = new MutableCurrentUser();
            user.Bind(id, "caller", ["admin"]);
            if (actsForOthers) user.MarkActingForOthers();
            return user;
        }

        await tokens.GetAccessTokenAsync(called, auth, Caller(alice), default);
        await tokens.GetAccessTokenAsync(called, auth, Caller(Guid.NewGuid()), default);
        await tokens.GetAccessTokenAsync(called, auth, Caller(alice, actsForOthers: true), default);
        Assert.Equal(3, tokens.CachedEntries);

        // Two hours on, all three have expired: the next grant (another caller's) sweeps them.
        now = now.AddHours(2);
        var dave = Guid.NewGuid();
        await tokens.GetAccessTokenAsync(called, auth, Caller(dave), default);
        Assert.Equal(1, tokens.CachedEntries);

        // Half an hour on, nothing has expired: a new grant keeps the unexpired entry, and its caller is served from it.
        now = now.AddMinutes(30);
        await tokens.GetAccessTokenAsync(called, auth, Caller(alice), default);
        Assert.Equal(2, tokens.CachedEntries);
        var sent = endpoint.Sent.Count;
        await tokens.GetAccessTokenAsync(called, auth, Caller(dave), default);
        Assert.Equal(sent, endpoint.Sent.Count);

        // An expired entry its own caller finds is dropped too, then granted afresh (one entry for that audience).
        now = now.AddHours(2);
        await tokens.GetAccessTokenAsync(called, auth, Caller(dave), default);
        Assert.Equal(1, tokens.CachedEntries);

        // Concurrent cold calls for one audience still make a single grant and share its token.
        var erin = Guid.NewGuid();
        sent = endpoint.Sent.Count;
        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => tokens.GetAccessTokenAsync(called, auth, Caller(erin), default))));
        Assert.Equal(sent + 1, endpoint.Sent.Count);
        Assert.Single(all.Distinct());
    }

    // ═══ R5-SF3. a host named "api" is never part of the path ═══

    [Theory]
    [InlineData("https://api?x=1", "https://api?x=1")]
    [InlineData("https://api", "https://api")]
    [InlineData("https://api/", "https://api")]
    [InlineData("https://api/api", "https://api")]
    [InlineData("https://api/api/?x=1", "https://api?x=1")]
    [InlineData("https://api:8443/api", "https://api:8443")]
    [InlineData("https://user@api/v1/api#f", "https://user@api/v1#f")]
    [InlineData("http://api/apiary", "http://api/apiary")]
    [InlineData("https://host/api", "https://host")]
    [InlineData("https://host/nashira/api?x=1", "https://host/nashira?x=1")]
    public void A_self_api_base_url_keeps_a_host_named_api_and_is_idempotent(string input, string expected)
    {
        var once = RestOperationExecutor.StripTrailingApiSegment(input);
        Assert.Equal(expected, once);
        Assert.Equal(once, RestOperationExecutor.StripTrailingApiSegment(once));
    }

    // Through the executor: the configured self URL (the na_* fallback, a spec with no base URL) and a spec that types
    // this backend's address are each normalized exactly once, so a proxy prefix that itself ends in /api keeps it: only
    // the last /api goes, however many there are. A single /api is still dropped.
    [Theory]
    [InlineData("https://203.0.113.22/proxy/api/api", "/proxy/api/echo")]
    [InlineData("https://203.0.113.22/proxy/api/api/api", "/proxy/api/api/echo")]
    [InlineData("https://203.0.113.22/proxy/api", "/proxy/echo")]
    [InlineData("https://203.0.113.22/api", "/echo")]
    [InlineData("https://203.0.113.22", "/echo")]
    public async Task A_self_base_url_is_normalized_once_on_every_executor_path(string configured, string expectedPath)
    {
        // The fallback: the spec has no base URL, so the configured self URL is used.
        using (var fallback = new RestRig(baseUrl: null, authType: "none", authConfig: "{}"))
        {
            var result = await fallback.Executor(selfBaseUrl: configured).ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);
            Assert.True(result.Success, result.Error);
            Assert.Equal(expectedPath, fallback.Http.LastRequestUri!.AbsolutePath);
        }
        // A spec that names this backend's own address (the same as configured): the same request.
        using (var typed = new RestRig(baseUrl: configured, authType: "none", authConfig: "{}"))
        {
            var result = await typed.Executor(selfBaseUrl: configured).ExecuteAsync("noca_get", JsonOf("{}"), JsonOf("{}"), default, default);
            Assert.True(result.Success, result.Error);
            Assert.Equal(expectedPath, typed.Http.LastRequestUri!.AbsolutePath);
        }
    }

    // ═══ R5-SF4. trailing whitespace, quoted wrapper arguments, wrapper flags, redirections, paths ═══

    private static IEnumerable<(string How, string Command)> R5Bypasses()
    {
        yield return ("a quoted sudo prompt", "sudo -p \"a b\" format /dev/sda");
        yield return ("a single-quoted sudo prompt", "sudo -p 'a b c' format /dev/sda");
        yield return ("a quoted assignment", "FOO=\"a b\" format /dev/sda");
        yield return ("a quoted env assignment", "env FOO='x y' delete flash:vlan.dat");
        yield return ("command -p", "command -p format /dev/sda");
        yield return ("exec -c", "exec -c format /dev/sda");
        yield return ("exec -a name", "exec -a name format /dev/sda");
        yield return ("nice -n", "nice -n 5 format /dev/sda");
        yield return ("timeout", "timeout -s KILL 5 format /dev/sda");
        yield return ("time", "time format /dev/sda");
        yield return ("an input redirection", "</dev/null format /dev/sda");
        yield return ("a spaced redirection", "2> /dev/null delete flash:vlan.dat");
        yield return ("a redirection after sudo", "sudo >/dev/null format /dev/sda");
        yield return ("a path", "/sbin/format /dev/sda");
        yield return ("a relative path", "./format /dev/sda");
        yield return ("a path after sudo", "sudo /usr/sbin/format /dev/sda");
        yield return ("a path to sudo", "/usr/bin/sudo -u root format /dev/sda");
        yield return ("a continuation with a trailing space", "rel\\ \noad");
        yield return ("a continuation with a trailing tab", "del\\\t\nete flash:vlan.dat");
    }

    private static IEnumerable<(string How, string[] Commands)> R5ContinuationsAcrossCommands()
    {
        yield return ("a trailing space", ["rel\\ ", "oad"]);
        yield return ("trailing spaces and a tab", ["show clock", "del\\  \t", "ete flash:vlan.dat"]);
    }

    private static readonly string[] R5ReadControls =
    [
        "show version",
        "show running-config | include sudo",
        "show logging | include format",
        "dir flash:/",
        "show interfaces Gi0/1",
        "sudo cat /etc/hosts",
        "show version\\\\ ",
    ];

    [Fact]
    public void Ssh_policy_reads_round_five_spellings_as_destructive_and_keeps_reads()
    {
        var policy = RealSshPolicy();
        foreach (var (how, command) in R5Bypasses())
        {
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, how);
            Assert.False(policy.Evaluate([command]).Allowed, how);
        }
        foreach (var (how, commands) in R5ContinuationsAcrossCommands())
        {
            var decision = policy.Evaluate(commands);
            Assert.False(decision.Allowed, how);
            Assert.Contains(commands[^1], decision.Blocked);
        }
        foreach (var command in R5ReadControls)
            Assert.True(policy.Classify(command) == SshCommandPolicy.Read, command);
        Assert.True(policy.Evaluate(R5ReadControls).Allowed);
        // Allowed (a mutation at most): a redirection or a wrapper in front of an ordinary command.
        string[] allowed =
        [
            "</dev/null cat /etc/hosts", "nice -n 5 cat /var/log/messages", "command -v show", "sudo -p \"a b\" cat /etc/hosts",
            "/usr/bin/cat /etc/os-release",
        ];
        foreach (var command in allowed) Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify(command));
        Assert.True(policy.Evaluate(allowed).Allowed);

        // "command -v" and "command -V" look a name up and run nothing: not destructive, whatever the name (as before
        // round 5). The forms that run the name stay destructive.
        string[] lookups =
        [
            "command -v format", "command -V format", "command -v delete", "command -V erase", "command -pv format",
            "command -p -V delete", "sudo command -v format", "/usr/bin/command -v format",
        ];
        foreach (var command in lookups)
        {
            Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify(command));
            Assert.True(policy.Evaluate([command]).Allowed, command);
        }
        foreach (var command in new[] { "command format /dev/sda", "command -p format /dev/sda", "command -- delete flash:vlan.dat", "command -p -- format /dev/sda" })
            Assert.True(policy.Classify(command) == SshCommandPolicy.Destructive, command);

        // Linear: long runs of quotes, redirections and wrappers are read in time.
        var sw = Stopwatch.StartNew();
        Assert.Equal(SshCommandPolicy.Destructive, policy.Classify(string.Concat(Enumerable.Repeat("sudo -p \"x y\" </dev/null A='b c' ", 10_000)) + "/sbin/format /dev/sda"));
        Assert.NotEqual(SshCommandPolicy.Destructive, policy.Classify("echo " + new string('"', 50_001)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Ssh_step_and_device_connect_refuse_round_five_spellings()
    {
        var cases = R5Bypasses().Select(b => (b.How, Commands: new[] { b.Command }))
            .Concat(R5ContinuationsAcrossCommands().Select(c => (c.How, c.Commands)));
        foreach (var (how, commands) in cases)
        {
            using var rig = new DeviceRig();
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands })), default);
            Assert.False(step.Success, how);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);

            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands }), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, result.GetProperty("error_code").GetString());
            Assert.Equal(0, connectRunner.Calls);
            Assert.Equal(0, rig.Protector.Decrypts);
        }

        // The trailing-space continuation from setup_commands into commands.
        using (var rig = new DeviceRig())
        {
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new
            {
                device = "edge-1", setup_commands = new[] { "rel\\ " }, commands = new[] { "oad" },
            })), default);
            Assert.Equal(SshSnippetHandler.PolicyBlockedCode, step.ErrorCode);
            Assert.Equal(0, sshRunner.Calls);
        }

        using (var rig = new DeviceRig())
        {
            var (handler, sshRunner) = rig.Ssh();
            var step = await handler.ExecuteAsync(Step("ssh", JsonSerializer.Serialize(new { device = "edge-1", commands = R5ReadControls })), default);
            Assert.True(step.Success, step.Error);
            Assert.Equal(1, sshRunner.Calls);
            var (tool, connectRunner) = rig.DeviceConnect();
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { device = "edge-1", commands = R5ReadControls }), default);
            Assert.False(result.TryGetProperty("error_code", out _), result.GetRawText());
            Assert.Equal(1, connectRunner.Calls);
        }
    }

    // ═══ R5-SF5. the permission catalog decides ownership as ConnectionAccess does ═══

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_permission_catalog_hides_owner_only_connections_from_their_owner_acting_for_others(bool actsForOthers)
    {
        await using var db = Kit.NewDb();
        var alice = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = Guid.NewGuid(), Name = "personal-api", Slug = "personal-api", Type = "generic", BaseUrl = "https://203.0.113.56",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Hub, OwnerUserId = alice, Visibility = ConnectionVisibility.OwnerOnly,
        });
        db.McpServers.Add(new McpServer
        {
            McpServerId = Guid.NewGuid(), Name = "personal-mcp", Url = "https://203.0.113.57/mcp", IsActive = true, Enabled = true,
            Origin = ConnectionOrigin.Hub, OwnerUserId = alice, Visibility = ConnectionVisibility.OwnerOnly,
        });
        await db.SaveChangesAsync();
        var user = new MutableCurrentUser();
        user.Bind(alice, "alice", ["admin"]);
        if (actsForOthers) user.MarkActingForOthers();
        var catalog = new PermissionCatalog(db, user);

        var keys = (await catalog.ListAsync(default)).Select(r => r.Key).ToList();
        var hidden = await catalog.HiddenTargetTestAsync(default);

        Assert.Equal(!actsForOthers, keys.Contains(PermissionCatalog.IntegrationPrefix + "personal-api"));
        Assert.Equal(!actsForOthers, keys.Contains(PermissionCatalog.McpPrefix + "personal-mcp"));
        Assert.Equal(actsForOthers, hidden(PermissionCatalog.IntegrationPrefix + "personal-api"));
        Assert.Equal(actsForOthers, hidden(PermissionCatalog.McpPrefix + "personal-mcp"));
    }

    // ═══ R5-SF6. per-device and OAuth-grant failures keep the documented codes and retry eligibility ═══

    // Each device's run withheld on its own: the first device's run received stored material, the second's did not.
    private sealed class PerDeviceHandler : ISnippetHandler
    {
        private int _calls;

        public string Type => "noca_per_device";

        public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                SecretResolutionScope.MarkResolved();
                return Task.FromResult(SnippetResult.Fail("upstream echoed " + Canary, "http_500", retryable: true));
            }
            return Task.FromResult(SnippetResult.Fail("upstream answered 500", "http_500", retryable: true));
        }
    }

    [Fact]
    public async Task A_per_device_step_withholds_each_device_and_fails_with_device_failures()
    {
        await using var db = Kit.NewDb();
        var handler = new PerDeviceHandler();
        var snippet = new Snippet
        {
            SnippetId = Guid.NewGuid(), Name = "fan-out", Slug = "fan-out", Type = handler.Type, TargetMode = Snippet.TargetPerDevice,
        };
        db.Snippets.Add(snippet);
        await db.SaveChangesAsync();
        using var services = new ServiceCollection().BuildServiceProvider();
        var executor = new SnippetNodeExecutor(db, new OneHandler(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), new WorkflowExecutionScope(), NullLogger<SnippetNodeExecutor>.Instance)
        {
            Targets =
            [
                new Device { DeviceId = Guid.NewGuid(), DeviceName = "edge-1", IpAddress = InScopeIp },
                new Device { DeviceId = Guid.NewGuid(), DeviceName = "edge-2", IpAddress = UnscopedIp },
            ],
        };

        var outcome = await executor.ExecuteAsync(new WorkflowNode("fan", snippet.SnippetId.ToString(), "task",
            JsonOf("""{"redact_output":false}""")), default);

        Assert.Equal(NodeResult.Failed, outcome.Result);
        Assert.Equal("device_failures", outcome.ErrorCode);
        Assert.False(outcome.Retryable);
        Assert.Contains("edge-1", outcome.Error);
        Assert.Contains("edge-2", outcome.Error);
        AssertNoCanary(JsonSerializer.Serialize(outcome), "the per-device outcome");
        using var aggregate = JsonDocument.Parse(outcome.Output!);
        Assert.Equal(2, aggregate.RootElement.GetProperty("failed").GetInt32());
        var devices = aggregate.RootElement.GetProperty("devices").EnumerateArray().ToList();
        Assert.Equal("output_redacted", devices[0].GetProperty("error_code").GetString());
        Assert.Equal("[redacted]", devices[0].GetProperty("error").GetString());
        Assert.Equal("[redacted]", devices[0].GetProperty("output").GetString());
        Assert.Equal("http_500", devices[1].GetProperty("error_code").GetString());
    }

    // Each call takes the next (tainted, succeeds) pair: whether the device's run received stored material, and
    // whether it succeeded.
    private sealed class ScriptedPerDeviceHandler((bool Tainted, bool Succeeds)[] script) : ISnippetHandler
    {
        private int _calls;

        public string Type => "noca_per_device_scripted";

        public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct)
        {
            var (tainted, succeeds) = script[Interlocked.Increment(ref _calls) - 1];
            if (tainted) SecretResolutionScope.MarkResolved();
            return Task.FromResult(succeeds
                ? SnippetResult.Ok(new { echoed = tainted ? Canary : "plain-output" }, StepChange.Unchanged)
                : SnippetResult.Fail("upstream echoed " + (tainted ? Canary : "nothing"), "http_500", retryable: true));
        }
    }

    private static async Task<NodeOutcome> RunPerDeviceAsync(params (bool Tainted, bool Succeeds)[] script)
    {
        await using var db = Kit.NewDb();
        var handler = new ScriptedPerDeviceHandler(script);
        var snippet = new Snippet
        {
            SnippetId = Guid.NewGuid(), Name = "fan-out", Slug = "fan-out", Type = handler.Type, TargetMode = Snippet.TargetPerDevice,
        };
        db.Snippets.Add(snippet);
        await db.SaveChangesAsync();
        using var services = new ServiceCollection().BuildServiceProvider();
        var executor = new SnippetNodeExecutor(db, new OneHandler(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), new WorkflowExecutionScope(), NullLogger<SnippetNodeExecutor>.Instance)
        {
            Targets = script.Select((_, k) => new Device { DeviceId = Guid.NewGuid(), DeviceName = $"edge-{k + 1}", IpAddress = InScopeIp }).ToList(),
        };
        return await executor.ExecuteAsync(new WorkflowNode("fan", snippet.SnippetId.ToString(), "task", JsonOf("""{"redact_output":false}""")), default);
    }

    // Withholding never turns a success into a failure: a withheld device that succeeded keeps success with a null
    // error code and a redacted output, and when every device succeeded the node succeeds (failed: 0).
    [Fact]
    public async Task A_per_device_step_whose_devices_all_succeed_succeeds_with_a_withheld_device()
    {
        var outcome = await RunPerDeviceAsync((true, true), (false, true));

        Assert.NotEqual(NodeResult.Failed, outcome.Result);
        Assert.Null(outcome.ErrorCode);
        AssertNoCanary(JsonSerializer.Serialize(outcome), "the per-device outcome");
        using var aggregate = JsonDocument.Parse(outcome.Output!);
        Assert.Equal(0, aggregate.RootElement.GetProperty("failed").GetInt32());
        var devices = aggregate.RootElement.GetProperty("devices").EnumerateArray().ToList();
        Assert.True(devices[0].GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, devices[0].GetProperty("error_code").ValueKind);
        Assert.Equal("[redacted]", devices[0].GetProperty("output").GetString());
        Assert.True(devices[1].GetProperty("success").GetBoolean());
        Assert.Equal("plain-output", devices[1].GetProperty("output").GetProperty("echoed").GetString());
    }

    // Mixed: the withheld device that succeeded stays a success; only the device that failed is counted and named.
    [Fact]
    public async Task A_per_device_step_fails_only_for_the_device_that_failed()
    {
        var outcome = await RunPerDeviceAsync((true, true), (true, false));

        Assert.Equal(NodeResult.Failed, outcome.Result);
        Assert.Equal("device_failures", outcome.ErrorCode);
        Assert.False(outcome.Retryable);
        Assert.Contains("edge-2", outcome.Error);
        Assert.DoesNotContain("edge-1", outcome.Error);
        AssertNoCanary(JsonSerializer.Serialize(outcome), "the per-device outcome");
        using var aggregate = JsonDocument.Parse(outcome.Output!);
        Assert.Equal(1, aggregate.RootElement.GetProperty("failed").GetInt32());
        var devices = aggregate.RootElement.GetProperty("devices").EnumerateArray().ToList();
        Assert.True(devices[0].GetProperty("success").GetBoolean());
        Assert.Equal(JsonValueKind.Null, devices[0].GetProperty("error_code").ValueKind);
        Assert.Equal("[redacted]", devices[0].GetProperty("output").GetString());
        Assert.False(devices[1].GetProperty("success").GetBoolean());
        Assert.Equal("output_redacted", devices[1].GetProperty("error_code").GetString());
        Assert.Equal("[redacted]", devices[1].GetProperty("error").GetString());
    }

    private sealed class FailingOAuth : IIntegrationOAuthTokenService
    {
        public Task<string> GetAccessTokenAsync(IntegrationEntity integration, IntegrationAuthConfig auth, ICurrentUser caller, CancellationToken ct) =>
            throw new InvalidOperationException("the token endpoint answered HTTP 400");
        public void Invalidate(Guid integrationId) { }
    }

    // An integration_action whose OAuth grant fails (the token endpoint answered 400) reports auth_failed, retryable,
    // and keeps that eligibility when withheld (as output_redacted), as documented.
    [Fact]
    public async Task An_integration_action_oauth_grant_failure_is_auth_failed_and_retryable()
    {
        await using var db = Kit.NewDb();
        var integrationId = Guid.NewGuid();
        db.Integrations.Add(new IntegrationEntity
        {
            IntegrationId = integrationId, Name = "noca-oauth", Slug = "noca-oauth", Type = "generic", BaseUrl = "https://203.0.113.58",
            AuthConfig = """{"method":"oauth2_client_credentials","token_url":"https://203.0.113.59/token","client_id":"cid","client_secret":"literal"}""",
            IsActive = true, Enabled = true, Origin = ConnectionOrigin.Legacy,
        });
        db.IntegrationActions.Add(new IntegrationAction
        {
            IntegrationActionId = Guid.NewGuid(), IntegrationId = integrationId, OperationId = "get_status",
            Name = "get-status", Method = "GET", Path = "/status", ReadOnly = true,
        });
        await db.SaveChangesAsync();
        var http = new EchoHttp();
        var user = new HardeningTestUser("admin");
        var protector = new Protector();
        var secrets = Resolver(db, protector, user, new CapturingTrace());
        var handler = new IntegrationActionSnippetHandler(db,
            new IntegrationAuthApplier(secrets, new FailingOAuth(), db, protector, user, NullLogger<IntegrationAuthApplier>.Instance),
            secrets, new RedirectRefusalMappingTests.AllowAllGuard(), http, NullLogger<IntegrationActionSnippetHandler>.Instance);

        var result = await handler.ExecuteAsync(RedirectRefusalMappingTests.Request(Snippet.TypeIntegrationAction,
            new { integration = "noca-oauth", action = "get-status" }), default);

        Assert.False(result.Success);
        Assert.Equal("auth_failed", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal(0, http.Calls);
        var withheld = StepOutputPrivacy.Withhold(result);
        Assert.Equal("output_redacted", withheld.ErrorCode);
        Assert.True(withheld.Retryable);
    }
}
