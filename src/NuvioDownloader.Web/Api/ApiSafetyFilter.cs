using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using NuvioDownloader.Core.Storage;

namespace NuvioDownloader.Web.Api;

public sealed class ApiSafetyFilter(IAntiforgery antiforgery, ILogger<ApiSafetyFilter> logger) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!http.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await next();
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            if (!http.Request.IsHttps)
            {
                context.Result = new StatusCodeResult(StatusCodes.Status426UpgradeRequired);
                return;
            }

            try { await antiforgery.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException)
            {
                context.Result = new ObjectResult(new ProblemDetails { Status = 400, Title = "A valid antiforgery token is required." }) { StatusCode = 400 };
                return;
            }
        }

        var executed = await next();
        if (executed.Exception is null || executed.ExceptionHandled) return;
        var exception = executed.Exception;
        if (exception is OperationCanceledException && http.RequestAborted.IsCancellationRequested) return;

        executed.ExceptionHandled = true;
        executed.Result = exception switch
        {
            ArgumentException => Problem(400, "Invalid request"),
            KeyNotFoundException => Problem(404, "Not found"),
            StorageUnavailableException => Problem(503, "Storage unavailable"),
            IOException => Problem(503, "Persistent state unavailable"),
            InvalidOperationException => Problem(409, "Operation unavailable"),
            _ => HandleUnexpected(http)
        };
    }

    private ObjectResult HandleUnexpected(HttpContext http)
    {
        logger.LogError("Management API request failed. TraceId={TraceId}", http.TraceIdentifier);
        return Problem(500, "The request could not be completed.", http.TraceIdentifier);
    }

    private static ObjectResult Problem(int status, string title, string? traceId = null)
    {
        var details = new ProblemDetails { Status = status, Title = title };
        if (traceId is not null) details.Extensions["traceId"] = traceId;
        return new ObjectResult(details) { StatusCode = status };
    }
}
