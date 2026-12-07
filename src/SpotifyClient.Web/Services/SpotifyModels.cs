namespace SpotifyClient.Web.Services;

// Shapes of the Spotify Web API responses (only the fields this app uses).
// Deserialized with snake_case naming, so DurationMs <- "duration_ms".

public sealed record SpotifyImage(string Url, int? Width, int? Height);

public sealed record SpotifyArtist(string Id, string Name);

public sealed record SpotifyAlbum(string? Id, string Name, List<SpotifyImage>? Images);

public sealed record SpotifyTrack(
    string? Id,
    string Uri,
    string Name,
    int DurationMs,
    List<SpotifyArtist>? Artists,
    SpotifyAlbum? Album)
{
    /// <summary>False for podcast episodes and local files, which this app skips.</summary>
    public bool IsPlayable => Id is not null && Album is not null && Artists is not null;

    public string ArtistNames => string.Join(", ", (Artists ?? []).Select(a => a.Name));

    public string? ImageUrl(int minWidth = 64) => SpotifyImages.Pick(Album?.Images, minWidth);
}

public sealed record SpotifyDevice(
    string? Id,
    string Name,
    string Type,
    bool IsActive,
    int? VolumePercent,
    bool? SupportsVolume);

public sealed record SpotifyPlayback(
    bool IsPlaying,
    int? ProgressMs,
    SpotifyTrack? Item,
    SpotifyDevice? Device,
    bool ShuffleState,
    string? RepeatState);

public sealed record SpotifyUser(string Id, string? DisplayName);

public sealed record PlaylistOwner(string Id, string? DisplayName);

public sealed record PlaylistCount(int Total);

public sealed record SpotifyPlaylist(
    string Id,
    string Name,
    string Uri,
    string? Description,
    bool Collaborative,
    List<SpotifyImage>? Images,
    PlaylistOwner Owner,
    PlaylistCount? Items,
    PlaylistCount? Tracks)
{
    public int TrackCount => (Items ?? Tracks)?.Total ?? 0;

    public bool CanEdit(string spotifyUserId) => Owner.Id == spotifyUserId || Collaborative;

    public string? ImageUrl(int minWidth = 160) => SpotifyImages.Pick(Images, minWidth);
}

public sealed record Paging<T>(List<T> Items, string? Next, int? Total);

/// <summary>Since Feb 2026, Development Mode playlist entries use "item" (formerly "track").</summary>
public sealed record PlaylistEntry(SpotifyTrack? Item, SpotifyTrack? Track);

public sealed record SpotifyQueue(SpotifyTrack? CurrentlyPlaying, List<SpotifyTrack>? Queue);

public sealed record SearchResponse(Paging<SpotifyTrack>? Tracks);

public static class SpotifyImages
{
    /// <summary>The smallest image at least <paramref name="minWidth"/> wide (Spotify lists largest first).</summary>
    public static string? Pick(List<SpotifyImage>? images, int minWidth)
    {
        if (images is null || images.Count == 0) return null;
        var fits = images.Where(i => (i.Width ?? 0) >= minWidth).ToList();
        return (fits.Count > 0 ? fits[^1] : images[0]).Url;
    }
}
