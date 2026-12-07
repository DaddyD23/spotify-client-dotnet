using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SpotifyClient.Web.Data;

namespace SpotifyClient.Web.Services;

public sealed record StatsRange(string Key, string Label, int? Days);

public sealed record TopTrackRow(string TrackId, SpotifyTrack? Track, int Plays, long ListenedMs, int Skips);

public sealed record TopArtistRow(string ArtistId, SpotifyArtistProfile? Artist, int Plays, long ListenedMs);

public sealed record DayRow(DateTime Day, long ListenedMs);

public sealed class StatsViewModel
{
    public required StatsRange Range { get; init; }
    public IReadOnlyList<StatsRange> Ranges => StatsService.Ranges;
    public int Plays { get; init; }
    public long ListenedMs { get; init; }
    public int Skips { get; init; }
    public int UniqueTracks { get; init; }
    public int StreakDays { get; init; }
    public IReadOnlyList<TopTrackRow> TopTracks { get; init; } = [];
    public IReadOnlyList<TopArtistRow> TopArtists { get; init; } = [];
    public IReadOnlyList<TopTrackRow> MostSkipped { get; init; } = [];

    /// <summary>Plays per hour of the day (index 0-23), in the viewer's time zone.</summary>
    public int[] PlaysByHour { get; init; } = new int[24];

    /// <summary>Listening time for each of the last 30 days, oldest first.</summary>
    public IReadOnlyList<DayRow> Last30Days { get; init; } = [];

    public int SkipRatePercent => Plays == 0 ? 0 : (int)Math.Round(100.0 * Skips / Plays);

    public static string FormatDuration(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} hr {t.Minutes} min" : $"{t.Minutes} min";
    }
}

/// <summary>
/// Listening statistics built with EF Core + LINQ. The heavy lifting (filtering,
/// grouping, counting, summing) is translated to SQL and runs in SQL Server;
/// only small result sets come back to the app.
/// </summary>
public sealed class StatsService(AppDbContext db, SpotifyApiClient spotify, IMemoryCache cache, TimeProvider time)
{
    public static readonly StatsRange[] Ranges =
    [
        new("7d", "Last 7 days", 7),
        new("30d", "Last 30 days", 30),
        new("all", "All time", null),
    ];

    // Spotify allows short-term caching of catalog data, not long-term storage.
    private static readonly TimeSpan CatalogCacheTime = TimeSpan.FromHours(1);

