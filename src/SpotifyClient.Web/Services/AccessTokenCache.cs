using System.Collections.Concurrent;

namespace SpotifyClient.Web.Services;

/// <summary>
/// Keeps each session's short-lived Spotify access token in server memory, and
/// makes sure only one refresh per session runs at a time (several tabs asking
/// at once would otherwise race and could invalidate a rotated refresh token).
/// </summary>
public sealed class AccessTokenCache(TimeProvider time)
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);

    private sealed record Entry(string Token, DateTimeOffset ExpiresAt, string Scope);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public sealed record Result(string AccessToken, int ExpiresIn, string Scope);

    public async Task<Result> GetAsync(Guid sessionId, Func<Task<SpotifyTokens>> refresh)
    {
        if (TryGetFresh(sessionId, out var cached)) return cached;

        var gate = _locks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            // Another request may have refreshed while we waited.
            if (TryGetFresh(sessionId, out cached)) return cached;
            var tokens = await refresh();
            Set(sessionId, tokens);
            return ToResult(_entries[sessionId]);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Set(Guid sessionId, SpotifyTokens tokens) =>
        _entries[sessionId] = new Entry(tokens.AccessToken, time.GetUtcNow().AddSeconds(tokens.ExpiresIn), tokens.Scope);

    public void Remove(Guid sessionId)
    {
        _entries.TryRemove(sessionId, out _);
        _locks.TryRemove(sessionId, out _); // a waiter holding the old lock still finishes normally
    }

    private bool TryGetFresh(Guid sessionId, out Result result)
    {
        if (_entries.TryGetValue(sessionId, out var e) && e.ExpiresAt - time.GetUtcNow() > RefreshMargin)
        {
            result = ToResult(e);
            return true;
        }
        result = null!;
        return false;
    }

    private Result ToResult(Entry e) =>
        new(e.Token, (int)Math.Max(0, (e.ExpiresAt - time.GetUtcNow()).TotalSeconds), e.Scope);
}
