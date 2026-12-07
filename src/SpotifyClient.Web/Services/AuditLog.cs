using SpotifyClient.Web.Data;

namespace SpotifyClient.Web.Services;

/// <summary>Adds security events to the current unit of work. The caller saves.</summary>
public sealed class AuditLog(AppDbContext db, TimeProvider time)
{
    public void Record(
        HttpContext http,
        string type,
        int? userId,
        Guid? sessionId,
        string? detail = null,
        string severity = AuditSeverity.Info)
    {
        db.AuditEvents.Add(new AuditEvent
        {
            Type = type,
            Severity = severity,
            UserId = userId,
            SessionId = sessionId,
            Detail = detail is { Length: > 400 } ? detail[..400] : detail,
            IpAddress = RequestInfo.IpAddress(http),
            UserAgent = RequestInfo.UserAgent(http),
            CreatedAt = time.GetUtcNow(),
        });
    }
}
