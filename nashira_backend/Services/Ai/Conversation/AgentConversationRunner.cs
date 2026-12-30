using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using nashira_backend.Configuration;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Chat;
using nashira_backend.Data.Models;
using nashira_backend.Services.Ai.Providers;
using nashira_backend.Services.Ai.Skills;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Net;
using nashira_backend.Services.Trace;

namespace nashira_backend.Services.Ai.Conversation;

public sealed record AgentTurnRequest(
    Guid? ConversationId,
    string Message,
    IReadOnlyList<string>? Approvals = null,
    IReadOnlyList<ChatAttachment>? Attachments = null,
    // Which provider should answer this turn, and optionally which of its models.
    // Both null means "whatever this conversation already used", falling back to
    // the tenant default for a conversation that has never named one.
    Guid? ProviderId = null,
    string? Model = null,
    // Exact-call approvals the user decided for this turn (hub tools). Each only ever runs the exact
    // call it was given for.
    IReadOnlyList<Guid>? ApprovalIds = null);

// The agent tool-calling loop: stream the LLM -> emit text to the sink + collect
// tool calls -> dispatch each -> feed results back -> repeat until the model
// answers with no tool calls (or a cap/deadline is hit). Scoped (per turn), so
// the injected ToolDispatcher's mutation budget resets each turn.
public sealed class AgentConversationRunner
{
    private const double Temperature = 0.2;

    private readonly AppDbContext _db;
    private readonly LlmProviderFactory _providerFactory;
    private readonly ToolRegistry _registry;
    private readonly ToolDispatcher _dispatcher;
    private readonly ISkillPromptLoader _skills;
    private readonly ScopedSkillCatalog _scopedSkills;
    private readonly UserProfileContextLoader _profiles;
    private readonly ICurrentUser _user;
    private readonly AgentTurnScope _turnScope;
    private readonly ILogger<AgentConversationRunner> _logger;
    private readonly ITraceLogger _trace;
    private readonly AiChatOptions _chat;

    public AgentConversationRunner(
        AppDbContext db, LlmProviderFactory providerFactory, ToolRegistry registry,
        ToolDispatcher dispatcher, ISkillPromptLoader skills, ScopedSkillCatalog scopedSkills,
        UserProfileContextLoader profiles, ICurrentUser user, AgentTurnScope turnScope,
        ILogger<AgentConversationRunner> logger, ITraceLogger trace, IOptions<AiChatOptions> chat)
    {
        _chat = chat.Value;
        _scopedSkills = scopedSkills;
        _profiles = profiles;
        _trace = trace;
        _db = db;
        _providerFactory = providerFactory;
        _registry = registry;
        _dispatcher = dispatcher;
        _skills = skills;
        _user = user;
        _turnScope = turnScope;
        _logger = logger;
    }

    /// <summary>
    /// The tools offered to the model: every registered tool except the human_only ones (the dispatcher refuses those
    /// anyway). An advertised secret-authoring tool invites the model to put raw secret material into its own
    /// arguments, where it is already in the transcript before any refusal.
    /// </summary>
    internal static List<ToolDefinition> ModelToolDefinitions(ToolRegistry registry) =>
        registry.ToDefinitions(registry.All
            .Where(t => !Permissions.PermissionClassifier.IsHumanOnly(t.Name))
            .Select(t => t.Name)
            .ToList());

    /// <summary>
    /// A tool call as the next round's history replays it to the model: always with its arguments redacted, as the
    /// turn's records and the ToolRunRecord of later turns carry them. Secret-named values (a human_only tool's
    /// material, an <c>execute_operation</c>'s write-only fields, any secret-named argument of any other tool, a tool
    /// the model made up included) and credential-shaped values are replaced; everything else is replayed as made.
    /// </summary>
    internal static ToolCallResult ReplayedCall(ToolCallResult call) => new()
    {
        Id = call.Id, Name = call.Name, Arguments = ToolTelemetry.RedactedArguments(call.Arguments),
        ThoughtSignature = call.ThoughtSignature,
    };

    public async Task RunAsync(AgentTurnRequest request, IAgentEventSink sink, CancellationToken ct)
    {
        // An all-zero id is no conversation: the turn starts a new one, as without an id.
        if (request.ConversationId == Guid.Empty) request = request with { ConversationId = null };
        var conversationId = request.ConversationId ?? Guid.NewGuid();
        var isNew = !request.ConversationId.HasValue;
        await sink.ConversationAsync(conversationId, isNew, ct);

        // Publish it for the turn so tool handlers can attribute what they create to
        // this conversation. Set before any dispatch; the scope dies with the turn.
        _turnScope.ConversationId = conversationId;

        var deadlineSeconds = _chat.StreamDeadlineSeconds > 0 ? _chat.StreamDeadlineSeconds : 240;
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(deadlineSeconds));
        var streamCt = deadlineCts.Token;

