using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Models;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Controllers;

/// <summary>The Security center: your sessions, your security log, and your data.</summary>
public sealed class SecurityController(
    AppDbContext db,
    SessionService sessions,
    AccessTokenCache tokenCache,
    AuditLog audit,
    TimeProvider time) : AppController
{
    private const int EventsPageSize = 25;

    public static readonly ScopeInfo[] Scopes =
    [
        new("user-read-playback-state", "See what is playing, on which device, and what is queued."),
        new("user-read-currently-playing", "Show the current track and album art."),
        new("user-modify-playback-state", "Play, pause, seek, skip, change volume and add to the queue."),
        new("streaming", "Play music directly in this browser tab."),
        new("user-read-email", "Required by Spotify's in-browser player. Never displayed or stored."),
        new("user-read-private", "Required by Spotify's in-browser player. Never displayed or stored."),
        new("playlist-read-private", "List your playlists, including private ones."),
        new("playlist-modify-private", "Create private playlists and add or remove songs in them."),
        new("playlist-modify-public", "Add or remove songs in your public playlists."),
    ];

    private IQueryable<UserSession> ActiveSessions(int userId, DateTimeOffset now)
    {
        var idleCutoff = now - SessionService.IdleTimeout;
        return db.Sessions.Where(s =>
            s.UserId == userId && s.RevokedAt == null && s.ExpiresAt > now && s.LastSeenAt > idleCutoff);
    }

    [HttpGet]
    public async Task<IActionResult> Index(long? before, CancellationToken ct)
    {
        ViewData["Title"] = "Security";
        var current = CurrentSession;
        var now = time.GetUtcNow();
        var weekAgo = now.AddDays(-7);

        var sessionRows = await ActiveSessions(current.UserId, now)
            .AsNoTracking()
            .OrderByDescending(s => s.LastSeenAt)
            .Select(s => new { s.Id, s.UserAgent, s.IpAddress, s.CreatedAt, s.LastSeenAt })
            .ToListAsync(ct);

        // Keyset pagination: "older than event #N" stays fast however long the log gets.
        var events = db.AuditEvents.AsNoTracking().Where(e => e.UserId == current.UserId);
        if (before is long cursor) events = events.Where(e => e.Id < cursor);
        var eventRows = await events
            .OrderByDescending(e => e.Id)
            .Take(EventsPageSize + 1)
            .ToListAsync(ct);
        var hasOlder = eventRows.Count > EventsPageSize;
        if (hasOlder) eventRows.RemoveAt(eventRows.Count - 1);

        var warnings = await db.AuditEvents.CountAsync(e =>
            e.UserId == current.UserId && e.Severity == AuditSeverity.Warning && e.CreatedAt > weekAgo, ct);
        var storedPlays = await db.PlayEvents.CountAsync(p => p.UserId == current.UserId, ct);

        return View(new SecurityViewModel(
            current.User.DisplayName,
            current.User.CreatedAt,
            warnings,
            sessionRows.Select(s => new SessionRow(
                s.Id, RequestInfo.DescribeBrowser(s.UserAgent), RequestInfo.DescribeLocation(s.IpAddress),
                s.CreatedAt, s.LastSeenAt, s.Id == current.Id)).ToList(),
            eventRows.Select(e => new EventRow(
                e.Id, e.Type, e.Severity, e.Detail,
                RequestInfo.DescribeBrowser(e.UserAgent), RequestInfo.DescribeLocation(e.IpAddress), e.CreatedAt)).ToList(),
            hasOlder ? eventRows[^1].Id : null,
            Scopes,
            current.GrantedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(),
            storedPlays));
    }

    [HttpPost]
    public async Task<IActionResult> RevokeSession(Guid id, CancellationToken ct)
    {
        var current = CurrentSession;
        // Scoped to the signed-in user: you can only sign out your own sessions.
        var target = await ActiveSessions(current.UserId, time.GetUtcNow()).SingleOrDefaultAsync(s => s.Id == id, ct);
        if (target is null) return NotFound();

        sessions.Revoke(target, "Signed out from the Security center");
        tokenCache.Remove(target.Id);
        audit.Record(HttpContext, AuditTypes.SessionRevoked, current.UserId, current.Id,
            $"Signed out {RequestInfo.DescribeBrowser(target.UserAgent)} ({RequestInfo.DescribeLocation(target.IpAddress)}).");
        await db.SaveChangesAsync(ct);

        if (target.Id == current.Id)
        {
            SessionService.ClearCookie(HttpContext);
            return RedirectToAction("Login", "Account", new { signedOut = true });
        }
        Flash($"Signed out {RequestInfo.DescribeBrowser(target.UserAgent)}");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> RevokeOthers(CancellationToken ct)
    {
        var current = CurrentSession;
        var others = await ActiveSessions(current.UserId, time.GetUtcNow())
            .Where(s => s.Id != current.Id)
            .ToListAsync(ct);

        foreach (var s in others)
        {
            sessions.Revoke(s, "Signed out everywhere else");
            tokenCache.Remove(s.Id);
        }

        var summary = others.Count == 1 ? "Signed out 1 other session" : $"Signed out {others.Count} other sessions";
        audit.Record(HttpContext, AuditTypes.OtherSessionsRevoked, current.UserId, current.Id, summary + ".");
        await db.SaveChangesAsync(ct);

        Flash(summary);
        return RedirectToAction(nameof(Index));
    }

    /// <summary>
    /// Everything stored about you, as a JSON download. Credentials are left out.
    /// POST (with an antiforgery token), so another site can't trigger it with a link.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Export(CancellationToken ct)
    {
        var current = CurrentSession;
        var user = current.User;

        var sessionData = await db.Sessions.AsNoTracking()
            .Where(s => s.UserId == user.Id)
            .OrderBy(s => s.CreatedAt)
            .Select(s => new
            {
                s.Id, s.CreatedAt, s.LastSeenAt, s.ExpiresAt, s.RevokedAt, s.RevokedReason,
                s.IpAddress, s.UserAgent, s.GrantedScopes,
                // TokenHash and EncryptedRefreshToken are credentials: never exported.
            })
            .ToListAsync(ct);

        var eventData = await db.AuditEvents.AsNoTracking()
            .Where(e => e.UserId == user.Id)
            .OrderBy(e => e.Id)
            .Select(e => new { e.Type, e.Severity, e.Detail, e.IpAddress, e.UserAgent, e.CreatedAt })
            .ToListAsync(ct);

        var playData = await db.PlayEvents.AsNoTracking()
            .Where(p => p.UserId == user.Id)
            .OrderBy(p => p.StartedAt)
            .Select(p => new { p.TrackId, p.ArtistId, p.StartedAt, p.DurationMs, p.ListenedMs, p.Skipped })
            .ToListAsync(ct);

        audit.Record(HttpContext, AuditTypes.DataExported, user.Id, current.Id, "Downloaded a copy of your data.");
        await db.SaveChangesAsync(ct);

        var export = new
        {
            exportedAt = time.GetUtcNow(),
            note = "Everything this app stores about you. Songs and playlists live in your Spotify account, not here.",
            account = new { user.SpotifyUserId, user.DisplayName, user.CreatedAt, user.LastLoginAt },
            sessions = sessionData,
            securityEvents = eventData,
            plays = playData,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(export, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
        });
        return File(json, "application/json", $"spotify-client-data-{time.GetUtcNow():yyyy-MM-dd}.json");
    }

    /// <summary>Deletes the account, sessions, security log and listening history. A hard delete.</summary>
    [HttpPost]
    public async Task<IActionResult> DeleteData(CancellationToken ct)
    {
        var userId = CurrentSession.UserId;

        var sessionIds = await db.Sessions.Where(s => s.UserId == userId).Select(s => s.Id).ToListAsync(ct);
        foreach (var id in sessionIds) tokenCache.Remove(id);

        // ON DELETE CASCADE removes sessions, security events and plays with the user.
        await db.Users.Where(u => u.Id == userId).ExecuteDeleteAsync(ct);

        SessionService.ClearCookie(HttpContext);
        return RedirectToAction("Login", "Account", new { signedOut = true });
    }
}
