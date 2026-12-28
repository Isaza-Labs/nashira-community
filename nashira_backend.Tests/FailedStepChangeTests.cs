using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Data.Models;
using nashira_backend.Services.Engine;
using nashira_backend.Services.Git;
using nashira_backend.Services.Worker;
using nashira_backend.Services.Worker.Handlers;
using nashira_backend.Services.Workflow;

namespace nashira_backend.Tests;

// A step that changed something and then failed: a commit that landed and whose requested
// push was refused or failed. The step is a failure, and the run still has to record the
// change. A run that lists no change for it ends `rolled_back` while the commit is still in
// the repository. A failed step that changed nothing must stay a failure with no change.
public class FailedStepChangeTests
{
    private static readonly Guid RepoId = Guid.NewGuid();

    private static readonly WorkflowExecutionContext Ctx =
        new(Guid.Parse("33333333-3333-3333-3333-333333333333"), "H1",
            "tester", new DateTime(2026, 7, 3, 0, 0, 0, DateTimeKind.Utc));

    // ── the run executor ────────────────────────────────────────────────

    private sealed class MapExecutor(Dictionary<string, NodeOutcome> map) : INodeExecutor
    {
        public Task<NodeOutcome> ExecuteAsync(WorkflowNode node, CancellationToken ct) =>
            Task.FromResult(map.TryGetValue(node.Id, out var o) ? o : new NodeOutcome(NodeResult.Changed));
    }

    private static Dag Build(string nodes, string edges)
    {
        using var n = JsonDocument.Parse(nodes);
        using var e = JsonDocument.Parse(edges);
        return Dag.Parse(n.RootElement.Clone(), e.RootElement.Clone());
    }

    private static Task<WorkflowRunResult> Run(Dag dag, Dictionary<string, NodeOutcome> map) =>
        new WorkflowExecutor().RunAsync(dag, new MapExecutor(map), Ctx, stopOnFailure: true, CancellationToken.None);

    [Fact]
    public async Task A_commit_whose_push_failed_is_recorded_as_a_change_and_the_run_is_not_rolled_back()
    {
        var dag = Build("""[{"id":"commit","snippet_id":"s"}]""", "[]");

        var run = await Run(dag, new()
        {
            // The git step's own tier is compensable. That is not enough to roll back a
            // step that stopped part-way.
            ["commit"] = new NodeOutcome(NodeResult.Failed, GitService.RemoteRefusedCode)
            {
                Tier = IdempotencyKind.RequiresCompensation,
                ChangedBeforeFailure = true,
            },
        });

        Assert.Equal("failed", run.Status);
        Assert.Equal("failed", run.FinalState);
        Assert.Empty(run.RollbackPlan);
        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal(GitService.RemoteRefusedCode, step.ErrorCode);
        Assert.True(step.ChangedBeforeFailure);
        var audit = Assert.Single(run.AuditEvents);
        Assert.Equal("commit", audit.NodeId);
        Assert.Equal(NodeResult.Failed, audit.Result);
    }

    [Fact]
    public async Task An_earlier_reversible_change_stays_in_the_plan_and_the_run_still_ends_failed()
    {
        var dag = Build(
            """[{"id":"a","snippet_id":"s"},{"id":"commit","snippet_id":"s"}]""",
            """[{"source":"a","target":"commit","type":"success"}]""");

        var run = await Run(dag, new()
        {
            ["a"] = new NodeOutcome(NodeResult.Changed) { Tier = IdempotencyKind.RequiresCompensation },
            ["commit"] = new NodeOutcome(NodeResult.Failed, GitService.RemoteRefusedCode)
            {
                Tier = IdempotencyKind.RequiresCompensation,
                ChangedBeforeFailure = true,
            },
        });

        Assert.Equal("failed", run.Status);
        Assert.Equal("failed", run.FinalState);
        Assert.Equal(["a"], run.RollbackPlan);
        Assert.Equal(["a", "commit"], run.AuditEvents.Select(e => e.NodeId));
    }