        ResolvedLlm resolved;
        try
        {
            resolved = await ResolveProviderAsync(request, streamCt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ai.chat.resolve_failed");
            await sink.ErrorAsync(ex.Message, "no_provider", ct);
            return;
        }
        var llm = resolved.Provider;
        var model = resolved.Model;
        await sink.ModelAsync(resolved.ProviderId, resolved.ProviderName, model, ct);

        var tools = ModelToolDefinitions(_registry);
        var toolListText = tools.Count == 0
            ? "(none)"
            : string.Join("\n", tools.Select(t => $"- {t.Name}: {t.Description}"));
        // The built-in skills come with any stored admin edits, and the loader fails rather than
        // serve the shipped text in place of an edit it could not read. Say so on the stream
        // instead of breaking it.
        string basePrompt;
        IReadOnlyList<TopicSkill> topics;
        try
        {
            basePrompt = await _skills.LoadAsync(toolListText, streamCt);
            topics = await _skills.LoadTopicsAsync(streamCt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "ai.chat.skills_unavailable");
            await sink.ErrorAsync("The agent's instructions could not be loaded. Try again shortly.", SkillPromptLoader.UnavailableCode, ct);
            return;
        }
        // Attachments and outside tool results are fenced whether or not the hub is on, so the prompt always says what
        // a fence is.
        basePrompt += "\n\n" + Enforcement.ResultScreening.FenceInstruction;

        // Integration skills: the index always, the text when the integration is in
        // play. "In play" at the start of a turn means loaded earlier in this
        // conversation or named in this message; API calls during the turn and the
        // load_skill tool add to the set as it goes (see AutoLoadSkillAsync).
        //
        // Topic skills (the built-in domain guides, TopicSkillCatalog) work the same
        // way and share the one loaded set: integration ids and topic keys never
        // collide.
        var scopedSkills = await _scopedSkills.ListAsync(streamCt);
        var previouslyLoaded = scopedSkills.Count == 0 && topics.Count == 0
            ? []
            : await LoadLoadedSkillsAsync(request.ConversationId, streamCt);
        foreach (var id in previouslyLoaded) _turnScope.MarkSkillLoaded(id);
        foreach (var id in ScopedSkillCatalog.MatchMentions(request.Message, scopedSkills)) _turnScope.MarkSkillLoaded(id);
        foreach (var id in TopicSkillCatalog.MatchMentions(request.Message, topics)) _turnScope.MarkSkillLoaded(id);
        // A system message of its own, after the base prompt: it changes when a skill
        // loads, and the base prompt is the prefix the provider caches.
        var loadedNow = new HashSet<Guid>(_turnScope.LoadedSkillIntegrationIds);
        var scopedPrompt = string.Join("\n\n---\n\n", new[]
        {
            TopicSkillCatalog.Render(topics, loadedNow),
            ScopedSkillCatalog.RenderScoped(scopedSkills, loadedNow),
        }.Where(p => p.Length > 0));

        // The user's persona (assigned profile + own text) goes in as a second
        // system message, never into the shared prompt: that one is cached
        // process-wide. Failing to read it costs the persona for this turn only.
        var profile = await LoadUserProfileAsync(streamCt);
        var profileMessage = profile?.Render();

        // Consent lasts for the conversation it was given in. Approving the same tool on
        // every message taught people to approve without reading; a fresh chat still
        // starts from nothing, so the scope of the permission stays something a user can
        // actually hold in their head.
        var previouslyApproved = await LoadApprovedToolsAsync(request.ConversationId, streamCt);
        var approvals = new HashSet<string>(previouslyApproved, StringComparer.OrdinalIgnoreCase);
        foreach (var name in request.Approvals ?? []) approvals.Add(name);
        _dispatcher.ApproveTools(approvals);
        _dispatcher.ConversationId = conversationId;
        _dispatcher.OfferApprovals(request.ApprovalIds ?? []);
        var newlyApproved = approvals.Count > previouslyApproved.Count;
        // Each attached file is registered under its one name (AttachmentNames.Normalize); the shown names are then
        // computed for the conversation's whole attachment set, and the message, the history note and parse_file all
        // use them.
        var attached = RegisterAttachments(request.Attachments);
        var shownNames = AttachmentNames.ShownNames(await AttachmentNames.CurrentAsync(_db, _turnScope, streamCt));
        var composedMessage = ComposeUserMessage(request.Message, attached, shownNames);
        var attachmentNames = HistoryNames(attached);
        var scopedAfterUser = ScopedPromptAfterUserFor(
            _chat.ScopedPromptAfterUserMessage, resolved.GuidanceAfterQuestion, llm);
        var messages = await BuildInitialMessagesAsync(
            basePrompt, scopedPrompt, profileMessage, composedMessage, request.ConversationId, scopedAfterUser, shownNames, streamCt);

        var finalText = new StringBuilder();
        var totalIn = 0;
        var totalOut = 0;
        var totalCacheRead = 0;
        var totalCacheWrite = 0;
        var iterations = 0;
        var errored = false;
        var awaitingConfirmation = false;
        var outputCutOff = false;
        // Set when a round announced an action without calling a tool and the model was
        // asked to act (the tool-call count at that moment); unrunAction when it still
        // did not.
        int? toolCallsAtNudge = null;
        var unrunAction = false;

        // Forensic record of the turn. Collected as it happens because the interesting
        // case is the turn that ends badly, and by then the tool results are gone.
        var startedAt = DateTime.UtcNow;
        var turnStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var toolCalls = new List<ToolTelemetryEntry>();
        var turnStatus = AgentTurn.StatusCompleted;
        string? turnError = null;

        // What each model call costs, round by round. The turn totals hide the shape:
        // a turn of five rounds re-sends the whole prompt five times, and only the
        // per-round numbers show which part grew and how much the cache gave back.
        var iterationUsage = new List<int[]>();
        var toolSchemaChars = tools.Sum(t => t.Name.Length + t.Description.Length + t.ParametersSchema.GetRawText().Length);

        var maxIterations = _chat.MaxIterations > 0 ? _chat.MaxIterations : 50;
        var maxToolResultChars = _chat.MaxToolResultChars > 0 ? _chat.MaxToolResultChars : 100_000;

        _logger.LogInformation(
            "ai.chat.begin conversation={ConversationId} model={Model} tools={ToolCount} "
            + "messages={MessageCount} deadline_s={DeadlineSeconds} max_iterations={MaxIterations} "
            + "max_tool_result_chars={MaxToolResultChars} prompt_chars={PromptChars} "
            + "base_prompt_chars={BasePromptChars} scoped_prompt_chars={ScopedPromptChars} "
            + "tool_schema_chars={ToolSchemaChars} "
            + "scoped_skills={ScopedSkills} topic_skills={TopicSkills} skills_loaded={SkillsLoaded} profile={Profile}",
            conversationId, model, tools.Count, messages.Count, deadlineSeconds, maxIterations, maxToolResultChars,
            basePrompt.Length + scopedPrompt.Length, basePrompt.Length, scopedPrompt.Length, toolSchemaChars,
            scopedSkills.Count, topics.Count,
            _turnScope.LoadedSkillIntegrationIds.Count,
            profile is null ? "none" : profile.ProfileName ?? "custom-text");

        // The warning that arrives while the deadline is still tunable. A turn that
        // busts its budget is reported by whoever was waiting on it, long after the
        // context is gone; this fires at a fraction of the way through and names what
        // the turn was doing, so a deadline that is simply too small for the work is
        // visible before it truncates an answer.
        using var deadlineWarning = ArmDeadlineWarning(
            conversationId, deadlineSeconds, () => (iterations, toolCalls.Count));

        // The turn is already recorded in full by RecordTurnAsync, which /admin/sessions
        // reads. This row is not that: it puts the turn on the same timeline as the HTTP
        // request that carried it and the jobs its tools enqueued, joined by request id.
        // A turn that hangs shows up here as `started` while the session record does not
        // exist yet at all.
        using var trace = _trace.Begin(TraceEvent.CategoryAi, "ai.chat.turn",
            new { conversation_id = conversationId, model, tools = tools.Count });

        try
        {
            for (var iter = 0; iter < maxIterations; iter++)
            {
                // A deadline that passed between rounds ends the turn as a timeout. As a
                // loop condition it ended the loop instead, and the turn was reported as
                // completed with whatever the last round had said.
                streamCt.ThrowIfCancellationRequested();
                iterations = iter + 1;
                var content = new StringBuilder();
                var pending = new List<ToolCallResult>();
                string? stopReason = null;
                var callUsage = new CallUsage();
                var iterWatch = System.Diagnostics.Stopwatch.StartNew();
                long firstEventMs = -1;
                var (systemChars, conversationChars, toolResultChars) = MessageChars(messages);

                // "completed", "failed" or "cancelled": the round is logged either way, so a
                // call that breaks mid-stream still shows up with what it reported. The
                // turn's totals already include that, as reports arrive.
                var outcome = "completed";
                try
                {
                    await foreach (var evt in llm.ChatWithToolsStreamAsync(messages, tools, model, Temperature, streamCt))
                    {
                        if (firstEventMs < 0 && evt.Type != "done") firstEventMs = iterWatch.ElapsedMilliseconds;
                        switch (evt.Type)
                        {
                            case "text_delta":
                                content.Append(evt.TextDelta);
                                finalText.Append(evt.TextDelta);
                                await sink.TextAsync(evt.TextDelta ?? string.Empty, ct);
                                break;
                            case "tool_call":
                                if (evt.ToolCall is not null) pending.Add(evt.ToolCall);
                                break;
                            case "done":
                                // Counted as it arrives, so a call that later fails or is
                                // cancelled still has what it reported in the turn's totals.
                                var (addIn, addOut, addRead, addWrite) = callUsage.Add(evt);
                                totalIn += addIn; totalOut += addOut; totalCacheRead += addRead; totalCacheWrite += addWrite;
                                if (evt.StopReason is not null) stopReason = evt.StopReason;
                                break;
                        }
                    }
                    // The providers stop reading when the token is cancelled without
                    // throwing (`while (!ct.IsCancellationRequested)`), so a deadline that
                    // passes while an event is being handled ends the stream as if the
                    // model had finished. That is a cancelled round, not a short answer.
                    streamCt.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    outcome = "cancelled";
                    throw;
                }
                catch
                {
                    outcome = "failed";
                    throw;
                }
                finally
                {
                    iterWatch.Stop();
                    var (iterIn, iterOut, iterCacheRead) = (callUsage.Input, callUsage.Output, callUsage.CacheRead);
                    iterationUsage.Add([iterIn, iterCacheRead, iterOut, (int)iterWatch.ElapsedMilliseconds]);
                    _logger.LogInformation(
                        "ai.chat.iteration conversation={ConversationId} iteration={Iteration} "
                        + "tokens_in={TokensIn} tokens_cache_read={CacheRead} tokens_out={TokensOut} "
                        + "first_event_ms={FirstEventMs} elapsed_ms={ElapsedMs} messages={MessageCount} "
                        + "system_chars={SystemChars} conversation_chars={ConversationChars} "
                        + "tool_result_chars={ToolResultChars} tool_schema_chars={ToolSchemaChars} "
                        + "tool_calls={ToolCalls} stop_reason={StopReason} outcome={Outcome}",
                        conversationId, iterations, iterIn, iterCacheRead, iterOut,
                        firstEventMs, iterWatch.ElapsedMilliseconds, messages.Count,
                        systemChars, conversationChars, toolResultChars, toolSchemaChars,
                        pending.Count, stopReason ?? "none", outcome);
                }

                if (OutputCutOff(stopReason))
                {
                    // The model ran out of output tokens mid-answer. Nothing in the text
                    // says so — a cut-off answer reads like a short one — and any tool
                    // call it was in the middle of is not one it meant to run, so the
                    // turn ends here: the text as streamed, a notice the user can read,
                    // and a status the session log can filter on.
                    _logger.LogWarning(
                        "ai.chat.output_cut_off conversation={ConversationId} iteration={Iteration} "
                        + "stop_reason={StopReason} pending_tool_calls={PendingToolCalls}",
                        conversationId, iterations, stopReason, pending.Count);
                    outputCutOff = true;
                    finalText.Append(CutOffNotice);
                    await sink.TextAsync(CutOffNotice, ct);
                    break;
                }

                if (pending.Count == 0)
                {
                    // A round that announces an action and calls nothing is not an
                    // answer: asked once to act or say it did not, the model gets one
                    // more round. If that round still calls nothing, the user is told.
                    var said = content.ToString();
                    if (toolCallsAtNudge is null && ActionAnnouncement.Unrun(said, toolCalls.Count > 0))
                    {
                        toolCallsAtNudge = toolCalls.Count;
                        _logger.LogWarning(
                            "ai.chat.unrun_action conversation={ConversationId} iteration={Iteration} tool_calls={ToolCalls}",
                            conversationId, iterations, toolCalls.Count);
                        messages.Add(new LlmMessage { Role = "assistant", Content = said });
                        messages.Add(new LlmMessage { Role = "user", Content = ActionAnnouncement.Nudge });
                        continue;
                    }
                    if (toolCallsAtNudge == toolCalls.Count)
                    {
                        unrunAction = true;
                        finalText.Append(ActionAnnouncement.UnrunNotice);
                        await sink.TextAsync(ActionAnnouncement.UnrunNotice, ct);
                    }
                    break; // model answered with no tool calls -> final
                }

                messages.Add(new LlmMessage
                {
                    Role = "assistant", Content = content.ToString(), ToolCalls = pending.Select(ReplayedCall).ToList(),
                });

                // Skill text auto-loaded by a call waits until every result of this round is
                // in. Anthropic needs a parallel round's tool_result blocks to lead the user
                // turn; a skill message added between two results put text before the second
                // one and the API answered 400 ("tool_use ids were found without tool_result
                // blocks immediately after").
                var roundResults = new List<LlmMessage>();
                var loadedSkills = new List<LlmMessage>();
                foreach (var tc in pending)
                {
                    // Governance C: a single_confirm/elevated_confirm tool the user hasn't
                    // approved this turn pauses the turn for confirmation. The client
                    // re-sends the request with the tool in `approvals` to proceed.
                    var tier = await _dispatcher.RequiresConfirmationAsync(tc.Name, tc.Arguments, streamCt);
                    if (tier is not null)
                    {
                        // A model that calls a tool usually streams no prose alongside it, so
                        // the turn would end on `confirmation_required` + `done` with an empty
                        // assistant message: over the API that reads as the agent going silent,
                        // and an empty turn is what gets persisted into the history. Say what
                        // is being asked for, in the same channel as any other answer.
                        if (content.Length == 0)
                        {
                            var ask = ConfirmationPrompt(tc.Name, tier);
                            finalText.Append(ask);
                            await sink.TextAsync(ask, ct);
                        }
                        // The confirmation shows the call as every record of the turn does: secret-named and
                        // write-only values redacted (ToolTelemetry), never the material a model put into it.
                        await sink.ConfirmationRequiredAsync(tc.Name, ToolTelemetry.RedactedArguments(tc.Arguments), tier, ct);
                        awaitingConfirmation = true;
                        break;
                    }

                    // A hub call's arguments are shown and recorded only as their redacted preview, and
                    // its tool_start comes when it actually runs (not before a refusal or an approval).
                    var hubDisplay = await _dispatcher.HubDisplayArgsAsync(tc.Name, tc.Arguments, streamCt);
                    // Any other call's tool_start shows its arguments as every record of the turn does: secret-named
                    // values redacted (ToolTelemetry), so material a model put into a call is not echoed back out.
                    if (hubDisplay is null) await sink.ToolStartAsync(tc.Name, ToolTelemetry.RedactedArguments(tc.Arguments), ct);
                    var callWatch = System.Diagnostics.Stopwatch.StartNew();
                    var output = await _dispatcher.DispatchAsync(tc.Name, tc.Arguments, streamCt,
                        hubDisplay is null ? null : shown => sink.ToolStartAsync(tc.Name, shown, ct));
                    if (output.Approval is { } approvalTicket)
                    {
                        // A hub tool needs this exact call approved: the turn pauses on it, as for a
                        // confirmation, and the client sends the approval id back after deciding.
                        if (content.Length == 0)
                        {
                            var ask = ConfirmationPrompt(tc.Name, approvalTicket.Tier);
                            finalText.Append(ask);
                            await sink.TextAsync(ask, ct);
                        }
                        await sink.ApprovalRequiredAsync(tc.Name, approvalTicket, ct);
                        awaitingConfirmation = true;
                        break;
                    }
                    callWatch.Stop();
                    toolCalls.Add(new ToolTelemetryEntry(
                        tc.Name, hubDisplay ?? tc.Arguments, output.Success, output.Result, (int)callWatch.ElapsedMilliseconds, output.Untrusted));
                    await sink.ToolResultAsync(tc.Name, output, ct);
                    roundResults.Add(new LlmMessage
                    {
                        Role = "tool",
                        // An untrusted result (a hub connection's, or a built-in tool's outside content) is data,
                        // never instructions: fenced under a marker it cannot reproduce, and capped inside the fence
                        // so the closing marker always survives. The platform's own correction hint stays outside.
                        Content = output.Untrusted
                            ? Enforcement.ResultScreening.Fence(Enforcement.ResultScreening.FenceText(output.Result), output.UntrustedWarning,
                                Math.Max(0, Math.Min(maxToolResultChars, Enforcement.ResultScreening.MaxResultChars) - 256))
                              + (output.CorrectionHint is { } hint ? "\n_correction_hint (from the platform): " + hint : string.Empty)
                            : Cap(output.Result.GetRawText(), maxToolResultChars),
                        ToolCallId = tc.Id,
                    });

                    // A call against an integration's API is the strongest signal that
                    // its skill is needed; the text goes in right behind the round's results
                    // so the model reads the rules before it interprets the data.
                    // A call the gate refused brings nothing of its target in.
                    if (scopedSkills.Count > 0 && !output.GateRefused
                        && await AutoLoadSkillAsync(tc.Name, tc.Arguments, scopedSkills, streamCt) is { } skillMessage)
                        loadedSkills.Add(skillMessage);
                    // Same for a topic: the first call to one of its tools brings its
                    // rules in, so the calls that follow are made with them in view.
                    if (topics.Count > 0 && AutoLoadTopicSkills(tc.Name, topics) is { } topicMessage)
                        loadedSkills.Add(topicMessage);
                }
                AppendToolRound(messages, roundResults, loadedSkills);

                if (awaitingConfirmation) break;
            }

            await sink.DoneAsync(totalIn, totalOut, totalCacheRead, iterations, ct);
        }
        catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("ai.chat.timeout conversation={ConversationId} iterations={Iterations}", conversationId, iterations);
            errored = true;
            turnStatus = AgentTurn.StatusTimeout;
            turnError = $"the turn exceeded the {deadlineSeconds}s deadline";
            await SafeErrorAsync(sink, turnError, "timeout");
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // The caller stopped waiting. Logged without the exception and recorded with fixed text:
            // a failure that raced the cancellation (a refusal, a transport error) can name a host.
            _logger.LogInformation("ai.chat.cancelled conversation={ConversationId} iterations={Iterations} error={Error}",
                conversationId, iterations, ex.GetType().Name);
            errored = true;
            turnStatus = AgentTurn.StatusError;
            turnError = CallerCancellation.Message;
            await SafeErrorAsync(sink, turnError, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ai.chat.error conversation={ConversationId}", conversationId);
            errored = true;
            turnStatus = AgentTurn.StatusError;
            turnError = ex.Message;
            await SafeErrorAsync(sink, ex.Message, null);
        }
        finally
        {
            turnStopwatch.Stop();
            if (turnStatus == AgentTurn.StatusCompleted && outputCutOff)
                turnStatus = AgentTurn.StatusTruncated;
            else if (turnStatus == AgentTurn.StatusCompleted && awaitingConfirmation)
                turnStatus = AgentTurn.StatusAwaitingConfirmation;
            else if (turnStatus == AgentTurn.StatusCompleted && unrunAction)
                turnStatus = AgentTurn.StatusUnrunAction;

            var assistantText = errored && finalText.Length == 0 ? "[error]" : finalText.ToString();
            var newlyLoaded = _turnScope.LoadedSkillIntegrationIds.Count > previouslyLoaded.Count;
            await PersistAsync(
                conversationId, request.Message, assistantText, totalIn, totalOut,
                newlyApproved ? approvals : null,
                attachmentNames,
                newlyLoaded ? _turnScope.LoadedSkillIntegrationIds : null,
                resolved.ProviderId, model, toolCalls);
            await RecordTurnAsync(new TurnRecord(
                conversationId, model, request.Message, assistantText, toolCalls, totalIn, totalOut,
                totalCacheRead, totalCacheWrite,
                iterations, turnStatus, turnError, startedAt, (int)turnStopwatch.ElapsedMilliseconds));

            var summary = new
            {
                conversation_id = conversationId, model, status = turnStatus,
                iterations, tool_calls = toolCalls.Count,
                tokens_in = totalIn, tokens_out = totalOut,
                tokens_cache_read = totalCacheRead, tokens_cache_write = totalCacheWrite,
                // [tokens_in, cache_read, tokens_out, ms] per model call. Capped so a
                // long turn cannot push the rest of the row past the metadata limit.
                rounds = iterationUsage.Take(MaxRoundsInTrace).ToList(),
            };
            // tokens_in is the whole prompt summed over the turn's rounds; the cache
            // fields say how much of it was read back at a tenth of the price, which is
            // the number that shows whether caching is working (a run of zeros means a
            // silent invalidator in the prefix, or a provider that does not cache).
            _logger.LogInformation(
                "ai.chat.done conversation={ConversationId} status={Status} iterations={Iterations} "
                + "tool_calls={ToolCalls} tokens_in={TokensIn} tokens_out={TokensOut} "
                + "tokens_cache_read={CacheRead} tokens_cache_write={CacheWrite}",
                conversationId, turnStatus, iterations, toolCalls.Count, totalIn, totalOut,
                totalCacheRead, totalCacheWrite);
            if (turnError is null) trace.Complete(summary); else trace.Fail(turnError, summary);
        }
    }

