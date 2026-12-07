using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using SpotifyClient.Web.Auth;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Models;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Controllers;

/// <summary>
/// "Backend for Frontend" login: the server runs the OAuth flow with Spotify,
/// keeps the refresh token, and gives the browser only a session cookie.
/// </summary>
public sealed class AccountController(
    SpotifyAuthClient spotify,
    SessionService sessions,
    AccessTokenCache tokenCache,
    AuditLog audit,
    AppDbContext db,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    ILogger<AccountController> logger) : Controller
{
    private const string OAuthCookie = "sc_oauth";
    private static readonly TimeSpan OAuthCookieLifetime = TimeSpan.FromMinutes(10);

    private static readonly Dictionary<string, string> LoginErrors = new()
    {
        ["cancelled"] = "Login was cancelled.",
        ["expired"] = "The login took too long or was started in another browser. Please try again.",
        ["state_mismatch"] = "That login response didn't match this browser, so it was blocked. Please try again.",
        ["exchange_failed"] = "Spotify didn't accept the login. Check the app's Client ID and secret.",
        ["spotify_error"] = "Spotify reported an error during login. Please try again.",
        ["spotify_access_ended"] = "Spotify access for your session ended. Please log in again.",
    };

    private ITimeLimitedDataProtector OAuthProtector =>
        dataProtection.CreateProtector("SpotifyClient.OAuthState.v1").ToTimeLimitedDataProtector();

    [AllowAnonymous]
    [HttpGet]
    public IActionResult Login(string? returnUrl, string? error, bool signedOut = false)
    {
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect(SafeReturnUrl(returnUrl));
        var message = error is not null ? LoginErrors.GetValueOrDefault(error, "Login failed. Please try again.") : null;
        return View(new LoginViewModel(returnUrl, message, signedOut));
    }

    /// <summary>Step 1: send the browser to Spotify's login page.</summary>
    [AllowAnonymous]
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public IActionResult Start(string? returnUrl)
    {
        var state = RandomUrlSafe(16);
        var verifier = RandomUrlSafe(64); // 86 characters; PKCE allows 43-128
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        // State, PKCE verifier and where to go afterwards, in an encrypted and
        // signed 10-minute cookie. SameSite=Lax because Spotify's redirect back
        // is a cross-site navigation, which Strict cookies wouldn't survive.
        var payload = string.Join('|', state, verifier, SafeReturnUrl(returnUrl));
        Response.Cookies.Append(OAuthCookie, OAuthProtector.Protect(payload, OAuthCookieLifetime), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = Request.IsHttps,
            Path = "/account",
            MaxAge = OAuthCookieLifetime,
            IsEssential = true,
        });

        return Redirect(spotify.BuildAuthorizeUrl(state, challenge));
    }

    /// <summary>Step 2: Spotify sends the browser back here with a one-time code.</summary>
    [AllowAnonymous]
    [HttpGet]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Callback(string? code, string? state, string? error, CancellationToken ct)
    {
        IActionResult Fail(string reason) => RedirectToAction(nameof(Login), new { error = reason });

        Response.Cookies.Delete(OAuthCookie, new CookieOptions { Path = "/account" });
        if (error is not null) return Fail(error == "access_denied" ? "cancelled" : "spotify_error");

        string? expectedState = null, verifier = null, returnUrl = "/";
        if (Request.Cookies.TryGetValue(OAuthCookie, out var protectedValue))
        {
            try
            {
                var parts = OAuthProtector.Unprotect(protectedValue).Split('|', 3);
                if (parts.Length == 3) (expectedState, verifier, returnUrl) = (parts[0], parts[1], parts[2]);
            }
            catch (CryptographicException)
            {
                // Expired or tampered with.
            }
        }
        if (expectedState is null || verifier is null) return Fail("expired");

        // The state must match the one set in this browser, or this is a login
        // the browser never started (login CSRF). Compared in constant time.
        if (code is null || state is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(state), Encoding.ASCII.GetBytes(expectedState)))
        {
            audit.Record(HttpContext, AuditTypes.LoginFailed, null, null,
                "Login response did not match this browser's login attempt.", AuditSeverity.Warning);
            await db.SaveChangesAsync(ct);
            return Fail("state_mismatch");
        }

        SpotifyTokens tokens;
        SpotifyProfile profile;
        try
        {
            tokens = await spotify.ExchangeCodeAsync(code, verifier, ct);
            profile = await spotify.GetProfileAsync(tokens.AccessToken, ct);
        }
        catch (Exception ex) when (ex is SpotifyAuthException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Spotify login exchange failed");
            return Fail("exchange_failed");
        }
        if (string.IsNullOrEmpty(tokens.RefreshToken)) return Fail("exchange_failed");

        var now = time.GetUtcNow();
        var userAgent = RequestInfo.UserAgent(HttpContext);
        var user = await db.Users.SingleOrDefaultAsync(u => u.SpotifyUserId == profile.Id, ct);
        var isNewUser = user is null;
        user ??= db.Users.Add(new AppUser { SpotifyUserId = profile.Id, CreatedAt = now }).Entity;
        user.DisplayName = profile.DisplayName;
        user.LastLoginAt = now;

        // "New device" = a browser this account has never signed in from before.
        var userId = user.Id;
        var knownBrowser = !isNewUser &&
            await db.Sessions.AnyAsync(s => s.UserId == userId && s.UserAgent == userAgent, ct);

        var (session, cookieValue) = await sessions.CreateAsync(user, tokens.RefreshToken, tokens.Scope, HttpContext, ct);
        tokenCache.Set(session.Id, tokens);

        audit.Record(HttpContext, AuditTypes.Login, user.Id, session.Id,
            isNewUser ? "First sign-in. Welcome!" : $"Signed in with {RequestInfo.DescribeBrowser(userAgent)}.");
        if (!isNewUser && !knownBrowser)
        {
            audit.Record(HttpContext, AuditTypes.NewDevice, user.Id, session.Id,
                $"Sign-in from a browser this account hasn't used before: {RequestInfo.DescribeBrowser(userAgent)}, " +
                $"{RequestInfo.DescribeLocation(RequestInfo.IpAddress(HttpContext))}. If this wasn't you, sign it out below.",
                AuditSeverity.Warning);
        }
        await db.SaveChangesAsync(ct);

        SessionService.WriteCookie(HttpContext, cookieValue, session.ExpiresAt);
        return LocalRedirect(SafeReturnUrl(returnUrl));
    }

    [HttpPost]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var session = HttpContext.CurrentSession();
        sessions.Revoke(session, "Signed out");
        tokenCache.Remove(session.Id);
        audit.Record(HttpContext, AuditTypes.Logout, session.UserId, session.Id, "Signed out.");
        await db.SaveChangesAsync(ct);

        SessionService.ClearCookie(HttpContext);
        return RedirectToAction(nameof(Login), new { signedOut = true });
    }

    private static string RandomUrlSafe(int bytes) => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>Only ever redirect within this site (prevents open-redirect attacks).</summary>
    private string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) && !returnUrl.StartsWith("/account", StringComparison.OrdinalIgnoreCase)
            ? returnUrl
            : "/";
}
