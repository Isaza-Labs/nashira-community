using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LibGit2Sharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Data.Models;
using nashira_backend.Services.Audit;
using nashira_backend.Services.DevicePools;
using nashira_backend.Services.Engine;
using nashira_backend.Services.Git;
using nashira_backend.Services.Net;
using nashira_backend.Services.Policy;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Workflow;
using GitRepoEntity = nashira_backend.Data.Models.GitRepository;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using WorkflowEntity = nashira_backend.Data.Models.Workflow;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// A write or commit that asked for a push has already made its commit when the push is prepared. An unexpected
// failure from there on (the preparation's database read, the egress proxy's listener, the libgit2 push itself)
// must not erase that commit from the result: the result keeps the SHA with fixed text and git_error, the workflow
// step records the change, and the run ends failed rather than rolled back. Only the caller's own cancellation
// still propagates.
public sealed partial class GitServiceHardeningTests
{
    // Throws from the URL guard, the first thing push preparation runs on an existing clone. Nothing else in
    // these operations reaches the guard, since the working copy is already in place.
    private sealed class FailingGuard(IUrlGuard inner, Func<Exception> failure) : IUrlGuard
    {
        public int Calls { get; private set; }

        public void EnsureSafe(string url, bool allowPrivate = false) => inner.EnsureSafe(url, allowPrivate);

        public Task EnsureSafeAsync(string url, bool allowPrivate, CancellationToken ct)
        {
            Calls++;
            throw failure();
        }
    }

    public static TheoryData<string, string> PushPreparationFailures() => new()
    {
        { "write_file", "socket" },
        { "write_file", "database" },
        { "write_file", "timeout" },
        { "commit", "socket" },
        { "commit", "database" },
        { "commit", "timeout" },
    };

    private const string FailureDetail = "internal detail that must not be returned";

    private static Exception Failure(string kind) => kind switch
    {
        "socket" => new SocketException((int)SocketError.AddressAlreadyInUse),
        "database" => new DbUpdateException(FailureDetail),
        // A cancellation the caller did not ask for (an internal timeout) is a failure like any other.
        "timeout" => new TaskCanceledException(FailureDetail),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static Task<GitOpResult> CommitAndPushAsync(
        GitService svc, Guid repoId, string local, string operation, CancellationToken ct)
    {
        if (operation == "write_file")
            return svc.WriteFileAsync(repoId,
                new GitWriteFileRequest { Path = "notes.txt", Content = "x", CommitMessage = "add", Push = true }, ct);
        File.WriteAllText(Path.Combine(local, "notes.txt"), "x");
        return svc.CommitAsync(repoId, new GitCommitRequest { CommitMessage = "add", Push = true }, ct);
    }

    private static string RemoteTip(string local)
    {
        using var repo = new Repository(local);
        var bare = repo.Network.Remotes["origin"].Url["file://".Length..];
        using var remote = new Repository(bare);
        return remote.Branches["master"].Tip.Sha;
    }

    [Theory]
    [MemberData(nameof(PushPreparationFailures))]
    public async Task An_unexpected_push_preparation_failure_after_the_commit_keeps_the_commit_sha(
        string operation, string kind)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var remoteTipBefore = RemoteTip(local);
        var guard = new FailingGuard(_guard, () => Failure(kind));

        var result = await CommitAndPushAsync(Service(guard), row.GitRepositoryId, local, operation, default);

        Assert.Equal(1, guard.Calls);
        Assert.False(result.Ok);
        Assert.Equal(GitService.PushErrorCode, result.Code);
        Assert.Equal("master", result.Branch);
        Assert.Equal($"committed, but the push failed: {GitService.PushErrorMessage}", result.Message);
        Assert.DoesNotContain(FailureDetail, result.Message);
        using (var repo = new Repository(local))
        {
            Assert.Equal(repo.Head.Tip.Sha, result.CommitSha);
            Assert.Equal("add", repo.Head.Tip.MessageShort);
        }
        // Nothing was sent.
        Assert.Equal(remoteTipBefore, RemoteTip(local));
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("commit")]
    public async Task The_callers_cancellation_during_push_preparation_still_propagates(string operation)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        using var cts = new CancellationTokenSource();
        var guard = new FailingGuard(_guard, () =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CommitAndPushAsync(Service(guard), row.GitRepositoryId, local, operation, cts.Token));

