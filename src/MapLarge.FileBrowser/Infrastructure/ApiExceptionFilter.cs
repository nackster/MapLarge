using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MapLarge.FileBrowser.Infrastructure;

/// <summary>
/// Maps known exceptions to HTTP status codes with an RFC 7807 "problem+json" body
/// ({ "status": 404, "title": "Not Found", "detail": "Folder 'x' was not found." }).
/// Anything unexpected is left alone and becomes a 500 from the framework.
/// </summary>
public sealed class ApiExceptionFilter(ILogger<ApiExceptionFilter> logger) : IExceptionFilter
{
    /// <summary>Non-standard code (nginx convention) for "the client went away before we answered".</summary>
    private const int ClientClosedRequest = 499;

    public void OnException(ExceptionContext context)
    {
        var exception = context.Exception;
        var status = exception switch
        {
            ApiException api => api.StatusCode,
            BadHttpRequestException badRequest => badRequest.StatusCode, // e.g. 413 body too large (it is an IOException, so must come first)
            OperationCanceledException => ClientClosedRequest,
            FileNotFoundException or DirectoryNotFoundException => StatusCodes.Status404NotFound,
            UnauthorizedAccessException => StatusCodes.Status403Forbidden,
            ArgumentException => StatusCodes.Status400BadRequest,
            IOException => StatusCodes.Status409Conflict, // file in use, already exists, ...
            _ => 0,
        };
        if (status == 0) return;

        logger.LogDebug("{Method} {Path} -> {Status}: {Message}",
            context.HttpContext.Request.Method, context.HttpContext.Request.Path, status, exception.Message);

        var problem = new ProblemDetails
        {
            Status = status,
            Title = ReasonPhrase(status),
            Detail = exception.Message,
        };
        context.Result = new ObjectResult(problem)
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }

    private static string ReasonPhrase(int status) => status switch
    {
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        ClientClosedRequest => "Client Closed Request",
        _ => "Error",
    };
}
