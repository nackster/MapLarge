namespace TestProject.Infrastructure;

/// <summary>
/// An expected, user-facing failure (bad input, missing file, name clash) that carries its HTTP status.
/// Services throw it; <see cref="ApiControllerBase"/> turns it into a ProblemDetails JSON response,
/// so services stay free of HTTP types and controllers stay free of try/catch.
/// </summary>
public sealed class ApiException(int statusCode, string message) : Exception(message) {
    public int StatusCode { get; } = statusCode;

    public static ApiException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);
    public static ApiException NotFound(string message) => new(StatusCodes.Status404NotFound, message);
    public static ApiException Conflict(string message) => new(StatusCodes.Status409Conflict, message);

    /// <summary>
    /// Translates an expected failure into a user-facing one; null means unexpected (a bug).
    /// System messages are replaced because they can contain full server paths ("Access to C:\Users\... denied").
    /// </summary>
    public static ApiException? From(Exception exception) => exception switch {
        ApiException api => api,
        OperationCanceledException => new(StatusCodes.Status499ClientClosedRequest, "The request was cancelled."),
        BadHttpRequestException request => new(request.StatusCode, request.Message), // e.g. 413; is an IOException, so must come first
        FileNotFoundException or DirectoryNotFoundException => NotFound("The file or folder no longer exists."),
        UnauthorizedAccessException => new(StatusCodes.Status403Forbidden, "Access denied. The item may be read-only or protected."),
        IOException => Conflict("The disk operation failed. The item may be in use, or the disk may be full."),
        ArgumentException => BadRequest("The path is not valid."),
        _ => null,
    };
}
