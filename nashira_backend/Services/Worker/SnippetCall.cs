using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Secrets;
using nashira_backend.Services.Net;

namespace nashira_backend.Services.Worker;

// How a handler is called on behalf of a step: the one wrapper a workflow run (SnippetNodeExecutor) and the action
// test bench (IntegrationActionController.Test) share, so both meet the same contract.
//  - Every secret the handler resolves is tracked (SecretResolutionScope); when one was, or the step asked for it
//    (redact_output), the result is withheld (StepOutputPrivacy.Withhold): host-decided codes only, no payload.
//  - A ForbiddenException (a denied secret lookup, a credential used outside its allowed hosts) is an authorization
//    decision: a structured, non-retryable failure that keeps the exception's code.
//  - The caller stopping (its token cancelled) is cancellation, whatever the handler threw as it stopped (a denial
//    included): not a failed step, and nothing of the exception that raced it is logged or carried.
//  - Any other exception is a handler bug: a failed result, with nothing of it shown or logged in detail when the
//    output is withheld. Its message is shown only where the caller asks for it (exposeExceptionMessage); otherwise
//    the result carries fixed text and the exception goes to the log alone.
internal static class SnippetCall
{
    /// <summary>The error a handler bug reports when its exception's message is not shown.</summary>
    public const string HandlerFailed = "handler failed";

    public static async Task<SnippetResult> RunAsync(
        SnippetRequest request, Func<SnippetRequest, CancellationToken, Task<SnippetResult>> execute,
        bool redactOutput, bool exposeExceptionMessage, ILogger logger, CancellationToken ct)
    {
        using var secrets = new SecretResolutionScope();
        try
        {
            var result = await execute(request, ct);
            return redactOutput || secrets.HasResolvedMaterial ? StepOutputPrivacy.Withhold(result) : result;
        }
        catch (Exception ex) when (CallerCancellation.Applies(ct))
        {
            // The caller stopped waiting: cancellation, not a failed step to record or a handler bug to log. First, so a
            // denial that races the caller stopping is cancellation too.
            CallerCancellation.Throw(ex, ct);
            throw;
        }
        catch (ForbiddenException ex)
        {
            // Permission failures stop the step and are not retryable. Preserve
            // the resolver's code rather than reporting an unexpected handler bug.
            var result = SnippetResult.Fail(ex.Message, ex.Code);
            return redactOutput || secrets.HasResolvedMaterial ? StepOutputPrivacy.Withhold(result) : result;
        }
        catch (Exception ex)
        {
            // A handler that throws is a bug in the handler, not a workflow failure
            // the author can act on — but the run still has to end, so it becomes a
            // failed step.
            if (secrets.HasResolvedMaterial || redactOutput)
            {
                // The type only: the message and stack may carry what the step was told to withhold.
                logger.LogWarning(
                    "workflow.node.handler_threw node={Node} type={Type} exception={ExceptionType} detail=withheld",
                    request.NodeId, request.SnippetType, ex.GetType().Name);
                return StepOutputPrivacy.Withhold(SnippetResult.Fail(HandlerFailed, "exception"));
            }
            logger.LogError(ex, "workflow.node.handler_threw node={Node} type={Type}", request.NodeId, request.SnippetType);
            return SnippetResult.Fail(exposeExceptionMessage ? ex.Message : HandlerFailed, "exception");
        }
    }
}