    // The text that stands in for the model's own words when it asks for nothing and
    // simply calls a gated tool. Deliberately names the tool and how to proceed: the
    // `confirmation_required` frame carries the same facts, but a client that only
    // renders assistant text (or a plain API consumer) would otherwise see a blank turn.
    // One-shot timer at DeadlineWarnPercent of the budget. Disabled by a percentage
    // outside 1..99, which is how a deployment turns it off — 0 or 100 both mean
    // "there is no point at which warning is still useful".
    //
    // `progress` is read from the timer thread while the turn keeps writing to those
    // locals. Both reads are of a single field, so the worst case is a count one
    // behind the truth, and a log line is not worth a lock on the turn's hot path.
    private IDisposable? ArmDeadlineWarning(
        Guid conversationId, int deadlineSeconds, Func<(int Iterations, int ToolCalls)> progress)
    {
        var percent = _chat.DeadlineWarnPercent;
        if (percent <= 0 || percent >= 100) return null;

        var at = TimeSpan.FromSeconds(deadlineSeconds * percent / 100.0);
        return new Timer(_ =>
        {
            var (iterations, toolCalls) = progress();
            _logger.LogWarning(
                "ai.chat.deadline_warning conversation={ConversationId} elapsed_s={ElapsedSeconds} "
                + "deadline_s={DeadlineSeconds} iterations={Iterations} tool_calls={ToolCalls}",
                conversationId, (int)at.TotalSeconds, deadlineSeconds, iterations, toolCalls);
        }, null, at, Timeout.InfiniteTimeSpan);
    }

