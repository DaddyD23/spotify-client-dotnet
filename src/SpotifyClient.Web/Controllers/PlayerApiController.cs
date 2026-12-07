using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using SpotifyClient.Web.Auth;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Controllers;

/// <summary>
/// JSON endpoints for the player bar (wwwroot/js/player.js). Commands go
/// through the server; the browser only needs a token for Spotify's own
/// in-browser player (the Web Playback SDK).
/// </summary>
[ApiController]
[Route("api/player")]
[RequestSizeLimit(64 * 1024)] // commands are tiny; refuse big bodies before they're read
public sealed class PlayerApiController(SpotifyApiClient spotify, SpotifyTokenService tokens, MixService mix) : ControllerBase
{
    private UserSession Session => HttpContext.CurrentSession();

    /// <param name="Upcoming">The rest of the list the song was picked from (search results, queue...), in order.</param>
    /// <param name="Shuffle">Whether shuffle is on in the player bar.</param>
    public sealed record PlayRequest(string Uri, string? ContextUri, string? DeviceId, List<string>? Upcoming, bool Shuffle = false);

    private const int MaxUpcoming = 50;
    private const int HistoryPicks = 25;
    public sealed record SeekRequest(int PositionMs);
    public sealed record VolumeRequest(int Percent);
    public sealed record ShuffleRequest(bool On);
    public sealed record RepeatRequest(string Mode);
    public sealed record DeviceRequest(string DeviceId);

    /// <summary>Short-lived access token for the Web Playback SDK. The refresh token never leaves the server.</summary>
    [HttpGet("token")]
    public async Task<IActionResult> Token(CancellationToken ct)
    {
        var token = await tokens.GetAsync(Session, ct);
        return Ok(new { accessToken = token.AccessToken, expiresIn = token.ExpiresIn });
    }

    /// <summary>A slim view of what's playing, for the player bar.</summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken ct)
    {
        var p = await spotify.GetPlaybackAsync(Session, ct);
        if (p?.Item is not { IsPlayable: true } t) return NoContent();
        return Ok(new
        {
            isPlaying = p.IsPlaying,
            progressMs = p.ProgressMs ?? 0,
            shuffle = p.ShuffleState,
            repeat = p.RepeatState ?? "off",
            track = new
            {
                id = t.Id,
                uri = t.Uri,
                name = t.Name,
                artists = t.ArtistNames,
                artistId = t.Artists?.FirstOrDefault()?.Id,
                album = t.Album?.Name,
                durationMs = t.DurationMs,
                image = t.ImageUrl(64),
                imageLarge = t.ImageUrl(600),
            },
            device = p.Device is null ? null : new
            {
                id = p.Device.Id,
                name = p.Device.Name,
                type = p.Device.Type,
                volume = p.Device.VolumePercent,
                supportsVolume = p.Device.SupportsVolume ?? true,
            },
        });
    }

    [HttpGet("devices")]
    public async Task<IActionResult> Devices(CancellationToken ct) =>
        Ok((await spotify.GetDevicesAsync(Session, ct)).Select(d => new { id = d.Id, name = d.Name, type = d.Type, active = d.IsActive }));

    [HttpPost("play")]
    public async Task<IActionResult> Play(PlayRequest body, CancellationToken ct)
    {
        if (!SpotifyUris.IsTrack(body.Uri)) return BadRequest();
        if (body.ContextUri is not null && !SpotifyUris.IsContext(body.ContextUri)) return BadRequest();
        if (body.DeviceId is not null && !SpotifyUris.IsDeviceId(body.DeviceId)) return BadRequest();

        // Inside a playlist or album, Spotify carries on through it by itself.
        if (body.ContextUri is not null)
        {
            await spotify.PlayAsync(Session, body.Uri, body.ContextUri, body.DeviceId, ct);
            return NoContent();
        }

        // A single song has nothing after it, so Spotify would just stop. Line up
        // the rest of the list it came from, then a mix from your listening history.
        var lineup = new List<string> { body.Uri };
        foreach (var uri in (body.Upcoming ?? []).Take(MaxUpcoming))
        {
            if (SpotifyUris.IsTrack(uri) && !lineup.Contains(uri)) lineup.Add(uri);
        }
        lineup.AddRange(await mix.HistoryPicksAsync(Session.UserId, lineup, HistoryPicks, ct));

        // Spotify doesn't reliably shuffle a list of songs handed to it, so when
        // shuffle is on, shuffle everything after the song you clicked ourselves.
        if (body.Shuffle && lineup.Count > 2)
        {
            var rest = lineup.Skip(1).ToArray();
            Random.Shared.Shuffle(rest);
            lineup = [lineup[0], .. rest];
        }

        await spotify.PlayUrisAsync(Session, lineup, body.DeviceId, ct);
        return NoContent();
    }