    [Fact]
    public async Task A_failed_step_that_changed_nothing_records_no_change()
    {
        var dag = Build(
            """[{"id":"a","snippet_id":"s"},{"id":"b","snippet_id":"s"}]""",
            """[{"source":"a","target":"b","type":"success"}]""");

        var run = await Run(dag, new()
        {
            ["a"] = new NodeOutcome(NodeResult.Changed) { Tier = IdempotencyKind.RequiresCompensation },
            ["b"] = new NodeOutcome(NodeResult.Failed, "git_rejected") { Tier = IdempotencyKind.RequiresCompensation },
        });

        Assert.Equal("failed", run.Status);
        Assert.Equal("rolled_back", run.FinalState);
        Assert.Equal(["a"], run.RollbackPlan);
        Assert.False(run.Steps.Single(s => s.NodeId == "b").ChangedBeforeFailure);
        Assert.Equal(["a"], run.AuditEvents.Select(e => e.NodeId));
    }

    // The flag means "failed after changing something". On an outcome that did not fail it
    // is not a second way to claim a change.
    [Fact]
    public async Task The_flag_on_an_outcome_that_did_not_fail_is_ignored()
    {
        var dag = Build("""[{"id":"a","snippet_id":"s"}]""", "[]");

        var run = await Run(dag, new()
        {
            ["a"] = new NodeOutcome(NodeResult.NoChange) { ChangedBeforeFailure = true },
        });

        Assert.Equal("completed", run.FinalState);
        Assert.Empty(run.AuditEvents);
        Assert.False(Assert.Single(run.Steps).ChangedBeforeFailure);
    }

    // ── through the snippet executor and the real git step ──────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_git_commit_whose_push_was_refused_fails_the_step_and_keeps_the_change(bool redact)
    {
        using var db = NewDb();
        var git = new FakeGitService
        {
            NextOp = new GitOpResult
            {
                Ok = false, Message = "committed, but the push failed: refused", CommitSha = "def5678abc",
                Branch = "main", Code = GitService.RemoteRefusedCode,
            },
        };
        var snippet = await AddSnippetAsync(db, Snippet.TypeGit, changesState: true);

        var run = await RunStepAsync(db, new GitSnippetHandler(git, db, NullLogger<GitSnippetHandler>.Instance),
            snippet, new
            {
                operation = "commit", repository_id = RepoId, commit_message = "m", push = true,
                redact_output = redact,
            });

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        // The refusal code is a host decision and survives a withheld output.
        Assert.Equal(GitService.RemoteRefusedCode, step.ErrorCode);
        Assert.True(step.ChangedBeforeFailure);
        Assert.Equal("failed", run.Status);
        Assert.Equal("failed", run.FinalState);
        Assert.Empty(run.RollbackPlan);
        Assert.Equal("step", Assert.Single(run.AuditEvents).NodeId);
        if (!redact) Assert.Contains("def5678abc", step.Output);
    }

    [Fact]
    public async Task A_git_rejection_with_no_commit_fails_the_step_with_no_change()
    {
        using var db = NewDb();
        var git = new FakeGitService
        {
            NextOp = new GitOpResult { Ok = false, Message = "Conflicts", Code = "git_rejected" },
        };
        var snippet = await AddSnippetAsync(db, Snippet.TypeGit, changesState: true);

        var run = await RunStepAsync(db, new GitSnippetHandler(git, db, NullLogger<GitSnippetHandler>.Instance),
            snippet, new { operation = "pull", repository_id = RepoId });

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.False(step.ChangedBeforeFailure);
        Assert.Equal("rolled_back", run.FinalState);
        Assert.Empty(run.AuditEvents);
    }

