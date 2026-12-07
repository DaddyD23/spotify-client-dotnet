using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SpotifyClient.Web.Data;

namespace SpotifyClient.Web.Services;

public sealed class SpotifyApiException(int status, string message, string? reason = null) : Exception(message)
{
    public const string NoDeviceReason = "NO_ACTIVE_DEVICE";

    public int Status { get; } = status;
    public string? Reason { get; } = reason;

    public static SpotifyApiException NoDevice() => new(404,
        "No active Spotify device. Wait a moment for the in-browser player, or open Spotify on another device.",
        NoDeviceReason);
}

/// <summary>
/// Calls the Spotify Web API on behalf of the signed-in user. All Spotify
/// traffic for pages goes through here, so tokens, retries and errors are
/// handled in one place on the server.
/// </summary>
public sealed class SpotifyApiClient(HttpClient http, SpotifyTokenService tokens, ILogger<SpotifyApiClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(5);

    // ---- Core ----

    private async Task<T?> SendAsync<T>(UserSession session, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var forceRefresh = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = await tokens.GetAsync(session, ct, forceRefresh);
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);

            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized && !forceRefresh)
            {
                forceRefresh = true; // token may have just expired: refresh once and retry
                continue;
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                if (wait > MaxRetryWait) break;
                await Task.Delay(wait, ct);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var error = await ToExceptionAsync(response, ct);
                // Log which call failed (path only: no query string, no token) so errors can be diagnosed.
                logger.LogWarning("Spotify {Method} {Path} failed: {Status} {Reason} {Message}",
                    method, path.Split('?')[0], error.Status, error.Reason ?? "-", error.Message);
                throw error;
            }

            // Player commands often answer 204, or 200 with a non-JSON body.
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (response.StatusCode == HttpStatusCode.NoContent || !mediaType.Contains("json")) return default;
            var text = await response.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<T>(text, Json);
        }
        throw new SpotifyApiException(429, "Spotify is rate limiting requests. Try again in a moment.");
    }

    private Task SendAsync(UserSession session, HttpMethod method, string path, object? body, CancellationToken ct) =>
        SendAsync<JsonElement>(session, method, path, body, ct);

    private static async Task<SpotifyApiException> ToExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                var reason = error.TryGetProperty("reason", out var r) ? r.GetString() : null;
                return new SpotifyApiException(status, message ?? $"Spotify error {status}", reason);
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall through.
        }
        return new SpotifyApiException(status, $"Spotify error {status}");
    }

    private static string Q(string value) => Uri.EscapeDataString(value);

    // ---- User ----

    public Task<SpotifyUser?> GetMeAsync(UserSession s, CancellationToken ct) =>
        SendAsync<SpotifyUser>(s, HttpMethod.Get, "me", null, ct);

    // ---- Player ----

    /// <summary>Null when nothing is active on any device.</summary>
    public Task<SpotifyPlayback?> GetPlaybackAsync(UserSession s, CancellationToken ct) =>
        SendAsync<SpotifyPlayback>(s, HttpMethod.Get, "me/player", null, ct);

    public async Task<List<SpotifyDevice>> GetDevicesAsync(UserSession s, CancellationToken ct) =>
        (await SendAsync<DevicesResponse>(s, HttpMethod.Get, "me/player/devices", null, ct))?.Devices ?? [];

    /// <summary>Play a track, optionally within a playlist so "next" continues through it.</summary>
    public Task PlayAsync(UserSession s, string trackUri, string? contextUri, string? fallbackDeviceId, CancellationToken ct)
    {
        object body = contextUri is null
            ? new { uris = new[] { trackUri } }
            : new { context_uri = contextUri, offset = new { uri = trackUri } };
        return PlayBodyAsync(s, body, fallbackDeviceId, ct);
    }

    /// <summary>Play a list of songs in order (first one starts now). Shuffle applies if it's on.</summary>
    public Task PlayUrisAsync(UserSession s, IReadOnlyList<string> trackUris, string? fallbackDeviceId, CancellationToken ct) =>
        PlayBodyAsync(s, new { uris = trackUris }, fallbackDeviceId, ct);

    private async Task PlayBodyAsync(UserSession s, object body, string? fallbackDeviceId, CancellationToken ct)
    {
        try
        {
            await SendAsync(s, HttpMethod.Put, "me/player/play", body, ct);
        }
        catch (SpotifyApiException e) when (e.Status == 404)
        {
            // Nothing active: start on this browser's player, or the first available device.
            var deviceId = fallbackDeviceId ?? (await GetDevicesAsync(s, ct)).FirstOrDefault(d => d.Id is not null)?.Id;
            if (deviceId is null) throw SpotifyApiException.NoDevice();
            await SendAsync(s, HttpMethod.Put, $"me/player/play?device_id={Q(deviceId)}", body, ct);
        }
    }

    public Task PauseAsync(UserSession s, CancellationToken ct) => SendAsync(s, HttpMethod.Put, "me/player/pause", null, ct);
    public Task ResumeAsync(UserSession s, CancellationToken ct) => SendAsync(s, HttpMethod.Put, "me/player/play", null, ct);
    public Task NextAsync(UserSession s, CancellationToken ct) => SendAsync(s, HttpMethod.Post, "me/player/next", null, ct);
    public Task PreviousAsync(UserSession s, CancellationToken ct) => SendAsync(s, HttpMethod.Post, "me/player/previous", null, ct);

    public Task SeekAsync(UserSession s, int positionMs, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Put, $"me/player/seek?position_ms={Math.Max(0, positionMs)}", null, ct);

    public Task SetVolumeAsync(UserSession s, int percent, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Put, $"me/player/volume?volume_percent={Math.Clamp(percent, 0, 100)}", null, ct);

    public Task SetShuffleAsync(UserSession s, bool on, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Put, $"me/player/shuffle?state={(on ? "true" : "false")}", null, ct);

    public Task SetRepeatAsync(UserSession s, string mode, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Put, $"me/player/repeat?state={Q(mode)}", null, ct);

    public Task TransferAsync(UserSession s, string deviceId, bool play, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Put, "me/player", new { device_ids = new[] { deviceId }, play }, ct);

    // ---- Queue ----

    public async Task<SpotifyQueue> GetQueueAsync(UserSession s, CancellationToken ct)
    {
        var queue = await SendAsync<SpotifyQueue>(s, HttpMethod.Get, "me/player/queue", null, ct);
        return new SpotifyQueue(
            queue?.CurrentlyPlaying is { IsPlayable: true } current ? current : null,
            (queue?.Queue ?? []).Where(t => t.IsPlayable).ToList());
    }

    public async Task AddToQueueAsync(UserSession s, string trackUri, CancellationToken ct)
    {
        try
        {
            await SendAsync(s, HttpMethod.Post, $"me/player/queue?uri={Q(trackUri)}", null, ct);
        }
        catch (SpotifyApiException e) when (e.Status == 404)
        {
            throw SpotifyApiException.NoDevice();
        }
    }

    // ---- Search ----

    /// <summary>Development Mode apps get at most 10 results per request.</summary>
    public const int SearchPageSize = 10;

    public async Task<Paging<SpotifyTrack>> SearchTracksAsync(UserSession s, string query, int offset, CancellationToken ct)
    {
        var path = $"search?type=track&limit={SearchPageSize}&offset={Math.Clamp(offset, 0, 990)}&q={Q(query)}";
        var result = await SendAsync<SearchResponse>(s, HttpMethod.Get, path, null, ct);
        var page = result?.Tracks ?? new Paging<SpotifyTrack>([], null, 0);
        return page with { Items = page.Items.Where(t => t.IsPlayable).ToList() };
    }

    // ---- Playlists ----

    public async Task<List<SpotifyPlaylist>> GetMyPlaylistsAsync(UserSession s, CancellationToken ct) =>
        (await SendAsync<Paging<SpotifyPlaylist>>(s, HttpMethod.Get, "me/playlists?limit=50", null, ct))?.Items ?? [];

    public Task<SpotifyPlaylist?> GetPlaylistAsync(UserSession s, string playlistId, CancellationToken ct) =>
        SendAsync<SpotifyPlaylist>(s, HttpMethod.Get, $"playlists/{Q(playlistId)}", null, ct);

    /// <summary>Since Feb 2026 Development Mode uses /items, and only for playlists you own or collaborate on.</summary>
    public async Task<List<SpotifyTrack>> GetPlaylistTracksAsync(UserSession s, string playlistId, CancellationToken ct)
    {
        var page = await SendAsync<Paging<PlaylistEntry>>(s, HttpMethod.Get, $"playlists/{Q(playlistId)}/items?limit=50", null, ct);
        return (page?.Items ?? [])
            .Select(e => e.Item ?? e.Track)
            .OfType<SpotifyTrack>()
            .Where(t => t.IsPlayable)
            .ToList();
    }

    public Task<SpotifyPlaylist?> CreatePlaylistAsync(UserSession s, string name, string? description, bool isPublic, CancellationToken ct) =>
        SendAsync<SpotifyPlaylist>(s, HttpMethod.Post, "me/playlists",
            new { name, description = description ?? "", @public = isPublic }, ct);

    public Task AddToPlaylistAsync(UserSession s, string playlistId, string trackUri, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Post, $"playlists/{Q(playlistId)}/items", new { uris = new[] { trackUri } }, ct);

    /// <summary>Removes every copy of the track from the playlist.</summary>
    public Task RemoveFromPlaylistAsync(UserSession s, string playlistId, string trackUri, CancellationToken ct) =>
        SendAsync(s, HttpMethod.Delete, $"playlists/{Q(playlistId)}/items", new { items = new[] { new { uri = trackUri } } }, ct);

    // ---- Catalog lookups (for the Stats page) ----

    public Task<SpotifyTrack?> GetTrackAsync(UserSession s, string trackId, CancellationToken ct) =>
        SendAsync<SpotifyTrack>(s, HttpMethod.Get, $"tracks/{Q(trackId)}", null, ct);

    public Task<SpotifyArtistProfile?> GetArtistAsync(UserSession s, string artistId, CancellationToken ct) =>
        SendAsync<SpotifyArtistProfile>(s, HttpMethod.Get, $"artists/{Q(artistId)}", null, ct);

    private sealed record DevicesResponse(List<SpotifyDevice> Devices);
}

public sealed record SpotifyArtistProfile(string Id, string Name, List<SpotifyImage>? Images)
{
    public string? ImageUrl(int minWidth = 64) => SpotifyImages.Pick(Images, minWidth);
}
