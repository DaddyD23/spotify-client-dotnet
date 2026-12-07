using System.Net;
using System.Net.Sockets;

namespace SpotifyClient.Web.Services;

/// <summary>Turns raw request details into something safe and readable for the UI.</summary>
public static class RequestInfo
{
    public static string? IpAddress(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    public static string? UserAgent(HttpContext http)
    {
        var ua = http.Request.Headers.UserAgent.ToString();
        return string.IsNullOrWhiteSpace(ua) ? null : ua.Length > 512 ? ua[..512] : ua;
    }

    /// <summary>"Edge on Windows" style label. Deliberately simple: good enough to spot a stranger.</summary>
    public static string DescribeBrowser(string? userAgent)
    {
        if (string.IsNullOrEmpty(userAgent)) return "Unknown browser";

        var browser =
            userAgent.Contains("Edg/") ? "Edge" :
            userAgent.Contains("OPR/") ? "Opera" :
            userAgent.Contains("Firefox/") ? "Firefox" :
            userAgent.Contains("Chrome/") ? "Chrome" :
            userAgent.Contains("Safari/") ? "Safari" :
            "Unknown browser";

        var os =
            userAgent.Contains("Windows") ? "Windows" :
            userAgent.Contains("iPhone") || userAgent.Contains("iPad") ? "iOS" :
            userAgent.Contains("Mac OS X") ? "macOS" :
            userAgent.Contains("Android") ? "Android" :
            userAgent.Contains("Linux") ? "Linux" :
            "unknown OS";

        return $"{browser} on {os}";
    }

    /// <summary>
    /// Shows enough of the IP address to recognize a network without exposing
    /// the full address: 203.0.113.x, or the first half of an IPv6 address.
    /// </summary>
    public static string DescribeLocation(string? ipAddress)
    {
        if (ipAddress is null || !IPAddress.TryParse(ipAddress, out var ip)) return "Unknown network";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return "This computer";

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return $"{b[0]}.{b[1]}.{b[2]}.x";
        }

        var groups = ip.ToString().Split(':');
        return string.Join(':', groups.Take(Math.Min(3, groups.Length))) + ":…";
    }
}
