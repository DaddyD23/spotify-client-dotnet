using SpotifyClient.Web.Controllers;

namespace SpotifyClient.Web.Tests;

/// <summary>
/// Everything the browser sends (track, playlist, device and context IDs) is
/// validated on the server before it reaches Spotify. These tests pin that down.
/// </summary>
public class InputValidationTests
{
    private const string ValidId = "4uLU6hMCjMI75M1A2tKUQC"; // 22 base-62 characters

    [Fact]
    public void Track_uri_with_a_valid_id_is_accepted() =>
        Assert.True(SpotifyUris.IsTrack($"spotify:track:{ValidId}"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("spotify:album:4uLU6hMCjMI75M1A2tKUQC")]   // wrong type
    [InlineData("spotify:track:4uLU6hMCjMI75M1A2tKUQ")]    // too short
    [InlineData("spotify:track:4uLU6hMCjMI75M1A2tKUQCX")]  // too long
    [InlineData("spotify:track:../../me/player/xxxxxxxx")] // path tricks
    [InlineData("spotify:track:4uLU6hMCjMI75M1A2tKU%20")]  // encoded characters
    public void Anything_else_is_rejected_as_a_track(string? uri) =>
        Assert.False(SpotifyUris.IsTrack(uri));

    [Theory]
    [InlineData("spotify:playlist:" + ValidId)]
    [InlineData("spotify:album:" + ValidId)]
    [InlineData("spotify:artist:" + ValidId)]
    public void Playlists_albums_and_artists_are_valid_contexts(string uri) =>
        Assert.True(SpotifyUris.IsContext(uri));

    [Theory]
    [InlineData(null)]
    [InlineData("spotify:user:" + ValidId)]
    [InlineData("spotify:playlist:short")]
    [InlineData("spotify:playlist:" + ValidId + ":extra")]
    [InlineData("https://open.spotify.com/playlist/" + ValidId)]
    public void Other_contexts_are_rejected(string? uri) =>
        Assert.False(SpotifyUris.IsContext(uri));

    [Theory]
    [InlineData("a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", true)]
    [InlineData("", false)]
    [InlineData("device-id-with-dashes", false)]
    [InlineData("device id", false)]
    public void Device_ids_must_be_plain_letters_and_digits(string id, bool expected) =>
        Assert.Equal(expected, SpotifyUris.IsDeviceId(id));

    [Fact]
    public void Device_ids_over_100_characters_are_rejected() =>
        Assert.False(SpotifyUris.IsDeviceId(new string('a', 101)));
}
