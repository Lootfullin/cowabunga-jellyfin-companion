using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Jellyfin.Plugin.Companion.Modules.Tv;

[ApiController]
[Authorize]
[Route("Cowabunga/Tv/v1")]
public sealed class TvController : ControllerBase
{
    private const string JellyfinUserIdClaim = "Jellyfin-UserId";

    private readonly TvCatalogService _catalog;
    private readonly IUserManager _userManager;
    private readonly IAuthorizationContext? _authorizationContext;

    public TvController(
        TvCatalogService catalog,
        IUserManager userManager,
        IAuthorizationContext? authorizationContext = null)
    {
        _catalog = catalog;
        _userManager = userManager;
        _authorizationContext = authorizationContext;
    }

    [HttpGet("status")]
    public async Task<ActionResult<TvStatusResponse>> GetStatus()
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        return Ok(_catalog.GetStatus(user));
    }

    [HttpGet("home")]
    public async Task<ActionResult<TvHomeResponse>> GetHome([FromQuery] int limit = 20)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        return Ok(_catalog.GetHome(user, limit));
    }

    [HttpGet("catalog/{kind}")]
    public async Task<ActionResult<TvCatalogResponse>> GetCatalog(
        [FromRoute] string kind,
        [FromQuery] int offset = 0,
        [FromQuery] int limit = 60,
        [FromQuery] string sort = "recent",
        [FromQuery] string? genre = null,
        [FromQuery] int? year = null)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        var result = _catalog.GetCatalog(user, kind, offset, limit, sort, genre, year);
        return result is null ? BadRequest("Unsupported catalog kind.") : Ok(result);
    }

    [HttpGet("cards/{id}")]
    public async Task<ActionResult<TvCardResponse>> GetCard([FromRoute] string id)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        if (!Guid.TryParse(id, out var itemId) || itemId == Guid.Empty) return BadRequest("Invalid item id.");
        var card = _catalog.GetCard(user, itemId);
        return card is null ? NotFound() : Ok(card);
    }

    [HttpGet("series/{seriesId}/seasons/{seasonId}/episodes")]
    public async Task<ActionResult<TvSeasonEpisodesResponse>> GetSeasonEpisodes(
        [FromRoute] string seriesId,
        [FromRoute] string seasonId)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        if (!Guid.TryParse(seriesId, out var parsedSeriesId) || parsedSeriesId == Guid.Empty
            || !Guid.TryParse(seasonId, out var parsedSeasonId) || parsedSeasonId == Guid.Empty)
        {
            return BadRequest("Invalid series or season id.");
        }

        var response = _catalog.GetSeasonEpisodes(user, parsedSeriesId, parsedSeasonId);
        return response is null ? NotFound() : Ok(response);
    }

    [HttpGet("search")]
    public async Task<ActionResult<TvSearchResponse>> Search(
        [FromQuery(Name = "q")] string? query = null,
        [FromQuery] int limit = 20)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        return Ok(_catalog.Search(user, query, limit));
    }

    [HttpGet("people/{name}/items")]
    public async Task<ActionResult<TvPersonItemsResponse>> GetPersonItems(
        [FromRoute] string name,
        [FromQuery] int limit = 40)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        var decoded = Uri.UnescapeDataString(name ?? string.Empty).Trim();
        if (decoded.Length == 0) return BadRequest("Person name is required.");
        return Ok(_catalog.GetPersonItems(user, decoded, limit));
    }

    [HttpPost("playback/report")]
    public async Task<ActionResult<TvPlaybackReportResponse>> ReportPlayback(
        [FromBody] TvPlaybackReportRequest? request,
        CancellationToken cancellationToken)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();

        var (response, statusCode, error) = _catalog.ReportPlayback(user, request, cancellationToken);
        return statusCode switch
        {
            200 => Ok(response),
            404 => NotFound(error),
            _ => BadRequest(error),
        };
    }

    [HttpPost("library/refresh")]
    public async Task<ActionResult<TvLibraryRefreshResponse>> RefreshLibrary(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TvLibraryRefreshRequest? request = null)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        if (!user.HasPermission(PermissionKind.IsAdministrator)) return Forbid();
        var result = _catalog.TriggerRefresh(request);
        return Accepted(result);
    }

    private static bool IsTvApiEnabled() => CompanionPlugin.GetConfiguration().EnableTvApi;

    private async Task<User?> ResolveUserAsync()
    {
        if (TryGetUserIdFromClaims(User, out var userId))
        {
            var user = _userManager.GetUserById(userId);
            if (user is not null)
            {
                return user;
            }
        }

        if (_authorizationContext is not null && HttpContext?.Request is not null)
        {
            try
            {
                var auth = await _authorizationContext.GetAuthorizationInfo(HttpContext.Request).ConfigureAwait(false);
                if (auth.User is not null)
                {
                    return auth.User;
                }

                if (auth.UserId != Guid.Empty)
                {
                    return _userManager.GetUserById(auth.UserId);
                }
            }
            catch
            {
                // Fall through to unauthorized.
            }
        }

        return null;
    }

    internal static bool TryGetUserIdFromClaims(ClaimsPrincipal? principal, out Guid userId)
    {
        userId = Guid.Empty;
        if (principal is null)
        {
            return false;
        }

        foreach (var claimType in new[] { JellyfinUserIdClaim, ClaimTypes.NameIdentifier, "sub" })
        {
            var raw = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out var parsed) && parsed != Guid.Empty)
            {
                userId = parsed;
                return true;
            }
        }

        return false;
    }
}
