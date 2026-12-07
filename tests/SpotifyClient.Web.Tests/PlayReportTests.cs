using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SpotifyClient.Web.Controllers;
using SpotifyClient.Web.Data;
using static SpotifyClient.Web.Tests.TestData;

namespace SpotifyClient.Web.Tests;

/// <summary>
/// The browser reports plays, so the server must not trust them blindly:
/// IDs validated, numbers clamped, and no more than an hour of listening per hour.
/// </summary>
[Collection("sql")]
public class PlayReportTests(SqlServerFixture sql)
{
    private static PlaysApiController ControllerFor(AppDbContext db, UserSession session)
    {
        var http = new DefaultHttpContext();
        http.Items["sc.session"] = session; // what authentication sets for a signed-in request
        return new PlaysApiController(db, TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    [Fact]
    public async Task A_bad_track_id_is_rejected()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);

        var result = await ControllerFor(db, me).Record(
            new("not-a-valid-id", null, 200_000, 60_000), CancellationToken.None);

        Assert.IsType<BadRequestResult>(result);
    }

    [Fact]
    public async Task A_listen_under_5_seconds_is_not_recorded()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);

        var result = await ControllerFor(db, me).Record(
            new(TrackId(50), null, 200_000, 3_000), CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await db.PlayEvents.AnyAsync(p => p.UserId == me.UserId));
    }

    [Fact]
    public async Task Listened_time_is_clamped_to_the_song_length_and_skips_are_detected()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);
        var controller = ControllerFor(db, me);

        await controller.Record(new(TrackId(51), null, 200_000, 999_999), CancellationToken.None);
        await controller.Record(new(TrackId(52), null, 200_000, 12_000), CancellationToken.None);

        var full = await db.PlayEvents.SingleAsync(p => p.UserId == me.UserId && p.TrackId == TrackId(51));
        var skip = await db.PlayEvents.SingleAsync(p => p.UserId == me.UserId && p.TrackId == TrackId(52));
        Assert.Equal(200_000, full.ListenedMs);
        Assert.False(full.Skipped);
        Assert.True(skip.Skipped);
    }

    [Fact]
    public async Task More_than_an_hour_of_listening_in_an_hour_is_refused()
    {
        await using var db = sql.CreateContext();
        var me = await NewUserAsync(db);

        // 64 minutes already reported in the last hour (the limit is 65).
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 16; i++)
        {
            db.PlayEvents.Add(Play(me.UserId, TrackId(60 + i), now.AddMinutes(-(i * 3) - 4), 240_000, false));
        }
        await db.SaveChangesAsync();

        var result = await ControllerFor(db, me).Record(
            new(TrackId(99), null, 200_000, 120_000), CancellationToken.None);

        var status = Assert.IsType<StatusCodeResult>(result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, status.StatusCode);
    }
}
