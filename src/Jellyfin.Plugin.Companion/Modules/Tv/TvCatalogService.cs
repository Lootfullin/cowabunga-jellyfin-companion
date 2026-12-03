using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Companion.Configuration;
using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Companion.Modules.Tv;

public sealed partial class TvCatalogService
{
    private const int MaxCastMembers = 32;
    private const double PlayedThresholdRatio = 0.90;
    private const double MinResumeSeconds = 30.0;

    private static readonly string[] NetworkSchemes =
    [
        "smb://",
        "nfs://",
        "http://",
        "https://",
        "ftp://",
        "sftp://",
        "dav://",
        "davs://",
    ];

    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly IServerApplicationHost _applicationHost;
    private readonly ArtworkIndex _artworkIndex;
    private readonly TvArtworkResolver _artworkResolver;
    private readonly ILogger<TvCatalogService> _logger;

    public TvCatalogService(
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IMediaSourceManager mediaSourceManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        IServerApplicationHost applicationHost,
        ArtworkIndex artworkIndex,
        TvArtworkResolver artworkResolver,
        ILogger<TvCatalogService> logger)
    {
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _mediaSourceManager = mediaSourceManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _applicationHost = applicationHost;
        _artworkIndex = artworkIndex;
        _artworkResolver = artworkResolver;
        _logger = logger;
    }

    internal Task? LastRefreshTask { get; private set; }

    public TvStatusResponse GetStatus(User user)
    {
        var config = CompanionPlugin.GetConfiguration();
        var version = typeof(TvCatalogService).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
        var mappingsCount = (config.TvPathMappings ?? [])
            .Count(m => m is not null
                && !string.IsNullOrWhiteSpace(m.ServerPrefix)
                && !string.IsNullOrWhiteSpace(m.ClientPrefix));

        return new TvStatusResponse
        {
            ApiVersion = 1,
            CompanionVersion = version,
            Enabled = config.EnableTvApi,
            ServerId = _applicationHost.SystemId ?? string.Empty,
            UserId = user.Id.ToString("N"),
            UserName = user.Username ?? string.Empty,
            IsAdministrator = user.HasPermission(PermissionKind.IsAdministrator),
            ArtworkAvailable = config.ArtworkEnabled
                && _artworkIndex.RemoteArtworkAvailable
                && !string.IsNullOrWhiteSpace(_artworkIndex.Revision),
            ArtworkRevision = _artworkIndex.Revision ?? string.Empty,
            PathMappingsCount = mappingsCount,
        };
    }

