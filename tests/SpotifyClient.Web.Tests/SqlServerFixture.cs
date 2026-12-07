using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Tests;

/// <summary>
/// A throwaway SQL Server database for integration tests: created before the
/// tests, deleted after. Running against real SQL Server (not an in-memory fake)
/// proves the LINQ queries actually translate to SQL and return the right numbers.
/// Override the server with the SPOTIFYCLIENT_TEST_SQL environment variable.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public string ConnectionString { get; } =
        Environment.GetEnvironmentVariable("SPOTIFYCLIENT_TEST_SQL")
        ?? $"Server=localhost\\SQLEXPRESS;Database=SpotifyClient_Tests_{Guid.NewGuid():N};Trusted_Connection=True;Encrypt=True;TrustServerCertificate=True";

    public AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(ConnectionString).Options);

    public async Task InitializeAsync()
    {
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await using var db = CreateContext();
        await db.Database.EnsureDeletedAsync();
    }
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlServerFixture> { }

/// <summary>Shared helpers for building test data.</summary>
public static class TestData
{
    /// <summary>A valid 22-character Spotify-style ID, e.g. T000000000000000000001.</summary>
    public static string TrackId(int n) => $"T{n:D21}";

    public static async Task<UserSession> NewUserAsync(AppDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var user = new AppUser
        {
            SpotifyUserId = "test" + Guid.NewGuid().ToString("N")[..12],
            CreatedAt = now,
            LastLoginAt = now,
        };
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            User = user,
            TokenHash = SessionService.HashToken(Guid.NewGuid().ToString()),
            EncryptedRefreshToken = "not-used-in-tests",
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now.AddDays(30),
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return session;
    }

    public static PlayEvent Play(int userId, string trackId, DateTimeOffset at, int listenedMs, bool skipped, string? artistId = null) => new()
    {
        UserId = userId,
        TrackId = trackId,
        ArtistId = artistId,
        DurationMs = 200_000,
        ListenedMs = listenedMs,
        Skipped = skipped,
        StartedAt = at,
    };

    /// <summary>
    /// A StatsService wired to a fake Spotify that answers 404 to everything, so
    /// the tests exercise only our SQL queries (name lookups just come back empty).
    /// </summary>
    public static StatsService Stats(AppDbContext db, UserSession session)
    {
        var time = TimeProvider.System;
        var tokenCache = new AccessTokenCache(time);
        tokenCache.Set(session.Id, new SpotifyTokens("test-access-token", 3600, null, ""));
        var audit = new AuditLog(db, time);
        var sessions = new SessionService(db, audit, new EphemeralDataProtectionProvider(), time);
        var auth = new SpotifyAuthClient(new HttpClient(), Options.Create(new SpotifyOptions()));
        var tokens = new SpotifyTokenService(tokenCache, auth, sessions, audit, db, new HttpContextAccessor());
        var spotify = new SpotifyApiClient(
            new HttpClient(new NotFoundHandler()) { BaseAddress = new Uri("https://api.spotify.com/v1/") }, tokens,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SpotifyApiClient>.Instance);
        return new StatsService(db, spotify, new MemoryCache(new MemoryCacheOptions()), time);
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
