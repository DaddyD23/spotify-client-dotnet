using Microsoft.EntityFrameworkCore;
using SpotifyClient.Web.Data;

namespace SpotifyClient.Web.Services;

/// <summary>
/// "Keep the music going": when you play a single song, Spotify has nothing to
/// play after it. This picks follow-up songs from your own listening history in
/// SQL Server: songs you've played most and haven't skipped.
/// </summary>
public sealed class MixService(AppDbContext db)
{
    /// <summary>
    /// Up to <paramref name="count"/> track URIs from your history, favourites first,
    /// then shuffled so the mix is different each time. Excludes <paramref name="exclude"/>.
    /// </summary>
    public async Task<List<string>> HistoryPicksAsync(int userId, IReadOnlyCollection<string> exclude, int count, CancellationToken ct)
    {
        // One SQL query: group your non-skipped plays by song, rank by how often
        // you played them (most recent first on ties), keep the top 60.
        var favourites = await db.PlayEvents
            .AsNoTracking()
            .Where(p => p.UserId == userId && !p.Skipped)
            .GroupBy(p => p.TrackId)
            .Select(g => new { TrackId = g.Key, Plays = g.Count(), LastPlayed = g.Max(p => p.StartedAt) })
            .OrderByDescending(t => t.Plays)
            .ThenByDescending(t => t.LastPlayed)
            .Take(60)
            .Select(t => t.TrackId)
            .ToListAsync(ct);

        var excluded = exclude.ToHashSet();
        var picks = favourites
            .Select(id => "spotify:track:" + id)
            .Where(uri => !excluded.Contains(uri))
            .ToArray();

        Random.Shared.Shuffle(picks);
        return picks.Take(count).ToList();
    }
}