    [HttpPost("pause")] public async Task<IActionResult> Pause(CancellationToken ct) { await spotify.PauseAsync(Session, ct); return NoContent(); }
    [HttpPost("resume")] public async Task<IActionResult> Resume(CancellationToken ct) { await spotify.ResumeAsync(Session, ct); return NoContent(); }
    [HttpPost("next")] public async Task<IActionResult> Next(CancellationToken ct) { await spotify.NextAsync(Session, ct); return NoContent(); }
    [HttpPost("previous")] public async Task<IActionResult> Previous(CancellationToken ct) { await spotify.PreviousAsync(Session, ct); return NoContent(); }

    [HttpPost("seek")]
    public async Task<IActionResult> Seek(SeekRequest body, CancellationToken ct)
    {
        await spotify.SeekAsync(Session, body.PositionMs, ct);
        return NoContent();
    }

    [HttpPost("volume")]
    public async Task<IActionResult> Volume(VolumeRequest body, CancellationToken ct)
    {
        await spotify.SetVolumeAsync(Session, body.Percent, ct);
        return NoContent();
    }

    [HttpPost("shuffle")]
    public async Task<IActionResult> Shuffle(ShuffleRequest body, CancellationToken ct)
    {
        await spotify.SetShuffleAsync(Session, body.On, ct);
        return NoContent();
    }

    [HttpPost("repeat")]
    public async Task<IActionResult> Repeat(RepeatRequest body, CancellationToken ct)
    {
        if (body.Mode is not ("off" or "context" or "track")) return BadRequest();
        await spotify.SetRepeatAsync(Session, body.Mode, ct);
        return NoContent();
    }

    [HttpPost("transfer")]
    public async Task<IActionResult> Transfer(DeviceRequest body, CancellationToken ct)
    {
        if (!SpotifyUris.IsDeviceId(body.DeviceId)) return BadRequest();
        await spotify.TransferAsync(Session, body.DeviceId, play: true, ct);
        return NoContent();
    }

    /// <summary>The in-browser player just connected: make it the active device if nothing else is playing.</summary>
    [HttpPost("device-ready")]
    public async Task<IActionResult> DeviceReady(DeviceRequest body, CancellationToken ct)
    {
        if (!SpotifyUris.IsDeviceId(body.DeviceId)) return BadRequest();
        if (await spotify.GetPlaybackAsync(Session, ct) is null)
        {
            await spotify.TransferAsync(Session, body.DeviceId, play: false, ct);
        }
        return NoContent();
    }
}

/// <summary>Records plays for the Stats page.</summary>
[ApiController]
[Route("api/plays")]
[RequestSizeLimit(4 * 1024)]
public sealed class PlaysApiController(AppDbContext db, TimeProvider time) : ControllerBase
{
    public sealed record PlayReport(string TrackId, string? ArtistId, int DurationMs, int ListenedMs);

    private const int MinimumListenMs = 5_000;
    private const int SkipThresholdMs = 30_000;
    private const long MaxListenedPerHourMs = 65 * 60 * 1000; // an hour, plus slack for timing

    [HttpPost]
    public async Task<IActionResult> Record(PlayReport report, CancellationToken ct)
    {
        // Never trust the browser: validate IDs and clamp numbers.
        if (!SpotifyUris.IsId(report.TrackId) || (report.ArtistId is not null && !SpotifyUris.IsId(report.ArtistId)))
            return BadRequest();
        if (report.DurationMs is <= 0 or > 3_600_000) return BadRequest();

        var listened = Math.Clamp(report.ListenedMs, 0, report.DurationMs);
        if (listened < MinimumListenMs) return NoContent(); // a tap, not a listen

        // Sanity check that can't be gamed: a Spotify account plays one thing at a
        // time, so the listening reported in the last hour can't exceed an hour.
        // Stops a script from filling the table with fake plays.
        var userId = HttpContext.CurrentSession().UserId;
        var now = time.GetUtcNow();
        var hourAgo = now.AddHours(-1);
        var listenedLastHour = await db.PlayEvents
            .Where(p => p.UserId == userId && p.StartedAt > hourAgo)
            .SumAsync(p => (long)p.ListenedMs, ct);
        if (listenedLastHour + listened > MaxListenedPerHourMs)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        db.PlayEvents.Add(new PlayEvent
        {
            UserId = userId,
            TrackId = report.TrackId,
            ArtistId = report.ArtistId,
            DurationMs = report.DurationMs,
            ListenedMs = listened,
            Skipped = listened < SkipThresholdMs && report.DurationMs > SkipThresholdMs,
            // Server clock, not the browser's.
            StartedAt = now.AddMilliseconds(-listened),
        });
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