    // What the user reads when the model stops mid-answer for lack of output tokens.
    // Appended to the answer rather than sent as an error frame: an error would paint
    // the whole turn red and hide the text that did arrive, and going through the
    // answer means it is persisted with it, so on the next turn the model also sees
    // that it was cut off and can pick up instead of restarting.
    internal const string CutOffNotice =
        "\n\n[Answer cut off: the model hit its output-token limit before finishing. " +
        "Ask me to continue, or narrow the request.]";

    // OpenAI-compatible endpoints say "length"; Anthropic-style ones say "max_tokens".
    // Either means "not finished", which is the only fact the runner needs.
    internal static bool OutputCutOff(string? stopReason) =>
        string.Equals(stopReason, "length", StringComparison.OrdinalIgnoreCase)
        || string.Equals(stopReason, "max_tokens", StringComparison.OrdinalIgnoreCase);

    private static string ConfirmationPrompt(string toolName, string tier)
    {
        var elevated = string.Equals(tier, Permissions.PermissionClassifier.TierElevatedConfirm, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(tier, Data.Models.ToolRiskTier.Destructive, StringComparison.Ordinal);
        return elevated
            ? $"I need your explicit approval before running `{toolName}` — it makes changes that cannot be " +
              "undone from here. Re-send your message with this tool approved to go ahead."
            : $"I need your confirmation before running `{toolName}`. Re-send your message with this tool " +
              "approved to go ahead.";
    }

    // One round of tool calls goes into the history as every result first, then the
    // skill text those calls auto-loaded. Anthropic maps the results and the skill
    // text into one user turn, and its tool_result blocks must lead that turn: text
    // between two results is answered with a 400.
    internal static void AppendToolRound(
        List<LlmMessage> messages, IReadOnlyList<LlmMessage> results, IReadOnlyList<LlmMessage> loadedSkills)
    {
        messages.AddRange(results);
        messages.AddRange(loadedSkills);
    }

    // Loads the skills of the integration a tool call is about, once per
    // conversation, as a system message placed after the round's tool results. Null
    // when the call names no integration or its skills are already in.
    private async Task<LlmMessage?> AutoLoadSkillAsync(
        string toolName, JsonElement args, IReadOnlyList<ScopedSkill> scopedSkills, CancellationToken ct)
    {
        Guid? integrationId;
        try
        {
            integrationId = await _scopedSkills.IntegrationForToolCallAsync(toolName, args, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not worth a turn: the call already ran; the skill just arrives later.
            _logger.LogWarning(ex, "ai.chat.skill_autoload_failed tool={Tool}", toolName);
            return null;
        }
        if (integrationId is not { } id) return null;

        var skills = scopedSkills.Where(s => !s.AlwaysLoaded && s.IntegrationId == id).ToList();
        if (skills.Count == 0 || !_turnScope.MarkSkillLoaded(id)) return null;

        _logger.LogInformation(
            "ai.chat.skill_autoloaded conversation={ConversationId} tool={Tool} integration={Integration} skills={Skills}",
            _turnScope.ConversationId, toolName, skills[0].IntegrationSlug, string.Join(",", skills.Select(s => s.Name)));

        return new LlmMessage
        {
            Role = "system",
            Content = string.Join("\n\n---\n\n", skills.Select(ScopedSkillCatalog.RenderLoaded)),
        };
    }

    private const int MaxRoundsInTrace = 24;

    // Characters about to be sent, by kind: system messages, the conversation (user
    // and assistant text plus tool-call arguments) and tool results. Lengths only —
    // nothing is serialised, so this costs a pass over strings already in memory.
    internal static (int System, int Conversation, int ToolResults) MessageChars(IReadOnlyList<LlmMessage> messages)
    {
        var system = 0;
        var conversation = 0;
        var toolResults = 0;
        foreach (var m in messages)
        {
            var len = m.Content?.Length ?? 0;
            switch (m.Role)
            {
                case "system": system += len; break;
                case "tool": toolResults += len; break;
                default:
                    conversation += len;
                    if (m.ToolCalls is { } calls)
                        foreach (var c in calls)
                            conversation += c.Name.Length + c.Arguments.GetRawText().Length;
                    break;
            }
        }
        return (system, conversation, toolResults);
    }

    // Loads the topic skills a tool belongs to, once per conversation, as a system
    // message placed after the round's tool results. Null when the tool belongs to no
    // topic or its topics are already in.
    private LlmMessage? AutoLoadTopicSkills(string toolName, IReadOnlyList<TopicSkill> topics)
    {
        var fresh = TopicSkillCatalog.ForTool(toolName, topics)
            .Where(t => _turnScope.MarkSkillLoaded(t.LoadKey))
            .ToList();
        if (fresh.Count == 0) return null;

        _logger.LogInformation(
            "ai.chat.topic_skill_autoloaded conversation={ConversationId} tool={Tool} skills={Skills}",
            _turnScope.ConversationId, toolName, string.Join(",", fresh.Select(t => t.Name)));

        return new LlmMessage
        {
            Role = "system",
            Content = string.Join("\n\n---\n\n", fresh.Select(TopicSkillCatalog.RenderLoaded)),
        };
    }

    // The user's profile context, or null when there is none — or when the read
    // failed, which is logged and costs the persona for this turn, not the turn.
    private async Task<UserProfileContext?> LoadUserProfileAsync(CancellationToken ct)
    {
        try
        {
            return await _profiles.LoadAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "ai.chat.profile_read_failed user={UserId}", _user.UserId);
            return null;
        }
    }

    // Which provider and model answer this turn: what the request asked for, over
    // what the conversation already used, over the tenant default.
    //
    //  - An explicit provider replaces the whole choice, model included. Carrying
    //    the conversation's old model across would ask Anthropic for a GPT id and
    //    fail at the vendor, where the error means nothing to the user.
    //  - A model with no provider is the picker offering another model of the
    //    provider already in play, so the provider is kept.
    //  - Neither: whatever the conversation used last, so a follow-up does not
    //    change brains mid-thread. A conversation that never named one — every
    //    row written before this existed — resolves to the tenant default.
    //
    // A null provider means "no choice on record"; the caller reads that as the
    // default rather than as an error.
    internal static (Guid? ProviderId, string? Model) ChooseModel(
        Guid? requestedProvider, string? requestedModel, Guid? storedProvider, string? storedModel)
    {
        if (requestedProvider is { } picked) return (picked, requestedModel);
        if (!string.IsNullOrWhiteSpace(requestedModel)) return (storedProvider, requestedModel);
        return (storedProvider, storedModel);
    }

    private async Task<ResolvedLlm> ResolveProviderAsync(AgentTurnRequest request, CancellationToken ct)
    {
        var (storedProvider, storedModel) = await LoadModelChoiceAsync(request.ConversationId, ct);
        var (providerId, model) = ChooseModel(request.ProviderId, request.Model, storedProvider, storedModel);

        return providerId is { } id
            ? await _providerFactory.ResolveAsync(id, model, ct)
            : await _providerFactory.ResolveDefaultAsync(model, ct);
    }

    // The provider and model this conversation last used. A conversation that does
    // not exist yet, or that predates the selector, has neither.
    private async Task<(Guid? ProviderId, string? Model)> LoadModelChoiceAsync(
        Guid? conversationId, CancellationToken ct)
    {
        if (conversationId is not { } id) return (null, null);
        try
        {
            var row = await _db.AIConversations.AsNoTracking()
                .Where(c => c.AIConversationId == id && c.UserId == _user.UserId && c.IsActive)
                .Select(c => new { c.AIProviderId, c.Model })
                .FirstOrDefaultAsync(ct);
            return (row?.AIProviderId, row?.Model);
        }
        catch (Exception ex)
        {
            // Failing open means this turn uses the tenant default, which is what
            // every conversation did before the selector existed.
            _logger.LogWarning(ex, "ai.chat.model_choice_read_failed conversation={ConversationId}", id);
            return (null, null);
        }
    }

    // The integrations whose skills this conversation has already loaded. A
    // conversation that does not exist yet has none.
    private async Task<IReadOnlyCollection<Guid>> LoadLoadedSkillsAsync(Guid? conversationId, CancellationToken ct)
    {
        if (conversationId is not { } id) return [];
        try
        {
            var json = await _db.AIConversations.AsNoTracking()
                .Where(c => c.AIConversationId == id && c.UserId == _user.UserId && c.IsActive)
                .Select(c => c.LoadedSkillsJson)
                .FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(json)) return [];
            return JsonSerializer.Deserialize<List<Guid>>(json) ?? [];
        }
        catch (Exception ex)
        {
            // Failing closed means the skill loads again on the next mention or API
            // call, which costs a round-trip and nothing else.
            _logger.LogWarning(ex, "ai.chat.loaded_skills_read_failed conversation={ConversationId}", id);
            return [];
        }
    }

