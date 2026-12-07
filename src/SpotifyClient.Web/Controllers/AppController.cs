using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using SpotifyClient.Web.Auth;
using SpotifyClient.Web.Data;
using SpotifyClient.Web.Models;
using SpotifyClient.Web.Services;

namespace SpotifyClient.Web.Controllers;

/// <summary>Base class for signed-in pages: current session and shared helpers.</summary>
public abstract class AppController : Controller
{
    protected UserSession CurrentSession => HttpContext.CurrentSession();

    protected string SpotifyUserId => CurrentSession.User.SpotifyUserId;

    /// <summary>Shown as a toast on the next page.</summary>
    protected void Flash(string message) => TempData["Flash"] = message;

    /// <summary>JSON for scripts ("add to queue" etc.), a redirect for normal form posts.</summary>
    protected IActionResult Done(string message, string redirectTo)
    {
        if (Request.WantsJson()) return Json(new { message });
        Flash(message);
        return LocalRedirect(redirectTo);
    }

    /// <summary>Where to go back to after a form post: the page it came from, if it's ours.</summary>
    protected string BackTo(string? returnUrl, string fallback) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : fallback;

    private string PlaylistCacheKey => $"editable-playlists:{CurrentSession.Id}";

    /// <summary>Playlists the user can add songs to, for the "⋯" menu. Cached for 2 minutes.</summary>
    protected async Task<List<SpotifyPlaylist>> EditablePlaylistsAsync(SpotifyApiClient spotify, CancellationToken ct)
    {
        var cache = HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
        return await cache.GetOrCreateAsync(PlaylistCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
            var all = await spotify.GetMyPlaylistsAsync(CurrentSession, ct);
            return all.Where(p => p.CanEdit(SpotifyUserId)).ToList();
        }) ?? [];
    }

    protected void ForgetEditablePlaylists() =>
        HttpContext.RequestServices.GetRequiredService<IMemoryCache>().Remove(PlaylistCacheKey);

    protected async Task<TrackListModel> TrackListAsync(
        SpotifyApiClient spotify, IReadOnlyList<SpotifyTrack> tracks, CancellationToken ct,
        string? contextUri = null, string? removeFromPlaylistId = null) =>
        new(tracks, await EditablePlaylistsAsync(spotify, ct), contextUri, removeFromPlaylistId,
            Request.Path + Request.QueryString);
}

/// <summary>Turns Spotify errors into a friendly page or a JSON error for scripts.</summary>
public sealed class SpotifyExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var request = context.HttpContext.Request;
        switch (context.Exception)
        {
            case SpotifySessionEndedException:
                context.Result = request.IsBackgroundRequest() || request.WantsJson()
                    ? new UnauthorizedResult()
                    : new RedirectResult("/account/login?error=spotify_access_ended");
                context.ExceptionHandled = true;
                break;

            case SpotifyApiException e:
                // Scripts (API calls, "add to queue") get JSON; page loads,
                // including soft navigation, get a friendly error page.
                var wantsJson = request.Path.StartsWithSegments("/api") || request.WantsJson();
                var message = e.Status == 403
                    ? "Spotify refused that. It needs Premium, and your account must be listed under User Management in the Spotify dashboard."
                    : e.Message;
                if (wantsJson)
                {
                    context.Result = new ObjectResult(new { error = message })
                    {
                        StatusCode = e.Status is >= 400 and < 500 ? e.Status : StatusCodes.Status502BadGateway,
                    };
                }
                else
                {
                    context.Result = new ViewResult
                    {
                        ViewName = "SpotifyError",
                        ViewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary(
                            new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(),
                            context.ModelState) { Model = message },
                    };
                }
                context.ExceptionHandled = true;
                break;
        }
    }
}
