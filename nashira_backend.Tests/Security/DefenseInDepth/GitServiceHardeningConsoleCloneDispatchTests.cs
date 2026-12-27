using System.Text.Json;
using LibGit2Sharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Ai.Tools.Handlers.Git;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Git;
using nashira_backend.Services.Net;
using nashira_backend.Services.Trace;
using AgentLearning = nashira_backend.Data.Models.AgentLearning;
using GitRepoEntity = nashira_backend.Data.Models.GitRepository;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// The console form (every field resent on save), the first fetch of a new clone, and Git refusals as the agent's
// tool dispatcher sees them.
public sealed partial class GitServiceHardeningTests
{
    // ── the console form ────────────────────────────────────────────────────

    // Exactly what the console form sends on save (git.api.ts, repoBody): every field, the URL included.
    private static UpdateGitRepository FormPayload(GitRepoEntity row, string url, bool allowPrivate) =>
        JsonSerializer.Deserialize<UpdateGitRepository>(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = row.Name,
            ["url"] = url,
            ["default_branch"] = row.DefaultBranch,
            ["description"] = "",
            ["auth_credential_id"] = null,
            ["allow_private_network"] = allowPrivate,
        }))!;

    [Fact]
    public async Task The_console_form_can_withdraw_the_private_network_opt_in_while_resending_the_same_url()
    {
        var row = AddRow($"https://{IntranetHost}/r.git", allowPrivate: true);

        var withdrawn = await Service().UpdateAsync(row.GitRepositoryId, FormPayload(row, $"https://{IntranetHost}/r.git", false), default);

        Assert.False(withdrawn.AllowPrivateNetwork);
        var stored = await _db.GitRepositories.AsNoTracking().SingleAsync(r => r.GitRepositoryId == row.GitRepositoryId);
        Assert.False(stored.AllowPrivateNetwork);
        Assert.Equal($"https://{IntranetHost}/r.git", stored.Url);
        // Another spelling of the same canonical URL is the same URL.
        var again = await Service().UpdateAsync(row.GitRepositoryId, FormPayload(row, $"  https://{IntranetHost.ToUpperInvariant()}/r.git ", false), default);
        Assert.False(again.AllowPrivateNetwork);
        // The next network operation is refused by the guard.
        var pull = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));
        Assert.Equal(EgressRefusedException.Code, pull.Code);
    }

    [Fact]
    public async Task The_console_form_with_a_different_url_is_still_judged_with_the_submitted_opt_in()
    {
        var row = AddRow($"https://{IntranetHost}/r.git", allowPrivate: true);

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().UpdateAsync(row.GitRepositoryId, FormPayload(row, $"https://{IntranetHost}/other.git", false), default));

        Assert.Equal(EgressRefusedException.Code, ex.Code);
        var stored = await _db.GitRepositories.AsNoTracking().SingleAsync(r => r.GitRepositoryId == row.GitRepositoryId);
        Assert.Equal($"https://{IntranetHost}/r.git", stored.Url);
        Assert.True(stored.AllowPrivateNetwork);
    }

    // ── the first fetch of a clone ──────────────────────────────────────────

    [Fact]
    public void A_clone_is_refused_before_its_first_fetch_when_a_url_rewrite_applies()
    {
        // The URL names no repository at all: if the clone fetched before checking, the fetch itself would fail
        // with a transport error, not with the remote refusal.
        var url = "file://" + Path.Combine(_root, "no-such-remote-" + Guid.NewGuid().ToString("N") + ".git");
        var target = Path.Combine(_gitRoot, "clone-" + Guid.NewGuid().ToString("N"));
        var transfers = 0;
        var options = new FetchOptions { OnTransferProgress = _ => { transfers++; return true; } };

        // Stands in for a rewrite inherited from the system, global or XDG configuration, which applies to a new
        // repository from its first operation on.
        var ex = Assert.Throws<ValidationException>(() => GitService.CloneHardened(url, target, "master", options,
            beforeOriginCheck: repo => repo.Config.Set("url.file:///elsewhere/.insteadOf", url, ConfigurationLevel.Local)));

        Assert.Equal(GitService.RemoteRefusedCode, ex.Code);
        Assert.Equal(0, transfers);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void A_clone_without_a_rewrite_passes_the_origin_check_and_checks_out_the_default_branch()
    {
        var bare = Path.Combine(_root, "clone-src-" + Guid.NewGuid().ToString("N") + ".git");
        Repository.Init(bare, isBare: true);
        var seed = Path.Combine(_root, "clone-seed-" + Guid.NewGuid().ToString("N"));
        Repository.Init(seed);
        using (var repo = new Repository(seed))
        {
            repo.Network.Remotes.Add("origin", "file://" + bare);
            Commit(repo, "README.md", "base");
            repo.Network.Push(repo.Network.Remotes["origin"], "refs/heads/master:refs/heads/master");
        }
        var target = Path.Combine(_gitRoot, "clone-" + Guid.NewGuid().ToString("N"));

        GitService.CloneHardened("file://" + bare, target, "master", new FetchOptions());

        using var cloned = new Repository(target);
        Assert.Equal("master", cloned.Head.FriendlyName);
        Assert.Equal("file://" + bare, cloned.Network.Remotes["origin"].Url);
        Assert.True(File.Exists(Path.Combine(target, "README.md")));
    }

    // ── refusals through the tool dispatcher ────────────────────────────────

    private async Task<(ToolCallOutput Output, DispatchAudit Audit, DispatchLearnings Learnings)> DispatchWriteAsync(object args)
    {
        var tool = new GitWriteFileHandler(Service());
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(tool);
        var services = new ServiceCollection().AddSingleton(tool.GetType(), tool).BuildServiceProvider();
        var audit = new DispatchAudit();
        var learnings = new DispatchLearnings();
        var dispatcher = new ToolDispatcher(
            registry, services, new HardeningTestUser("operator"),
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance),
            new DispatchGuard(), new DispatchAutonomy(), audit,
            new SelfCorrectionEngine(learnings, NullLogger<SelfCorrectionEngine>.Instance),
            NullLogger<ToolDispatcher>.Instance, new DispatchTrace());
        var output = await dispatcher.DispatchAsync(tool.Name, JsonSerializer.SerializeToElement(args), default);
        return (output, audit, learnings);
    }

    [Fact]
    public async Task A_write_refused_for_a_link_is_a_failed_final_tool_call_and_is_audited_as_failed()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        Directory.CreateSymbolicLink(Path.Combine(local, "linked"), _outside);

        var (output, audit, learnings) = await DispatchWriteAsync(new
        {
            repository_id = row.GitRepositoryId, path = "linked/planted.txt", content = "planted", commit_message = "m",
        });

        Assert.False(output.Success);
        Assert.Equal(GitService.SymlinkRefusedMessage, output.Result.GetProperty("error").GetString());
        Assert.Equal(GitService.SymlinkRefusedCode, output.Result.GetProperty("error_code").GetString());
        Assert.False(output.Result.GetProperty("ok").GetBoolean());
        Assert.Equal(0, learnings.Lookups);                 // final: no correction is looked up or run
        Assert.Equal([false], audit.Outcomes);              // audited as a failure
        Assert.False(File.Exists(Path.Combine(_outside, "planted.txt")));
    }

    [Fact]
    public async Task A_write_refused_for_naming_the_git_directory_is_a_failed_final_tool_call()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row);

        var (output, audit, learnings) = await DispatchWriteAsync(new
        {
            repository_id = row.GitRepositoryId, path = ".git/config", content = "x", commit_message = "m",
        });

        Assert.False(output.Success);
        Assert.Equal(GitService.PathRefusedCode, output.Result.GetProperty("error_code").GetString());
        Assert.Equal(0, learnings.Lookups);
        Assert.Equal([false], audit.Outcomes);
    }

    [Fact]
    public async Task A_successful_write_is_still_a_successful_tool_call()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row);

        var (output, audit, _) = await DispatchWriteAsync(new
        {
            repository_id = row.GitRepositoryId, path = "notes.txt", content = "hello", commit_message = "m",
        });

        Assert.True(output.Success);
        Assert.True(output.Result.GetProperty("ok").GetBoolean());
        Assert.False(output.Result.TryGetProperty("error", out _));
        Assert.Equal([true], audit.Outcomes);
    }

    [Fact]
    public void An_unsuccessful_git_operation_without_a_final_code_is_an_error_that_stays_correctable()
    {
        var result = GitToolSupport.Op(new GitOpResult { Ok = false, Message = "Conflicts", Branch = "master" });

        Assert.Equal("Conflicts", result.GetProperty("error").GetString());
        Assert.False(result.TryGetProperty("error_code", out _));
        Assert.Equal("master", result.GetProperty("branch").GetString());
        Assert.True(ToolFailure.IsFinalCode(GitService.RemoteRefusedCode));
        Assert.True(ToolFailure.IsFinalCode(GitService.CredentialUnavailableCode));
    }

    // Offers a parameter adjustment for any error, so a retry would always be available if one were looked up.
    private sealed class DispatchLearnings : ILearningsStore
    {
        public int Lookups;
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct)
        {
            Lookups++;
            return Task.FromResult<AgentLearning?>(new AgentLearning
            {
                AgentLearningId = Guid.NewGuid(), FixStrategy = AgentLearning.StrategyParameterAdjust,
                FixParamsJson = """{"path":"elsewhere.txt"}""", Confidence = 0.9,
            });
        }
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class DispatchAudit : IAuditLogger
    {
        public List<bool> Outcomes { get; } = [];
        public Task LogAsync(string entityType, Guid? entityId, string action,
            object? before = null, object? after = null, CancellationToken ct = default)
        {
            if (entityType == "agent.tool" && after is not null)
                Outcomes.Add(JsonSerializer.SerializeToElement(after).GetProperty("ok").GetBoolean());
            return Task.CompletedTask;
        }
    }

    private sealed class DispatchGuard : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class DispatchAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class DispatchTrace : ITraceLogger
    {
        public void Event(string category, string action, object? metadata = null, string? error = null, int? durationMs = null) { }
        public ITraceScope Begin(string category, string action, object? metadata = null) => new Scope();
        private sealed class Scope : ITraceScope
        {
            public void Complete(object? metadata = null) { }
            public void Fail(string error, object? metadata = null) { }
            public void Dispose() { }
        }
    }
}