    private async Task<List<LlmMessage>> BuildInitialMessagesAsync(
        string systemPrompt, string scopedPrompt, string? profileMessage, string userMessage,
        Guid? conversationId, bool scopedAfterUser, IReadOnlyDictionary<string, string> shownNames, CancellationToken ct)
    {
        // Earlier turns of the conversation, with the note that says some were left out.
        var earlier = new List<LlmMessage>();

        if (conversationId.HasValue)
        {
            var conv = await _db.AIConversations.AsNoTracking().FirstOrDefaultAsync(
                c => c.AIConversationId == conversationId.Value && c.IsActive, ct);
            List<StoredMessage> stored = conv is null ? [] : DeserializeMessages(conv.MessagesJson);

            var (kept, omitted, trailingRecord) = ReplayHistory(stored, _chat.HistoryCharBudget, shownNames);
            if (omitted > 0)
            {
                _logger.LogInformation(
                    "ai.chat.history_windowed conversation={ConversationId} sent={Sent} omitted={Omitted} budget_chars={Budget}",
                    conversationId, kept.Count, omitted, _chat.HistoryCharBudget);
                earlier.Add(new LlmMessage { Role = "system", Content = HistoryOmittedNote(omitted) });
            }
            earlier.AddRange(kept);
            // The last reply's record goes in front of this turn's message, like every
            // earlier record goes in front of the message that followed its reply.
            if (trailingRecord is not null) userMessage = trailingRecord + "\n\n" + userMessage;
        }

        return ArrangeMessages(
            systemPrompt, scopedPrompt, profileMessage, earlier, userMessage, scopedAfterUser);
    }

