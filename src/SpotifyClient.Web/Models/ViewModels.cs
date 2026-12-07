using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Models;

/// <summary>A list of songs with play buttons and the "⋯" menu.</summary>
public sealed record TrackListModel(
    IReadOnlyList<SpotifyTrack> Tracks,
    IReadOnlyList<SpotifyPlaylist> EditablePlaylists,
    string? ContextUri,
    string? RemoveFromPlaylistId,
    string ReturnUrl);

public sealed record SearchViewModel(string? Query, int Offset, int? Total, TrackListModel? Results)
{
    public bool HasMore => Total is int t && Offset + SpotifyApiClient.SearchPageSize < t && Results?.Tracks.Count > 0;
}

public sealed record PlaylistsViewModel(IReadOnlyList<SpotifyPlaylist> Playlists, string SpotifyUserId);

public sealed record PlaylistDetailsViewModel(SpotifyPlaylist Playlist, bool CanEdit, TrackListModel Tracks, string? Note);

public sealed record QueueViewModel(TrackListModel? Current, TrackListModel Next);

public sealed record LoginViewModel(string? ReturnUrl, string? Error, bool SignedOut);

public sealed record ScopeInfo(string Scope, string Why);

public sealed record SessionRow(
    Guid Id, string Browser, string Location,
    DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, bool Current);

public sealed record EventRow(
    long Id, string Type, string Severity, string? Detail,
    string Browser, string Location, DateTimeOffset CreatedAt)
{
    public bool IsWarning => Severity == "warning";

    public string Label => Type switch
    {
        "login" => "Signed in",
        "new_device" => "New browser signed in",
        "login_failed" => "Blocked a login attempt",
        "logout" => "Signed out",
        "session_revoked" => "Session signed out",
        "sessions_revoked_all" => "Signed out everywhere else",
        "revoked_session_used" => "Blocked a signed-out session",
        "spotify_access_lost" => "Spotify access ended",
        "data_exported" => "Data downloaded",
        _ => Type,
    };
}

public sealed record SecurityViewModel(
    string? DisplayName,
    DateTimeOffset MemberSince,
    int WarningsThisWeek,
    IReadOnlyList<SessionRow> Sessions,
    IReadOnlyList<EventRow> Events,
    long? OlderEventsCursor,
    IReadOnlyList<ScopeInfo> Scopes,
    ISet<string> GrantedScopes,
    int StoredPlays);

public static class Format
{
    public static string Time(int ms)
    {
        var total = Math.Max(0, ms / 1000);
        return $"{total / 60}:{total % 60:00}";
    }

    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var span = now - when;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} hr ago";
        return (int)span.TotalDays == 1 ? "yesterday" : $"{(int)span.TotalDays} days ago";
    }
}