    public TvHomeResponse GetHome(User user, int limit = 20)
    {
        var clampedLimit = Math.Clamp(limit, 1, 50);

        var resumableRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            IsResumable = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? [];

        var continueEntries = resumableRaw
            .Select(item => (Item: item, Data: GetUserDataSafe(user, item)))
            .Where(entry => entry.Data is { PlaybackPositionTicks: > 0, Played: false })
            .OrderByDescending(entry => entry.Data!.LastPlayedDate ?? DateTime.MinValue)
            .ThenByDescending(entry => entry.Item.DateLastSaved)
            .Take(clampedLimit)
            .ToArray();

        var moviesRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? [];

        var latestMovies = moviesRaw
            .OrderByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var episodesRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
            IsMissing = false,
        }) ?? [];

        var latestEpisodes = episodesRaw
            .OrderByDescending(item => item.DateCreated)
            .ThenByDescending(item => item.PremiereDate ?? DateTime.MinValue)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var seriesRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? [];

        var latestSeries = seriesRaw
            .OrderByDescending(item => item is Series s ? (s.DateLastMediaAdded ?? s.DateCreated) : item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var collectionsRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.BoxSet],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? [];

        var collections = collectionsRaw
            .OrderByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();

        var continueShelf = continueEntries
            .Select(entry => BuildSummaryItem(entry.Item, user, entry.Data, includePlayback: false, seriesCache, seasonCache))
            .ToArray();
        var latestMoviesShelf = latestMovies
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();
        var latestEpisodesShelf = latestEpisodes
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();
        var latestSeriesShelf = latestSeries
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();
        var collectionsShelf = collections
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();

        var revision = ComputeHomeRevision(
            _artworkIndex.Revision ?? string.Empty,
            moviesRaw.Count,
            episodesRaw.Count,
            seriesRaw.Count,
            collectionsRaw.Count,
            continueEntries,
            latestMovies,
            latestEpisodes,
            latestSeries,
            collections,
            user);

        return new TvHomeResponse
        {
            ApiVersion = 1,
            Revision = revision,
            User = new TvUserSummary
            {
                Id = user.Id.ToString("N"),
                Name = user.Username ?? string.Empty,
            },
            Shelves = new TvHomeShelves
            {
                ContinueWatching = continueShelf,
                LatestMovies = latestMoviesShelf,
                LatestEpisodes = latestEpisodesShelf,
                LatestSeries = latestSeriesShelf,
                Collections = collectionsShelf,
            },
        };
    }

    public TvCatalogResponse? GetCatalog(
        User user,
        string kind,
        int offset = 0,
        int limit = 60,
        string? sort = "recent",
        string? genre = null,
        int? year = null)
    {
        var normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
        var itemKind = normalizedKind switch
        {
            "movies" => BaseItemKind.Movie,
            "series" => BaseItemKind.Series,
            "collections" => BaseItemKind.BoxSet,
            "episodes" => BaseItemKind.Episode,
            _ => (BaseItemKind?)null,
        };

        if (itemKind is null)
        {
            return null;
        }

        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 200);

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [itemKind.Value],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
            IsMissing = itemKind == BaseItemKind.Episode ? false : null,
        }) ?? [];

        IEnumerable<BaseItem> filtered = items;
        if (!string.IsNullOrWhiteSpace(genre))
        {
            var trimmedGenre = genre.Trim();
            filtered = filtered.Where(item =>
                item.Genres is { Length: > 0 }
                && item.Genres.Any(g => string.Equals(g, trimmedGenre, StringComparison.OrdinalIgnoreCase)));
        }

        if (year.HasValue)
        {
            filtered = filtered.Where(item => item.ProductionYear == year.Value);
        }

        var sorted = ApplySort(filtered, sort).ToArray();
        var page = sorted.Skip(safeOffset).Take(safeLimit).ToArray();
        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();

        return new TvCatalogResponse
        {
            Kind = normalizedKind,
            Offset = safeOffset,
            Limit = safeLimit,
            Total = sorted.Length,
            Items = page
                .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
                .ToArray(),
        };
    }

    public TvCardResponse? GetCard(User user, Guid id)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        var item = _libraryManager.GetItemById(id);
        if (item is not (Movie or Series or Episode or BoxSet))
        {
            return null;
        }

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();
        var userData = GetUserDataSafe(user, item);
        var card = new TvCardResponse();
        PopulateSummary(card, item, user, userData, includePlayback: item is Movie or Episode, seriesCache, seasonCache);

        card.Plot = string.IsNullOrWhiteSpace(item.Overview) ? null : item.Overview;
        card.Tagline = string.IsNullOrWhiteSpace(item.Tagline) ? null : item.Tagline;
        card.Genres = item.Genres?.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

        var ratings = new Dictionary<string, double>(StringComparer.Ordinal);
        if (item.CommunityRating is > 0)
        {
            ratings["tmdb"] = Math.Round((double)item.CommunityRating.Value, 1);
        }

        if (item.CriticRating is > 0)
        {
            ratings["critic"] = Math.Round((double)item.CriticRating.Value, 1);
        }

        card.Ratings = ratings;

        var people = GetPeopleSafe(item);
        card.Director = people
            .Where(p => p.Type == PersonKind.Director && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => p.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        card.Creator = people
            .Where(p => p.Type == PersonKind.Creator && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => p.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        card.Cast = people
            .Where(p => p.Type is PersonKind.Actor or PersonKind.GuestStar && !string.IsNullOrWhiteSpace(p.Name))
            .OrderBy(p => p.SortOrder ?? int.MaxValue)
            .GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Take(MaxCastMembers)
            .Select(group =>
            {
                var personInfo = group.First();
                var personEntity = ResolvePersonEntity(personInfo);
                return new TvCastMember
                {
                    Name = personInfo.Name.Trim(),
                    Role = string.IsNullOrWhiteSpace(personInfo.Role) ? null : personInfo.Role.Trim(),
                    Portrait = _artworkResolver.ResolvePortrait(personEntity),
                };
            })
            .ToArray();

        if (item is Series series)
        {
            card.Seasons = BuildSeasons(series, user);
        }
        else if (item is BoxSet boxSet)
        {
            card.Items = BuildCollectionItems(boxSet, user, seriesCache, seasonCache);
        }

        return card;
    }

    public TvSeasonEpisodesResponse? GetSeasonEpisodes(User user, Guid seriesId, Guid seasonId)
    {
        if (seriesId == Guid.Empty || seasonId == Guid.Empty)
        {
            return null;
        }

        if (_libraryManager.GetItemById(seriesId) is not Series series)
        {
            return null;
        }

        if (_libraryManager.GetItemById(seasonId) is not Season season)
        {
            return null;
        }

        if (season.SeriesId != Guid.Empty && season.SeriesId != seriesId)
        {
            return null;
        }

        var episodes = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            ParentId = seasonId,
            User = user,
            IsVirtualItem = false,
            IsMissing = false,
        }) ?? []).OfType<Episode>().ToArray();

        if (episodes.Length == 0)
        {
            episodes = (_libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Episode],
                AncestorIds = [seriesId],
                Recursive = true,
                User = user,
                IsVirtualItem = false,
                IsMissing = false,
            }) ?? [])
                .OfType<Episode>()
                .Where(ep => ep.SeasonId == seasonId
                    || ep.ParentId == seasonId
                    || (season.IndexNumber.HasValue && ep.ParentIndexNumber == season.IndexNumber))
                .ToArray();
        }

        var ordered = episodes
            .OrderBy(ep => ep.IndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.PremiereDate ?? DateTime.MaxValue)
            .ThenBy(ep => ep.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var seriesCache = new Dictionary<Guid, Series?> { [series.Id] = series };
        var seasonCache = new Dictionary<Guid, Season?> { [season.Id] = season };

        return new TvSeasonEpisodesResponse
        {
            SeriesId = seriesId.ToString("N"),
            SeasonId = seasonId.ToString("N"),
            Items = ordered
                .Select(ep => BuildSummaryItem(ep, user, null, includePlayback: true, seriesCache, seasonCache))
                .ToArray(),
        };
    }

    public TvSearchResponse Search(User user, string? query, int limit = 20)
    {
        var trimmed = (query ?? string.Empty).Trim();
        var clampedLimit = Math.Clamp(limit, 1, 50);

        if (trimmed.Length == 0)
        {
            return new TvSearchResponse { Query = string.Empty };
        }

        var mediaItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.BoxSet],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? [];

        var matchedMedia = mediaItems
            .Where(item => MatchesSearch(item, trimmed))
            .OrderBy(item => SearchRank(item, trimmed))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();

        var movies = matchedMedia
            .OfType<Movie>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();

        var series = matchedMedia
            .OfType<Series>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();

        var collections = matchedMedia
            .OfType<BoxSet>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();

        var peopleRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Recursive = true,
        }) ?? [];

        var people = peopleRaw
            .OfType<Person>()
            .Where(person => MatchesSearch(person, trimmed))
            .OrderBy(person => SearchRank(person, trimmed))
            .ThenBy(person => person.Name, StringComparer.OrdinalIgnoreCase)
            .GroupBy(person => person.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .Take(clampedLimit)
            .Select(group =>
            {
                var best = group.OrderByDescending(p => p.HasImage(ImageType.Primary, 0)).First();
                return new TvPersonSummary
                {
                    Name = best.Name.Trim(),
                    Portrait = _artworkResolver.ResolvePortrait(best),
                };
            })
            .ToArray();

        return new TvSearchResponse
        {
            Query = trimmed,
            Movies = movies,
            Series = series,
            Collections = collections,
            People = people,
        };
    }

    public TvPersonItemsResponse GetPersonItems(User user, string name, int limit = 40)
    {
        var trimmed = (name ?? string.Empty).Trim();
        var clampedLimit = Math.Clamp(limit, 1, 100);
        if (trimmed.Length == 0)
        {
            return new TvPersonItemsResponse { Name = string.Empty };
        }

        Person? person = null;
        try
        {
            person = _libraryManager.GetPerson(trimmed);
        }
        catch
        {
            person = null;
        }

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        };

        if (person is not null && person.Id != Guid.Empty)
        {
            query.PersonIds = [person.Id];
        }
        else
        {
            query.Person = trimmed;
        }

        var items = (_libraryManager.GetItemList(query) ?? [])
            .OrderByDescending(item => item.ProductionYear ?? 0)
            .ThenByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();

        return new TvPersonItemsResponse
        {
            Name = person?.Name ?? trimmed,
            Items = items
                .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
                .ToArray(),
        };
    }

    public (TvPlaybackReportResponse? Response, int StatusCode, string? Error) ReportPlayback(
        User user,
        TvPlaybackReportRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is null || !Guid.TryParse(request.ItemId, out var itemId) || itemId == Guid.Empty)
        {
            return (null, 400, "A valid item_id is required.");
        }

        var eventName = (request.Event ?? string.Empty).Trim().ToLowerInvariant();
        if (eventName is not ("start" or "progress" or "stop"))
        {
            return (null, 400, "event must be one of: start, progress, stop.");
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return (null, 404, "Item not found.");
        }

        var userData = GetUserDataSafe(user, item) ?? new UserItemData
        {
            Key = item.Id.ToString("N"),
        };

        var positionSeconds = Math.Max(0.0, request.PositionSeconds);
        var runtimeSeconds = request.RuntimeSeconds > 0
            ? request.RuntimeSeconds
            : (item.RunTimeTicks is > 0 ? item.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond : 0.0);
        var positionTicks = (long)Math.Round(positionSeconds * TimeSpan.TicksPerSecond);
        var reachedPlayedThreshold = runtimeSeconds > 0 && (positionSeconds / runtimeSeconds) >= PlayedThresholdRatio;

        userData.LastPlayedDate = DateTime.UtcNow;

        UserDataSaveReason saveReason;
        switch (eventName)
        {
            case "start":
                saveReason = UserDataSaveReason.PlaybackStart;
                if (positionSeconds >= MinResumeSeconds && !reachedPlayedThreshold)
                {
                    userData.PlaybackPositionTicks = positionTicks;
                }

                break;

            case "progress":
                saveReason = UserDataSaveReason.PlaybackProgress;
                if (positionSeconds >= MinResumeSeconds && !reachedPlayedThreshold)
                {
                    userData.PlaybackPositionTicks = positionTicks;
                }
                else if (positionSeconds < MinResumeSeconds)
                {
                    userData.PlaybackPositionTicks = 0;
                }

                break;

            case "stop":
                saveReason = UserDataSaveReason.PlaybackFinished;
                if (reachedPlayedThreshold)
                {
                    userData.PlaybackPositionTicks = 0;
                    userData.Played = true;
                    userData.PlayCount++;
                }
                else if (positionSeconds >= MinResumeSeconds)
                {
                    userData.PlaybackPositionTicks = positionTicks;
                }
                else
                {
                    userData.PlaybackPositionTicks = 0;
                }

                break;

            default:
                return (null, 400, "Unsupported event.");
        }

        _userDataManager.SaveUserData(user, item, userData, saveReason, cancellationToken);

        return (new TvPlaybackReportResponse
        {
            Ok = true,
            ItemId = item.Id.ToString("N"),
            Played = userData.Played,
            ResumeSeconds = (int)(userData.PlaybackPositionTicks / TimeSpan.TicksPerSecond),
        }, 200, null);
    }

    public TvLibraryRefreshResponse TriggerRefresh(TvLibraryRefreshRequest? request)
    {
        var config = CompanionPlugin.GetConfiguration();
        var (scope, targetItem, resolvedPath) = ResolveRefreshScope(request, config.TvPathMappings);

        LastRefreshTask = Task.Run(async () =>
        {
            try
            {
                if (scope == "item" && targetItem is not null)
                {
                    var refreshId = targetItem.ParentId != Guid.Empty ? targetItem.ParentId : targetItem.Id;
                    var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                    {
                        MetadataRefreshMode = MetadataRefreshMode.Default,
                        ImageRefreshMode = MetadataRefreshMode.Default,
                    };
                    _providerManager.QueueRefresh(refreshId, options, RefreshPriority.High);
                    if (refreshId != targetItem.Id)
                    {
                        _providerManager.QueueRefresh(targetItem.Id, options, RefreshPriority.High);
                    }

                    _logger.LogInformation("Cowabunga TV API: queued item refresh for {ItemId} (parent {ParentId})", targetItem.Id, targetItem.ParentId);
                }
                else
                {
                    _logger.LogInformation("Cowabunga TV API: starting background library validation (scope={Scope}, path={Path})", scope, resolvedPath ?? "<all>");
                    await _libraryManager.ValidateMediaLibrary(new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                _logger.LogWarning(error, "Cowabunga TV API: background library refresh failed (scope={Scope})", scope);
            }
        });

        return new TvLibraryRefreshResponse
        {
            Accepted = true,
            Scope = scope,
        };
    }

    public static (string? DirectPath, bool IsNetworkPath) MapDirectPath(
        string? itemPath,
        IReadOnlyList<TvPathMapping>? mappings)
    {
        if (string.IsNullOrWhiteSpace(itemPath) || mappings is null || mappings.Count == 0)
        {
            return (null, false);
        }

        var normalizedItem = NormalizeForMatching(itemPath, out _);
        if (normalizedItem.Length == 0)
        {
            return (null, false);
        }

        TvPathMapping? bestMapping = null;
        string bestNormalizedPrefix = string.Empty;
        int bestPrefixLength = -1;

        foreach (var mapping in mappings)
        {
            if (mapping is null
                || string.IsNullOrWhiteSpace(mapping.ServerPrefix)
                || string.IsNullOrWhiteSpace(mapping.ClientPrefix))
            {
                continue;
            }

            var normalizedPrefix = NormalizeForMatching(mapping.ServerPrefix, out var isWindowsPath);
            if (normalizedPrefix.Length == 0)
            {
                continue;
            }

            var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!IsPrefixMatch(normalizedItem, normalizedPrefix, comparison))
            {
                continue;
            }

            if (normalizedPrefix.Length > bestPrefixLength)
            {
                bestPrefixLength = normalizedPrefix.Length;
                bestMapping = mapping;
                bestNormalizedPrefix = normalizedPrefix;
            }
        }

        if (bestMapping is null)
        {
            return (null, false);
        }

        var remainder = normalizedItem.Length > bestNormalizedPrefix.Length
            ? normalizedItem[bestNormalizedPrefix.Length..].TrimStart('/')
            : string.Empty;

        var clientPrefix = bestMapping.ClientPrefix.Trim();
        var isNetwork = IsNetworkUriOrUnc(clientPrefix);
        var useForwardSlash = isNetwork || clientPrefix.Contains('/') || !clientPrefix.Contains('\\');

        string mapped;
        if (useForwardSlash)
        {
            var trimmedClient = clientPrefix.Replace('\\', '/').TrimEnd('/');
            mapped = remainder.Length == 0 ? trimmedClient : $"{trimmedClient}/{remainder}";
        }
        else
        {
            var trimmedClient = clientPrefix.TrimEnd('\\');
            var winRemainder = remainder.Replace('/', '\\');
            mapped = winRemainder.Length == 0 ? trimmedClient : $"{trimmedClient}\\{winRemainder}";
        }

        return (mapped, isNetwork);
    }

    internal static string? ReverseMapClientPath(
        string? clientPath,
        IReadOnlyList<TvPathMapping>? mappings)
    {
        if (string.IsNullOrWhiteSpace(clientPath) || mappings is null || mappings.Count == 0)
        {
            return null;
        }

        var normalizedClient = NormalizeForMatching(clientPath, out _);
        if (normalizedClient.Length == 0)
        {
            return null;
        }

        TvPathMapping? bestMapping = null;
        string bestPrefix = string.Empty;
        foreach (var mapping in mappings)
        {
            if (mapping is null
                || string.IsNullOrWhiteSpace(mapping.ServerPrefix)
                || string.IsNullOrWhiteSpace(mapping.ClientPrefix))
            {
                continue;
            }

            var normalizedPrefix = NormalizeForMatching(mapping.ClientPrefix, out _);
            if (normalizedPrefix.Length == 0)
            {
                continue;
            }

            if (IsPrefixMatch(normalizedClient, normalizedPrefix, StringComparison.OrdinalIgnoreCase)
                && normalizedPrefix.Length > bestPrefix.Length)
            {
                bestMapping = mapping;
                bestPrefix = normalizedPrefix;
            }
        }

        if (bestMapping is null)
        {
            return null;
        }

        var remainder = normalizedClient.Length > bestPrefix.Length
            ? normalizedClient[bestPrefix.Length..].TrimStart('/')
            : string.Empty;
        var serverPrefix = bestMapping.ServerPrefix.Trim();
        var isWindowsServer = IsWindowsStylePath(serverPrefix);
        if (isWindowsServer)
        {
            var trimmedServer = serverPrefix.TrimEnd('\\', '/');
            var winRemainder = remainder.Replace('/', '\\');
            return winRemainder.Length == 0 ? trimmedServer : $"{trimmedServer}\\{winRemainder}";
        }

        var unixServer = serverPrefix.TrimEnd('/');
        return remainder.Length == 0 ? unixServer : $"{unixServer}/{remainder}";
    }

    public TvTechnicalInfo? ExtractTechnical(BaseItem item, IReadOnlyList<MediaStream>? streams = null)
    {
        if (item is not (Movie or Episode))
        {
            return null;
        }

        var resolvedStreams = streams ?? GetMediaStreamsSafe(item);
        return ExtractTechnicalFromStreams(item, resolvedStreams);
    }

    public static TvTechnicalInfo ExtractTechnicalFromStreams(BaseItem item, IReadOnlyList<MediaStream> streams)
    {
        var videoStream = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var audioStream = streams
            .Where(s => s.Type == MediaStreamType.Audio)
            .OrderByDescending(s => s.IsDefault)
            .ThenByDescending(s => s.Channels ?? 0)
            .ThenByDescending(s => s.BitRate ?? 0)
            .FirstOrDefault();

        var fileName = !string.IsNullOrWhiteSpace(item.Path) ? Path.GetFileName(item.Path) : item.Name ?? string.Empty;
        var parentFolder = !string.IsNullOrWhiteSpace(item.Path) ? Path.GetFileName(Path.GetDirectoryName(item.Path)) ?? string.Empty : string.Empty;
        var pathHints = string.IsNullOrEmpty(parentFolder) ? fileName : $"{fileName} {parentFolder}";

        var resolution = ExtractResolution(videoStream, item, pathHints);
        var (hdr, dolbyVision) = ExtractHdrAndDolbyVision(videoStream, pathHints);
        var source = ExtractReleaseSource(pathHints);
        var audio = ExtractAudioCodec(audioStream);
        var audioChannels = ExtractAudioChannels(audioStream);
        var container = ExtractContainer(item);
        var bitrate = ExtractBitrate(item, videoStream, audioStream);

        return new TvTechnicalInfo
        {
            Source = source,
            Resolution = resolution,
            Hdr = hdr,
            DolbyVision = dolbyVision,
            Audio = audio,
            AudioChannels = audioChannels,
            Container = container,
            Bitrate = bitrate,
        };
    }

    private TvSummaryItem BuildSummaryItem(
        BaseItem item,
        User user,
        UserItemData? cachedUserData,
        bool includePlayback,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache)
    {
        var summary = new TvSummaryItem();
        PopulateSummary(summary, item, user, cachedUserData, includePlayback, seriesCache, seasonCache);
        return summary;
    }

    private void PopulateSummary(
        TvSummaryItem target,
        BaseItem item,
        User user,
        UserItemData? cachedUserData,
        bool includePlayback,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache)
    {
        var userData = cachedUserData ?? GetUserDataSafe(user, item);
        var runtimeSeconds = item.RunTimeTicks is > 0
            ? (int)Math.Round(item.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond)
            : 0;
        var runtimeMinutes = runtimeSeconds > 0
            ? (int)Math.Round(runtimeSeconds / 60.0)
            : 0;
        var resumeSeconds = userData is { PlaybackPositionTicks: > 0 }
            ? (int)(userData.PlaybackPositionTicks / TimeSpan.TicksPerSecond)
            : 0;

        Series? parentSeries = null;
        Season? parentSeason = null;
        string? subtitle = null;
        string? seriesId = null;
        string? seriesTitle = null;
        int? seasonNumber = null;
        int? episodeNumber = null;

        if (item is Episode episode)
        {
            seasonNumber = episode.ParentIndexNumber;
            episodeNumber = episode.IndexNumber;
            if (episode.SeasonId != Guid.Empty)
            {
                parentSeason = GetCachedSeason(episode.SeasonId, seasonCache);
            }

            var resolvedSeriesId = episode.SeriesId != Guid.Empty ? episode.SeriesId : (parentSeason?.SeriesId ?? Guid.Empty);
            if (resolvedSeriesId != Guid.Empty)
            {
                parentSeries = GetCachedSeries(resolvedSeriesId, seriesCache);
                seriesId = resolvedSeriesId.ToString("N");
            }

            seriesTitle = parentSeries?.Name;
            if (string.IsNullOrWhiteSpace(seriesTitle))
            {
                try
                {
                    seriesTitle = episode.SeriesName;
                }
                catch
                {
                    seriesTitle = null;
                }
            }

            subtitle = FormatEpisodeSubtitle(seriesTitle, seasonNumber, episodeNumber);
        }

        target.Id = item.Id.ToString("N");
        target.Kind = item switch
        {
            Movie => "movie",
            Series => "tv",
            Episode => "episode",
            BoxSet => "collection",
            _ => "item",
        };
        target.Title = item.Name ?? string.Empty;
        target.OriginalTitle = string.IsNullOrWhiteSpace(item.OriginalTitle) ? null : item.OriginalTitle;
        target.Year = item.ProductionYear ?? item.PremiereDate?.Year;
        target.Subtitle = subtitle;
        target.SeriesId = seriesId;
        target.SeriesTitle = string.IsNullOrWhiteSpace(seriesTitle) ? null : seriesTitle;
        target.SeasonNumber = seasonNumber;
        target.EpisodeNumber = episodeNumber;
        target.Rating = item.CommunityRating is > 0 ? Math.Round((double)item.CommunityRating.Value, 1) : null;
        target.RuntimeMinutes = runtimeMinutes;
        target.RuntimeSeconds = runtimeSeconds;
        target.ResumeSeconds = resumeSeconds;
        target.Played = userData?.Played ?? false;
        target.TmdbId = GetProviderIdSafe(item, MetadataProvider.Tmdb);
        target.ImdbId = GetProviderIdSafe(item, MetadataProvider.Imdb);
        target.Art = _artworkResolver.Resolve(item, parentSeries, parentSeason);
        target.Technical = ExtractTechnical(item);

        if (includePlayback && item is Movie or Episode)
        {
            var config = CompanionPlugin.GetConfiguration();
            var (directPath, isNetwork) = MapDirectPath(item.Path, config.TvPathMappings);
            var mediaSourceId = item.Id.ToString("N");
            target.Playback = new TvPlaybackInfo
            {
                DirectPath = directPath,
                StreamPath = $"/Videos/{item.Id:N}/stream?static=true&MediaSourceId={mediaSourceId}",
                IsNetworkPath = isNetwork,
                MediaSourceId = mediaSourceId,
            };
        }
    }

    private IReadOnlyList<TvSeasonSummary> BuildSeasons(Series series, User user)
    {
        var seasons = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Season],
            ParentId = series.Id,
            User = user,
            IsVirtualItem = false,
        }) ?? []).OfType<Season>().ToArray();

        if (seasons.Length == 0)
        {
            return [];
        }

        var episodes = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = [series.Id],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
            IsMissing = false,
        }) ?? []).OfType<Episode>().ToArray();

        var countsBySeasonId = new Dictionary<Guid, int>();
        var countsBySeasonNumber = new Dictionary<int, int>();
        foreach (var ep in episodes)
        {
            var sid = ep.SeasonId != Guid.Empty ? ep.SeasonId : ep.ParentId;
            if (sid != Guid.Empty)
            {
                countsBySeasonId[sid] = countsBySeasonId.GetValueOrDefault(sid) + 1;
            }

            if (ep.ParentIndexNumber.HasValue)
            {
                countsBySeasonNumber[ep.ParentIndexNumber.Value] = countsBySeasonNumber.GetValueOrDefault(ep.ParentIndexNumber.Value) + 1;
            }
        }

        return seasons
            .OrderBy(s => s.IndexNumber is > 0 ? 0 : 1)
            .ThenBy(s => s.IndexNumber ?? int.MaxValue)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(season =>
            {
                var count = countsBySeasonId.TryGetValue(season.Id, out var byId)
                    ? byId
                    : (season.IndexNumber.HasValue && countsBySeasonNumber.TryGetValue(season.IndexNumber.Value, out var byNum) ? byNum : 0);

                return new TvSeasonSummary
                {
                    Id = season.Id.ToString("N"),
                    Number = season.IndexNumber ?? 0,
                    Title = string.IsNullOrWhiteSpace(season.Name)
                        ? (season.IndexNumber.HasValue ? $"Сезон {season.IndexNumber.Value}" : "Сезон")
                        : season.Name,
                    EpisodeCount = count,
                    Art = _artworkResolver.Resolve(season, parentSeries: series),
                };
            })
            .ToArray();
    }

    private IReadOnlyList<TvSummaryItem> BuildCollectionItems(
        BoxSet boxSet,
        User user,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache)
    {
        IReadOnlyList<BaseItem> members = [];

        var linkedIds = (boxSet.LinkedChildren ?? [])
            .Where(link => link.ItemId.HasValue && link.ItemId.Value != Guid.Empty)
            .Select(link => link.ItemId!.Value)
            .Distinct()
            .ToArray();

        if (linkedIds.Length > 0)
        {
            members = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ItemIds = linkedIds,
                User = user,
                CollapseBoxSetItems = false,
                IsVirtualItem = false,
            }) ?? [];

            if (members.Count == 0)
            {
                members = linkedIds
                    .Select(id => _libraryManager.GetItemById(id))
                    .Where(item => item is not null)
                    .Cast<BaseItem>()
                    .ToArray();
            }
        }

        if (members.Count == 0)
        {
            members = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = boxSet.Id,
                User = user,
                CollapseBoxSetItems = false,
                IsVirtualItem = false,
            }) ?? [];
        }

        return members
            .OrderBy(item => item.PremiereDate ?? (item.ProductionYear.HasValue ? new DateTime(item.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache))
            .ToArray();
    }

    private (string Scope, BaseItem? TargetItem, string? ResolvedPath) ResolveRefreshScope(
        TvLibraryRefreshRequest? request,
        IReadOnlyList<TvPathMapping>? mappings)
    {
        if (request is null)
        {
            return ("library", null, null);
        }

        if (!string.IsNullOrWhiteSpace(request.ItemId)
            && Guid.TryParse(request.ItemId.Trim(), out var itemId)
            && itemId != Guid.Empty)
        {
            var item = _libraryManager.GetItemById(itemId);
            if (item is not null)
            {
                return ("item", item, item.Path);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.TmdbId))
        {
            var tmdbId = request.TmdbId.Trim();
            var match = (_libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.BoxSet],
                Recursive = true,
                CollapseBoxSetItems = false,
                IsVirtualItem = false,
            }) ?? []).FirstOrDefault(item =>
                string.Equals(GetProviderIdSafe(item, MetadataProvider.Tmdb), tmdbId, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                return ("item", match, match.Path);
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Path))
        {
            var candidatePath = request.Path.Trim();
            var serverPath = ReverseMapClientPath(candidatePath, mappings) ?? candidatePath;

            BaseItem? byPath = null;
            try
            {
                byPath = _libraryManager.FindByPath(serverPath, null)
                    ?? (serverPath != candidatePath ? _libraryManager.FindByPath(candidatePath, null) : null);
            }
            catch
            {
                byPath = null;
            }

            if (byPath is not null)
            {
                return ("item", byPath, byPath.Path ?? serverPath);
            }

            if (IsPathWithinConfiguredLibrary(serverPath) && (File.Exists(serverPath) || Directory.Exists(serverPath)))
            {
                return ("path", null, serverPath);
            }
        }

        return ("library", null, null);
    }

    private bool IsPathWithinConfiguredLibrary(string path)
    {
        var normalizedTarget = NormalizeForMatching(path, out _);
        if (normalizedTarget.Length == 0)
        {
            return false;
        }

        var folders = _libraryManager.GetVirtualFolders() ?? [];
        foreach (var folder in folders)
        {
            if (folder.Locations is null)
            {
                continue;
            }

            foreach (var location in folder.Locations)
            {
                if (string.IsNullOrWhiteSpace(location))
                {
                    continue;
                }

                var normalizedRoot = NormalizeForMatching(location, out var isWindowsPath);
                if (normalizedRoot.Length == 0)
                {
                    continue;
                }

                var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (IsPrefixMatch(normalizedTarget, normalizedRoot, comparison))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<BaseItem> ApplySort(IEnumerable<BaseItem> items, string? sort)
    {
        return (sort ?? "recent").Trim().ToLowerInvariant() switch
        {
            "title" => items
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(item => item.ProductionYear ?? 0),
            "year" => items
                .OrderByDescending(item => item.ProductionYear ?? 0)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            "rating" => items
                .OrderByDescending(item => item.CommunityRating ?? -1f)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            _ => items
                .OrderByDescending(item => item.DateCreated)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
        };
    }

    private static bool MatchesSearch(BaseItem item, string query) =>
        (!string.IsNullOrWhiteSpace(item.Name) && item.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(item.OriginalTitle) && item.OriginalTitle.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static int SearchRank(BaseItem item, string query)
    {
        if (string.Equals(item.Name, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.OriginalTitle, query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if ((!string.IsNullOrWhiteSpace(item.Name) && item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(item.OriginalTitle) && item.OriginalTitle.StartsWith(query, StringComparison.OrdinalIgnoreCase)))
        {
            return 1;
        }

        return 2;
    }

    private static string? FormatEpisodeSubtitle(string? seriesTitle, int? seasonNumber, int? episodeNumber)
    {
        string? code = seasonNumber.HasValue && episodeNumber.HasValue
            ? $"S{seasonNumber.Value:00}E{episodeNumber.Value:00}"
            : episodeNumber.HasValue
                ? $"E{episodeNumber.Value:00}"
                : null;

        if (!string.IsNullOrWhiteSpace(seriesTitle) && code is not null)
        {
            return $"{seriesTitle} · {code}";
        }

        return code ?? (string.IsNullOrWhiteSpace(seriesTitle) ? null : seriesTitle);
    }

    private string ComputeHomeRevision(
        string artworkRevision,
        int movieCount,
        int episodeCount,
        int seriesCount,
        int collectionCount,
        (BaseItem Item, UserItemData? Data)[] continueEntries,
        BaseItem[] latestMovies,
        BaseItem[] latestEpisodes,
        BaseItem[] latestSeries,
        BaseItem[] collections,
        User user)
    {
        var sb = new StringBuilder(512);
        sb.Append(artworkRevision).Append('|')
            .Append(user.Id.ToString("N")).Append('|')
            .Append(movieCount).Append(':')
            .Append(episodeCount).Append(':')
            .Append(seriesCount).Append(':')
            .Append(collectionCount);

        long maxSaved = 0;
        foreach (var entry in continueEntries)
        {
            if (entry.Item.DateLastSaved.Ticks > maxSaved) maxSaved = entry.Item.DateLastSaved.Ticks;
            sb.Append("|c:")
                .Append(entry.Item.Id.ToString("N")).Append(':')
                .Append(entry.Data?.PlaybackPositionTicks ?? 0).Append(':')
                .Append(entry.Data?.Played == true ? 1 : 0).Append(':')
                .Append(entry.Data?.LastPlayedDate?.Ticks ?? 0);
        }

        void AppendShelf(string tag, BaseItem[] shelf)
        {
            foreach (var item in shelf)
            {
                if (item.DateLastSaved.Ticks > maxSaved) maxSaved = item.DateLastSaved.Ticks;
                var data = GetUserDataSafe(user, item);
                sb.Append('|').Append(tag).Append(':')
                    .Append(item.Id.ToString("N")).Append(':')
                    .Append(item.DateLastSaved.Ticks).Append(':')
                    .Append(data?.Played == true ? 1 : 0).Append(':')
                    .Append(data?.PlaybackPositionTicks ?? 0);
            }
        }

        AppendShelf("m", latestMovies);
        AppendShelf("e", latestEpisodes);
        AppendShelf("s", latestSeries);
        AppendShelf("b", collections);
        sb.Append("|max:").Append(maxSaved);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private UserItemData? GetUserDataSafe(User user, BaseItem item)
    {
        try
        {
            return _userDataManager.GetUserData(user, item);
        }
        catch
        {
            return null;
        }
    }

    private IReadOnlyList<MediaStream> GetMediaStreamsSafe(BaseItem item)
    {
        try
        {
            return _mediaSourceManager.GetMediaStreams(item.Id) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private IReadOnlyList<PersonInfo> GetPeopleSafe(BaseItem item)
    {
        try
        {
            return _libraryManager.GetPeople(item) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private Person? ResolvePersonEntity(PersonInfo info)
    {
        try
        {
            if (info.Id != Guid.Empty && _libraryManager.GetItemById(info.Id) is Person byId)
            {
                return byId;
            }

            return !string.IsNullOrWhiteSpace(info.Name) ? _libraryManager.GetPerson(info.Name) : null;
        }
        catch
        {
            return null;
        }
    }

    private Series? GetCachedSeries(Guid id, Dictionary<Guid, Series?> cache)
    {
        if (cache.TryGetValue(id, out var existing))
        {
            return existing;
        }

        var loaded = _libraryManager.GetItemById(id) as Series;
        cache[id] = loaded;
        return loaded;
    }

    private Season? GetCachedSeason(Guid id, Dictionary<Guid, Season?> cache)
    {
        if (cache.TryGetValue(id, out var existing))
        {
            return existing;
        }

        var loaded = _libraryManager.GetItemById(id) as Season;
        cache[id] = loaded;
        return loaded;
    }

    private static string? GetProviderIdSafe(BaseItem item, MetadataProvider provider)
    {
        var value = item.GetProviderId(provider);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool IsWindowsStylePath(string path) =>
        (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        || path.StartsWith(@"\\", StringComparison.Ordinal)
        || path.Contains('\\');

    private static bool IsNetworkUriOrUnc(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal)
        || NetworkSchemes.Any(scheme => path.StartsWith(scheme, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeForMatching(string path, out bool isWindowsPath)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            isWindowsPath = false;
            return string.Empty;
        }

        isWindowsPath = IsWindowsStylePath(trimmed);
        var normalized = trimmed.Replace('\\', '/');

        // Keep root "/" or drive root "C:/" intact while stripping trailing slashes from non-root paths.
        if (normalized.Length > 1 && !(normalized.Length == 3 && normalized[1] == ':' && normalized[2] == '/'))
        {
            normalized = normalized.TrimEnd('/');
        }

        return normalized;
    }

    private static bool IsPrefixMatch(string normalizedItem, string normalizedPrefix, StringComparison comparison)
    {
        if (!normalizedItem.StartsWith(normalizedPrefix, comparison))
        {
            return false;
        }

        if (normalizedItem.Length == normalizedPrefix.Length)
        {
            return true;
        }

        if (normalizedPrefix.EndsWith('/'))
        {
            return true;
        }

        return normalizedItem[normalizedPrefix.Length] == '/';
    }

    private static string? ExtractResolution(MediaStream? video, BaseItem item, string pathHints)
    {
        var width = video?.Width ?? item.Width;
        var height = video?.Height ?? item.Height;

        if (width >= 3800 || height >= 2100) return "4K";
        if (width >= 1900 || height >= 1060) return "1080p";
        if (width >= 1260 || height >= 700) return "720p";
        if (width > 0 || height > 0) return "SD";

        if (Resolution4KRegex().IsMatch(pathHints)) return "4K";
        if (Resolution1080Regex().IsMatch(pathHints)) return "1080p";
        if (Resolution720Regex().IsMatch(pathHints)) return "720p";
        return null;
    }

    private static (string? Hdr, string? DolbyVision) ExtractHdrAndDolbyVision(MediaStream? video, string pathHints)
    {
        string? hdr = null;
        string? dolbyVision = null;

        if (video is not null)
        {
            var isDv = video.DvProfile is > 0
                || !string.IsNullOrWhiteSpace(video.VideoDoViTitle)
                || video.VideoRangeType is VideoRangeType.DOVI
                    or VideoRangeType.DOVIWithHDR10
                    or VideoRangeType.DOVIWithHLG
                    or VideoRangeType.DOVIWithSDR
                    or VideoRangeType.DOVIWithEL
                    or VideoRangeType.DOVIWithHDR10Plus
                    or VideoRangeType.DOVIWithELHDR10Plus;

            if (isDv)
            {
                dolbyVision = video.DvProfile is > 0
                    ? $"Dolby Vision P{video.DvProfile.Value}"
                    : "Dolby Vision";
            }

            hdr = video.VideoRangeType switch
            {
                VideoRangeType.HDR10Plus or VideoRangeType.DOVIWithHDR10Plus or VideoRangeType.DOVIWithELHDR10Plus => "HDR10+",
                VideoRangeType.HDR10 or VideoRangeType.DOVIWithHDR10 or VideoRangeType.DOVIWithEL => "HDR10",
                VideoRangeType.HLG or VideoRangeType.DOVIWithHLG => "HLG",
                _ when video.Hdr10PlusPresentFlag == true => "HDR10+",
                _ when video.VideoRange == VideoRange.HDR && !isDv => "HDR",
                _ => null,
            };
        }

        if (dolbyVision is null && DolbyVisionFileRegex().IsMatch(pathHints))
        {
            dolbyVision = "Dolby Vision";
        }

        if (hdr is null)
        {
            if (Hdr10PlusFileRegex().IsMatch(pathHints)) hdr = "HDR10+";
            else if (Hdr10FileRegex().IsMatch(pathHints)) hdr = "HDR10";
            else if (HlgFileRegex().IsMatch(pathHints)) hdr = "HLG";
            else if (HdrGenericFileRegex().IsMatch(pathHints)) hdr = "HDR";
        }

        return (hdr, dolbyVision);
    }

    private static string? ExtractReleaseSource(string pathHints)
    {
        if (string.IsNullOrWhiteSpace(pathHints)) return null;
        if (SourceRemuxRegex().IsMatch(pathHints)) return "BDRemux";
        if (SourceUhdBlurayRegex().IsMatch(pathHints)) return "UHD Blu-ray";
        if (SourceBlurayRegex().IsMatch(pathHints)) return "Blu-ray";
        if (SourceWebDlRegex().IsMatch(pathHints)) return "WEB-DL";
        if (SourceWebRipRegex().IsMatch(pathHints)) return "WEBRip";
        if (SourceBdRipRegex().IsMatch(pathHints)) return "BDRip";
        if (SourceHdRipRegex().IsMatch(pathHints)) return "HDRip";
        return null;
    }

    private static string? ExtractAudioCodec(MediaStream? audio)
    {
        if (audio is null) return null;

        var codec = (audio.Codec ?? string.Empty).Trim().ToLowerInvariant();
        var descriptor = $"{audio.Profile} {audio.DisplayTitle} {audio.Title}";
        var isAtmos = audio.AudioSpatialFormat == AudioSpatialFormat.DolbyAtmos
            || descriptor.Contains("Atmos", StringComparison.OrdinalIgnoreCase);
        var isDtsX = audio.AudioSpatialFormat == AudioSpatialFormat.DTSX
            || descriptor.Contains("DTS:X", StringComparison.OrdinalIgnoreCase)
            || descriptor.Contains("DTS-X", StringComparison.OrdinalIgnoreCase);

        return codec switch
        {
            "truehd" => isAtmos ? "TrueHD Atmos" : "TrueHD",
            "eac3" or "ec-3" => isAtmos ? "EAC3 Atmos" : "EAC3",
            "ac3" => "AC3",
            "dts" when isDtsX => "DTS:X",
            "dts" when descriptor.Contains("HD MA", StringComparison.OrdinalIgnoreCase)
                || descriptor.Contains("HD-MA", StringComparison.OrdinalIgnoreCase)
                || descriptor.Contains("MA", StringComparison.OrdinalIgnoreCase) => "DTS-HD MA",
            "dts" when descriptor.Contains("HD HRA", StringComparison.OrdinalIgnoreCase)
                || descriptor.Contains("HRA", StringComparison.OrdinalIgnoreCase) => "DTS-HD HRA",
            "dts" => "DTS",
            "aac" => "AAC",
            "flac" => "FLAC",
            "opus" => "Opus",
            "mp3" => "MP3",
            _ when codec.StartsWith("pcm", StringComparison.Ordinal) || codec == "lpcm" => "PCM",
            _ when codec.Length > 0 => codec.ToUpperInvariant(),
            _ => null,
        };
    }

    private static string? ExtractAudioChannels(MediaStream? audio)
    {
        if (audio is null) return null;

        if (!string.IsNullOrWhiteSpace(audio.ChannelLayout))
        {
            var layout = audio.ChannelLayout.Trim();
            var parenIdx = layout.IndexOf('(');
            if (parenIdx > 0) layout = layout[..parenIdx].Trim();
            if (layout.Equals("stereo", StringComparison.OrdinalIgnoreCase)) return "2.0";
            if (layout.Equals("mono", StringComparison.OrdinalIgnoreCase)) return "1.0";
            if (ChannelLayoutRegex().IsMatch(layout)) return layout;
        }

        return audio.Channels switch
        {
            8 => "7.1",
            6 => "5.1",
            2 => "2.0",
            1 => "1.0",
            > 0 and var count => $"{count.ToString(CultureInfo.InvariantCulture)}.0",
            _ => null,
        };
    }

    private static string? ExtractContainer(BaseItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Container))
        {
            var first = item.Container.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
            {
                return first.ToLowerInvariant();
            }
        }

        if (!string.IsNullOrWhiteSpace(item.Path))
        {
            var ext = Path.GetExtension(item.Path)?.TrimStart('.');
            if (!string.IsNullOrWhiteSpace(ext))
            {
                return ext.ToLowerInvariant();
            }
        }

        return null;
    }

    private static long ExtractBitrate(BaseItem item, MediaStream? video, MediaStream? audio)
    {
        if (item.TotalBitrate is > 0)
        {
            return item.TotalBitrate.Value;
        }

        long total = 0;
        if (video?.BitRate is > 0) total += video.BitRate.Value;
        if (audio?.BitRate is > 0) total += audio.BitRate.Value;
        return total;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])(2160p|4K|UHD)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Resolution4KRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(1080[pi])(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Resolution1080Regex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(720p)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Resolution720Regex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(Dolby[\s._-]*Vision|DoVi|DV)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DolbyVisionFileRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(HDR10\+|HDR10Plus)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hdr10PlusFileRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])HDR10(?![A-Za-z0-9+])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hdr10FileRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])HLG(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HlgFileRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])HDR(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HdrGenericFileRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(BDRemux|Blu-?Ray[\s._-]*Remux|UHD[\s._-]*Remux|Remux)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceRemuxRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(UHD[\s._-]*Blu-?Ray|4K[\s._-]*Blu-?Ray|Blu-?Ray[\s._-]*UHD)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceUhdBlurayRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(Blu-?Ray|BDMV)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceBlurayRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])WEB-?DL(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceWebDlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])WEB-?Rip(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceWebRipRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(BDRip|BRRip)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceBdRipRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])HDRip(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceHdRipRegex();

    [GeneratedRegex(@"^\d+\.\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelLayoutRegex();
}