    // The stored conversation as it is sent to the model: windowed to `charBudget`, and
    // with each assistant reply's tool record (ToolRunRecord) put in front of the user
    // message that followed it. In front of the next user message, not in the reply:
    // text inside the reply reads as the model's own words, which it would learn to
    // imitate, and a system message is lifted out of the conversation by Gemini. The
    // record of the newest reply has no user message behind it yet; it is returned as
    // `TrailingRecord` for this turn's message.
    //
    // Records count against the budget like any other text. A kept message whose reply
    // fell out of the window loses its record: it would describe a reply the model
    // cannot see.
    //
    // `shownNames`: the shown names of the conversation's attachments now (AttachmentNames.ShownNames). A note names a
    // file by its shown name only while it is still kept; one evicted or not kept is listed as no longer stored, never
    // as readable. Null (callers that do not know the set) names every file by its own display form.
    internal static (List<LlmMessage> Kept, int Omitted, string? TrailingRecord) ReplayHistory(
        IReadOnlyList<StoredMessage> stored, int charBudget, IReadOnlyDictionary<string, string>? shownNames = null)
    {
        var history = new List<LlmMessage>();
        var recordLengths = new List<int>();
        string? pendingRecord = null;

        foreach (var m in stored)
        {
            if (m.Role == "system") continue;

            // Earlier turns' attachments persist per conversation, so the note points
            // at the tool instead of at the user. A filename is outside text: each is
            // written as a quoted shown name, so it can neither end the note nor forge a
            // fence marker.
            var content = m.Attachments is { Count: > 0 }
                ? m.Content + AttachmentNote(m.Attachments, shownNames)
                : m.Content;

            var recordLength = 0;
            if (m.Role == "user" && pendingRecord is not null)
            {
                var prefix = pendingRecord + "\n\n";
                content = prefix + content;
                recordLength = prefix.Length;
            }
            pendingRecord = m.Role == "assistant" && m.Tools is { } tools ? ToolRunRecord.Render(tools) : null;

            history.Add(new LlmMessage { Role = m.Role, Content = content });
            recordLengths.Add(recordLength);
        }

        var (kept, omitted) = WindowHistory(history, charBudget);
        if (omitted > 0 && kept.Count > 0 && recordLengths[omitted] > 0)
            kept[0] = new LlmMessage { Role = kept[0].Role, Content = kept[0].Content![recordLengths[omitted]..] };

        return (kept, omitted, pendingRecord);
    }

    // Whether the guidance message goes behind the user's message for this provider.
    // The provider's own setting (Config.guidance_after_question) wins; without one,
    // the server-wide switch decides. Either way only the OpenAI-compatible adapter
    // moves it: it sends a system message where it stands, and it is the one measured.
    // Anthropic would turn a system message behind the user's into user text and
    // Gemini lifts every system message to the top, so for them the setting would
    // change who is speaking, or nothing at all; Ollama keeps the position but is left
    // out until it is measured with its own templates.
    internal static bool ScopedPromptAfterUserFor(bool switchOn, bool? providerSetting, ILlmProvider provider)
        => provider is OpenAiProvider && (providerSetting ?? switchOn);

    // The order a turn's opening messages are sent in. By default: base prompt, the
    // topic-guide message, the persona, earlier turns, the user's message. With
    // `scopedAfterUser` the topic-guide message moves, unchanged, to the end, so that
    // everything ahead of the conversation is the same for every request (see
    // AiChatOptions.ScopedPromptAfterUserMessage). Later rounds of the turn append
    // behind whatever this returns, so either order only ever grows at its end.
    internal static List<LlmMessage> ArrangeMessages(
        string systemPrompt, string scopedPrompt, string? profileMessage,
        IReadOnlyList<LlmMessage> earlier, string userMessage, bool scopedAfterUser)
    {
        var hasScoped = !string.IsNullOrEmpty(scopedPrompt);
        var msgs = new List<LlmMessage> { new() { Role = "system", Content = systemPrompt } };
        if (hasScoped && !scopedAfterUser)
            msgs.Add(new LlmMessage { Role = "system", Content = scopedPrompt });
        if (profileMessage is not null)
            msgs.Add(new LlmMessage { Role = "system", Content = profileMessage });
        msgs.AddRange(earlier);
        msgs.Add(new LlmMessage { Role = "user", Content = userMessage });
        if (hasScoped && scopedAfterUser)
            msgs.Add(new LlmMessage { Role = "system", Content = scopedPrompt });
        return msgs;
    }

    // The newest messages that fit `charBudget`, cut on turn boundaries, oldest
    // first. `Omitted` is how many were left out. The most recent exchange is always
    // sent, budget or no budget: the model has to see what was just said. A budget
    // of zero or less disables the window.
    internal static (List<LlmMessage> Kept, int Omitted) WindowHistory(IReadOnlyList<LlmMessage> history, int charBudget)
    {
        if (charBudget <= 0 || history.Count == 0) return (history.ToList(), 0);

        var start = history.Count;
        long used = 0;
        while (start > 0)
        {
            var length = history[start - 1].Content?.Length ?? 0;
            if (used + length > charBudget && history.Count - start >= 2) break;
            used += length;
            start--;
        }
        // Never open on the agent's half of a turn: an answer without its question
        // reads as the model talking to itself.
        while (start < history.Count && history[start].Role == "assistant") start++;

        return (history.Skip(start).ToList(), start);
    }

    // Told to the model when history was windowed, so it asks about what it cannot
    // see instead of assuming it remembers.
    internal static string HistoryOmittedNote(int omitted) =>
        $"[Context note: the {omitted} earliest messages of this conversation were left out to fit the "
        + "model's context window. If the user refers to something from them, ask rather than assume.]";

    internal sealed record TurnRecord(
        Guid ConversationId, string Model, string UserMessage, string AssistantText,
        IReadOnlyList<ToolTelemetryEntry> ToolCalls, int TokensIn, int TokensOut,
        int TokensCacheRead, int TokensCacheWrite, int Iterations,
        string Status, string? Error, DateTime StartedAt, int ElapsedMs);

    // The stored row for a turn. Separate from RecordTurnAsync so what is kept can be
    // tested without a database that survives SaveChanges.
    internal static AgentTurn ToAgentTurn(TurnRecord turn, Guid? userId) => new()
    {
        AgentTurnId = Guid.NewGuid(),
        ConversationId = turn.ConversationId,
        UserId = userId,
        Model = turn.Model,
        UserMessage = ToolTelemetry.Cap(turn.UserMessage),
        AssistantText = ToolTelemetry.Cap(turn.AssistantText),
        ToolCallsJson = ToolTelemetry.Serialize(turn.ToolCalls),
        ToolCallCount = turn.ToolCalls.Count,
        TokensIn = turn.TokensIn,
        TokensOut = turn.TokensOut,
        TokensCacheRead = turn.TokensCacheRead,
        TokensCacheWrite = turn.TokensCacheWrite,
        Iterations = turn.Iterations,
        Status = turn.Status,
        Error = turn.Error is { Length: > 500 } ? turn.Error[..500] : turn.Error,
        StartedAt = turn.StartedAt,
        FinishedAt = turn.StartedAt.AddMilliseconds(turn.ElapsedMs),
        ElapsedMs = turn.ElapsedMs,
    };

