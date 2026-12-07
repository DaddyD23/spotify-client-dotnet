namespace SpotifyClient.Web.Auth;

public static class RateLimitPolicies
{
    /// <summary>Stricter limit for the login flow.</summary>
    public const string Auth = "auth";
}

public static class SecurityHeaders
{
    // Content Security Policy: scripts only from this site and Spotify's official
    // player, connections only to this site and Spotify, no inline scripts or
    // styles, and the site can't be framed (clickjacking).
    private static readonly string Csp = string.Join("; ",
        "default-src 'self'",
        "script-src 'self' https://sdk.scdn.co",
        "frame-src https://sdk.scdn.co",
        "style-src 'self'",
        "img-src 'self' data: https://*.scdn.co https://*.spotifycdn.com",
        "media-src 'self' blob: https://*.scdn.co https://*.spotifycdn.com",
        "connect-src 'self' https://*.spotify.com wss://*.spotify.com https://*.scdn.co https://*.spotifycdn.com",
        "object-src 'none'",
        "base-uri 'self'",
        "form-action 'self'",
        "frame-ancestors 'none'");

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = Csp;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            if (!context.Request.Path.StartsWithSegments("/css") && !context.Request.Path.StartsWithSegments("/js"))
            {
                headers.CacheControl = "no-store"; // pages and API responses hold personal data
            }
            await next();
        });
}
