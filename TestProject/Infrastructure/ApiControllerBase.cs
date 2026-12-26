using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace TestProject.Infrastructure;

/// <summary>
/// Runs an action and turns expected failures into an HTTP status with an RFC 7807 "problem+json" body
/// ({ "status": 404, "title": "Not Found", "detail": "Folder 'x' was not found." }).
/// Anything unexpected is left alone and becomes a 500 from the framework.
///
/// This could be an MVC exception filter, but Visual Studio pauses the whole app whenever an exception
/// leaves our own code, even if a filter would handle it. So it is caught here.
/// </summary>
public abstract class ApiControllerBase(ILogger logger) : ControllerBase {
    protected ActionResult<T> Run<T>(Func<T> action) {
        try {
            return new ActionResult<T>(action());
        } catch (Exception ex) when (ApiException.From(ex) is { } error) {
            return Failure(ex, error);
        }
    }

    protected async Task<ActionResult<T>> RunAsync<T>(Func<Task<T>> action) {
        try {
            return new ActionResult<T>(await action());
        } catch (Exception ex) when (ApiException.From(ex) is { } error) {
            return Failure(ex, error);
        }
    }

    private ObjectResult Failure(Exception original, ApiException error) {
        // The log keeps the original message; the client gets the safe one.
        logger.LogDebug("{Method} {Path} -> {Status}: {Message}", Request.Method, Request.Path, error.StatusCode, original.Message);
        return Problem(error.Message, statusCode: error.StatusCode, title: ReasonPhrases.GetReasonPhrase(error.StatusCode));
    }
}
