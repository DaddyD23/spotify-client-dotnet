using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Tests;

/// <summary>Session cookies are stored only as hashes, and the UI never shows full IP addresses.</summary>
public class SessionAndPrivacyTests
{
    [Fact]
    public void Session_token_hash_is_a_32_byte_sha256() =>
        Assert.Equal(32, SessionService.HashToken("any-cookie-value").Length);

    [Fact]
    public void Same_cookie_always_hashes_the_same_so_it_can_be_looked_up() =>
        Assert.Equal(SessionService.HashToken("abc"), SessionService.HashToken("abc"));

    [Fact]
    public void Different_cookies_hash_differently() =>
        Assert.NotEqual(SessionService.HashToken("abc"), SessionService.HashToken("abd"));

    [Fact]
    public void The_hash_does_not_contain_the_cookie_value()
    {
        var cookie = "secret-cookie-value";
        var hashText = Convert.ToHexString(SessionService.HashToken(cookie));
        Assert.DoesNotContain(Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(cookie)), hashText);
    }

    [Theory]
    [InlineData("203.0.113.57", "203.0.113.x")]
    [InlineData("::ffff:198.51.100.7", "198.51.100.x")] // IPv4 written as IPv6
    [InlineData("127.0.0.1", "This computer")]
    [InlineData("::1", "This computer")]
    [InlineData(null, "Unknown network")]
    [InlineData("not-an-ip", "Unknown network")]
    public void Ip_addresses_are_masked_for_display(string? ip, string expected) =>
        Assert.Equal(expected, RequestInfo.DescribeLocation(ip));

    [Fact]
    public void Ipv6_addresses_keep_only_the_network_part()
    {
        var shown = RequestInfo.DescribeLocation("2001:db8:85a3::8a2e:370:7334");
        Assert.StartsWith("2001:db8:85a3", shown);
        Assert.DoesNotContain("7334", shown);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0", "Edge on Windows")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0", "Firefox on Windows")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1", "Safari on iOS")]
    [InlineData(null, "Unknown browser")]
    public void Browsers_are_described_in_plain_words(string? userAgent, string expected) =>
        Assert.Equal(expected, RequestInfo.DescribeBrowser(userAgent));
}