    public async Task<StatsViewModel> GetAsync(UserSession session, string? rangeKey, int utcOffsetMinutes, CancellationToken ct)
    {
        var range = Ranges.FirstOrDefault(r => r.Key == rangeKey) ?? Ranges[1];
        var offset = Math.Clamp(utcOffsetMinutes, -14 * 60, 14 * 60);
        var now = time.GetUtcNow();

        // Base query: this user's plays in the chosen range. Nothing runs until
        // a query below is awaited; each one becomes a single SQL statement.
        var plays = db.PlayEvents.AsNoTracking().Where(p => p.UserId == session.UserId);
        if (range.Days is int days)
        {
            var since = now.AddDays(-days);
            plays = plays.Where(p => p.StartedAt >= since);
        }

        var playCount = await plays.CountAsync(ct);
        if (playCount == 0) return new StatsViewModel { Range = range, Last30Days = EmptyDays(now, offset) };

        var listenedMs = await plays.SumAsync(p => (long)p.ListenedMs, ct);
        var skips = await plays.CountAsync(p => p.Skipped, ct);
        var uniqueTracks = await plays.Select(p => p.TrackId).Distinct().CountAsync(ct);

        // GROUP BY TrackId, then rank.
        var perTrack = plays
            .GroupBy(p => p.TrackId)
            .Select(g => new
            {
                TrackId = g.Key,
                Plays = g.Count(),
                ListenedMs = g.Sum(p => (long)p.ListenedMs),
                Skips = g.Count(p => p.Skipped),
            });

        var topTracks = await perTrack
            .OrderByDescending(t => t.Plays)
            .ThenByDescending(t => t.ListenedMs)
            .Take(10)
            .ToListAsync(ct);

        var mostSkipped = await perTrack
            .Where(t => t.Plays >= 2 && t.Skips > 0)
            .OrderByDescending(t => (double)t.Skips / t.Plays)
            .ThenByDescending(t => t.Skips)
            .Take(5)
            .ToListAsync(ct);

        var topArtists = await plays
            .Where(p => p.ArtistId != null)
            .GroupBy(p => p.ArtistId!)
            .Select(g => new { ArtistId = g.Key, Plays = g.Count(), ListenedMs = g.Sum(p => (long)p.ListenedMs) })
            .OrderByDescending(a => a.ListenedMs)
            .Take(5)
            .ToListAsync(ct);

        // Shift to the viewer's time zone in SQL (DATEADD), then group by hour (DATEPART).
        var byHour = await plays
            .GroupBy(p => p.StartedAt.AddMinutes(offset).Hour)
            .Select(g => new { Hour = g.Key, Plays = g.Count() })
            .ToListAsync(ct);
        var playsByHour = new int[24];
        foreach (var h in byHour) playsByHour[h.Hour] = h.Plays;

        // Last 30 days, always (independent of the range picker).
        var since30 = now.AddDays(-30);
        var daily = await db.PlayEvents.AsNoTracking()
            .Where(p => p.UserId == session.UserId && p.StartedAt >= since30)
            .GroupBy(p => p.StartedAt.AddMinutes(offset).Date)
            .Select(g => new { Day = g.Key, ListenedMs = g.Sum(p => (long)p.ListenedMs) })
            .ToListAsync(ct);
        var dailyLookup = daily.ToDictionary(d => d.Day.Date, d => d.ListenedMs);
        var last30 = EmptyDays(now, offset)
            .Select(d => d with { ListenedMs = dailyLookup.GetValueOrDefault(d.Day) })
            .ToList();

        var streak = await StreakAsync(session.UserId, offset, now, ct);

        // Names and artwork come from Spotify (cached briefly), never from our database.
        var trackLookup = await LookupTracksAsync(session, topTracks.Select(t => t.TrackId).Concat(mostSkipped.Select(t => t.TrackId)), ct);
        var artistLookup = await LookupArtistsAsync(session, topArtists.Select(a => a.ArtistId), ct);

        return new StatsViewModel
        {
            Range = range,
            Plays = playCount,
            ListenedMs = listenedMs,
            Skips = skips,
            UniqueTracks = uniqueTracks,
            StreakDays = streak,
            TopTracks = topTracks.Select(t => new TopTrackRow(t.TrackId, trackLookup.GetValueOrDefault(t.TrackId), t.Plays, t.ListenedMs, t.Skips)).ToList(),
            MostSkipped = mostSkipped.Select(t => new TopTrackRow(t.TrackId, trackLookup.GetValueOrDefault(t.TrackId), t.Plays, t.ListenedMs, t.Skips)).ToList(),
            TopArtists = topArtists.Select(a => new TopArtistRow(a.ArtistId, artistLookup.GetValueOrDefault(a.ArtistId), a.Plays, a.ListenedMs)).ToList(),
            PlaysByHour = playsByHour,
            Last30Days = last30,
        };
    }

    /// <summary>Consecutive days with at least one play, ending today (or yesterday).</summary>
    private async Task<int> StreakAsync(int userId, int offset, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-366);
        var days = await db.PlayEvents.AsNoTracking()
            .Where(p => p.UserId == userId && p.StartedAt >= since)
            .Select(p => p.StartedAt.AddMinutes(offset).Date)
            .Distinct()
            .ToListAsync(ct);

        var set = days.Select(d => d.Date).ToHashSet();
        var day = now.AddMinutes(offset).Date;
        if (!set.Contains(day)) day = day.AddDays(-1); // today may not have a play yet
        var streak = 0;
        while (set.Contains(day))
        {
            streak++;
            day = day.AddDays(-1);
        }
        return streak;
    }

    private static List<DayRow> EmptyDays(DateTimeOffset now, int offset)
    {
        var today = now.AddMinutes(offset).Date;
        return Enumerable.Range(0, 30).Select(i => new DayRow(today.AddDays(i - 29), 0)).ToList();
    }

    private async Task<Dictionary<string, SpotifyTrack>> LookupTracksAsync(UserSession s, IEnumerable<string> ids, CancellationToken ct)
    {
        var result = new Dictionary<string, SpotifyTrack>();
        // Sequential on purpose: the calls share this request's DbContext (via token refresh).
        foreach (var id in ids.Distinct())
        {
            var track = await cache.GetOrCreateAsync($"track:{id}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CatalogCacheTime;
                try { return await spotify.GetTrackAsync(s, id, ct); }
                catch (SpotifyApiException) { return null; }
            });
            if (track is not null) result[id] = track;
        }
        return result;
    }

    private async Task<Dictionary<string, SpotifyArtistProfile>> LookupArtistsAsync(UserSession s, IEnumerable<string> ids, CancellationToken ct)
    {
        var result = new Dictionary<string, SpotifyArtistProfile>();
        foreach (var id in ids.Distinct())
        {
            var artist = await cache.GetOrCreateAsync($"artist:{id}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CatalogCacheTime;
                try { return await spotify.GetArtistAsync(s, id, ct); }
                catch (SpotifyApiException) { return null; }
            });
            if (artist is not null) result[id] = artist;
        }
        return result;
    }
}
