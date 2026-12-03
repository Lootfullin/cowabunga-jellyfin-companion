using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace RussianMetadata;

public sealed class RussianSeasonProvider :
    IRemoteMetadataProvider<Season, SeasonInfo>,
    ICustomMetadataProvider<Season>
{
    private const string TmdbApiBase = "https://api.themoviedb.org/3";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly CompanionHttpClientFactory _httpClients;
    private readonly ILogger<RussianSeasonProvider> _logger;
    private CompanionPlugin CurrentPlugin => CompanionPlugin.Instance!;

    public RussianSeasonProvider(
        CompanionHttpClientFactory httpClients,
        ILogger<RussianSeasonProvider> logger)
    {
        _httpClients = httpClients;
        _logger = logger;
    }

    public string Name => CompanionPlugin.MetadataProviderName;

    public async Task<MetadataResult<Season>> GetMetadata(
        SeasonInfo info,
        CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.AllowsPath(CompanionModule.Metadata, info.Path)) return new MetadataResult<Season>();

        var result = new MetadataResult<Season>();
        int? seriesTmdbId = ExtractTmdbId(info.SeriesProviderIds);
        if (seriesTmdbId is null || info.IndexNumber is null)
        {
            _logger.LogInformation(
                "ChooseYourMeta (Season): Missing series TMDB ID or season number for '{Name}'",
                info.Name);
            return result;
        }

        var details = await FetchSeason(
            seriesTmdbId.Value,
            info.IndexNumber.Value,
            includePeople: true,
            cancellationToken).ConfigureAwait(false);
        if (details is null)
        {
            return result;
        }

        var config = CurrentPlugin.Configuration;
        result.Item = new Season
        {
            IndexNumber = info.IndexNumber,
            Name = config.EnableRussianTitles
                ? MovieTextLocalization.RussianOrNull(details.Name)
                    ?? details.Name
                : info.Name,
            Overview = config.EnableRussianOverviews
                ? MovieTextLocalization.RussianOrNull(details.Overview)
                : null,
            PremiereDate = ParseDate(details.AirDate),
            ProductionYear = ParseDate(details.AirDate)?.Year
        };
        result.Item.SetProviderId(
            "Tmdb",
            details.Id.ToString(CultureInfo.InvariantCulture));
        result.ResultLanguage = "ru";

        if (config.EnableRussianPeople && details.Credits is not null)
        {
            await TmdbPeopleLocalization.AddLocalizedPeople(
                details.Credits,
                result,
                _httpClients,
                _logger,
                cancellationToken).ConfigureAwait(false);
        }

        result.HasMetadata = true;
        _logger.LogInformation(
            "ChooseYourMeta (Season): Loaded TMDB {SeriesId} season {Season}: '{Name}', people={People}",
            seriesTmdbId,
            info.IndexNumber,
            result.Item.Name,
            result.People?.Count ?? 0);
        return result;
    }

    public async Task<ItemUpdateType> FetchAsync(
        Season item,
        MetadataRefreshOptions options,
        CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.Allows(CompanionModule.Metadata, item) || item.IsLocked) return ItemUpdateType.None;

        var series = item.FindParent<Series>();
        int? seriesTmdbId = series is null
            ? null
            : ExtractTmdbId(series.ProviderIds);
        if (seriesTmdbId is null || item.IndexNumber is null)
        {
            return ItemUpdateType.None;
        }

        var details = await FetchSeason(
            seriesTmdbId.Value,
            item.IndexNumber.Value,
            includePeople: false,
            cancellationToken).ConfigureAwait(false);
        if (details is null)
        {
            return ItemUpdateType.None;
        }

        var config = CurrentPlugin.Configuration;
        bool changed = false;
        var russianName = MovieTextLocalization.RussianOrNull(details.Name);
        if (config.EnableRussianTitles
            && !item.LockedFields.Contains(MetadataField.Name)
            && !string.IsNullOrWhiteSpace(russianName)
            && !string.Equals(
                item.Name,
                russianName,
                StringComparison.Ordinal))
        {
            item.Name = russianName;
            changed = true;
        }

        var russianOverview = MovieTextLocalization.RussianOrNull(details.Overview);
        if (config.EnableRussianOverviews
            && !item.LockedFields.Contains(MetadataField.Overview)
            && !string.IsNullOrWhiteSpace(russianOverview)
            && !string.Equals(
                item.Overview,
                russianOverview,
                StringComparison.Ordinal))
        {
            item.Overview = russianOverview;
            changed = true;
        }

        if (changed)
        {
            _logger.LogInformation(
                "ChooseYourMeta (Season): Applied Russian data to TMDB {SeriesId} season {Season}: '{Name}'",
                seriesTmdbId,
                item.IndexNumber,
                item.Name);
            return ItemUpdateType.MetadataEdit;
        }

        return ItemUpdateType.None;
    }

    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(
        SeasonInfo searchInfo,
        CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.AllowsPath(CompanionModule.Metadata, searchInfo.Path)) return Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());

        return Task.FromResult(Enumerable.Empty<RemoteSearchResult>());
    }

    public Task<HttpResponseMessage> GetImageResponse(
        string url,
        CancellationToken cancellationToken)
    {
        return _httpClients.GetDirectClient().GetAsync(url, cancellationToken);
    }

    private async Task<TmdbSeasonDetails?> FetchSeason(
        int seriesTmdbId,
        int seasonNumber,
        bool includePeople,
        CancellationToken cancellationToken)
    {
        var config = CurrentPlugin.Configuration;
        var apiKey = TmdbApiKeyResolver.Resolve(config);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogWarning(
                "ChooseYourMeta (Season): TMDB integration unavailable");
            return null;
        }

        try
        {
            var url =
                $"{TmdbApiBase}/tv/{seriesTmdbId}/season/{seasonNumber}?api_key={Uri.EscapeDataString(apiKey)}&language=ru-RU";
            if (includePeople)
            {
                url += "&append_to_response=credits";
            }

            using var response = await _httpClients.SendTmdbGetAsync(
                config,
                url,
                RequestTimeout,
                _logger,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "ChooseYourMeta (Season): TMDB {SeriesId} season {Season} failed ({Status})",
                    seriesTmdbId,
                    seasonNumber,
                    response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(
                cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<TmdbSeasonDetails>(
                json,
                JsonOptions.Default);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "ChooseYourMeta (Season): Failed TMDB {SeriesId} season {Season}",
                seriesTmdbId,
                seasonNumber);
            return null;
        }
    }

    private static int? ExtractTmdbId(
        IReadOnlyDictionary<string, string> providerIds)
    {
        foreach (var pair in providerIds)
        {
            if (pair.Key.Equals("Tmdb", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(
                    pair.Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var id)
                && id > 0)
            {
                return id;
            }
        }

        return null;
    }

    private static DateTime? ParseDate(string? value)
    {
        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var date)
            ? date
            : null;
    }
}

internal sealed class TmdbSeasonDetails
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }

    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }

    public TmdbCredits? Credits { get; set; }
}
