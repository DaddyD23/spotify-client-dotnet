namespace SpotifyClient.Web.Data;

// Design rule: store only data this app creates (sessions, security events, plays) plus
// the user's Spotify ID to link them. Spotify's Developer Terms don't allow
// building a database of Spotify content, so songs, names and artwork are always
// fetched live from Spotify instead of stored here.

/// <summary>A person who has signed in to the app.</summary>
public class AppUser
{
    public int Id { get; set; }

    /// <summary>The user's Spotify account ID (the link back to Spotify).</summary>
    public required string SpotifyUserId { get; set; }

    /// <summary>Shown in the Security center so people know which account this is.</summary>
    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastLoginAt { get; set; }

    public List<UserSession> Sessions { get; set; } = [];
}

/// <summary>One signed-in browser. Each sign-in creates a new session.</summary>
public class UserSession
{
    /// <summary>Public ID, safe to show in the UI and use in URLs. Not a credential.</summary>
    public Guid Id { get; set; }

    public int UserId { get; set; }
    public AppUser User { get; set; } = null!;

    /// <summary>
    /// SHA-256 of the session cookie. The cookie itself is never stored, so a
    /// leaked database can't be used to sign in as anyone.
    /// </summary>
    public required byte[] TokenHash { get; set; }

    /// <summary>Spotify refresh token, encrypted with ASP.NET Core Data Protection.</summary>
    public required string EncryptedRefreshToken { get; set; }

    public string GrantedScopes { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>Hard limit: the session ends here no matter how active it is.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }

    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
}

/// <summary>
/// Security log entry. Only events the server itself observed are recorded, so
/// the log can't be faked by the browser.
/// </summary>
public class AuditEvent
{
    public long Id { get; set; }

    /// <summary>Null for events that can't be tied to an account (for example a forged login).</summary>
    public int? UserId { get; set; }
    public Guid? SessionId { get; set; }

    public required string Type { get; set; }
    public string Severity { get; set; } = AuditSeverity.Info;
    public string? Detail { get; set; }

    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One song played through this app. Powers the Stats page. Only Spotify IDs
/// are stored; names and artwork are looked up live when the page is shown.
/// </summary>
public class PlayEvent
{
    public long Id { get; set; }
    public int UserId { get; set; }

    /// <summary>Spotify track ID (22 characters, base-62).</summary>
    public required string TrackId { get; set; }

    /// <summary>The track's first artist, for "top artists".</summary>
    public string? ArtistId { get; set; }

    public int DurationMs { get; set; }

    /// <summary>Time actually spent playing (pauses excluded).</summary>
    public int ListenedMs { get; set; }

    /// <summary>Moved on before 30 seconds.</summary>
    public bool Skipped { get; set; }

    public DateTimeOffset StartedAt { get; set; }
}

public static class AuditSeverity
{
    public const string Info = "info";
    public const string Warning = "warning";
}

public static class AuditTypes
{
    public const string Login = "login";
    public const string NewDevice = "new_device";
    public const string LoginFailed = "login_failed";
    public const string Logout = "logout";
    public const string SessionRevoked = "session_revoked";
    public const string OtherSessionsRevoked = "sessions_revoked_all";
    public const string RevokedSessionUsed = "revoked_session_used";
    public const string SpotifyAccessLost = "spotify_access_lost";
    public const string DataExported = "data_exported";
}