    // Only the handler's measured answer counts. A snippet that declares it changes state
    // says nothing about how far a failed run of it got.
    [Theory]
    [InlineData(StepChange.AuthorDecides)]
    [InlineData(StepChange.Unchanged)]
    public async Task A_declared_change_does_not_mark_a_failed_step_as_changed(StepChange reported)
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: true);
        var failure = new SnippetResult
        {
            Success = false, Change = reported, Error = "boom", ErrorCode = "script_error",
            Output = JsonSerializer.SerializeToElement(new { error = "boom" }),
        };

        var run = await RunStepAsync(db, new ReturningHandler(failure), snippet, new { });

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.False(step.ChangedBeforeFailure);
        Assert.Equal("rolled_back", run.FinalState);
        Assert.Empty(run.AuditEvents);
    }

    // ── a per-device fan-out ────────────────────────────────────────────

    private static GitOpResult PushFailedAfterCommit(string sha) => new()
    {
        Ok = false, Message = "committed, but the push failed: refused", CommitSha = sha,
        Branch = "main", Code = GitService.RemoteRefusedCode,
    };

    private static GitOpResult Rejected() => new() { Ok = false, Message = "Conflicts", Code = "git_rejected" };

    [Fact]
    public async Task A_per_device_git_commit_whose_push_failed_keeps_the_change()
    {
        using var db = NewDb();
        var git = new FakeGitService();
        git.Ops.Enqueue(PushFailedAfterCommit("aaa1111bbb"));
        git.Ops.Enqueue(Rejected());
        var snippet = await AddSnippetAsync(db, Snippet.TypeGit, changesState: true, perDevice: true);

        var run = await RunStepAsync(db, new GitSnippetHandler(git, db, NullLogger<GitSnippetHandler>.Instance),
            snippet, new { operation = "commit", repository_id = RepoId, commit_message = "m", push = true },
            Devices("edge-a", "edge-b"));

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal("device_failures", step.ErrorCode);
        Assert.True(step.ChangedBeforeFailure);
        Assert.Equal("failed", run.Status);
        Assert.Equal("failed", run.FinalState);
        Assert.Empty(run.RollbackPlan);
        var audit = Assert.Single(run.AuditEvents);
        Assert.Equal("step", audit.NodeId);
        Assert.Equal(NodeResult.Failed, audit.Result);
        Assert.Contains("aaa1111bbb", step.Output);
    }

    [Fact]
    public async Task A_per_device_device_that_succeeded_with_a_measured_change_keeps_it_when_another_fails()
    {
        using var db = NewDb();
        var git = new FakeGitService();
        git.Ops.Enqueue(new GitOpResult { Ok = true, Message = "committed", CommitSha = "ccc2222ddd", Branch = "main" });
        git.Ops.Enqueue(Rejected());
        var snippet = await AddSnippetAsync(db, Snippet.TypeGit, changesState: true, perDevice: true);

        var run = await RunStepAsync(db, new GitSnippetHandler(git, db, NullLogger<GitSnippetHandler>.Instance),
            snippet, new { operation = "commit", repository_id = RepoId, commit_message = "m" },
            Devices("edge-a", "edge-b"));

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal("device_failures", step.ErrorCode);
        Assert.True(step.ChangedBeforeFailure);
        Assert.Equal("failed", run.FinalState);
        Assert.Empty(run.RollbackPlan);
        Assert.Equal("step", Assert.Single(run.AuditEvents).NodeId);
    }

    [Fact]
    public async Task A_per_device_failure_where_no_device_changed_anything_records_no_change()
    {
        using var db = NewDb();
        var git = new FakeGitService();
        // Succeeded with nothing to commit, then a rejection with no commit.
        git.Ops.Enqueue(new GitOpResult { Ok = true, Message = "nothing to commit", Branch = "main" });
        git.Ops.Enqueue(Rejected());
        var snippet = await AddSnippetAsync(db, Snippet.TypeGit, changesState: true, perDevice: true);

        var run = await RunStepAsync(db, new GitSnippetHandler(git, db, NullLogger<GitSnippetHandler>.Instance),
            snippet, new { operation = "commit", repository_id = RepoId, commit_message = "m" },
            Devices("edge-a", "edge-b"));

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal("device_failures", step.ErrorCode);
        Assert.False(step.ChangedBeforeFailure);
        Assert.Equal("failed", run.Status);
        Assert.Equal("rolled_back", run.FinalState);
        Assert.Empty(run.AuditEvents);
    }

    // A device that succeeded on the author's word alone did not measure anything. The
    // failed fan-out does not borrow that declaration as evidence.
    [Fact]
    public async Task A_per_device_failure_does_not_count_an_author_declared_change()
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: true, perDevice: true);
        var handler = new SequenceHandler(
            new SnippetResult
            {
                Success = true, Change = StepChange.AuthorDecides,
                Output = JsonSerializer.SerializeToElement(new { ok = true }),
            },
            SnippetResult.Fail("boom", "script_error"));

        var run = await RunStepAsync(db, handler, snippet, new { changes = true }, Devices("edge-a", "edge-b"));

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.False(step.ChangedBeforeFailure);
        Assert.Equal("rolled_back", run.FinalState);
        Assert.Empty(run.AuditEvents);
    }

    // The fan-out stops at a device whose handler cannot say and whose author did not.
    // A device before it that measured a change still changed something.
    [Theory]
    [InlineData(StepChange.Changed, true, "failed")]
    [InlineData(StepChange.Unchanged, false, "rolled_back")]
    public async Task A_per_device_fan_out_stopped_as_undeclared_keeps_an_earlier_devices_measured_change(
        StepChange first, bool changed, string finalState)
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: null, perDevice: true);
        var handler = new SequenceHandler(
            SnippetResult.Ok(new { ok = true }, first),
            SnippetResult.Ok(new { ok = true }, StepChange.AuthorDecides));

        var run = await RunStepAsync(db, handler, snippet, new { }, Devices("edge-a", "edge-b"));

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal("change_undeclared", step.ErrorCode);
        Assert.Equal(changed, step.ChangedBeforeFailure);
        Assert.Equal(finalState, run.FinalState);
        Assert.Equal(changed ? 1 : 0, run.AuditEvents.Count);
    }

    // ── retries ─────────────────────────────────────────────────────────

    private static SnippetResult FailedAfterChange(bool retryable) => new()
    {
        Success = false, Change = StepChange.Changed, Error = "partial", ErrorCode = "script_error",
        Retryable = retryable, Output = JsonSerializer.SerializeToElement(new { error = "partial" }),
    };

    // An attempt that changed something and failed is not undone by the retry after it.
    [Fact]
    public async Task A_retried_step_whose_earlier_attempt_measured_a_change_keeps_it_when_the_last_attempt_fails()
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: true, retries: 1);
        var handler = new SequenceHandler(
            FailedAfterChange(retryable: true),
            SnippetResult.Fail("still failing", "script_error"));

        var run = await RunStepAsync(db, handler, snippet, new { });

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal(2, step.Attempts);
        Assert.True(step.ChangedBeforeFailure);
        Assert.Equal("failed", run.FinalState);
        Assert.Single(run.AuditEvents);
    }

    [Fact]
    public async Task A_retried_step_whose_earlier_attempt_measured_a_change_is_changed_when_the_last_attempt_succeeds()
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: false, retries: 1);
        var handler = new SequenceHandler(
            FailedAfterChange(retryable: true),
            SnippetResult.Ok(new { ok = true }, StepChange.Unchanged));

        var run = await RunStepAsync(db, handler, snippet, new { });

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Changed, step.Result);
        Assert.Equal(2, step.Attempts);
        Assert.Equal("completed", run.FinalState);
        Assert.Single(run.AuditEvents);
    }

    [Fact]
    public async Task A_retried_step_where_no_attempt_changed_anything_records_no_change()
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: true, retries: 1);
        var handler = new SequenceHandler(
            SnippetResult.Fail("timed out", "timeout", retryable: true),
            SnippetResult.Fail("still failing", "script_error"));

        var run = await RunStepAsync(db, handler, snippet, new { });

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal(2, step.Attempts);
        Assert.False(step.ChangedBeforeFailure);
        Assert.Equal("rolled_back", run.FinalState);
        Assert.Empty(run.AuditEvents);
    }

    [Fact]
    public async Task A_per_device_retry_whose_earlier_attempt_measured_a_change_keeps_it()
    {
        using var db = NewDb();
        var snippet = await AddSnippetAsync(db, "fails", changesState: true, perDevice: true, retries: 1);
        var handler = new SequenceHandler(
            FailedAfterChange(retryable: true),
            SnippetResult.Fail("still failing", "script_error"),
            SnippetResult.Ok(new { ok = true }, StepChange.Unchanged));

        var run = await RunStepAsync(db, handler, snippet, new { }, Devices("edge-a", "edge-b"));

        var step = Assert.Single(run.Steps);
        Assert.Equal(NodeResult.Failed, step.Result);
        Assert.Equal("device_failures", step.ErrorCode);
        Assert.True(step.ChangedBeforeFailure);
        Assert.Equal("failed", run.FinalState);
    }

    private static IReadOnlyList<Device> Devices(params string[] names) =>
        names.Select(n => new Device { DeviceId = Guid.NewGuid(), DeviceName = n, IsActive = true }).ToList();

    // Hands back the given results in order, one per call, across attempts and devices.
    private sealed class SequenceHandler(params SnippetResult[] results) : ISnippetHandler
    {
        private int _next;

        public string Type => "fails";

        // Retries need an idempotent step; the snippet row says so as well.
        public IdempotencyKind DefaultIdempotency => IdempotencyKind.Idempotent;

        public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct) =>
            Task.FromResult(results[Math.Min(_next++, results.Length - 1)]);
    }

    private static AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"failed-step-change-{Guid.NewGuid()}").Options);

    private static async Task<Snippet> AddSnippetAsync(
        AppDbContext db, string type, bool? changesState, bool perDevice = false, int retries = 0)
    {
        var snippet = new Snippet
        {
            SnippetId = Guid.NewGuid(), Name = type, Type = type, ChangesState = changesState,
            TargetMode = perDevice ? Snippet.TargetPerDevice : Snippet.TargetOnce,
            RetryPolicyJson = retries > 0
                ? JsonSerializer.Serialize(new { max_retries = retries, initial_delay_seconds = 0 })
                : null,
            Idempotency = retries > 0 ? "idempotent" : null,
        };
        db.Snippets.Add(snippet);
        await db.SaveChangesAsync();
        return snippet;
    }

    private static async Task<WorkflowRunResult> RunStepAsync(
        AppDbContext db, ISnippetHandler handler, Snippet snippet, object overrides,
        IReadOnlyList<Device>? targets = null)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var nodes = new SnippetNodeExecutor(db, new Registry(handler), services,
            new VariableResolver(NullLogger<VariableResolver>.Instance), new WorkflowExecutionScope(),
            NullLogger<SnippetNodeExecutor>.Instance)
        {
            Targets = targets ?? [],
        };
        var config = JsonSerializer.SerializeToElement(new[]
        {
            new { id = "step", snippet_id = snippet.SnippetId, config_overrides = overrides },
        });
        using var edges = JsonDocument.Parse("[]");
        return await new WorkflowExecutor().RunAsync(Dag.Parse(config, edges.RootElement), nodes,
            Ctx, stopOnFailure: true, CancellationToken.None);
    }

    private sealed class ReturningHandler(SnippetResult result) : ISnippetHandler
    {
        public string Type => "fails";

        public Task<SnippetResult> ExecuteAsync(SnippetRequest request, CancellationToken ct) =>
            Task.FromResult(result);
    }

    private sealed class Registry(ISnippetHandler handler) : ISnippetHandlerRegistry
    {
        public IReadOnlyCollection<string> KnownTypes => [handler.Type];
        public ISnippetHandler? Resolve(string type, IServiceProvider services) => handler;
    }

    // Only the write operations a workflow git step reaches are implemented.
    private sealed class FakeGitService : IGitService
    {
        public GitOpResult NextOp { get; set; } = new() { Ok = true, Message = "done", CommitSha = "abc1234" };

        // Answers for successive calls, one per device in a fan-out; NextOp once empty.
        public Queue<GitOpResult> Ops { get; } = new();

        private Task<GitOpResult> Next() => Task.FromResult(Ops.Count > 0 ? Ops.Dequeue() : NextOp);

        public Task<GitOpResult> CommitAsync(Guid id, GitCommitRequest req, CancellationToken ct) => Next();
        public Task<GitOpResult> WriteFileAsync(Guid id, GitWriteFileRequest req, CancellationToken ct) => Next();
        public Task<GitOpResult> PullAsync(Guid id, string? branch, CancellationToken ct) => Next();
        public Task<GitOpResult> PushAsync(Guid id, string? branch, CancellationToken ct) => Next();

        public Task<ListResponse<GitRepositoryResponse>> ListAsync(int l, int o, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitRepositoryResponse> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitRepositoryResponse> CreateAsync(CreateGitRepository dto, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitRepositoryResponse> UpdateAsync(Guid id, UpdateGitRepository dto, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitRepositoryResponse> DeleteAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitBranchesResponse> ListBranchesAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitOpResult> CheckoutAsync(Guid id, string branch, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitStatusResponse> StatusAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitListFilesResponse> ListFilesAsync(Guid id, string? path, string? @ref, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitReadFileResponse> ReadFileAsync(Guid id, string path, string? @ref, CancellationToken ct) => throw new NotSupportedException();
        public Task<GitDiffResponse> DiffAsync(Guid id, string? @from, string? to, string? path, CancellationToken ct) => throw new NotSupportedException();
    }
}
