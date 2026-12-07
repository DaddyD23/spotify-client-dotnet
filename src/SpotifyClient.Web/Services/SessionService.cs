using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using SpotifyClient.Web.Data;

namespace SpotifyClient.Web.Services;

/// <summary>
/// Server-side sessions. The browser holds a random 256-bit value in an HttpOnly
/// cookie; the database holds only its SHA-256 hash and the user's encrypted
/// Spotify refresh token.
/// </summary>
public sealed class SessionService(
    AppDbContext db,
    AuditLog audit,
    IDataProtectionProvider dataProtection,
    TimeProvider time)
{
    public const string CookieName = "sc_session";

    /// <summary>Signed out after a week without use.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromDays(7);

    /// <summary>Signed out after 30 days regardless of use.</summary>
    public static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromDays(30);

    private const string HttpItemKey = "sc.session";

    private readonly IDataProtector _refreshTokenProtector =
        dataProtection.CreateProtector("SpotifyClient.RefreshToken.v1");

    public string ProtectRefreshToken(string refreshToken) => _refreshTokenProtector.Protect(refreshToken);

    public string UnprotectRefreshToken(string encrypted) => _refreshTokenProtector.Unprotect(encrypted);

    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public async Task<(UserSession Session, string CookieValue)> CreateAsync(
        AppUser user, string refreshToken, string scopes, HttpContext http, CancellationToken ct)
    {
        var cookieValue = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            User = user,
            TokenHash = HashToken(cookieValue),
            EncryptedRefreshToken = ProtectRefreshToken(refreshToken),
            GrantedScopes = scopes,
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now + AbsoluteLifetime,
            IpAddress = RequestInfo.IpAddress(http),
            UserAgent = RequestInfo.UserAgent(http),
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(ct);
        return (session, cookieValue);
    }

    /// <summary>The valid session for this request, or null. Records use of revoked sessions.</summary>
    public async Task<UserSession?> GetCurrentAsync(HttpContext http, CancellationToken ct, bool recordRevokedUse = true)
    {
        if (http.Items.TryGetValue(HttpItemKey, out var existing)) return existing as UserSession;

        if (!http.Request.Cookies.TryGetValue(CookieName, out var cookie) ||
            string.IsNullOrEmpty(cookie) || cookie.Length > 64)
        {
            return null;
        }

        var hash = HashToken(cookie);
        var session = await db.Sessions.Include(s => s.User).SingleOrDefaultAsync(s => s.TokenHash == hash, ct);
        if (session is null) return null;

        var now = time.GetUtcNow();
        if (session.RevokedAt is not null)
        {
            if (!recordRevokedUse) return null;
            // A cookie for a session that was signed out is still being used. That's
            // expected for a tab left open, but it's also what a stolen cookie looks like.
            // Logged at most once per 10 minutes per session, so a script replaying the
            // cookie can't flood the log.
            var recent = now.AddMinutes(-10);
            var alreadyLogged = await db.AuditEvents.AnyAsync(e =>
                e.SessionId == session.Id && e.Type == AuditTypes.RevokedSessionUsed && e.CreatedAt > recent, ct);
            if (!alreadyLogged)
            {
                audit.Record(http, AuditTypes.RevokedSessionUsed, session.UserId, session.Id,
                    $"Blocked a request from a signed-out session ({RequestInfo.DescribeBrowser(RequestInfo.UserAgent(http))}).",
                    AuditSeverity.Warning);
                await db.SaveChangesAsync(ct);
            }
            return null;
        }

        if (now >= session.ExpiresAt || now - session.LastSeenAt > IdleTimeout) return null;

        // Don't write to the database on every request.
        if (now - session.LastSeenAt > TimeSpan.FromMinutes(1))
        {
            session.LastSeenAt = now;
            await db.SaveChangesAsync(ct);
        }

        http.Items[HttpItemKey] = session;
        return session;
    }

    public static UserSession Current(HttpContext http) =>
        http.Items.TryGetValue(HttpItemKey, out var value) && value is UserSession session
            ? session
            : throw new InvalidOperationException("No session. Is the controller missing [Authorize]?");

    public void Revoke(UserSession session, string reason)
    {
        session.RevokedAt ??= time.GetUtcNow();
        session.RevokedReason ??= reason;
    }

    public static void WriteCookie(HttpContext http, string value, DateTimeOffset expires) =>
        http.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,                    // JavaScript can't read it (XSS can't steal it)
            // Lax: sent when you follow a link to the site (so you land signed in,
            // including right after Spotify's login redirect), but never with
            // cross-site POSTs. Every form and POST also needs an antiforgery token.
            SameSite = SameSiteMode.Lax,
            Secure = http.Request.IsHttps,      // HTTPS-only whenever the site runs on HTTPS
            Path = "/",
            Expires = expires,
            IsEssential = true,
        });

    public static void ClearCookie(HttpContext http) =>
        http.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = http.Request.IsHttps,
            Path = "/",
        });
}
