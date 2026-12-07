using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace SpotifyClient.Web.Services;

public sealed class SpotifyOptions
{
    public string ClientId { get; set; } = "";

    /// <summary>Kept in dotnet user-secrets, never in the repo or the browser.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>Must match a Redirect URI registered in the Spotify dashboard exactly.</summary>
    public string RedirectUri { get; set; } = "";

}

public sealed record SpotifyTokens(string AccessToken, int ExpiresIn, string? RefreshToken, string Scope);

public sealed record SpotifyProfile(string Id, string? DisplayName);

public sealed class SpotifyAuthException(int status, string error)
    : Exception($"Spotify token request failed ({status}): {error}")
{
    public int Status { get; } = status;

    /// <summary>OAuth error code, for example "invalid_grant" when access was revoked.</summary>
    public string Error { get; } = error;
}

/// <summary>Talks to Spotify's accounts service on the server's behalf.</summary>
public sealed class SpotifyAuthClient(HttpClient http, IOptions<SpotifyOptions> options)
{
    private const string AuthorizeUrl = "https://accounts.spotify.com/authorize";
    private const string TokenUrl = "https://accounts.spotify.com/api/token";
    private const string ProfileUrl = "https://api.spotify.com/v1/me";

    // Least privilege: only what the app's features use. Each one is explained
    // on the Security page (see SecurityController.Scopes).
    public static readonly string[] Scopes =
    [
        "user-read-playback-state",
        "user-read-currently-playing",
        "user-modify-playback-state",
        "streaming",
        "user-read-email",
        "user-read-private",
        "playlist-read-private",
        "playlist-modify-private",
        "playlist-modify-public",
    ];

    private readonly SpotifyOptions _options = options.Value;

    public string BuildAuthorizeUrl(string state, string codeChallenge) =>
        QueryHelpers.AddQueryString(AuthorizeUrl, new Dictionary<string, string?>
        {
            ["client_id"] = _options.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = _options.RedirectUri,
            ["scope"] = string.Join(' ', Scopes),
            ["state"] = state,
            // PKCE on top of the client secret: defense in depth if a code leaks.
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = codeChallenge,
        });

    public Task<SpotifyTokens> ExchangeCodeAsync(string code, string codeVerifier, CancellationToken ct) =>
        TokenRequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = _options.RedirectUri,
            ["code_verifier"] = codeVerifier,
        }, ct);

    public Task<SpotifyTokens> RefreshAsync(string refreshToken, CancellationToken ct) =>
        TokenRequestAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, ct);

    public async Task<SpotifyProfile> GetProfileAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProfileUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var me = await response.Content.ReadFromJsonAsync<ProfileJson>(ct)
            ?? throw new InvalidOperationException("Empty profile response from Spotify.");
        return new SpotifyProfile(me.Id, me.DisplayName);
    }

    private async Task<SpotifyTokens> TokenRequestAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl)
        {
            Content = new FormUrlEncodedContent(form),
        };
        // Confidential client: the server proves who it is with the client secret.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new SpotifyAuthException((int)response.StatusCode, ReadErrorCode(body));
        }

        var token = await response.Content.ReadFromJsonAsync<TokenJson>(ct)
            ?? throw new InvalidOperationException("Empty token response from Spotify.");
        return new SpotifyTokens(token.AccessToken, token.ExpiresIn, token.RefreshToken, token.Scope ?? "");
    }

    private static string ReadErrorCode(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() ?? "unknown"
                : "unknown";
        }
        catch (JsonException)
        {
            return "unknown";
        }
    }

    private sealed record TokenJson(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("scope")] string? Scope);

    private sealed record ProfileJson(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("display_name")] string? DisplayName);
}
