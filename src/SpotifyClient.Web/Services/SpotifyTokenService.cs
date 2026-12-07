using System.Security.Cryptography;
using SpotifyClient.Web.Data;

namespace SpotifyClient.Web.Services;

/// <summary>Thrown when Spotify no longer accepts a session; the session has been revoked.</summary>
public sealed class SpotifySessionEndedException() : Exception("Spotify access for this session has ended.");

/// <summary>
/// Hands out a valid Spotify access token for a session, refreshing it with the
/// encrypted refresh token when needed. The refresh token never leaves the server.
/// </summary>
public sealed class SpotifyTokenService(
    AccessTokenCache cache,
    SpotifyAuthClient spotify,
    SessionService sessions,
    AuditLog audit,
    AppDbContext db,
    IHttpContextAccessor httpContextAccessor)
{
    public async Task<AccessTokenCache.Result> GetAsync(UserSession session, CancellationToken ct, bool forceRefresh = false)
    {
        if (forceRefresh) cache.Remove(session.Id);

        try
        {
            return await cache.GetAsync(session.Id, async () =>
            {
                var refreshToken = sessions.UnprotectRefreshToken(session.EncryptedRefreshToken);
                var fresh = await spotify.RefreshAsync(refreshToken, ct);
                // Spotify may rotate the refresh token; keep the newest one, encrypted.
                if (!string.IsNullOrEmpty(fresh.RefreshToken))
                {
                    session.EncryptedRefreshToken = sessions.ProtectRefreshToken(fresh.RefreshToken);
                }
                if (!string.IsNullOrEmpty(fresh.Scope)) session.GrantedScopes = fresh.Scope;
                await db.SaveChangesAsync(ct);
                return fresh;
            });
        }
        catch (Exception ex) when (ex is CryptographicException ||
                                   ex is SpotifyAuthException { Error: "invalid_grant" })
        {
            // The user removed the app at spotify.com/account/apps, or the stored
            // token can no longer be decrypted. Either way this session is over.
            sessions.Revoke(session, "Spotify access ended");
            cache.Remove(session.Id);
            if (httpContextAccessor.HttpContext is { } http)
            {
                audit.Record(http, AuditTypes.SpotifyAccessLost, session.UserId, session.Id,
                    "Spotify no longer accepts this session's access (it may have been removed in your Spotify account settings).",
                    AuditSeverity.Warning);
                SessionService.ClearCookie(http);
            }
            await db.SaveChangesAsync(ct);
            throw new SpotifySessionEndedException();
        }
    }
}