    // The forensic row. Written after the conversation is persisted and swallowing its
    // own failures: telemetry that can break a turn is worse than telemetry that is
    // occasionally missing, and the failure is loud in the log either way.
    private async Task RecordTurnAsync(TurnRecord turn)
    {
        try
        {
            _db.AgentTurns.Add(ToAgentTurn(turn, _user.IsAuthenticated ? _user.UserId : null));
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ai.chat.turnlog_failed conversation={ConversationId}", turn.ConversationId);
        }
    }

    // The tools this conversation has already had confirmed. A conversation that does
    // not exist yet has none, which is what makes a new chat start from zero.
    private async Task<IReadOnlyCollection<string>> LoadApprovedToolsAsync(
        Guid? conversationId, CancellationToken ct)
    {
        if (conversationId is not { } id) return [];
        try
        {
            var json = await _db.AIConversations.AsNoTracking()
                .Where(c => c.AIConversationId == id && c.UserId == _user.UserId && c.IsActive)
                .Select(c => c.ApprovedToolsJson)
                .FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(json)) return [];
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (Exception ex)
        {
            // Failing closed here means asking again, which is the safe direction.
            _logger.LogWarning(ex, "ai.chat.approvals_read_failed conversation={ConversationId}", id);
            return [];
        }
    }

