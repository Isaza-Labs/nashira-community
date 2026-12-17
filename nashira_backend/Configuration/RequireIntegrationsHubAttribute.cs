using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace nashira_backend.Configuration;

/// <summary>
/// Answers 404 for every route it covers while <c>Integrations:Hub</c> is off, before the request body
/// is read or bound: it runs after the module gate (order 0) and before <see cref="BoundedRequestBodyAttribute"/>
/// (order 10) and model binding, so a disabled feature does not reveal itself through a 413 or a 400,
/// and does not buffer or parse a body it will never use.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireIntegrationsHubAttribute : Attribute, IAsyncResourceFilter, IOrderedFilter
{
    public int Order => 5;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var options = context.HttpContext.RequestServices.GetService(typeof(IntegrationsOptions)) as IntegrationsOptions;
        if (options is not { Hub: true })
        {
            context.Result = new ObjectResult(new
            {
                type = "https://httpstatuses.io/404",
                title = "not_found",
                status = StatusCodes.Status404NotFound,
                detail = "not found",
                error = "not found",
                code = "not_found",
            })
            {
                StatusCode = StatusCodes.Status404NotFound,
                ContentTypes = { "application/problem+json" },
            };
            return;
        }
        await next();
    }
}
