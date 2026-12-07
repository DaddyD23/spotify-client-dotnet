using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SpotifyClient.Web.Models;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Controllers;

public sealed class HomeController : Controller
{
    [AllowAnonymous]
    public IActionResult Error() => View();
}

public sealed class SearchController(SpotifyApiClient spotify) : AppController
{
    [HttpGet]
    public async Task<IActionResult> Index(string? q, int offset, CancellationToken ct)
    {
        ViewData["Title"] = "Search";
        var query = q?.Trim();
        if (string.IsNullOrEmpty(query)) return View(new SearchViewModel(null, 0, null, null));
        if (query.Length > 200) query = query[..200];

        var page = await spotify.SearchTracksAsync(CurrentSession, query, offset, ct);
        var list = await TrackListAsync(spotify, page.Items, ct);
        return View(new SearchViewModel(query, offset, page.Total, list));
    }
}

public sealed class PlaylistsController(SpotifyApiClient spotify) : AppController
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Title"] = "Playlists";
        var playlists = await spotify.GetMyPlaylistsAsync(CurrentSession, ct);
        return View(new PlaylistsViewModel(playlists, SpotifyUserId));
    }

    [HttpGet]
    public async Task<IActionResult> Details(string id, CancellationToken ct)
    {
        if (!SpotifyUris.IsId(id)) return NotFound();
        var playlist = await spotify.GetPlaylistAsync(CurrentSession, id, ct);
        if (playlist is null) return NotFound();
        ViewData["Title"] = playlist.Name;

        var canEdit = playlist.CanEdit(SpotifyUserId);
        List<SpotifyTrack> tracks = [];
        string? note = null;
        try
        {
            tracks = await spotify.GetPlaylistTracksAsync(CurrentSession, id, ct);
        }
        catch (SpotifyApiException e) when (e.Status == 403)
        {
            note = "Spotify only lets developer apps open playlists you own or collaborate on.";
        }

        var list = await TrackListAsync(spotify, tracks, ct, playlist.Uri, canEdit ? playlist.Id : null);
        return View(new PlaylistDetailsViewModel(playlist, canEdit, list, note));
    }

    [HttpPost]
    public async Task<IActionResult> Create(string name, string? description, bool isPublic, CancellationToken ct)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Flash("Give the playlist a name (up to 100 characters).");
            return RedirectToAction(nameof(Index));
        }
        description = description?.Trim() is { Length: > 300 } d ? d[..300] : description?.Trim();

        var playlist = await spotify.CreatePlaylistAsync(CurrentSession, name, description, isPublic, ct);
        ForgetEditablePlaylists();
        Flash($"Created playlist “{name}”");
        return playlist is null ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Details), new { id = playlist.Id });
    }

    [HttpPost]
    public async Task<IActionResult> AddTrack(string id, string uri, string? playlistName, string? returnUrl, CancellationToken ct)
    {
        if (!SpotifyUris.IsTrack(uri) || !SpotifyUris.IsId(id)) return BadRequest();
        await spotify.AddToPlaylistAsync(CurrentSession, id, uri, ct);
        ForgetEditablePlaylists();
        return Done(playlistName is null ? "Added to playlist" : $"Added to {playlistName}", BackTo(returnUrl, "/playlists"));
    }

    [HttpPost]
    public async Task<IActionResult> RemoveTrack(string id, string uri, string? returnUrl, CancellationToken ct)
    {
        if (!SpotifyUris.IsTrack(uri) || !SpotifyUris.IsId(id)) return BadRequest();
        await spotify.RemoveFromPlaylistAsync(CurrentSession, id, uri, ct);
        ForgetEditablePlaylists();
        return Done("Removed from playlist", BackTo(returnUrl, $"/playlists/details/{id}"));
    }
}

public sealed class QueueController(SpotifyApiClient spotify) : AppController
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Title"] = "Queue";
        SpotifyQueue queue;
        try
        {
            queue = await spotify.GetQueueAsync(CurrentSession, ct);
        }
        catch (SpotifyApiException e) when (e.Status == 404)
        {
            queue = new SpotifyQueue(null, []);
        }

        var current = queue.CurrentlyPlaying is { } c ? await TrackListAsync(spotify, [c], ct) : null;
        var next = await TrackListAsync(spotify, queue.Queue ?? [], ct);
        return View(new QueueViewModel(current, next));
    }

    [HttpPost]
    public async Task<IActionResult> Add(string uri, string? returnUrl, CancellationToken ct)
    {
        if (!SpotifyUris.IsTrack(uri)) return BadRequest();
        await spotify.AddToQueueAsync(CurrentSession, uri, ct);
        return Done("Added to the queue", BackTo(returnUrl, "/queue"));
    }
}

public sealed class StatsController(StatsService stats) : AppController
{
    [HttpGet]
    public async Task<IActionResult> Index(string? range, CancellationToken ct)
    {
        ViewData["Title"] = "Stats";
        // The browser's UTC offset (set by app.js) so hours and days are local.
        var offset = int.TryParse(Request.Cookies["tz_offset"], out var o) ? o : 0;
        return View(await stats.GetAsync(CurrentSession, range, offset, ct));
    }
}

public static class SpotifyUris
{
    /// <summary>"spotify:track:" + 22 base-62 characters. Rejects anything else before it reaches Spotify.</summary>
    public static bool IsTrack(string? uri) =>
        uri is { Length: 36 } && uri.StartsWith("spotify:track:", StringComparison.Ordinal) && uri[14..].All(char.IsAsciiLetterOrDigit);

    public static bool IsId(string? id) => id is { Length: 22 } && id.All(char.IsAsciiLetterOrDigit);

    /// <summary>Spotify device IDs are hex/alphanumeric strings (40 characters today); allow some slack.</summary>
    public static bool IsDeviceId(string? id) => id is { Length: > 0 and <= 100 } && id.All(char.IsAsciiLetterOrDigit);

    /// <summary>A playlist, album or artist URI, for "play within this list".</summary>
    public static bool IsContext(string? uri)
    {
        if (uri is null) return false;
        var parts = uri.Split(':');
        return parts.Length == 3 && parts[0] == "spotify" && parts[1] is "playlist" or "album" or "artist" && IsId(parts[2]);
    }
}
