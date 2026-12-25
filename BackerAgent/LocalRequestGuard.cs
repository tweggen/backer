using Microsoft.Extensions.Primitives;

namespace BackerAgent;

/// <summary>
/// The agent listens on loopback only, but the browser on this computer can
/// reach that as well, on behalf of any web page. Refuses what such a page can
/// send: a host name that is not this computer (a foreign domain that resolves
/// to 127.0.0.1), and the origin of another site. The control apps send no
/// origin.
/// </summary>
public static class LocalRequestGuard
{
    /// <summary>Where the browser comes back to after an OAuth2 login.</summary>
    public const int OAuth2ReturnPort = 53682;

    public static IApplicationBuilder UseLocalRequestGuard(this IApplicationBuilder app)
        => app.Use(async (context, next) =>
        {
            if (!_isAllowed(context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });


    private static bool _isAllowed(HttpRequest request)
    {
        if (request.Host.Host.ToLowerInvariant() is not ("localhost" or "127.0.0.1" or "[::1]"))
        {
            return false;
        }

        // The provider's page sends the browser here, and it may name its origin.
        if (HttpMethods.IsGet(request.Method) && request.Path == "/" && request.Host.Port == OAuth2ReturnPort)
        {
            return true;
        }

        return StringValues.IsNullOrEmpty(request.Headers.Origin)
               || string.Equals(request.Headers.Origin, $"{request.Scheme}://{request.Host}",
                   StringComparison.OrdinalIgnoreCase);
    }
}
