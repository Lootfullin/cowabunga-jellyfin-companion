using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace RussianMetadata;

public partial class RussianEpisodeProvider : IRemoteMetadataProvider<Episode, EpisodeInfo>, ICustomMetadataProvider<Episode>
{
    private const string TmdbApiBase = "https://api.themoviedb.org/3";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly CompanionHttpClientFactory _httpClients;
    private readonly ILogger<RussianEpisodeProvider> _logger;
    private CompanionPlugin CurrentPlugin => CompanionPlugin.Instance!;

    [GeneratedRegex(@"\b(tt\d{7,})\b")]
    private static partial Regex ImdbIdRegex();

    [GeneratedRegex(@"[Ss](\d+)[.\s_-]*[Ee](\d+)")]
    private static partial Regex SeasonEpisodeRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})[xX](\d{1,3})(?!\d)")]
    private static partial Regex SeasonEpisodeAltRegex();

    public RussianEpisodeProvider(
        CompanionHttpClientFactory httpClients,
        ILogger<RussianEpisodeProvider> logger)
    {
        _httpClients = httpClients;
        _logger = logger;
    }

    public string Name => CompanionPlugin.MetadataProviderName;

    public Task<MetadataResult<Episode>> GetMetadata(EpisodeInfo info, CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.AllowsPath(CompanionModule.Metadata, info.Path)) return Task.FromResult(new MetadataResult<Episode>());

        var result = new MetadataResult<Episode>();

        _logger.LogInformation(
            "RussianMetadata (Episode): GetMetadata — Series='{Name}', S{Season}E{Episode}, SeriesTmdbId={Tmdb}",
            info.Name ?? "?",
            info.ParentIndexNumber,
            info.IndexNumber,
            info.SeriesProviderIds.TryGetValue("Tmdb", out var tid) ? tid : "N/A");

        return Task.FromResult(result);
    }

    public async Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.Allows(CompanionModule.Metadata, item) || item.IsLocked) return ItemUpdateType.None;

        _logger.LogInformation(
            "RussianMetadata (Episode): FetchAsync — '{Name}' (Series={SeriesId})",
            item.Name, item.SeriesId);

        // Need series TMDB ID + season/episode numbers
        int seasonNumber, episodeNumber;

        if (item.ParentIndexNumber.HasValue && item.IndexNumber.HasValue)
        {
            seasonNumber = item.ParentIndexNumber.Value;
            episodeNumber = item.IndexNumber.Value;
        }
        else
        {
            // Episode entity may not have ParentIndexNumber/IndexNumber populated
            // during metadata refresh; try to extract from file path.
            if (!TryParseSeasonEpisode(item.Path, out seasonNumber, out episodeNumber))
            {
                _logger.LogWarning(
                    "RussianMetadata (Episode): Missing season/episode for '{Name}' (path={Path}), skipping",
                    item.Name, item.Path);
                return ItemUpdateType.None;
            }

            _logger.LogInformation(
                "RussianMetadata (Episode): Parsed S{Season}E{Episode} from path",
                seasonNumber, episodeNumber);

            // Restore missing season/episode numbers so Jellyfin sorts correctly
            if (!item.ParentIndexNumber.HasValue)
                item.ParentIndexNumber = seasonNumber;
            if (!item.IndexNumber.HasValue)
                item.IndexNumber = episodeNumber;
        }

        // Get series TMDB ID from parent Series (episodes have their own Tmdb ID)
        var seriesTmdbId = item.FindParent<Series>()?.ProviderIds?.TryGetValue("Tmdb", out var sid) == true
            ? sid
            : null;

        _logger.LogInformation(
            "RussianMetadata (Episode): Series TMDB ID from FindParent: {TmdbId}",
            seriesTmdbId ?? "N/A");

        if (string.IsNullOrEmpty(seriesTmdbId))
        {
            _logger.LogWarning(
                "RussianMetadata (Episode): No TMDB ID for series of '{Name}', skipping",
                item.Name);
            return ItemUpdateType.None;
        }

        var config = CurrentPlugin.Configuration;
        var tmdbApiKey = TmdbApiKeyResolver.Resolve(config);

        if (string.IsNullOrEmpty(tmdbApiKey))
        {
            _logger.LogWarning(
                "RussianMetadata (Episode): Jellyfin TMDB integration is unavailable, skipping");
            return ItemUpdateType.None;
        }

        bool success = await TryTmdbEpisode(
            seriesTmdbId,
            seasonNumber,
            episodeNumber,
            config,
            tmdbApiKey,
            item,
            cancellationToken).ConfigureAwait(false);

        if (success)
        {
            _logger.LogInformation(
                "RussianMetadata (Episode): Applied Russian data for S{Season}E{Episode} of series {TmdbId}",
                seasonNumber, episodeNumber, seriesTmdbId);
            return ItemUpdateType.MetadataEdit;
        }

        _logger.LogInformation("RussianMetadata (Episode): No Russian data for '{Name}'", item.Name);
        return ItemUpdateType.None;
    }

    internal static bool TryParseSeasonEpisode(string? path, out int season, out int episode)
    {
        season = 0;
        episode = 0;
        if (string.IsNullOrEmpty(path)) return false;

        // Try S01E01 / S01.E01 / S01 E01 / S01-E01
        var match = SeasonEpisodeRegex().Match(path);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out season)
            && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out episode))
        {
            return true;
        }

        // Try 1x01 format (1-2 digit season, 1-3 digit episode; ignores 1920x1080 etc.)
        var altMatch = SeasonEpisodeAltRegex().Match(path);
        if (altMatch.Success
            && int.TryParse(altMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out season)
            && int.TryParse(altMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out episode))
        {
            return true;
        }

        season = 0;
        episode = 0;
        return false;
    }

    private async Task<bool> TryTmdbEpisode(
        string seriesTmdbId,
        int seasonNumber,
        int episodeNumber,
        Configuration.PluginConfiguration config,
        string tmdbApiKey,
        Episode item,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "RussianMetadata (Episode): Trying TMDB for series {TmdbId} S{Season}E{Episode}",
            seriesTmdbId, seasonNumber, episodeNumber);

        try
        {
            var detailsUrl = $"{TmdbApiBase}/tv/{Uri.EscapeDataString(seriesTmdbId)}/season/{seasonNumber}/episode/{episodeNumber}?api_key={Uri.EscapeDataString(tmdbApiKey)}&language=ru-RU";
            _logger.LogInformation(
                "RussianMetadata (Episode): TMDB URL (without key): {Url}",
                CompanionHttpClientFactory.MaskApiKey(detailsUrl));

            using var response = await _httpClients.SendTmdbGetAsync(
                config,
                detailsUrl,
                RequestTimeout,
                _logger,
                cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "RussianMetadata (Episode): TMDB response status: {Status}",
                (int)response.StatusCode);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "RussianMetadata (Episode): TMDB failed ({Status}) for S{Season}E{Episode} of tmdbId {TmdbId}",
                    (int)response.StatusCode, seasonNumber, episodeNumber, seriesTmdbId);
                return false;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var details = JsonSerializer.Deserialize<TmdbEpisodeDetails>(json, JsonOptions.Default);

            _logger.LogInformation(
                "RussianMetadata (Episode): TMDB details parsed — Name='{N}', OverviewLen={Ol}",
                details?.Name ?? "N", details?.Overview?.Length ?? 0);

            if (details == null) return false;

            bool changed = false;

            var russianName = MovieTextLocalization.RussianOrNull(details.Name);
            if (config.EnableRussianTitles
                && !item.LockedFields.Contains(MetadataField.Name)
                && !string.IsNullOrWhiteSpace(russianName)
                && !string.Equals(item.Name, russianName, StringComparison.Ordinal))
            {
                item.Name = russianName;
                _logger.LogInformation("RussianMetadata (Episode): TMDB — set name: {Name}", russianName);
                changed = true;
            }

            var russianOverview = MovieTextLocalization.RussianOrNull(details.Overview);
            if (config.EnableRussianOverviews
                && !item.LockedFields.Contains(MetadataField.Overview)
                && !string.IsNullOrWhiteSpace(russianOverview)
                && !string.Equals(item.Overview, russianOverview, StringComparison.Ordinal))
            {
                item.Overview = russianOverview;
                _logger.LogInformation("RussianMetadata (Episode): TMDB — set overview ({Len} chars)", russianOverview.Length);
                changed = true;
            }

            return changed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "RussianMetadata (Episode): TMDB failed for S{Season}E{Episode} of tmdbId {TmdbId}",
                seasonNumber, episodeNumber, seriesTmdbId);
            return false;
        }
    }

    // ───── Search ─────

    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(EpisodeInfo searchInfo, CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.AllowsPath(CompanionModule.Metadata, searchInfo.Path)) return Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());

        // Episode search by name is not meaningful — episodes are identified by
        // season/episode number. Return empty list.
        return Task.FromResult<IEnumerable<RemoteSearchResult>>(new List<RemoteSearchResult>());
    }

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
    {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

internal class TmdbEpisodeDetails
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("season_number")]
    public int SeasonNumber { get; set; }
    [JsonPropertyName("episode_number")]
    public int EpisodeNumber { get; set; }
    [JsonPropertyName("still_path")]
    public string? StillPath { get; set; }
}
