namespace MapLarge.FileBrowser.Infrastructure;

/// <summary>
/// An expected, user-facing failure (bad input, missing file, name clash) that carries its HTTP status.
/// Services throw it; <see cref="ApiExceptionFilter"/> turns it into a ProblemDetails JSON response,
/// so services stay free of HTTP types and controllers stay free of try/catch.
/// </summary>
public sealed class ApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static ApiException BadRequest(string message) => new(StatusCodes.Status400BadRequest, message);
    public static ApiException NotFound(string message) => new(StatusCodes.Status404NotFound, message);
    public static ApiException Conflict(string message) => new(StatusCodes.Status409Conflict, message);
}
