namespace MapLarge.FileBrowser.Infrastructure;

/// <summary>
/// Runs first on every request. Blocks calls made by other websites and adds the security headers.
///
/// The app has no login, so without this check any page open in the user's browser could silently post
/// files to it. Browsers add an Origin header to such calls and a page cannot fake it.
/// (AllowedHosts in appsettings.json covers the related trick of pointing a foreign name at this server.)
/// </summary>
public sealed class SecurityMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'"; // only our own scripts; no embedding
        headers.XContentTypeOptions = "nosniff";

        // Keep a copy but ask if it is still current (304 if so). Otherwise browsers guess, and can keep
        // running old JavaScript after an update.
        headers.CacheControl = "no-cache";

        if (IsFromAnotherSite(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        return next(context);
    }

    private static bool IsFromAnotherSite(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0) return false; // normal navigation, or not a browser

        return !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || !uri.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