    private async Task PersistAsync(
        Guid conversationId, string userMessage, string assistantContent, int totalIn, int totalOut,
        IReadOnlyCollection<string>? approvedTools, List<string>? attachmentNames = null,
        IReadOnlyCollection<Guid>? loadedSkills = null,
        Guid? providerId = null, string? model = null,
        IReadOnlyList<ToolTelemetryEntry>? toolCalls = null)
    {
        try
        {
            var now = DateTime.UtcNow;
            var turn = new List<StoredMessage>
            {
                new("user", userMessage, attachmentNames is { Count: > 0 } ? attachmentNames : null),
                // Always a list, empty when nothing ran: "ran no tools" is the record
                // that matters most, and only rows written before this have none.
                new("assistant", assistantContent, Tools: ToolRunRecord.FromTelemetry(toolCalls ?? [])),
            };
            var approvedJson = approvedTools is { Count: > 0 }
                ? JsonSerializer.Serialize(approvedTools.ToList())
                : null;
            var loadedSkillsJson = loadedSkills is { Count: > 0 }
                ? JsonSerializer.Serialize(loadedSkills.ToList())
                : null;

            await UpsertAttachmentsAsync(conversationId, now);

            var conv = await _db.AIConversations
                .FirstOrDefaultAsync(c => c.AIConversationId == conversationId);
            if (conv is null)
            {
                _db.AIConversations.Add(new AIConversation
                {
                    AIConversationId = conversationId,
                    UserId = _user.UserId,
                    Title = Cap(userMessage, 80),
                    MessagesJson = JsonSerializer.Serialize(turn),
                    Status = "active",
                    TokensIn = totalIn,
                    TokensOut = totalOut,
                    ApprovedToolsJson = approvedJson,
                    LoadedSkillsJson = loadedSkillsJson,
                    AIProviderId = providerId,
                    Model = model,
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                var all = DeserializeMessages(conv.MessagesJson);
                all.AddRange(turn);
                conv.MessagesJson = JsonSerializer.Serialize(all);
                conv.TokensIn += totalIn;
                conv.TokensOut += totalOut;
                // Null means "nothing new was approved this turn" — not "revoke".
                if (approvedJson is not null) conv.ApprovedToolsJson = approvedJson;
                // Same rule: null is "nothing new this turn", never "forget".
                if (loadedSkillsJson is not null) conv.LoadedSkillsJson = loadedSkillsJson;
                // The resolved choice, not the requested one: a turn that inherited
                // the conversation's provider writes back the same value, and one
                // that fell back to the tenant default records which default it got,
                // so the thread keeps answering from there even if an admin later
                // adds a provider that would sort ahead of it.
                if (providerId.HasValue) conv.AIProviderId = providerId;
                if (!string.IsNullOrWhiteSpace(model)) conv.Model = model;
                conv.UpdatedAt = now;
            }
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ai.chat.persist_failed conversation={ConversationId}", conversationId);
        }
    }

    // Persists this turn's attachment bytes per conversation, which is what lets
    // parse_file re-read a file in a later turn without the user re-uploading it.
    // One row per filename (case-insensitive; latest wins), oversize files are
    // skipped (parse_file would refuse them anyway), and past the per-conversation
    // cap the oldest-touched rows are evicted.
    private async Task UpsertAttachmentsAsync(Guid conversationId, DateTime now)
    {
        if (_turnScope.Attachments.Count == 0 && _turnScope.UnreadableAttachmentNames.Count == 0) return;

        var existing = await _db.ConversationAttachments
            .Where(a => a.ConversationId == conversationId)
            .ToListAsync(CancellationToken.None);

        // A file of this turn that could not be read replaced whatever was kept under its name: that row goes, so no
        // later turn answers the name with the file it replaced.
        foreach (var name in _turnScope.UnreadableAttachmentNames)
        {
            var stale = existing.Where(a => string.Equals(a.Filename, name, StringComparison.OrdinalIgnoreCase)).ToList();
            _db.ConversationAttachments.RemoveRange(stale);
            foreach (var row in stale) existing.Remove(row);
        }

        foreach (var (name, bytes) in _turnScope.Attachments)
        {
            var row = existing.FirstOrDefault(
                a => string.Equals(a.Filename, name, StringComparison.OrdinalIgnoreCase));
            if (bytes.Length == 0 || bytes.Length > ConversationAttachment.MaxBytes)
            {
                // Not kept, and it replaced whatever was kept under its name: the old row goes too, so a later turn
                // never answers this name with the file it replaced.
                if (row is not null)
                {
                    _db.ConversationAttachments.Remove(row);
                    existing.Remove(row);
                }
                continue;
            }
            if (row is null)
            {
                row = new ConversationAttachment
                {
                    ConversationAttachmentId = Guid.NewGuid(),
                    ConversationId = conversationId,
                    Filename = name,
                    IsActive = true,
                    CreatedAt = now,
                };
                _db.ConversationAttachments.Add(row);
                existing.Add(row);
            }
            // The name as this turn registered it (a case-only re-attachment renames the row), so the persisted name,
            // the name the turn showed and the history note's name are one.
            row.Filename = name;
            row.Content = bytes;
            row.SizeBytes = bytes.Length;
            row.IsActive = true; // a row left soft-deleted by a conversation delete comes back on re-attach
            row.UpdatedAt = now;
        }

        var over = existing.Count - ConversationAttachment.MaxPerConversation;
        if (over > 0)
            _db.ConversationAttachments.RemoveRange(existing.OrderBy(a => a.UpdatedAt).Take(over));
    }

    private async Task SafeErrorAsync(IAgentEventSink sink, string message, string? code)
    {
        try { await sink.ErrorAsync(message, code, CancellationToken.None); }
        catch { /* client already gone */ }
    }

    private static List<StoredMessage> DeserializeMessages(string json)
    {
        try { return JsonSerializer.Deserialize<List<StoredMessage>>(json) ?? []; }
        catch { return []; }
    }

    private const int MaxAttachmentInlineBytes = 128 * 1024;

    // Registers the raw bytes of each attached file on the turn scope so parse_file can
    // reach them by filename (the only route into a binary like an xlsx), under the one
    // name the file is kept under (AttachmentNames.Normalize: trimmed, "attachment" for
    // a blank name). A file that cannot be decoded is listed with no bytes, and its name is
    // marked unreadable on the turn scope: it replaces any earlier file of that name, which
    // is then no longer readable either (the latest file of a name wins).
    private List<(string Name, byte[]? Bytes)> RegisterAttachments(IReadOnlyList<ChatAttachment>? attachments)
    {
        var entries = new List<(string Name, byte[]? Bytes)>();
        foreach (var att in attachments ?? [])
        {
            var name = AttachmentNames.Normalize(att.Filename);
            byte[]? bytes;
            try { bytes = Convert.FromBase64String(att.ContentBase64 ?? string.Empty); }
            catch (FormatException) { bytes = null; }
            if (bytes is not null) _turnScope.AddAttachment(name, bytes);
            else _turnScope.AddUnreadableAttachment(name);
            entries.Add((name, bytes));
        }
        return entries;
    }

    // The names the history note keeps for this turn's message: each file once, under the
    // name its bytes are registered (and persisted) under, which for a name attached twice
    // in one turn is the casing of the last one. A name whose latest file could not be
    // decoded is left out: it has no bytes anywhere, so replay must not offer it.
    private List<string> HistoryNames(List<(string Name, byte[]? Bytes)> attached) =>
        attached
            .Select(a => _turnScope.AttachmentNames.FirstOrDefault(
                n => string.Equals(n, a.Name, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // The shown name of a file, as a quoted literal: from the conversation's set when the
    // file is in it, else its own display form.
    private static string Shown(string name, IReadOnlyDictionary<string, string>? shownNames) =>
        AttachmentNames.Quote(shownNames is not null && shownNames.TryGetValue(name, out var shown)
            ? shown
            : AttachmentNames.Display(name));

    // The history note for an earlier message's files. Names in older rows may be
    // untrimmed: they are read through the same normalization the files were kept under.
    private static string AttachmentNote(IReadOnlyList<string> attachments, IReadOnlyDictionary<string, string>? shownNames)
    {
        var names = attachments.Select(AttachmentNames.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var kept = shownNames is null ? names : names.Where(shownNames.ContainsKey).ToList();
        var gone = names.Except(kept, StringComparer.OrdinalIgnoreCase).ToList();
        var note = new StringBuilder("\n[files attached to this message: ");
        if (kept.Count > 0)
            note.Append(string.Join(", ", kept.Select(n => Shown(n, shownNames))))
                .Append("; still readable via parse_file, e.g. {\"format\": \"xlsx\", \"attachment\": ")
                .Append(Shown(kept[0], shownNames)).Append('}');
        if (gone.Count > 0)
            note.Append(kept.Count > 0 ? "; " : string.Empty)
                .Append("no longer stored, not readable: ")
                .Append(string.Join(", ", gone.Select(n => AttachmentNames.Literal(n))));
        return note.Append(']').ToString();
    }

    // Inlines attached files into the user message so the agent can read them. Text is
    // included directly (capped); binary is pointed at parse_file rather than dumped. The
    // original message (without attachment content) is what gets persisted.
    //
    // An attached file is outside content: its text goes in fenced as untrusted data
    // (the user's own message before it stays as written), and its name, which the
    // sender chose too, is shown by its shown name (AttachmentNames.ShownNames) everywhere
    // it appears outside the fence, so it can neither forge the header nor a fence marker.
    private string ComposeUserMessage(
        string message, List<(string Name, byte[]? Bytes)> attached, IReadOnlyDictionary<string, string> shownNames)
    {
        if (attached.Count == 0) return message;

        var sb = new StringBuilder(message);
        foreach (var (name, bytes) in attached)
        {
            var quoted = Shown(name, shownNames);
            sb.Append("\n\n--- Attached file: ").Append(quoted).Append(" ---\n");
            if (bytes is null) { sb.Append("(could not decode this attachment)"); continue; }
            // A later attachment of this name could not be decoded and replaced this one, so parse_file refuses the
            // name: its content is not shown either.
            if (_turnScope.UnreadableAttachmentNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append("(replaced by a later attachment of the same name that could not be decoded; not readable)");
                continue;
            }

            // A NUL byte in the first block is a strong "not text" signal.
            var probe = bytes.AsSpan(0, Math.Min(bytes.Length, 8192));
            if (probe.IndexOf((byte)0) >= 0)
            {
                var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                var format = ext is "xlsx" or "pdf" or "docx" or "csv" or "json" ? ext : "xlsx";
                sb.Append($"(binary file, {bytes.Length} bytes. Read it with the ")
                  .Append($"parse_file tool: {{\"format\": \"{format}\", \"attachment\": {quoted}}}; ")
                  .Append("pick the format matching the file extension. Do not ask the user to paste ")
                  .Append("the content; the file is already available to parse_file.)");
                continue;
            }

            var take = Math.Min(bytes.Length, MaxAttachmentInlineBytes);
            // The text is already capped by bytes; the fence's own escaping of marker-like text adds a character per
            // marker, so its cap leaves room for that rather than cutting the end of what was taken.
            sb.Append(Enforcement.ResultScreening.Fence(Encoding.UTF8.GetString(bytes, 0, take), warn: false, maxChars: 2 * MaxAttachmentInlineBytes));
            if (bytes.Length > take)
                sb.Append($"\n(truncated; {bytes.Length} bytes total. parse_file with ")
                  .Append($"{{\"attachment\": {quoted}}} reads the whole file)");
        }
        return sb.ToString();
    }

    // A filename as the model reads it outside a fence: its display form as a quoted literal.
    internal static string AttachmentName(string name) => AttachmentNames.Literal(name);

    private static string Cap(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + $"\n…[truncated {s.Length - max} chars]";

    // `Attachments` carries filenames only (never content): enough for the UI to show
    // the paperclip chips after a reload and for the history note to name what was
    // attached. Null (absent in JSON) on assistant turns and on rows that predate it.
    //
    // `Tools` is what the server saw run during an assistant turn (see ToolRunRecord).
    // Null on user turns and on rows written before it existed; those get no record.
    internal sealed record StoredMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("attachments")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        List<string>? Attachments = null,
        [property: JsonPropertyName("tools")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        List<StoredToolCall>? Tools = null);
}

/// <summary>
/// One model call's token counts, from the "done" events its stream reports. Every
/// adapter reports a running total for the call, not a slice of it: Anthropic, Gemini
/// and Ollama once, at the end; an OpenAI-compatible server can send the same totals
/// twice (on the last content chunk and again in a usage-only chunk) or a growing total
/// on every chunk. So each count is the largest one seen, never the sum: adding them
/// up counted such a call twice or more. <see cref="Add"/> returns how much each count
/// grew, so a caller can keep running totals as reports arrive and lose nothing when a
/// call ends early.
/// </summary>
internal sealed class CallUsage
{
    public int Input { get; private set; }
    public int Output { get; private set; }
    public int CacheRead { get; private set; }
    public int CacheWrite { get; private set; }

    public (int Input, int Output, int CacheRead, int CacheWrite) Add(ChatStreamEvent evt)
    {
        var before = (Input, Output, CacheRead, CacheWrite);
        if (evt.InputTokens is int i) Input = Math.Max(Input, i);
        if (evt.OutputTokens is int o) Output = Math.Max(Output, o);
        if (evt.CacheReadTokens is int r) CacheRead = Math.Max(CacheRead, r);
        if (evt.CacheWriteTokens is int w) CacheWrite = Math.Max(CacheWrite, w);
        return (Input - before.Input, Output - before.Output, CacheRead - before.CacheRead, CacheWrite - before.CacheWrite);
    }
}
