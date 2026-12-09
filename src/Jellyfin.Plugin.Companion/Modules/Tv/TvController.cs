using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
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
    private readonly TvEventHub? _eventHub;
    private readonly IAuthorizationContext? _authorizationContext;

    public TvController(
        TvCatalogService catalog,
        IUserManager userManager,
        TvEventHub? eventHub = null,
        IAuthorizationContext? authorizationContext = null)
    {
        _catalog = catalog;
        _userManager = userManager;
        _eventHub = eventHub;
        _authorizationContext = authorizationContext;
    }

    internal TimeSpan SseKeepaliveInterval { get; set; } = TimeSpan.FromSeconds(25);

    [HttpGet("status")]
    public async Task<ActionResult<TvStatusResponse>> GetStatus()
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        return Ok(_catalog.GetStatus(user));
    }

    [HttpGet("profiles")]
    public async Task<ActionResult<TvProfilesResponse>> GetProfiles()
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        var users = _userManager.GetUsers() ?? [];
        return Ok(_catalog.GetProfiles(user, users));
    }

    [HttpGet("qbit-config")]
    public async Task<ActionResult<TvQbitConfigResponse>> GetQbitConfig()
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        return Ok(_catalog.GetQbitConfig(user));
    }

    [HttpGet("qbit/stream")]
    [HttpHead("qbit/stream")]
    public async Task<IActionResult> StreamQbitFile([FromQuery] string? path)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();

        var (fullPath, contentType, statusCode, error) = await _catalog.TryResolveQbitStreamFileAsync(
            user,
            path,
            HttpContext?.RequestAborted ?? CancellationToken.None).ConfigureAwait(false);
        if (statusCode != StatusCodes.Status200OK || string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(contentType))
        {
            return StatusCode(statusCode, error);
        }

        FileStream stream;
        try
        {
            stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 65536,
                useAsync: true);
        }
        catch (FileNotFoundException)
        {
            return NotFound("Requested video file was not found.");
        }
        catch (DirectoryNotFoundException)
        {
            return NotFound("Requested video file was not found.");
        }
        catch (UnauthorizedAccessException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Access to requested video file was denied.");
        }

        return File(stream, contentType, enableRangeProcessing: true);
    }

    [HttpGet("diagnostics")]
    public async Task<ActionResult<TvDiagnosticsResponse>> GetDiagnostics()
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        return Ok(_catalog.GetDiagnostics(user));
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
        [FromQuery] int? year = null,
        [FromQuery] bool? unwatched = null,
        [FromQuery] bool? favorite = null,
        [FromQuery] string? studio = null,
        [FromQuery] string? country = null,
        [FromQuery] string? person = null,
        [FromQuery(Name = "min_rating")] double? minRating = null,
        [FromQuery] string? media = null,
        [FromQuery(Name = "include_playback")] bool includePlayback = true)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        var result = _catalog.GetCatalog(
            user,
            kind,
            offset,
            limit,
            sort,
            genre,
            year,
            unwatched,
            favorite,
            studio,
            country,
            person,
            minRating,
            media,
            includePlayback);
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

    [HttpPost("items/{id}/user-data")]
    public async Task<ActionResult<TvUserDataUpdateResponse>> UpdateUserData(
        [FromRoute] string id,
        [FromBody] TvUserDataUpdateRequest? request,
        CancellationToken cancellationToken = default)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        if (!Guid.TryParse(id, out var itemId) || itemId == Guid.Empty) return BadRequest("Invalid item id.");

        var (response, statusCode, error) = _catalog.UpdateUserData(user, itemId, request, cancellationToken);
        return statusCode switch
        {
            200 => Ok(response),
            404 => NotFound(error),
            _ => BadRequest(error),
        };
    }

    [HttpPost("library/refresh")]
    public async Task<ActionResult<TvLibraryRefreshResponse>> RefreshLibrary(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TvLibraryRefreshRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsTvApiEnabled()) return NotFound();
        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null) return Unauthorized();
        if (!user.HasPermission(PermissionKind.IsAdministrator)) return Forbid();
        var result = await _catalog.RefreshLibraryAsync(request, cancellationToken).ConfigureAwait(false);
        return Accepted(result);
    }

    [HttpGet("events")]
    public async Task GetEvents()
    {
        if (!IsTvApiEnabled())
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var user = await ResolveUserAsync().ConfigureAwait(false);
        if (user is null)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var ct = HttpContext.RequestAborted;
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        var revision = _catalog.GetCurrentRevision(user);
        var connectedPayload = JsonSerializer.Serialize(new TvConnectedEvent
        {
            ApiVersion = 1,
            Revision = revision,
        });

        try
        {
            await WriteSseAsync($"event: connected\ndata: {connectedPayload}\n\n", ct).ConfigureAwait(false);

            if (_eventHub is null)
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(SseKeepaliveInterval, ct).ConfigureAwait(false);
                    await WriteSseAsync(": ping\n\n", ct).ConfigureAwait(false);
                }

                return;
            }

            using var subscription = _eventHub.Subscribe(user.Id);
            var reader = subscription.Reader;

            while (!ct.IsCancellationRequested)
            {
                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                keepaliveCts.CancelAfter(SseKeepaliveInterval);

                bool hasData;
                try
                {
                    hasData = await reader.WaitToReadAsync(keepaliveCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await WriteSseAsync(": ping\n\n", ct).ConfigureAwait(false);
                    continue;
                }

                if (!hasData)
                {
                    break;
                }

                var builder = new StringBuilder();
                while (reader.TryRead(out var tvEvent))
                {
                    var payload = JsonSerializer.Serialize(tvEvent);
                    builder.Append("event: ").Append(tvEvent.Kind).Append('\n')
                        .Append("data: ").Append(payload).Append("\n\n");
                }

                if (builder.Length > 0)
                {
                    await WriteSseAsync(builder.ToString(), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal client disconnect.
        }
    }

    private async Task WriteSseAsync(string frame, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        await Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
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