        Assert.Equal(1, guard.Calls);
    }

    // ── a libgit2 failure while the push is sent ────────────────────────────

    // Answers the always-denied check that push preparation runs, then fails every later lookup: the egress
    // proxy's, made when libgit2 opens its tunnel for the push. The proxy refuses that tunnel, so the failure is
    // libgit2's own, raised inside the push after preparation succeeded, with nothing leaving the machine.
    private sealed class ProxyRefusingResolver : IEgressResolver
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromResult(Resolve(host))
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
    }

    // What GitService logs, with the exception it logged.
    private sealed class GitLog : ILogger<GitService>
    {
        private readonly List<(string Message, Exception? Exception)> _entries = [];

        public IReadOnlyList<(string Message, Exception? Exception)> Entries
        {
            get { lock (_entries) return _entries.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((formatter(state, exception), exception));
        }
    }

    // The push failure libgit2 raised, as GitService logged it. Its text is what must never be returned.
    private static string LoggedLibGit2PushFailure(GitLog log)
    {
        var logged = Assert.Single(log.Entries, e => e.Message.StartsWith("git.push.failed ", StringComparison.Ordinal));
        var ex = Assert.IsAssignableFrom<LibGit2SharpException>(logged.Exception);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.DoesNotContain(ex.Message, GitService.PushErrorMessage);
        return ex.Message;
    }

    private static string BarePath(string local)
    {
        using var repo = new Repository(local);
        return repo.Network.Remotes["origin"].Url["file://".Length..];
    }

    private static string CheckedOutBranch(string local)
    {
        using var repo = new Repository(local);
        return repo.Head.FriendlyName;
    }

    private static string BranchTip(string bare, string branch)
    {
        using var remote = new Repository(bare);
        return remote.Branches[branch].Tip.Sha;
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("commit")]
    public async Task A_libgit2_failure_while_the_push_is_sent_returns_fixed_text_and_keeps_the_commit_sha(
        string operation)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var branch = CheckedOutBranch(local);
        var bare = BarePath(local);
        var remoteTipBefore = BranchTip(bare, branch);
        var resolver = new ProxyRefusingResolver();
        var log = new GitLog();

        var result = await CommitAndPushAsync(
            Service(resolver: resolver, logger: log), row.GitRepositoryId, local, operation, default);

        // Preparation passed (its check made the first lookup) and libgit2 reached the proxy for the push.
        Assert.True(resolver.Calls >= 2, $"resolver calls: {resolver.Calls}");
        var raw = LoggedLibGit2PushFailure(log);

        Assert.False(result.Ok);
        Assert.Equal(GitService.PushErrorCode, result.Code);
        Assert.Equal($"committed, but the push failed: {GitService.PushErrorMessage}", result.Message);
        Assert.DoesNotContain(raw, result.Message);
        Assert.Equal(branch, result.Branch);
        using (var repo = new Repository(local))
        {
            Assert.Equal(repo.Head.Tip.Sha, result.CommitSha);
            Assert.Equal("add", repo.Head.Tip.MessageShort);
        }
        // Nothing reached the remote.
        Assert.Equal(remoteTipBefore, BranchTip(bare, branch));

        // The agent's Git tool result: the commit and the code, not final (no error_code), and none of libgit2's text.
        var tool = nashira_backend.Services.Ai.Tools.Handlers.Git.GitToolSupport.Op(result);
        Assert.Equal(GitService.PushErrorCode, tool.GetProperty("code").GetString());
        Assert.False(tool.TryGetProperty("error_code", out _));
        Assert.Equal(result.CommitSha, tool.GetProperty("commit_sha").GetString());
        Assert.DoesNotContain(raw, tool.GetRawText());
    }

    // ── through the workflow git step and the run ───────────────────────────

    private sealed class OneHandler(ISnippetHandler handler) : ISnippetHandlerRegistry
    {
        public IReadOnlyCollection<string> KnownTypes => [handler.Type];
        public ISnippetHandler? Resolve(string type, IServiceProvider services) => handler;
    }

    private sealed class RecordingAudit : IAuditLogger
    {
        public List<string> Nodes { get; } = [];

        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null,
            object? after = null, CancellationToken ct = default)
        {
            Nodes.Add(JsonSerializer.SerializeToElement(after).GetProperty("node_id").GetString()!);
            return Task.CompletedTask;
        }
    }

    // One workflow with a single git step that writes or commits and pushes, run through the real run service.
    private async Task<(WorkflowRun Run, WorkflowRunResult Result, RecordingAudit Audit)> RunGitStepAsync(
        GitService git, GitRepoEntity row, string local, string operation)
    {
        if (operation == "commit") File.WriteAllText(Path.Combine(local, "notes.txt"), "x");

        var snippet = new Snippet
        {
            SnippetId = Guid.NewGuid(), Name = "git", Type = Snippet.TypeGit, ChangesState = true,
            TargetMode = Snippet.TargetOnce,
        };
        _db.Snippets.Add(snippet);
        await _db.SaveChangesAsync();
        object overrides = operation == "write_file"
            ? new { operation, repository_id = row.GitRepositoryId, path = "notes.txt", content = "x", commit_message = "add", push = true }
            : new { operation, repository_id = row.GitRepositoryId, commit_message = "add", push = true };
        var workflow = new WorkflowEntity
        {
            WorkflowId = Guid.NewGuid(), Name = "wf", SchemaHash = "H1", Environment = "qa", IsActive = true,
            NodesJson = JsonSerializer.Serialize(new[]
            {
                new { id = "step", snippet_id = snippet.SnippetId, config_overrides = overrides },
            }),
            EdgesJson = "[]",
        };

        var scope = new WorkflowExecutionScope();
        using var services = new ServiceCollection().BuildServiceProvider();
        var nodes = new SnippetNodeExecutor(_db,
            new OneHandler(new GitSnippetHandler(git, _db, NullLogger<GitSnippetHandler>.Instance)), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), scope, NullLogger<SnippetNodeExecutor>.Instance);
        var audit = new RecordingAudit();
        var runs = new WorkflowRunService(_db, new HardeningTestUser(), nodes, audit, scope,
            new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance),
            new PolicyEvaluator(_db, NullLogger<PolicyEvaluator>.Instance),
            new DevicePoolResolver(_db), NullLogger<WorkflowRunService>.Instance);

        var (run, result) = await runs.RunDetailedAsync(workflow, null, [], CancellationToken.None);
        return (run, result, audit);
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("commit")]
    public async Task A_workflow_git_step_whose_push_preparation_threw_after_the_commit_ends_the_run_failed(
        string operation)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var guard = new FailingGuard(_guard, () => new SocketException((int)SocketError.AddressAlreadyInUse));

        var (run, result, audit) = await RunGitStepAsync(Service(guard), row, local, operation);

        Assert.Equal(1, guard.Calls);
        string head;
        using (var repo = new Repository(local)) head = repo.Head.Tip.Sha;
        var step = Assert.Single(result.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.True(step.ChangedBeforeFailure);
        Assert.False(step.Retryable);
        Assert.Contains(head, step.Output);
        Assert.Equal("failed", run.Status);
        Assert.Equal("failed", run.FinalState);
        Assert.Equal(1, run.ChangedCount);
        Assert.Equal(1, run.FailedCount);
        Assert.Empty(result.RollbackPlan);
        Assert.Equal(["step"], audit.Nodes);
        var stored = await _db.StepRuns.SingleAsync(s => s.WorkflowRunId == run.WorkflowRunId);
        Assert.Equal(NodeResult.Failed, stored.Result);
        Assert.Contains(head, stored.OutputJson);
    }

    [Theory]
    [InlineData("write_file")]
    [InlineData("commit")]
    public async Task A_workflow_git_step_whose_libgit2_push_failed_after_the_commit_ends_the_run_failed(
        string operation)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var branch = CheckedOutBranch(local);
        var bare = BarePath(local);
        var remoteTipBefore = BranchTip(bare, branch);
        var resolver = new ProxyRefusingResolver();
        var log = new GitLog();

        var (run, result, audit) = await RunGitStepAsync(
            Service(resolver: resolver, logger: log), row, local, operation);

        Assert.True(resolver.Calls >= 2, $"resolver calls: {resolver.Calls}");
        var raw = LoggedLibGit2PushFailure(log);
        string head;
        using (var repo = new Repository(local)) head = repo.Head.Tip.Sha;
        Assert.Equal(remoteTipBefore, BranchTip(bare, branch));

        // git_error is not a final code, so the step stores the handler's fallback, git_rejected, and is not retried.
        var step = Assert.Single(result.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal("git_rejected", step.ErrorCode);
        Assert.True(step.ChangedBeforeFailure);
        Assert.False(step.Retryable);
        Assert.Equal($"git {operation}: committed, but the push failed: {GitService.PushErrorMessage}", step.Error);
        Assert.Contains(head, step.Output);
        Assert.Contains(GitService.PushErrorMessage, step.Logs);
        Assert.Contains(branch, step.Logs);
        foreach (var text in new[] { step.Error, step.Output, step.Logs })
            Assert.DoesNotContain(raw, text);

        Assert.Equal("failed", run.Status);
        Assert.Equal("failed", run.FinalState);
        Assert.Equal(1, run.ChangedCount);
        Assert.Equal(1, run.FailedCount);
        Assert.Empty(result.RollbackPlan);
        Assert.Equal(["step"], audit.Nodes);

        var stored = await _db.StepRuns.SingleAsync(s => s.WorkflowRunId == run.WorkflowRunId);
        Assert.Equal(NodeResult.Failed, stored.Result);
        Assert.Equal("git_rejected", stored.ErrorCode);
        Assert.False(stored.Retryable);
        Assert.Contains(head, stored.OutputJson);
        Assert.Contains(branch, stored.OutputJson);
        Assert.Contains(GitService.PushErrorMessage, stored.Error);
        foreach (var text in new[] { stored.Error, stored.OutputJson, stored.Logs })
            Assert.DoesNotContain(raw, text ?? string.Empty);
    }
}
