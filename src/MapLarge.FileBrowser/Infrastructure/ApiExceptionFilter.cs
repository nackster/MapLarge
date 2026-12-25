using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;

namespace MapLarge.FileBrowser.Infrastructure;

/// <summary>
/// Turns expected exceptions into an HTTP status with an RFC 7807 "problem+json" body
/// ({ "status": 404, "title": "Not Found", "detail": "Folder 'x' was not found." }).
/// Anything unexpected is left alone and becomes a 500 from the framework.
/// </summary>
public sealed class ApiExceptionFilter(ILogger<ApiExceptionFilter> logger) : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var error = context.Exception is OperationCanceledException
            ? new ApiException(StatusCodes.Status499ClientClosedRequest, "The request was cancelled.")
            : ApiException.From(context.Exception);
        if (error is null) return;

        // The log keeps the original message; the client gets the safe one.
        logger.LogDebug("{Method} {Path} -> {Status}: {Message}",
            context.HttpContext.Request.Method, context.HttpContext.Request.Path, error.StatusCode, context.Exception.Message);

        context.Result = new ObjectResult(new ProblemDetails
        {
            Status = error.StatusCode,
            Title = ReasonPhrases.GetReasonPhrase(error.StatusCode),
            Detail = error.Message,
        })
        {
            StatusCode = error.StatusCode,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }
}
