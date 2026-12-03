using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.Companion.Configuration;

namespace RussianMetadata;

public sealed class ChooseYourMetaBoxSetProvider
    : IRemoteMetadataProvider<BoxSet, BoxSetInfo>,
      ICustomMetadataProvider<BoxSet>
{
    private const string TmdbApiBase = "https://api.themoviedb.org/3";
    private const int MaxMovieCollectionCacheEntries = 10_000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MovieCollectionCacheTtl = TimeSpan.FromHours(6);
    private readonly CompanionHttpClientFactory _httpClients;
    private readonly ILogger<ChooseYourMetaBoxSetProvider> _logger;
    private readonly ConcurrentDictionary<int, (int? CollectionId, DateTimeOffset ExpiresUtc)> _movieCollectionIds = new();

    public ChooseYourMetaBoxSetProvider(
        CompanionHttpClientFactory httpClients,
        ILogger<ChooseYourMetaBoxSetProvider> logger)
    {
        _httpClients = httpClients;
        _logger = logger;
    }

    public string Name => CompanionPlugin.MetadataProviderName;

    private PluginConfiguration Configuration =>
        CompanionPlugin.Instance?.Configuration ?? new PluginConfiguration();

    public async Task<MetadataResult<BoxSet>> GetMetadata(
        BoxSetInfo info,
        CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.AllowsCollection(CompanionModule.Metadata)) return new MetadataResult<BoxSet>();

        var result = new MetadataResult<BoxSet>();
        var apiKey = TmdbApiKeyResolver.Resolve(Configuration);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return result;
        }

        try
        {
            // Never identify a collection by taking the first title-search
            // result. TMDB contains unrelated collections with identical
            // names (for example two different "Blade Collection" entries).
            // Automatic identification is repaired from the linked movies in
            // FetchAsync, where we have enough evidence to choose safely.
            var tmdbId = ParseTmdbId(info.GetProviderId(MetadataProvider.Tmdb));

            var collection = await GetCollection(
                tmdbId,
                apiKey,
                Configuration,
                cancellationToken).ConfigureAwait(false);
            if (collection is null)
            {
                return result;
            }

            var item = new BoxSet();
            ApplyRussianLanguagePreference(item);
            var russianName = MovieTextLocalization.RussianOrNull(
                collection.Name);
            var russianOverview = MovieTextLocalization.RussianOrNull(
                collection.Overview);
            if (Configuration.EnableRussianTitles
                && !string.IsNullOrWhiteSpace(russianName))
            {
                item.Name = russianName;
            }
            else if (!string.IsNullOrWhiteSpace(info.Name))
            {
                item.Name = info.Name;
            }

            if (Configuration.EnableRussianOverviews
                && !string.IsNullOrWhiteSpace(russianOverview))
            {
                item.Overview = russianOverview;
            }

            item.SetProviderId(
                MetadataProvider.Tmdb,
                collection.Id.ToString(CultureInfo.InvariantCulture));
            result.Item = item;
            result.HasMetadata = true;
            result.ResultLanguage = "ru";
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "ChooseYourMeta: TMDB collection metadata failed");
            return result;
        }
    }

    public async Task<ItemUpdateType> FetchAsync(
        BoxSet item,
        MetadataRefreshOptions options,
        CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.Allows(CompanionModule.Metadata, item) || item.IsLocked) return ItemUpdateType.None;

        var config = Configuration;
        var apiKey = TmdbApiKeyResolver.Resolve(config);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return ItemUpdateType.None;
        }

        var tmdbId = ParseTmdbId(item.GetProviderId(MetadataProvider.Tmdb));
        try
        {
            var memberCollectionId = await ResolveCollectionIdFromMembers(
                item,
                apiKey,
                config,
                cancellationToken).ConfigureAwait(false);
            var changed = false;
            if (memberCollectionId is > 0 && memberCollectionId.Value != tmdbId)
            {
                _logger.LogInformation(
                    "ChooseYourMeta: corrected collection {Name} TMDB ID from {OldTmdbId} to {NewTmdbId} using linked movies",
                    item.Name,
                    tmdbId > 0 ? tmdbId : null,
                    memberCollectionId.Value);
                tmdbId = memberCollectionId.Value;
                item.SetProviderId(
                    MetadataProvider.Tmdb,
                    tmdbId.ToString(CultureInfo.InvariantCulture));
                changed = true;
            }

            if (tmdbId <= 0)
            {
                return changed ? ItemUpdateType.MetadataEdit : ItemUpdateType.None;
            }

            if (!config.EnableRussianTitles && !config.EnableRussianOverviews)
            {
                return changed ? ItemUpdateType.MetadataEdit : ItemUpdateType.None;
            }

            ApplyRussianLanguagePreference(item);
            var collection = await GetCollection(tmdbId, apiKey, config, cancellationToken).ConfigureAwait(false);
            if (collection is null)
            {
                return changed ? ItemUpdateType.MetadataEdit : ItemUpdateType.None;
            }

            changed |= ApplyLocalizedMetadata(item, collection, config);
            if (CompanionPlugin.CollectionNames is { } names)
                await names.SynchronizeMembersAsync(item, cancellationToken).ConfigureAwait(false);
            return changed ? ItemUpdateType.MetadataEdit : ItemUpdateType.None;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "ChooseYourMeta: final BoxSet localization failed for TMDB {TmdbId}", tmdbId);
            return ItemUpdateType.None;
        }
    }

    internal static bool ApplyLocalizedMetadata(BoxSet item, TmdbCollectionDetails collection, PluginConfiguration config)
    {
        if (item.IsLocked) return false;
        var changed = false;
        var russianName = MovieTextLocalization.RussianOrNull(collection.Name);
        if (config.EnableRussianTitles && !item.LockedFields.Contains(MetadataField.Name)
            && !string.IsNullOrWhiteSpace(russianName) && item.Name != russianName)
        {
            item.Name = russianName;
            changed = true;
        }

        var russianOverview = MovieTextLocalization.RussianOrNull(collection.Overview);
        if (config.EnableRussianOverviews
            && !item.LockedFields.Contains(MetadataField.Overview)
            && !string.IsNullOrWhiteSpace(russianOverview)
            && item.Overview != russianOverview)
        {
            item.Overview = russianOverview;
            changed = true;
        }
        return changed;
    }

    public async Task<IEnumerable<RemoteSearchResult>> GetSearchResults(
        BoxSetInfo searchInfo,
        CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.AllowsCollection(CompanionModule.Metadata)) return Array.Empty<RemoteSearchResult>();

        var apiKey = TmdbApiKeyResolver.Resolve(Configuration);
        if (string.IsNullOrWhiteSpace(apiKey)
            || string.IsNullOrWhiteSpace(searchInfo.Name))
        {
            return [];
        }

        try
        {
            var url = $"{TmdbApiBase}/search/collection"
                + $"?api_key={Uri.EscapeDataString(apiKey)}"
                + "&language=ru-RU"
                + $"&query={Uri.EscapeDataString(searchInfo.Name)}";
            using var response = await _httpClients.SendTmdbGetAsync(
                Configuration,
                url,
                RequestTimeout,
                _logger,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var json = await response.Content.ReadAsStringAsync(
                cancellationToken).ConfigureAwait(false);
            var search = JsonSerializer.Deserialize<TmdbCollectionSearchResponse>(
                json,
                JsonOptions.Default);
            return search?.Results?
                .Select(collection =>
                {
                    var result = new RemoteSearchResult
                    {
                        Name = collection.Name ?? searchInfo.Name,
                        Overview = collection.Overview,
                        SearchProviderName = Name,
                        ImageUrl = string.IsNullOrWhiteSpace(
                            collection.PosterPath)
                            ? null
                            : "https://image.tmdb.org/t/p/original"
                                + collection.PosterPath
                    };
                    result.SetProviderId(
                        MetadataProvider.Tmdb,
                        collection.Id.ToString(CultureInfo.InvariantCulture));
                    return result;
                })
                .ToArray()
                ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "ChooseYourMeta: TMDB collection search failed");
            return [];
        }
    }

    public Task<HttpResponseMessage> GetImageResponse(
        string url,
        CancellationToken cancellationToken)
    {
        return _httpClients.GetDirectClient().GetAsync(url, cancellationToken);
    }

    private async Task<int?> ResolveCollectionIdFromMembers(
        BoxSet item,
        string apiKey,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var movieIds = item.GetLinkedChildren()
            .OfType<Movie>()
            .Select(movie => ParseTmdbId(movie.GetProviderId(MetadataProvider.Tmdb)))
            .Where(id => id > 0)
            .Distinct()
            .ToArray();
        if (movieIds.Length < 2)
        {
            return null;
        }

        var collectionIds = new List<int?>(movieIds.Length);
        foreach (var movieId in movieIds)
        {
            collectionIds.Add(await GetMovieCollectionId(
                movieId,
                apiKey,
                config,
                cancellationToken).ConfigureAwait(false));
        }

        return ResolveMemberConsensus(collectionIds);
    }

    internal static int? ResolveMemberConsensus(IEnumerable<int?> collectionIds)
    {
        var ids = collectionIds.ToArray();
        if (ids.Length < 2 || ids.Any(id => id is null or <= 0))
        {
            return null;
        }

        var first = ids[0]!.Value;
        return ids.All(id => id == first) ? first : null;
    }

    private async Task<int?> GetMovieCollectionId(
        int movieId,
        string apiKey,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (_movieCollectionIds.TryGetValue(movieId, out var cached))
        {
            if (cached.ExpiresUtc > now)
            {
                return cached.CollectionId;
            }

            _movieCollectionIds.TryRemove(movieId, out _);
        }

        var url = $"{TmdbApiBase}/movie/{movieId.ToString(CultureInfo.InvariantCulture)}"
            + $"?api_key={Uri.EscapeDataString(apiKey)}"
            + "&language=en-US";
        using var response = await _httpClients.SendTmdbGetAsync(
            config,
            url,
            RequestTimeout,
            _logger,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var movie = JsonSerializer.Deserialize<BoxSetTmdbMovieDetails>(json, JsonOptions.Default);
        var collectionId = movie?.BelongsToCollection?.Id;
        TrimMovieCollectionCache(now);
        _movieCollectionIds[movieId] = (collectionId, now + MovieCollectionCacheTtl);
        return collectionId;
    }

    private void TrimMovieCollectionCache(DateTimeOffset now)
    {
        if (_movieCollectionIds.Count < MaxMovieCollectionCacheEntries)
        {
            return;
        }

        foreach (var pair in _movieCollectionIds.Where(entry => entry.Value.ExpiresUtc <= now).ToArray())
        {
            _movieCollectionIds.TryRemove(pair.Key, out _);
        }

        if (_movieCollectionIds.Count < MaxMovieCollectionCacheEntries)
        {
            return;
        }

        var toRemove = _movieCollectionIds
            .OrderBy(pair => pair.Value.ExpiresUtc)
            .Take(Math.Max(1, _movieCollectionIds.Count / 4))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in toRemove)
        {
            _movieCollectionIds.TryRemove(key, out _);
        }
    }

    private async Task<TmdbCollectionDetails?> GetCollection(
        int tmdbId,
        string apiKey,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (tmdbId <= 0)
        {
            return null;
        }

        var url = $"{TmdbApiBase}/collection/{tmdbId.ToString(CultureInfo.InvariantCulture)}"
            + $"?api_key={Uri.EscapeDataString(apiKey)}"
            + "&language=ru-RU";
        using var response = await _httpClients.SendTmdbGetAsync(
            config,
            url,
            RequestTimeout,
            _logger,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<TmdbCollectionDetails>(
            json,
            JsonOptions.Default);
    }

    private static int ParseTmdbId(string? value)
    {
        return int.TryParse(
            value,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var id)
            ? id
            : 0;
    }

    private static void ApplyRussianLanguagePreference(BoxSet item)
    {
        item.PreferredMetadataLanguage = "ru";
        item.PreferredMetadataCountryCode = "RU";
    }
}

internal sealed class TmdbCollectionSearchResponse
{
    public List<TmdbCollectionDetails>? Results { get; set; }
}

internal sealed class TmdbCollectionDetails
{
    public int Id { get; set; }

    public string? Name { get; set; }

    public string? Overview { get; set; }

    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
}

internal sealed class BoxSetTmdbMovieDetails
{
    [JsonPropertyName("belongs_to_collection")]
    public BoxSetTmdbCollectionReference? BelongsToCollection { get; set; }
}

internal sealed class BoxSetTmdbCollectionReference
{
    public int Id { get; set; }
}
