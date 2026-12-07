# Spotify Client (.NET)

A security-first Spotify player built on the Microsoft stack: **ASP.NET Core MVC
(.NET 11)**, **Entity Framework Core + LINQ**, **SQL Server 2025 Express** and
**Tailwind CSS**. Pages are rendered on the server with Razor; the server does
all Spotify API calls, owns the login, and stores the app's data in SQL Server.

**Features**

- Plays music in the browser (Spotify Web Playback SDK) or controls any of your Spotify devices
- Search, playlists (create, add, remove), queue, device switching
- Player bar: draggable seek bar, −10 / +30 second skips, volume, shuffle, repeat, click-to-enlarge album art
- Keyboard: `Space` play/pause, `←`/`→` seek 10 s, `Shift+←`/`Shift+→` previous/next, `/` search
- **Stats:** listening time, top songs and artists, skip rate, streaks, listening by hour and by day
- **Security center:** every signed-in browser with sign-out, "sign out everywhere else", a security activity log with new-browser and stolen-cookie warnings, download or delete your data
- Music keeps playing while you move between pages (only `<main>` is swapped)

## Architecture

```
Browser ──HTML pages──▶ ASP.NET Core MVC (Razor + Tailwind)
   │                         │  Controllers ─▶ SpotifyApiClient ─▶ Spotify Web API
   │                         │  EF Core + LINQ ─▶ SQL Server 2025 Express
   │                         │  Data Protection (refresh tokens encrypted at rest)
   └── player.js ──JSON──▶ /api/player/* (commands)    /api/plays (listening history)
        └─ Spotify Web Playback SDK (audio; needs a short-lived token in the page)
```

| Layer | What's here |
|---|---|
| `Controllers/` | MVC pages (Search, Playlists, Queue, Stats, Security, Account) and two small JSON APIs for the player |
| `Services/` | Spotify API client, OAuth client, token refresh, sessions, audit log, stats queries |
| `Data/` | EF Core entities and `AppDbContext` (users, sessions, audit events, plays) |
| `Auth/` | Custom authentication handler for the server-side sessions, security headers |
| `Views/` | Razor views styled with Tailwind; `_TrackList` partial reused on every page |
| `wwwroot/js/` | `app.js` (soft navigation, toasts) and `player.js` (player bar) |

### Data model

| Table | Purpose |
|---|---|
| `Users` | Spotify user ID, display name, first and last sign-in |
| `Sessions` | One per signed-in browser: SHA-256 of the cookie, encrypted refresh token, expiry, revocation |
| `AuditEvents` | Security log: logins, sign-outs, new-browser and blocked-session warnings |
| `PlayEvents` | Each listen: track and artist IDs, duration, time listened, skipped |

**Only data the app creates is stored.** Song names, artwork and playlists are
always fetched live from Spotify (catalog lookups are cached in memory for an
hour). Spotify's Developer Terms don't allow building a database of Spotify
content, so the schema is designed around that.

### EF Core + LINQ highlights (`Services/StatsService.cs`)

- One composable `IQueryable` per page, filtered by user and date range, so every statistic is a single SQL statement
- `GroupBy` + `Count`/`Sum`/conditional `Count` for top songs, top artists and most-skipped (`HAVING` via `Where` after `GroupBy`)
- Time-zone-aware grouping by hour and by day pushed into SQL (`DATEADD` + `DATEPART` / `CONVERT(date)`)
- `AsNoTracking()` and projections to anonymous types for read-only queries
- Keyset pagination for the activity log (`Id < cursor`), which stays fast as the table grows
- Composite indexes on `(UserId, StartedAt)` and `(UserId, TrackId)` to match those queries
- `ExecuteDeleteAsync` plus `ON DELETE CASCADE` for "delete my data"

## Security design

| Concern | What the app does |
|---|---|
| Login | Server-side OAuth (confidential client: client secret + PKCE), `state` checked in constant time against an encrypted, signed, 10-minute cookie |
| Client secret | `dotnet user-secrets`, never in the repo; the app refuses to start without it |
| Refresh tokens | Encrypted with ASP.NET Core Data Protection before saving; on Windows the key ring is protected with DPAPI; never sent to the browser |
| Session cookie | 256-bit random, `HttpOnly`, `SameSite=Lax`; only its SHA-256 hash is stored; 7 days idle / 30 days absolute; revocable |
| CSRF | ASP.NET Core antiforgery on every POST (forms and scripts) |
| XSS | Razor encodes all output; scripts use `textContent`; strict Content Security Policy (no inline script or style) |
| Clickjacking | `frame-ancestors 'none'` + `X-Frame-Options: DENY` |
| Input | Spotify IDs/URIs validated server-side; play reports clamped; redirects restricted to local URLs |
| Abuse | Per-IP rate limits (stricter on login); `AllowedHosts` restricted |
| Detection | Requests from signed-out sessions are blocked and logged; sign-ins from new browsers are flagged |
| Privacy | IPs shown masked; export omits credentials and is a POST (a link elsewhere can't trigger it); delete is a hard delete with cascades |
| Data integrity | Play reports are validated and clamped, and an account can't report more than an hour of listening per hour |
| Log flooding | A replayed signed-out cookie is blocked every time but logged at most once per 10 minutes |

## Run it

**Install once**
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- [SQL Server 2025 Express](https://www.microsoft.com/sql-server/sql-server-downloads) (Basic install creates `localhost\SQLEXPRESS`)
- [Node.js](https://nodejs.org) LTS, only to compile Tailwind CSS
- EF Core tools: `dotnet tool install --global dotnet-ef`

**Spotify dashboard** ([developer.spotify.com/dashboard](https://developer.spotify.com/dashboard)): in your app's
settings add the Redirect URI `http://127.0.0.1:5080/account/callback`, tick **Web API** and
**Web Playback SDK**, and copy the **Client ID** and **Client secret**.

**Then, from `src/SpotifyClient.Web`:**
```
npm install
dotnet user-secrets set "Spotify:ClientId" "<client id>"
dotnet user-secrets set "Spotify:ClientSecret" "<client secret>"
dotnet ef migrations add InitialCreate
dotnet run
```
Open http://127.0.0.1:5080. The database is created by the migration on first run.
While styling, `npm run css:watch` rebuilds Tailwind on save (`dotnet build` also runs it).

## Tests

`tests/SpotifyClient.Web.Tests` (xUnit) covers the security-critical and data logic:

| Area | What's checked |
|---|---|
| Input validation | Track, playlist, device and context IDs; path tricks and malformed values rejected |
| Sessions and privacy | Cookies stored only as SHA-256 hashes; IPs masked for display; browser descriptions |
| Stats (integration) | Totals, top songs, skip rate, date ranges and time-zone grouping, computed by SQL Server |
| Data isolation | One user's stats never include another user's plays |
| Mix service | Favourites picked, skipped songs left out, exclusions respected |
| Play reports | Bad IDs rejected, short taps ignored, values clamped, "an hour per hour" cap enforced |

Integration tests run against a real SQL Server (a throwaway `SpotifyClient_Tests_*` database
that is created and deleted automatically), so they prove the LINQ queries translate to SQL.
Run everything from the repo root:

```
dotnet test
```

## Before going to production

Serve over HTTPS (cookies then become `Secure` automatically and HSTS turns on),
use a SQL login or managed identity instead of `TrustServerCertificate=True`,
store Data Protection keys somewhere shared if more than one server runs the app,
and add a retention job for old security events and plays.

## Spotify Development Mode limits

The app owner needs Spotify Premium; up to five users can be added under
**User Management**; search returns at most 10 results per page; playlist
contents are only available for playlists you own or collaborate on.
