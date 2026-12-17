using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Permissions;
using nashira_backend.Services.Ai.SelfCorrection;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Audit;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Net;
using nashira_backend.Services.Trace;

namespace nashira_backend.Tests.Security.Integrations;

// When the caller has stopped waiting, the failure that raced the cancellation is not carried: the
// caller gets a plain cancellation on its own original token, with fixed text and no inner exception.
// The failure can be a refusal or a transport error whose text names host:port, and the chat runner
// would otherwise write it to an Error log line. The runner logs a caller's cancellation without any
// exception and records it with fixed text.
public class CallerCancellationTests
{
    private const string Secret = "secret-host.internal.example";
    private static readonly string[] Markers = [Secret, ":8443", "/private"];

    private static Exception Refusal() =>
        new HttpRequestException($"Connection refused ({Secret}:8443)", new EgressRefusedException("loopback address"));

    public static TheoryData<string> Failures() => new() { "egress refusal", "redirect refusal", "transport error", "cancellation carrying a transport error" };

    private static Exception Failure(string kind) => kind switch
    {
        "egress refusal" => Refusal(),
        "redirect refusal" => new InvalidOperationException($"wrapped https://{Secret}:8443/private/next", new RedirectRefusedException(302)),
        "transport error" => new HttpRequestException($"Name or service not known ({Secret}:8443)"),
        _ => new TaskCanceledException("The operation was canceled.", new HttpRequestException($"Connection refused ({Secret}:8443)", Refusal())),
    };

    private static void AssertNoMarkers(string? text)
    {
        foreach (var marker in Markers) Assert.DoesNotContain(marker, text ?? "");
    }

    private static OperationCanceledException Thrown(Exception failure, CancellationToken caller)
    {
        try
        {
            CallerCancellation.Throw(failure, caller);
        }
        catch (OperationCanceledException cancelled)
        {
            return cancelled;
        }
        throw new InvalidOperationException("unreachable");
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void A_cancelled_caller_gets_a_plain_cancellation_on_its_own_token_with_no_inner_failure(string kind)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var cancelled = Thrown(Failure(kind), caller.Token);

        Assert.Equal(typeof(OperationCanceledException), cancelled.GetType());
        Assert.Null(cancelled.InnerException);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(CallerCancellation.Message, cancelled.Message);
        AssertNoMarkers(cancelled.ToString());
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public void Behind_nested_budgets_the_cancellation_is_on_the_original_callers_token(string kind)
    {
        using var caller = new CancellationTokenSource();
        using var outer = RequestBudget.Start(caller.Token, TimeSpan.FromMinutes(5));
        using var inner = RequestBudget.Start(outer.Token, TimeSpan.FromMinutes(5));
        caller.Cancel();

        Assert.True(CallerCancellation.Applies(inner.Token));
        var cancelled = Thrown(Failure(kind), inner.Token);

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Null(cancelled.InnerException);
        AssertNoMarkers(cancelled.ToString());
    }

    // ── through the chat runner ────────────────────────────────────────────

    // A read tool (no confirmation) that, once the turn is cancelled, fails with an egress refusal
    // whose transport wrapper names the host: the refusal racing the user's cancel.
    private sealed class RacingTool : IToolHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "get_workflow";
        public string Description => "reads a workflow";
        public JsonElement ParametersSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public async Task<JsonElement> ExecuteAsync(JsonElement args, CancellationToken ct)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            throw Refusal();
        }
    }

    private sealed class OpenGuard : IToolResourceGuard
    {
        public Task<string?> DenyReasonAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class NoAutonomy : IToolAutonomyResolver
    {
        public Task<bool> IsReadOnlyCallAsync(string toolName, JsonElement args, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class NoAudit : IAuditLogger
    {
        public Task LogAsync(string entityType, Guid? entityId, string action, object? before = null, object? after = null,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoLearnings : ILearningsStore
    {
        public Task<AgentLearning?> FindBestFixAsync(string toolName, string serviceType, string errorMessage, CancellationToken ct) =>
            Task.FromResult<AgentLearning?>(null);
        public Task RecordOutcomeAsync(Guid learningId, bool success, CancellationToken ct) => Task.CompletedTask;
        public Task RecordDiscoveredAsync(string errorPattern, string errorCategory, string serviceType,
            string toolName, string fixStrategy, string? fixParamsJson, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoTrace : ITraceLogger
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

    private static (ToolRegistry, ToolDispatcher) Tools(RacingTool tool, ICurrentUser user)
    {
        var registry = new ToolRegistry(NullLogger<ToolRegistry>.Instance);
        registry.Register(tool);
        var services = new ServiceCollection().AddSingleton(tool).BuildServiceProvider();
        var dispatcher = new ToolDispatcher(registry, services, user,
            new PermissionClassifier(NullLogger<PermissionClassifier>.Instance), new OpenGuard(), new NoAutonomy(), new NoAudit(),
            new SelfCorrectionEngine(new NoLearnings(), NullLogger<SelfCorrectionEngine>.Instance), NullLogger<ToolDispatcher>.Instance,
            new NoTrace());
        return (registry, dispatcher);
    }

    private const string ToolCallRound =
        "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"get_workflow\",\"arguments\":\"{}\"}}]}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + "data: [DONE]\n\n";

    [Fact]
    public async Task A_refusal_racing_the_users_cancel_is_logged_without_the_host_and_not_as_an_error()
    {
        var tool = new RacingTool();
        await using var kit = new RunnerTestKit(new ScriptedHttp(ToolCallRound), tools: (user, _) => Tools(tool, user));
        using var user = new CancellationTokenSource();

        var turn = kit.RunAsync(ct: user.Token);
        await tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        user.Cancel();
        await Record.ExceptionAsync(() => turn.WaitAsync(TimeSpan.FromSeconds(20)));

        var entries = kit.Log.Entries;
        foreach (var (_, message, exception) in entries)
        {
            AssertNoMarkers(message);
            AssertNoMarkers(exception);
        }
        Assert.Contains(entries, e => e.Message.StartsWith("ai.chat.cancelled ", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Level >= LogLevel.Error);
        Assert.Equal(CallerCancellation.Message, kit.Sink.ErrorMessage);
        AssertNoMarkers(kit.Sink.ErrorMessage);
    }
}
