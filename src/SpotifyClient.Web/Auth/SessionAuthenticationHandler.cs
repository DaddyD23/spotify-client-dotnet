using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Auth;

/// <summary>
/// Plugs the app's own server-side sessions into ASP.NET Core authentication,
/// so controllers can simply use [Authorize] and User.Identity.
/// </summary>
public sealed class SessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SessionService sessions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "SpotifySession";
    public const string SpotifyUserIdClaim = "spotify_user_id";
    public const string SessionIdClaim = "session_id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var session = await sessions.GetCurrentAsync(Context, Context.RequestAborted);
        if (session is null) return AuthenticateResult.NoResult();

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, session.UserId.ToString()),
            new Claim(ClaimTypes.Name, session.User.DisplayName ?? session.User.SpotifyUserId),
            new Claim(SpotifyUserIdClaim, session.User.SpotifyUserId),
            new Claim(SessionIdClaim, session.Id.ToString()),
        ], SchemeName);

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    /// <summary>Pages redirect to the login page; background requests get a plain 401.</summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Request.IsBackgroundRequest())
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        var returnUrl = Request.PathBase + Request.Path + Request.QueryString;
        Response.Redirect($"/account/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        return Task.CompletedTask;
    }
}

public static class HttpRequestExtensions
{
    /// <summary>True for fetch() calls from the app's own scripts (they send this header).</summary>
    public static bool IsBackgroundRequest(this HttpRequest request) =>
        request.Path.StartsWithSegments("/api") ||
        string.Equals(request.Headers["X-Requested-With"], "fetch", StringComparison.Ordinal);

    /// <summary>True when a script asked for JSON instead of a page (e.g. "add to queue").</summary>
    public static bool WantsJson(this HttpRequest request) =>
        request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
}

public static class SessionHttpContextExtensions
{
    /// <summary>The signed-in user's session (set during authentication).</summary>
    public static UserSession CurrentSession(this HttpContext http) => SessionService.Current(http);
}
