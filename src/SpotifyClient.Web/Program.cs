using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SpotifyClient.Web.Auth;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Don't advertise the server software ("Server: Kestrel") to scanners.
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

// ---- Configuration ----
builder.Services.Configure<SpotifyOptions>(builder.Configuration.GetSection("Spotify"));
// Note: no LowercaseUrls. It lowercases route values too, which breaks Spotify
// IDs in URLs (they're case-sensitive: /playlists/details/{id}).
builder.Services.AddSingleton(TimeProvider.System);

// ---- Data (EF Core + SQL Server Express) ----
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("Default")));

// Encryption keys for refresh tokens and the login cookie. Stored outside the
// repo; on Windows the key files are themselves encrypted with DPAPI.
var keyFolder = new DirectoryInfo(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpotifyClient", "keys"));
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("SpotifyClient")
    .PersistKeysToFileSystem(keyFolder);
if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi();

// ---- Spotify ----
builder.Services.AddHttpClient<SpotifyAuthClient>(c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddHttpClient<SpotifyApiClient>(c =>
{
    c.BaseAddress = new Uri("https://api.spotify.com/v1/");
    c.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<AccessTokenCache>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddScoped<SessionService>();
builder.Services.AddScoped<SpotifyTokenService>();
builder.Services.AddScoped<StatsService>();
builder.Services.AddScoped<MixService>();

// ---- Authentication: our own server-side sessions ----
builder.Services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, SessionAuthenticationHandler>(
        SessionAuthenticationHandler.SchemeName, null);

// Everything requires sign-in unless marked [AllowAnonymous].
builder.Services.AddAuthorization(o => o.FallbackPolicy =
    new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

// ---- MVC, with antiforgery checks on every POST/PUT/DELETE ----
builder.Services.AddControllersWithViews(o =>
{
    o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
    o.Filters.Add<SpotifyClient.Web.Controllers.SpotifyExceptionFilter>();
});
builder.Services.AddAntiforgery(o =>
{
    o.HeaderName = "X-CSRF-TOKEN"; // scripts send the token in this header
    o.Cookie.Name = "sc_csrf";
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.HttpOnly = true;
});

// ---- Rate limits (per IP) ----
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(RateLimitPolicies.Auth, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

// Fail fast with clear instructions instead of a confusing error later.
var spotify = app.Services.GetRequiredService<IOptions<SpotifyOptions>>().Value;
if (string.IsNullOrWhiteSpace(spotify.ClientId) || string.IsNullOrWhiteSpace(spotify.ClientSecret))
{
    throw new InvalidOperationException(
        "Spotify ClientId/ClientSecret are not set. In the src/SpotifyClient.Web folder run:\n" +
        "  dotnet user-secrets set \"Spotify:ClientId\" \"<your client id>\"\n" +
        "  dotnet user-secrets set \"Spotify:ClientSecret\" \"<your client secret>\"");
}

// Apply EF Core migrations on start-up (creates the database the first time).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (!db.Database.GetMigrations().Any())
    {
        throw new InvalidOperationException(
            "No EF Core migrations found. In the src/SpotifyClient.Web folder run:\n" +
            "  dotnet ef migrations add InitialCreate");
    }
    db.Database.Migrate();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/home/error");
    app.UseHsts();
    app.UseHttpsRedirection();
}

// Spotify only accepts http:// redirect URIs on 127.0.0.1, not "localhost".
// Cookies are per host, so a login started on localhost would fail on return.
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
    {
        var port = context.Request.Host.Port is int p ? $":{p}" : "";
        context.Response.Redirect($"{context.Request.Scheme}://127.0.0.1{port}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}");
        return;
    }
    await next();
});

app.UseSecurityHeaders();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute("default", "{controller=Search}/{action=Index}/{id?}");

app.Run();
