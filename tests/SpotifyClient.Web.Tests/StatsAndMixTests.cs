using SpotifyClient.Web.Services;
using static SpotifyClient.Web.Tests.TestData;

namespace SpotifyClient.Web.Tests;

/// <summary>Integration tests: the Stats and Mix LINQ queries, run against real SQL Server.</summary>
[Collection("sql")]
public class StatsAndMixTests(SqlServerFixture sql)
{
    // Yesterday at 15:30 UTC: inside every date range, and 9:30 am in Central time (UTC-6).
    private static readonly DateTimeOffset Yesterday1530 =
        new(DateTime.UtcNow.Date.AddDays(-1).AddHours(15).AddMinutes(30), TimeSpan.Zero);

    [Fact]
    public async Task Stats_totals_top_songs_and_skips_are_computed_in_sql()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);
        string a = TrackId(1), b = TrackId(2);

        // Song A: 3 full listens. Song B: 2 skips after 10 seconds.
        for (var i = 0; i < 3; i++) db.PlayEvents.Add(Play(me.UserId, a, Yesterday1530, 200_000, skipped: false));
        for (var i = 0; i < 2; i++) db.PlayEvents.Add(Play(me.UserId, b, Yesterday1530, 10_000, skipped: true));
        await db.SaveChangesAsync();

        var stats = await Stats(db, me).GetAsync(me, "30d", utcOffsetMinutes: 0, CancellationToken.None);

        Assert.Equal(5, stats.Plays);
        Assert.Equal(2, stats.UniqueTracks);
        Assert.Equal(3 * 200_000 + 2 * 10_000, stats.ListenedMs);
        Assert.Equal(40, stats.SkipRatePercent);
        Assert.Equal(a, stats.TopTracks[0].TrackId);
        Assert.Equal(3, stats.TopTracks[0].Plays);
        Assert.Equal(b, Assert.Single(stats.MostSkipped).TrackId);
    }

    [Fact]
    public async Task Stats_never_include_another_users_plays()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);
        var someoneElse = await NewUserAsync(db);

        db.PlayEvents.Add(Play(me.UserId, TrackId(10), Yesterday1530, 60_000, skipped: false));
        for (var i = 0; i < 5; i++) db.PlayEvents.Add(Play(someoneElse.UserId, TrackId(11), Yesterday1530, 60_000, skipped: false));
        await db.SaveChangesAsync();

        var stats = await Stats(db, me).GetAsync(me, "all", 0, CancellationToken.None);

        Assert.Equal(1, stats.Plays);
        Assert.DoesNotContain(stats.TopTracks, t => t.TrackId == TrackId(11));
    }

    [Fact]
    public async Task Listening_by_hour_uses_the_viewers_time_zone()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);
        db.PlayEvents.Add(Play(me.UserId, TrackId(20), Yesterday1530, 60_000, skipped: false));
        await db.SaveChangesAsync();

        // 15:30 UTC is 09:30 in Central time (UTC-6 = -360 minutes).
        var stats = await Stats(db, me).GetAsync(me, "7d", utcOffsetMinutes: -360, CancellationToken.None);

        Assert.Equal(1, stats.PlaysByHour[9]);
        Assert.Equal(0, stats.PlaysByHour[15]);
    }

    [Fact]
    public async Task Plays_outside_the_range_are_left_out()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);
        db.PlayEvents.Add(Play(me.UserId, TrackId(30), DateTimeOffset.UtcNow.AddDays(-20), 60_000, skipped: false));
        db.PlayEvents.Add(Play(me.UserId, TrackId(31), Yesterday1530, 60_000, skipped: false));
        await db.SaveChangesAsync();

        var lastWeek = await Stats(db, me).GetAsync(me, "7d", 0, CancellationToken.None);
        var lastMonth = await Stats(db, me).GetAsync(me, "30d", 0, CancellationToken.None);

        Assert.Equal(1, lastWeek.Plays);
        Assert.Equal(2, lastMonth.Plays);
    }

    [Fact]
    public async Task No_plays_gives_an_empty_page_not_an_error()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);

        var stats = await Stats(db, me).GetAsync(me, "30d", 0, CancellationToken.None);

        Assert.Equal(0, stats.Plays);
        Assert.Equal(30, stats.Last30Days.Count);
    }

    [Fact]
    public async Task Mix_picks_favourites_skips_skipped_songs_and_respects_exclusions()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);
        string favourite = TrackId(40), alsoLiked = TrackId(41), alwaysSkipped = TrackId(42);

        for (var i = 0; i < 3; i++) db.PlayEvents.Add(Play(me.UserId, favourite, Yesterday1530, 200_000, false));
        db.PlayEvents.Add(Play(me.UserId, alsoLiked, Yesterday1530, 200_000, false));
        for (var i = 0; i < 4; i++) db.PlayEvents.Add(Play(me.UserId, alwaysSkipped, Yesterday1530, 8_000, true));
        await db.SaveChangesAsync();

        var picks = await new MixService(db).HistoryPicksAsync(
            me.UserId, exclude: [$"spotify:track:{favourite}"], count: 10, CancellationToken.None);

        Assert.Contains($"spotify:track:{alsoLiked}", picks);
        Assert.DoesNotContain($"spotify:track:{favourite}", picks);     // excluded (already in the lineup)
        Assert.DoesNotContain($"spotify:track:{alwaysSkipped}", picks); // only ever skipped
    }
}
