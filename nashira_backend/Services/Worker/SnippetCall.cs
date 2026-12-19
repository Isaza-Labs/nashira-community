using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Secrets;

namespace nashira_backend.Services.Worker;

// How a handler is called on behalf of a step: the one wrapper a workflow run (SnippetNodeExecutor) and the action
// test bench (IntegrationActionController.Test) share, so both meet the same contract.
//  - Every secret the handler resolves is tracked (SecretResolutionScope); when one was, or the step asked for it
//    (redact_output), the result is withheld (StepOutputPrivacy.Withhold): host-decided codes only, no payload.
//  - A ForbiddenException (a denied secret lookup, a credential used outside its allowed hosts) is an authorization
//    decision: a structured, non-retryable failure that keeps the exception's code.
//  - Any other exception is a handler bug: a failed result, with nothing of it shown or logged in detail when the
//    output is withheld.
public static class SnippetCall
{
    public static async Task<SnippetResult> RunAsync(
        SnippetRequest request, Func<SnippetRequest, CancellationToken, Task<SnippetResult>> execute,
        bool redactOutput, ILogger logger, CancellationToken ct)
    {
        using var secrets = new SecretResolutionScope();
        try
        {
            var result = await execute(request, ct);
            return redactOutput || secrets.HasResolvedMaterial ? StepOutputPrivacy.Withhold(result) : result;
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
            // failed step with the message attached.
            if (secrets.HasResolvedMaterial || redactOutput)
            {
                // The type only: the message and stack may carry what the step was told to withhold.
                logger.LogWarning(
                    "workflow.node.handler_threw node={Node} type={Type} exception={ExceptionType} detail=withheld",
                    request.NodeId, request.SnippetType, ex.GetType().Name);
                return StepOutputPrivacy.Withhold(SnippetResult.Fail("handler failed", "exception"));
            }
            logger.LogError(ex, "workflow.node.handler_threw node={Node} type={Type}", request.NodeId, request.SnippetType);
            return SnippetResult.Fail(ex.Message, "exception");
        }
    }
}
