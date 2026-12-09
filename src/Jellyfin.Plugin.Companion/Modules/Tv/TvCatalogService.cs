using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Companion.Configuration;
using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Companion.Modules.Tv;

public sealed partial class TvCatalogService : IDisposable
{
    private const int MaxCastMembers = 32;
    private const double PlayedThresholdRatio = 0.90;
    private const double MinResumeSeconds = 30.0;
    private const int MaxCacheEntries = 512;
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan QbitDynamicRootsCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan QbitDynamicRootsErrorCacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QbitDynamicRootsRequestTimeout = TimeSpan.FromMilliseconds(2500);

    private static readonly Dictionary<string, string> QbitStreamVideoMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mkv"] = "video/x-matroska",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".avi"] = "video/x-msvideo",
        [".ts"] = "video/mp2t",
        [".m2ts"] = "video/mp2t",
        [".mov"] = "video/quicktime",
        [".webm"] = "video/webm",
    };

    private readonly record struct CacheToken(long GlobalVersion, long UserVersion, string ArtworkRevision);

    private sealed class CacheSlot
    {
        public readonly object SyncRoot = new();
        public object? Value;
        public CacheToken Token;
        public long ExpiresAtTicks;
        public bool HasValue;
    }

    private long _globalVersion;
    private int _disposed;
    private readonly ConcurrentDictionary<Guid, long> _userVersions = new();
    private readonly ConcurrentDictionary<string, CacheSlot> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (long SavedTicks, TvTechnicalInfo? Info)> _technicalCache = new();
    private readonly object _qbitRootsSync = new();
    private (string? Key, IReadOnlyList<string>? Roots, long ExpiresAtTicks) _qbitDynamicRootsCache;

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
    private readonly TvEventHub? _eventHub;
    private readonly TvHandoffRegistry? _handoffRegistry;
    private readonly IChapterRepository? _chapterRepository;
    private readonly IUserManager? _userManager;
    private readonly CompanionHttpClientFactory? _httpClientFactory;

    public TvCatalogService(
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IMediaSourceManager mediaSourceManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        IServerApplicationHost applicationHost,
        ArtworkIndex artworkIndex,
        TvArtworkResolver artworkResolver,
        ILogger<TvCatalogService> logger,
        TvEventHub? eventHub = null,
        TvHandoffRegistry? handoffRegistry = null,
        IChapterRepository? chapterRepository = null,
        IUserManager? userManager = null,
        CompanionHttpClientFactory? httpClientFactory = null)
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
        _eventHub = eventHub;
        _handoffRegistry = handoffRegistry;
        _chapterRepository = chapterRepository;
        _userManager = userManager;
        _httpClientFactory = httpClientFactory;

        _libraryManager.ItemAdded += OnLibraryChanged;
        _libraryManager.ItemUpdated += OnLibraryChanged;
        _libraryManager.ItemRemoved += OnLibraryChanged;
        _userDataManager.UserDataSaved += OnUserDataSaved;
        _artworkIndex.IndexUpdated += OnArtworkIndexUpdated;
        if (_userManager is not null)
        {
            _userManager.OnUserUpdated += OnUserUpdated;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _libraryManager.ItemAdded -= OnLibraryChanged;
        _libraryManager.ItemUpdated -= OnLibraryChanged;
        _libraryManager.ItemRemoved -= OnLibraryChanged;
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        _artworkIndex.IndexUpdated -= OnArtworkIndexUpdated;
        if (_userManager is not null)
        {
            _userManager.OnUserUpdated -= OnUserUpdated;
        }

        _cache.Clear();
        _technicalCache.Clear();
        lock (_qbitRootsSync)
        {
            _qbitDynamicRootsCache = default;
        }
    }

    internal void InvalidateCache(Guid? userId = null)
    {
        if (userId is Guid id && id != Guid.Empty)
        {
            _userVersions.AddOrUpdate(id, 1, static (_, prev) => prev + 1);
            var homePrefix = $"home:{id:N}:";
            var catPrefix = $"cat:{id:N}:";
            var cardPrefix = $"card:{id:N}:";
            var searchPrefix = $"search:{id:N}:";
            foreach (var key in _cache.Keys)
            {
                if (key.StartsWith(homePrefix, StringComparison.Ordinal)
                    || key.StartsWith(catPrefix, StringComparison.Ordinal)
                    || key.StartsWith(cardPrefix, StringComparison.Ordinal)
                    || key.StartsWith(searchPrefix, StringComparison.Ordinal))
                {
                    _cache.TryRemove(key, out _);
                }
            }
        }
        else
        {
            Interlocked.Increment(ref _globalVersion);
            _cache.Clear();
            _technicalCache.Clear();
            lock (_qbitRootsSync)
            {
                _qbitDynamicRootsCache = default;
            }
        }
    }

    private void OnLibraryChanged(object? sender, ItemChangeEventArgs e) => InvalidateCache();

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e is not null && e.UserId != Guid.Empty)
        {
            InvalidateCache(e.UserId);
        }
        else
        {
            InvalidateCache();
        }
    }

    private void OnArtworkIndexUpdated(object? sender, EventArgs e) => InvalidateCache();

    private void OnUserUpdated(object? sender, GenericEventArgs<User> e)
    {
        var userId = e?.Argument?.Id ?? Guid.Empty;
        if (userId != Guid.Empty)
        {
            InvalidateCache(userId);
        }
        else
        {
            InvalidateCache();
        }
    }

    private CacheToken GetCacheToken(Guid userId) => new(
        Volatile.Read(ref _globalVersion),
        _userVersions.GetOrAdd(userId, 0),
        _artworkIndex.Revision ?? string.Empty);

    private T GetOrAddCached<T>(Guid userId, string cacheKey, Func<T> factory)
    {
        var token = GetCacheToken(userId);
        var nowTicks = DateTime.UtcNow.Ticks;
        if (_cache.TryGetValue(cacheKey, out var existing)
            && existing.HasValue
            && existing.Token == token
            && nowTicks < existing.ExpiresAtTicks)
        {
            return (T)existing.Value!;
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            PruneCache(nowTicks);
        }

        var slot = _cache.GetOrAdd(cacheKey, static _ => new CacheSlot());
        lock (slot.SyncRoot)
        {
            token = GetCacheToken(userId);
            nowTicks = DateTime.UtcNow.Ticks;
            if (slot.HasValue && slot.Token == token && nowTicks < slot.ExpiresAtTicks)
            {
                return (T)slot.Value!;
            }

            var computed = factory();
            slot.Value = computed;
            slot.Token = token;
            slot.ExpiresAtTicks = DateTime.UtcNow.Add(CacheTtl).Ticks;
            slot.HasValue = true;
            return computed;
        }
    }

    private void PruneCache(long nowTicks)
    {
        foreach (var pair in _cache)
        {
            if (!pair.Value.HasValue || nowTicks >= pair.Value.ExpiresAtTicks)
            {
                _cache.TryRemove(pair.Key, out _);
            }
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }
    }

    internal Task? LastRefreshTask { get; private set; }

    public TvStatusResponse GetStatus(User user)
    {
        var config = CompanionPlugin.GetConfiguration();
        var version = typeof(TvCatalogService).Assembly.GetName().Version?.ToString(3) ?? "1.2.0";
        var mappingsCount = (config.TvPathMappings ?? [])
            .Count(m => m is not null
                && !string.IsNullOrWhiteSpace(m.ServerPrefix)
                && !string.IsNullOrWhiteSpace(m.ClientPrefix));
        var blockUnrated = GetUserPreferenceStrings(user, PreferenceKind.BlockUnratedItems);

        return new TvStatusResponse
        {
            ApiVersion = 1,
            CompanionVersion = version,
            Enabled = config.EnableTvApi,
            ServerId = _applicationHost.SystemId ?? string.Empty,
            ServerName = _applicationHost.FriendlyName ?? string.Empty,
            UserId = user.Id.ToString("N"),
            UserName = user.Username ?? string.Empty,
            IsAdministrator = user.HasPermission(PermissionKind.IsAdministrator),
            ArtworkAvailable = config.ArtworkEnabled
                && _artworkIndex.RemoteArtworkAvailable
                && !string.IsNullOrWhiteSpace(_artworkIndex.Revision),
            ArtworkRevision = _artworkIndex.Revision ?? string.Empty,
            PathMappingsCount = mappingsCount,
            UserAvatarUrl = ResolveUserAvatarUrl(user),
            MaxParentalRating = user.MaxParentalRatingScore,
            MaxParentalRatingLabel = FormatParentalRatingLabel(user.MaxParentalRatingScore),
            IsKidsProfile = HasParentalRestrictions(user),
            BlockUnratedItems = blockUnrated.Length > 0 ? blockUnrated : null,
            QbitConfigured = !HasParentalRestrictions(user) && !string.IsNullOrWhiteSpace(config.TvQbitUrl),
        };
    }

    public TvQbitConfigResponse GetQbitConfig(User user)
    {
        if (HasParentalRestrictions(user))
        {
            return new TvQbitConfigResponse { ApiVersion = 1, Configured = false };
        }

        var config = CompanionPlugin.GetConfiguration();
        var url = (config.TvQbitUrl ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            return new TvQbitConfigResponse { ApiVersion = 1, Configured = false };
        }

        var downloadPath = (config.TvQbitDownloadPath ?? string.Empty).Trim();
        var moviePath = (config.TvQbitMoviePath ?? string.Empty).Trim();
        var animationPath = (config.TvQbitAnimationPath ?? string.Empty).Trim();
        var seriesPath = (config.TvQbitSeriesPath ?? string.Empty).Trim();
        var clientPath = (config.TvQbitClientPath ?? string.Empty).Trim();
        var mapProbe = downloadPath.Length > 0 ? downloadPath : moviePath;
        if (clientPath.Length == 0 && mapProbe.Length > 0)
        {
            var (mapped, _) = MapDirectPath(mapProbe, config.TvPathMappings);
            if (!string.IsNullOrWhiteSpace(mapped))
            {
                clientPath = mapped;
            }
        }

        var rawMode = (config.TvQbitSaveMode ?? "folders").Trim().ToLowerInvariant();
        var saveMode = rawMode is "folders" or "categories" or "default" ? rawMode : "folders";

        var mappings = (config.TvPathMappings ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.ServerPrefix) && !string.IsNullOrWhiteSpace(m.ClientPrefix))
            .Select(m => new TvQbitPathMappingItem
            {
                ServerPrefix = m.ServerPrefix.Trim(),
                ClientPrefix = m.ClientPrefix.Trim(),
            })
            .ToArray();

        var libFolders = (_libraryManager.GetVirtualFolders() ?? [])
            .Where(f =>
            {
                var ct = f.CollectionType?.ToString()?.ToLowerInvariant();
                return ct is "movies" or "tvshows" or "mixed" or null;
            })
            .Select(f => new TvQbitLibraryFolderItem
            {
                Name = f.Name ?? string.Empty,
                CollectionType = f.CollectionType?.ToString()?.ToLowerInvariant(),
                Paths = (f.Locations ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray(),
            })
            .Where(f => f.Paths.Count > 0)
            .ToArray();

        return new TvQbitConfigResponse
        {
            ApiVersion = 1,
            Configured = true,
            Url = url,
            ApiKey = NormalizeOptionalText(config.TvQbitApiKey),
            Username = NormalizeOptionalText(config.TvQbitUsername),
            Password = NormalizeOptionalText(config.TvQbitPassword),
            DownloadPath = NormalizeOptionalText(downloadPath),
            ClientPath = NormalizeOptionalText(clientPath),
            SaveMode = saveMode,
            MoviePath = NormalizeOptionalText(moviePath),
            AnimationPath = NormalizeOptionalText(animationPath),
            SeriesPath = NormalizeOptionalText(seriesPath),
            MovieTemplate = config.TvQbitMovieTemplate?.Trim() ?? string.Empty,
            SeriesTemplate = config.TvQbitSeriesTemplate?.Trim() ?? string.Empty,
            MovieCategory = NormalizeOptionalText(config.TvQbitMovieCategory),
            AnimationCategory = NormalizeOptionalText(config.TvQbitAnimationCategory),
            SeriesCategory = NormalizeOptionalText(config.TvQbitSeriesCategory),
            AskFolder = config.TvQbitAskFolder,
            PathMappings = mappings,
            LibraryFolders = libFolders,
        };
    }

    public (string? FullPath, string? ContentType, int StatusCode, string? Error) TryResolveQbitStreamFile(
        User user,
        string? requestedPath) =>
        TryResolveQbitStreamFileAsync(user, requestedPath, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<(string? FullPath, string? ContentType, int StatusCode, string? Error)> TryResolveQbitStreamFileAsync(
        User user,
        string? requestedPath,
        CancellationToken cancellationToken = default)
    {
        if (HasParentalRestrictions(user))
        {
            return (null, null, 403, "Kids profiles cannot stream qBittorrent files.");
        }

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return (null, null, 400, "File path is required.");
        }

        var trimmed = requestedPath.Trim();
        if (trimmed.Contains('\0')
            || NetworkSchemes.Any(scheme => trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            || TvHandoffRegistry.HasParentTraversalSegment(trimmed.Replace('\\', '/'))
            || !Path.IsPathFullyQualified(trimmed))
        {
            return (null, null, 403, "Path is not allowed.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, null, 403, "Invalid file path.");
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var config = CompanionPlugin.GetConfiguration();
        var staticRoots = CollectStaticQbitStreamRoots(config);
        IReadOnlyList<string> allowedRoots = staticRoots;
        var fetchedDynamicRoots = false;

        if (!IsPathStrictlyInsideAnyRoot(fullPath, allowedRoots, comparison)
            && !string.IsNullOrWhiteSpace(config.TvQbitUrl))
        {
            var dynamicRoots = await GetQbitDynamicRootsAsync(config, cancellationToken).ConfigureAwait(false);
            fetchedDynamicRoots = true;
            allowedRoots = MergeNormalizedRoots(staticRoots, dynamicRoots);
        }

        if (!IsPathStrictlyInsideAnyRoot(fullPath, allowedRoots, comparison))
        {
            return (null, null, 403, "Path is outside configured media roots.");
        }

        var extension = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(extension) || !QbitStreamVideoMimeTypes.TryGetValue(extension, out var contentType))
        {
            return (null, null, 403, "File type is not allowed for streaming.");
        }

        if (!File.Exists(fullPath))
        {
            return (null, null, 404, "Requested video file was not found.");
        }

        string realPath;
        try
        {
            realPath = ResolveCanonicalRealPath(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null, 403, "Unable to verify file path.");
        }

        var canonicalAllowedRoots = ExpandAllowedRootsWithRealPaths(allowedRoots, comparison);
        if (!IsPathStrictlyInsideAnyRoot(realPath, canonicalAllowedRoots, comparison))
        {
            if (!fetchedDynamicRoots && !string.IsNullOrWhiteSpace(config.TvQbitUrl))
            {
                var dynamicRoots = await GetQbitDynamicRootsAsync(config, cancellationToken).ConfigureAwait(false);
                allowedRoots = MergeNormalizedRoots(staticRoots, dynamicRoots);
                canonicalAllowedRoots = ExpandAllowedRootsWithRealPaths(allowedRoots, comparison);
            }

            if (!IsPathStrictlyInsideAnyRoot(realPath, canonicalAllowedRoots, comparison))
            {
                return (null, null, 403, "Resolved file target is outside configured media roots.");
            }
        }

        return (realPath, contentType, 200, null);
    }

    private List<string> CollectStaticQbitStreamRoots(PluginConfiguration config)
    {
        var rawRoots = new List<string?>
        {
            config.TvQbitMoviePath,
            config.TvQbitAnimationPath,
            config.TvQbitSeriesPath,
            config.TvQbitDownloadPath,
        };

        var folders = _libraryManager.GetVirtualFolders() ?? [];
        foreach (var folder in folders)
        {
            if (folder?.Locations is null)
            {
                continue;
            }

            foreach (var location in folder.Locations)
            {
                rawRoots.Add(location);
            }
        }

        return NormalizeAllowedRootList(rawRoots);
    }

    private static List<string> NormalizeAllowedRootList(IEnumerable<string?> rawRoots)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparison);
        var roots = new List<string>();
        foreach (var raw in rawRoots)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var candidate = raw.Trim();
            if (candidate.Contains('\0')
                || NetworkSchemes.Any(scheme => candidate.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                || TvHandoffRegistry.HasParentTraversalSegment(candidate.Replace('\\', '/'))
                || !Path.IsPathFullyQualified(candidate))
            {
                continue;
            }

            try
            {
                var canonical = NormalizeCanonicalRoot(Path.GetFullPath(candidate));
                if (canonical.Length > 0 && seen.Add(canonical))
                {
                    roots.Add(canonical);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed configured paths.
            }
        }

        return roots;
    }

    private static List<string> MergeNormalizedRoots(
        IReadOnlyList<string> staticRoots,
        IReadOnlyList<string> dynamicRoots)
    {
        if (dynamicRoots.Count == 0)
        {
            return [.. staticRoots];
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(staticRoots, comparison);
        var merged = new List<string>(staticRoots.Count + dynamicRoots.Count);
        merged.AddRange(staticRoots);
        foreach (var root in dynamicRoots)
        {
            if (seen.Add(root))
            {
                merged.Add(root);
            }
        }

        return merged;
    }

    private static List<string> ExpandAllowedRootsWithRealPaths(
        IReadOnlyList<string> roots,
        StringComparison comparison)
    {
        var comparer = comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var expanded = new List<string>(roots.Count);

        foreach (var root in roots)
        {
            if (seen.Add(root))
            {
                expanded.Add(root);
            }

            try
            {
                if (Directory.Exists(root))
                {
                    var realRoot = NormalizeCanonicalRoot(ResolveCanonicalRealPath(root));
                    if (realRoot.Length > 0 && seen.Add(realRoot))
                    {
                        expanded.Add(realRoot);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Keep configured root as-is if real path cannot be inspected.
            }
        }

        return expanded;
    }

    internal static string ResolveCanonicalRealPath(string fullPath, int depth = 0)
    {
        var normalized = Path.GetFullPath(fullPath);
        if (depth >= 8)
        {
            return normalized;
        }

        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
        {
            return normalized;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var remainder = normalized[root.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var isLast = i == segments.Length - 1;
            current = Path.Combine(current, segments[i]);

            FileSystemInfo info = isLast && File.Exists(current)
                ? new FileInfo(current)
                : new DirectoryInfo(current);

            if (!info.Exists)
            {
                continue;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                var resolvedTarget = Path.GetFullPath(target.FullName);
                if (!string.Equals(resolvedTarget, current, comparison))
                {
                    current = ResolveCanonicalRealPath(resolvedTarget, depth + 1);
                }
            }
        }

        return Path.GetFullPath(current);
    }

    private async Task<IReadOnlyList<string>> GetQbitDynamicRootsAsync(
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var baseUrl = (config.TvQbitUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return [];
        }

        var rawApiKey = (config.TvQbitApiKey ?? string.Empty).Trim();
        if (rawApiKey.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            rawApiKey = rawApiKey[7..].Trim();
        }

        var username = (config.TvQbitUsername ?? string.Empty).Trim();
        var password = config.TvQbitPassword ?? string.Empty;
        var cacheKey = ComputeQbitConfigFingerprint(baseUrl, rawApiKey, username, password);
        var nowTicks = DateTime.UtcNow.Ticks;

        lock (_qbitRootsSync)
        {
            if (string.Equals(_qbitDynamicRootsCache.Key, cacheKey, StringComparison.Ordinal)
                && nowTicks < _qbitDynamicRootsCache.ExpiresAtTicks
                && _qbitDynamicRootsCache.Roots is not null)
            {
                return _qbitDynamicRootsCache.Roots;
            }
        }

        IReadOnlyList<string> fetched = [];
        var succeeded = false;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(QbitDynamicRootsRequestTimeout);
            var token = timeoutCts.Token;

            var client = (_httpClientFactory ?? CompanionHttpClientFactory.Shared).GetDirectClient();
            string? cookieHeader = null;
            if (string.IsNullOrEmpty(rawApiKey)
                && (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password)))
            {
                cookieHeader = await LoginQbitAsync(client, baseUrl, username, password, token).ConfigureAwait(false);
            }

            var prefsJson = await GetQbitJsonAsync(client, $"{baseUrl}/api/v2/app/preferences", baseUrl, rawApiKey, cookieHeader, token).ConfigureAwait(false);
            var categoriesJson = await GetQbitJsonAsync(client, $"{baseUrl}/api/v2/torrents/categories", baseUrl, rawApiKey, cookieHeader, token).ConfigureAwait(false);

            if (prefsJson is not null || categoriesJson is not null)
            {
                fetched = ParseQbitPreferencesAndCategoriesRoots(prefsJson, categoriesJson);
                succeeded = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not query qBittorrent save paths for stream validation.");
        }

        var ttl = succeeded ? QbitDynamicRootsCacheTtl : QbitDynamicRootsErrorCacheTtl;
        var expiresAt = DateTime.UtcNow.Add(ttl).Ticks;
        lock (_qbitRootsSync)
        {
            _qbitDynamicRootsCache = (cacheKey, fetched, expiresAt);
        }

        return fetched;
    }

    private static string ComputeQbitConfigFingerprint(string baseUrl, string apiKey, string username, string password)
    {
        var raw = string.Join('\0', baseUrl, apiKey, username, password);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static async Task<string?> LoginQbitAsync(
        HttpClient client,
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/auth/login")
        {
            Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("username", username),
                new KeyValuePair<string, string>("password", password),
            ]),
        };
        request.Headers.TryAddWithoutValidation("Referer", $"{baseUrl}/");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var header in setCookies)
            {
                if (string.IsNullOrWhiteSpace(header))
                {
                    continue;
                }

                var firstSegment = header.Split(';', 2)[0].Trim();
                if (firstSegment.StartsWith("SID=", StringComparison.OrdinalIgnoreCase))
                {
                    return firstSegment;
                }
            }
        }

        return null;
    }

    private static async Task<string?> GetQbitJsonAsync(
        HttpClient client,
        string url,
        string baseUrl,
        string apiKey,
        string? cookieHeader,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Referer", $"{baseUrl}/");
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        else if (!string.IsNullOrEmpty(cookieHeader))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static IReadOnlyList<string> ParseQbitPreferencesAndCategoriesRoots(
        string? prefsJson,
        string? categoriesJson)
    {
        var roots = new List<string>();
        string? defaultSavePath = null;

        if (!string.IsNullOrWhiteSpace(prefsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(prefsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("save_path", out var savePathEl)
                        && savePathEl.ValueKind == JsonValueKind.String)
                    {
                        var value = savePathEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            defaultSavePath = value;
                            roots.Add(value);
                        }
                    }

                    var tempEnabled = !doc.RootElement.TryGetProperty("temp_path_enabled", out var tempEnabledEl)
                        || tempEnabledEl.ValueKind == JsonValueKind.True;
                    if (tempEnabled
                        && doc.RootElement.TryGetProperty("temp_path", out var tempPathEl)
                        && tempPathEl.ValueKind == JsonValueKind.String)
                    {
                        var value = tempPathEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            roots.Add(value);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed preferences JSON.
            }
        }

        if (!string.IsNullOrWhiteSpace(categoriesJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(categoriesJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var category in doc.RootElement.EnumerateObject())
                    {
                        if (category.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string? catPath = null;
                        if (category.Value.TryGetProperty("savePath", out var savePathProp)
                            && savePathProp.ValueKind == JsonValueKind.String)
                        {
                            catPath = savePathProp.GetString()?.Trim();
                        }
                        else if (category.Value.TryGetProperty("save_path", out var altProp)
                            && altProp.ValueKind == JsonValueKind.String)
                        {
                            catPath = altProp.GetString()?.Trim();
                        }

                        if (string.IsNullOrWhiteSpace(catPath))
                        {
                            continue;
                        }

                        if (Path.IsPathFullyQualified(catPath))
                        {
                            roots.Add(catPath);
                        }
                        else if (!string.IsNullOrWhiteSpace(defaultSavePath)
                            && !TvHandoffRegistry.HasParentTraversalSegment(catPath.Replace('\\', '/')))
                        {
                            roots.Add(Path.Combine(defaultSavePath, catPath));
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed categories JSON.
            }
        }

        return NormalizeAllowedRootList(roots);
    }

    private static string NormalizeCanonicalRoot(string canonicalPath)
    {
        var root = Path.GetPathRoot(canonicalPath);
        if (!string.IsNullOrEmpty(root) && canonicalPath.Length == root.Length)
        {
            return canonicalPath;
        }

        return canonicalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsPathStrictlyInsideAnyRoot(
        string canonicalFilePath,
        IReadOnlyList<string> canonicalRoots,
        StringComparison comparison)
    {
        foreach (var root in canonicalRoots)
        {
            if (!canonicalFilePath.StartsWith(root, comparison) || canonicalFilePath.Length <= root.Length)
            {
                continue;
            }

            var lastRootChar = root[^1];
            if (lastRootChar == Path.DirectorySeparatorChar || lastRootChar == Path.AltDirectorySeparatorChar)
            {
                return true;
            }

            var boundary = canonicalFilePath[root.Length];
            if (boundary == Path.DirectorySeparatorChar || boundary == Path.AltDirectorySeparatorChar)
            {
                return true;
            }
        }

        return false;
    }

    public TvProfilesResponse GetProfiles(User currentUser, IEnumerable<User> allUsers)
    {
        var callerIsAdmin = currentUser.HasPermission(PermissionKind.IsAdministrator);
        var visible = (allUsers ?? [])
            .Where(u => u is not null
                && !u.HasPermission(PermissionKind.IsDisabled)
                && (u.Id == currentUser.Id || callerIsAdmin || !u.HasPermission(PermissionKind.IsHidden)))
            .OrderByDescending(u => u.Id == currentUser.Id)
            .ThenBy(u => u.Username ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(u => new TvProfileItem
            {
                Id = u.Id.ToString("N"),
                Name = u.Username ?? string.Empty,
                IsAdministrator = u.HasPermission(PermissionKind.IsAdministrator),
                IsCurrent = u.Id == currentUser.Id,
                HasPassword = !string.IsNullOrWhiteSpace(u.Password),
                AvatarUrl = ResolveUserAvatarUrl(u),
                MaxParentalRating = u.MaxParentalRatingScore,
                MaxParentalRatingLabel = FormatParentalRatingLabel(u.MaxParentalRatingScore),
                IsKidsProfile = HasParentalRestrictions(u),
            })
            .ToArray();

        return new TvProfilesResponse
        {
            ApiVersion = 1,
            ServerId = _applicationHost.SystemId ?? string.Empty,
            ServerName = _applicationHost.FriendlyName ?? string.Empty,
            CurrentUserId = currentUser.Id.ToString("N"),
            Profiles = visible,
        };
    }

    internal static string? ResolveUserAvatarUrl(User user)
    {
        if (user.ProfileImage is null || string.IsNullOrWhiteSpace(user.ProfileImage.Path))
        {
            return null;
        }

        var ticks = user.ProfileImage.LastModified.Ticks;
        return ticks > 0
            ? $"/Users/{user.Id:N}/Images/Primary?quality=90&maxWidth=256&t={ticks}"
            : $"/Users/{user.Id:N}/Images/Primary?quality=90&maxWidth=256";
    }

    internal static string[] GetUserPreferenceStrings(User user, PreferenceKind kind)
    {
        try
        {
            return user.GetPreferenceValues<string>(kind)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    internal static bool HasParentalRestrictions(User user)
    {
        if (user.MaxParentalRatingScore.HasValue)
        {
            return true;
        }

        return GetUserPreferenceStrings(user, PreferenceKind.BlockedTags).Length > 0
            || GetUserPreferenceStrings(user, PreferenceKind.AllowedTags).Length > 0
            || GetUserPreferenceStrings(user, PreferenceKind.BlockUnratedItems).Length > 0;
    }

    internal static string? FormatParentalRatingLabel(int? score)
    {
        if (!score.HasValue)
        {
            return null;
        }

        var val = score.Value;
        if (val <= 0) return "0+";
        if (val <= 6) return "6+";
        if (val <= 12) return "12+";
        if (val <= 16) return "16+";
        return "18+";
    }

    internal static int? TryParseParentalAge(string? rating)
    {
        var raw = (rating ?? string.Empty).Trim().ToUpperInvariant();
        if (raw.Length == 0)
        {
            return null;
        }

        var plusMatch = Regex.Match(raw, @"(?:^|[^0-9])(\d{1,2})\s*\+");
        if (plusMatch.Success && int.TryParse(plusMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAge))
        {
            return parsedAge;
        }

        var normalized = raw.Replace("RU-", string.Empty, StringComparison.Ordinal)
            .Replace("US-", string.Empty, StringComparison.Ordinal)
            .Replace("FSK ", string.Empty, StringComparison.Ordinal)
            .Replace("FSK-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericAge) && numericAge >= 0 && numericAge <= 21)
        {
            return numericAge;
        }

        return normalized switch
        {
            "G" or "TV-G" or "TV-Y" or "U" or "AL" or "APPROVED" or "PASSED" => 0,
            "TV-Y7" or "TV-Y7-FV" or "PG" or "TV-PG" => 6,
            "PG-13" or "TV-14" or "12A" => 12,
            "R" or "M" or "MA15" => 16,
            "NC-17" or "TV-MA" or "X" or "XXX" or "R18" => 18,
            _ => null,
        };
    }

    private int? ResolveItemParentalScore(BaseItem item, int depth = 0)
    {
        if (item.InheritedParentalRatingValue.HasValue)
        {
            return item.InheritedParentalRatingValue.Value;
        }

        var parsed = TryParseParentalAge(item.CustomRating) ?? TryParseParentalAge(item.OfficialRating);
        if (parsed.HasValue)
        {
            return parsed.Value;
        }

        if (depth == 0 && item is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var parentSeries = _libraryManager.GetItemById(ep.SeriesId);
            if (parentSeries is not null)
            {
                return ResolveItemParentalScore(parentSeries, depth + 1);
            }
        }

        return null;
    }

    internal bool IsItemAllowedForUser(BaseItem? item, User user, bool checkCollectionChildren = true)
    {
        if (item is null)
        {
            return false;
        }

        if (!HasParentalRestrictions(user))
        {
            return true;
        }

        var blockedTags = GetUserPreferenceStrings(user, PreferenceKind.BlockedTags);
        var itemTags = item.Tags ?? [];
        if (blockedTags.Length > 0 && itemTags.Length > 0)
        {
            foreach (var tag in itemTags)
            {
                if (!string.IsNullOrWhiteSpace(tag) && blockedTags.Any(bt => string.Equals(bt, tag.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        var allowedTags = GetUserPreferenceStrings(user, PreferenceKind.AllowedTags);
        if (allowedTags.Length > 0 && item is Movie or Series or Episode or BoxSet)
        {
            var matchesAllowed = itemTags.Any(tag =>
                !string.IsNullOrWhiteSpace(tag) && allowedTags.Any(at => string.Equals(at, tag.Trim(), StringComparison.OrdinalIgnoreCase)));
            if (!matchesAllowed)
            {
                return false;
            }
        }

        if (user.MaxParentalRatingScore is { } maxScore)
        {
            var itemScore = ResolveItemParentalScore(item);
            if (itemScore.HasValue)
            {
                if (itemScore.Value > maxScore)
                {
                    return false;
                }
            }
            else if (item is Movie or Series or Episode or BoxSet)
            {
                var blockUnrated = GetUserPreferenceStrings(user, PreferenceKind.BlockUnratedItems);
                var kindName = item switch
                {
                    Movie => "Movie",
                    Series or Episode => "Series",
                    BoxSet => "Other",
                    _ => string.Empty,
                };
                if (!string.IsNullOrEmpty(kindName) && blockUnrated.Any(b => string.Equals(b, kindName, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        try
        {
            if (!item.IsParentalAllowed(user, false))
            {
                return false;
            }
        }
        catch
        {
            // Ignore when BaseItem.LocalizationManager is uninitialized in isolated unit tests.
        }

        if (checkCollectionChildren && item is BoxSet boxSet)
        {
            var linkedIds = (boxSet.LinkedChildren ?? [])
                .Where(link => link.ItemId.HasValue && link.ItemId.Value != Guid.Empty)
                .Select(link => link.ItemId!.Value)
                .Distinct()
                .ToArray();
            if (linkedIds.Length > 0)
            {
                var resolvedAny = false;
                var allowedAny = false;
                foreach (var childId in linkedIds)
                {
                    var child = _libraryManager.GetItemById(childId);
                    if (child is not null)
                    {
                        resolvedAny = true;
                        if (IsItemAllowedForUser(child, user, checkCollectionChildren: false))
                        {
                            allowedAny = true;
                            break;
                        }
                    }
                }

                if (resolvedAny && !allowedAny)
                {
                    return false;
                }
            }
        }

        if (checkCollectionChildren && item is Playlist playlist)
        {
            var children = GetPlaylistChildrenSafe(playlist, user);
            if (children.Count > 0)
            {
                var allowedAny = children.Any(child => IsItemAllowedForUser(child, user, checkCollectionChildren: false));
                if (!allowedAny)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public TvHomeResponse GetHome(User user, int limit = 20)
    {
        var clampedLimit = Math.Clamp(limit, 1, 50);
        return GetOrAddCached(
            user.Id,
            $"home:{user.Id:N}:{clampedLimit}",
            () => BuildHomeCore(user, clampedLimit));
    }

    private TvHomeResponse BuildHomeCore(User user, int clampedLimit)
    {
        var userDataCache = new Dictionary<Guid, UserItemData?>();
        UserItemData? GetCachedUserData(BaseItem item)
        {
            if (userDataCache.TryGetValue(item.Id, out var existing))
            {
                return existing;
            }

            var loaded = GetUserDataSafe(user, item);
            userDataCache[item.Id] = loaded;
            return loaded;
        }

        var resumableRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true,
            IsResumable = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToArray();

        var continueEntries = resumableRaw
            .Select(item => (Item: item, Data: GetCachedUserData(item)))
            .Where(entry => entry.Data is { PlaybackPositionTicks: > 0, Played: false })
            .OrderByDescending(entry => entry.Data!.LastPlayedDate ?? DateTime.MinValue)
            .ThenByDescending(entry => entry.Item.DateLastSaved)
            .Take(clampedLimit)
            .ToArray();

        var moviesRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToList();

        var latestMovies = moviesRaw
            .OrderByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var episodesRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
            IsMissing = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToList();

        var latestEpisodes = episodesRaw
            .OrderByDescending(item => item.DateCreated)
            .ThenByDescending(item => item.PremiereDate ?? DateTime.MinValue)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var seriesRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToList();

        var latestSeries = seriesRaw
            .OrderByDescending(item => item is Series s ? (s.DateLastMediaAdded ?? s.DateCreated) : item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var collectionsRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.BoxSet],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToList();

        var collections = collectionsRaw
            .OrderByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var albumsRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToList();

        var allAlbums = albumsRaw.OfType<MusicAlbum>().ToArray();

        var latestAlbums = allAlbums
            .OrderByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var audioTracks = allAlbums.Length > 0
            ? (_libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Audio],
                Recursive = true,
                User = user,
                IsVirtualItem = false,
            }) ?? []).OfType<Audio>().Where(track => IsItemAllowedForUser(track, user)).ToArray()
            : [];

        var albumStats = allAlbums.Length > 0
            ? ComputeAlbumPlayStats(allAlbums, audioTracks, user, GetCachedUserData)
            : new Dictionary<Guid, (int PlayCount, DateTime LastPlayedUtc)>();

        var recentlyPlayedAlbums = allAlbums
            .Select(album =>
            {
                albumStats.TryGetValue(album.Id, out var stat);
                return (Album: album, stat.LastPlayedUtc);
            })
            .Where(entry => entry.LastPlayedUtc > DateTime.MinValue)
            .OrderByDescending(entry => entry.LastPlayedUtc)
            .ThenBy(entry => entry.Album.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var randomAlbums = ShuffleCopy(allAlbums).Take(clampedLimit).ToArray();

        var topAlbums = allAlbums
            .Select(album =>
            {
                albumStats.TryGetValue(album.Id, out var stat);
                return (Album: album, stat.PlayCount, stat.LastPlayedUtc);
            })
            .Where(entry => entry.PlayCount > 0)
            .OrderByDescending(entry => entry.PlayCount)
            .ThenByDescending(entry => entry.LastPlayedUtc)
            .ThenBy(entry => entry.Album.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var playlistsRaw = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Playlist],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToList();

        var playlists = playlistsRaw
            .OfType<Playlist>()
            .OrderByDescending(item => item.DateCreated)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(clampedLimit)
            .ToArray();

        var nextUpEntries = ResolveNextUpEpisodes(episodesRaw, continueEntries, user, clampedLimit, GetCachedUserData);

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();
        var albumCache = new Dictionary<Guid, MusicAlbum?>();
        var artistCache = new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);

        var continueShelf = continueEntries
            .Select(entry => BuildSummaryItem(entry.Item, user, entry.Data, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var nextUpShelf = nextUpEntries
            .Select(entry => BuildSummaryItem(entry.Episode, user, entry.Data, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var latestMoviesShelf = latestMovies
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var latestEpisodesShelf = latestEpisodes
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var latestSeriesShelf = latestSeries
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var collectionsShelf = collections
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var latestAlbumsShelf = latestAlbums
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var recentlyPlayedAlbumsShelf = recentlyPlayedAlbums
            .Select(entry => BuildSummaryItem(entry.Album, user, GetCachedUserData(entry.Album), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var randomAlbumsShelf = randomAlbums
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var topAlbumsShelf = topAlbums
            .Select(entry => BuildSummaryItem(entry.Album, user, GetCachedUserData(entry.Album), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
        var playlistsShelf = playlists
            .Select(item => BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();

        var revision = ComputeHomeRevision(
            _artworkIndex.Revision ?? string.Empty,
            moviesRaw.Count,
            episodesRaw.Count,
            seriesRaw.Count,
            collectionsRaw.Count,
            albumsRaw.Count,
            playlistsRaw.Count,
            continueEntries,
            nextUpEntries,
            latestMovies,
            latestEpisodes,
            latestSeries,
            collections,
            latestAlbums,
            recentlyPlayedAlbums,
            topAlbums,
            playlists,
            GetCachedUserData,
            user);

        return new TvHomeResponse
        {
            ApiVersion = 1,
            Revision = revision,
            User = new TvUserSummary
            {
                Id = user.Id.ToString("N"),
                Name = user.Username ?? string.Empty,
                AvatarUrl = ResolveUserAvatarUrl(user),
                MaxParentalRating = user.MaxParentalRatingScore,
                MaxParentalRatingLabel = FormatParentalRatingLabel(user.MaxParentalRatingScore),
                IsKidsProfile = HasParentalRestrictions(user),
            },
            Shelves = new TvHomeShelves
            {
                ContinueWatching = continueShelf,
                NextUp = nextUpShelf,
                LatestMovies = latestMoviesShelf,
                LatestEpisodes = latestEpisodesShelf,
                LatestSeries = latestSeriesShelf,
                Collections = collectionsShelf,
                LatestAlbums = latestAlbumsShelf,
                RecentlyPlayedAlbums = recentlyPlayedAlbumsShelf,
                RandomAlbums = randomAlbumsShelf,
                TopAlbums = topAlbumsShelf,
                Playlists = playlistsShelf,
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
        int? year = null,
        bool? unwatched = null,
        bool? favorite = null,
        string? studio = null,
        string? country = null,
        string? person = null,
        double? minRating = null,
        string? media = null,
        bool includePlayback = true)
    {
        var normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
        var safeOffset = Math.Max(0, offset);
        var safeLimit = limit <= 0 ? 10000 : Math.Clamp(limit, 1, 10000);
        var normalizedSort = (sort ?? "recent").Trim().ToLowerInvariant();

        if (normalizedSort == "random")
        {
            return GetCatalogCore(user, normalizedKind, safeOffset, safeLimit, normalizedSort, genre, year, unwatched, favorite, studio, country, person, minRating, media, includePlayback);
        }

        var cacheKey = string.Create(
            CultureInfo.InvariantCulture,
            $"cat:{user.Id:N}:{normalizedKind}:{safeOffset}:{safeLimit}:{normalizedSort}:{genre?.Trim().ToLowerInvariant()}:{year}:{unwatched}:{favorite}:{studio?.Trim().ToLowerInvariant()}:{country?.Trim().ToLowerInvariant()}:{person?.Trim().ToLowerInvariant()}:{minRating}:{media?.Trim().ToLowerInvariant()}:{(includePlayback ? 1 : 0)}");

        return GetOrAddCached(
            user.Id,
            cacheKey,
            () => GetCatalogCore(user, normalizedKind, safeOffset, safeLimit, normalizedSort, genre, year, unwatched, favorite, studio, country, person, minRating, media, includePlayback));
    }

    private TvCatalogResponse? GetCatalogCore(
        User user,
        string normalizedKind,
        int safeOffset,
        int safeLimit,
        string sort,
        string? genre,
        int? year,
        bool? unwatched,
        bool? favorite,
        string? studio,
        string? country,
        string? person,
        double? minRating,
        string? media,
        bool includePlayback = true)
    {
        switch (normalizedKind)
        {
            case "music_genres":
                return GetMusicGenresCatalog(user, safeOffset, safeLimit);
            case "video_genres":
                return GetVideoGenresFacetCatalog(user, safeOffset, safeLimit, media);
            case "years":
                return GetVideoYearsFacetCatalog(user, safeOffset, safeLimit, media);
            case "music_years":
                return GetMusicYearsFacetCatalog(user, safeOffset, safeLimit);
            case "studios":
                return GetStudiosFacetCatalog(user, safeOffset, safeLimit, media);
            case "countries":
                return GetCountriesFacetCatalog(user, safeOffset, safeLimit, media);
            case "directors":
                return GetPeopleFacetCatalog(user, "directors", safeOffset, safeLimit, media, directorsOnly: true);
            case "actors":
                return GetPeopleFacetCatalog(user, "actors", safeOffset, safeLimit, media, directorsOnly: false);
        }

        BaseItemKind[]? itemKinds = normalizedKind switch
        {
            "movies" => [BaseItemKind.Movie],
            "series" => [BaseItemKind.Series],
            "collections" => [BaseItemKind.BoxSet],
            "episodes" => [BaseItemKind.Episode],
            "albums" => [BaseItemKind.MusicAlbum],
            "artists" => [BaseItemKind.MusicArtist],
            "tracks" => [BaseItemKind.Audio],
            "playlists" => [BaseItemKind.Playlist],
            "favorites" => ResolveFavoriteItemKinds(media),
            _ => null,
        };

        if (itemKinds is null)
        {
            return null;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = itemKinds,
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
            IsMissing = normalizedKind == "episodes" ? false : null,
        }) ?? [];

        var userDataCache = new Dictionary<Guid, UserItemData?>();
        UserItemData? GetCachedUserData(BaseItem item)
        {
            if (userDataCache.TryGetValue(item.Id, out var existing))
            {
                return existing;
            }

            var loaded = GetUserDataSafe(user, item);
            userDataCache[item.Id] = loaded;
            return loaded;
        }

        IEnumerable<BaseItem> filtered = items.Where(item => IsItemAllowedForUser(item, user));

        MusicAlbum[]? allowedAlbumsForArtists = null;
        if (normalizedKind == "artists")
        {
            allowedAlbumsForArtists = (_libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.MusicAlbum],
                Recursive = true,
                User = user,
                IsVirtualItem = false,
            }) ?? [])
                .OfType<MusicAlbum>()
                .Where(album => IsItemAllowedForUser(album, user))
                .ToArray();

            var albumArtistIds = new HashSet<Guid>();
            var albumArtistNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var album in allowedAlbumsForArtists)
            {
                if (album.ParentId != Guid.Empty)
                {
                    albumArtistIds.Add(album.ParentId);
                }

                if (album.AlbumArtists is { Count: > 0 })
                {
                    foreach (var rawName in album.AlbumArtists)
                    {
                        var trimmedName = rawName?.Trim();
                        if (!string.IsNullOrEmpty(trimmedName))
                        {
                            albumArtistNames.Add(trimmedName);
                        }
                    }
                }
                else if (album.ParentId == Guid.Empty && album.Artists is { Count: > 0 })
                {
                    foreach (var rawName in album.Artists)
                    {
                        var trimmedName = rawName?.Trim();
                        if (!string.IsNullOrEmpty(trimmedName))
                        {
                            albumArtistNames.Add(trimmedName);
                        }
                    }
                }
            }

            filtered = filtered.Where(item =>
                item is MusicArtist artist
                && (albumArtistIds.Contains(artist.Id)
                    || (!string.IsNullOrWhiteSpace(artist.Name) && albumArtistNames.Contains(artist.Name.Trim()))));
        }

        if (normalizedKind == "favorites")
        {
            filtered = filtered.Where(item => GetCachedUserData(item)?.IsFavorite == true);
        }

        if (!string.IsNullOrWhiteSpace(genre))
        {
            var trimmedGenre = genre.Trim();
            filtered = filtered.Where(item =>
                item.Genres is { Length: > 0 }
                && item.Genres.Any(g => string.Equals(g?.Trim(), trimmedGenre, StringComparison.OrdinalIgnoreCase)));
        }

        if (year.HasValue)
        {
            filtered = filtered.Where(item => (item.ProductionYear ?? item.PremiereDate?.Year) == year.Value);
        }

        if (unwatched.HasValue)
        {
            var wantUnwatched = unwatched.Value;
            filtered = filtered.Where(item =>
            {
                var played = GetCachedUserData(item)?.Played ?? false;
                return wantUnwatched ? !played : played;
            });
        }

        if (favorite.HasValue && normalizedKind != "favorites")
        {
            var wantFavorite = favorite.Value;
            filtered = filtered.Where(item =>
            {
                var isFav = GetCachedUserData(item)?.IsFavorite == true;
                return wantFavorite ? isFav : !isFav;
            });
        }

        if (!string.IsNullOrWhiteSpace(studio))
        {
            var trimmedStudio = studio.Trim();
            filtered = filtered.Where(item =>
                item.Studios is { Length: > 0 }
                && item.Studios.Any(s => string.Equals(s?.Trim(), trimmedStudio, StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrWhiteSpace(country))
        {
            var trimmedCountry = country.Trim();
            filtered = filtered.Where(item =>
                item.ProductionLocations is { Length: > 0 }
                && item.ProductionLocations.Any(c => string.Equals(c?.Trim(), trimmedCountry, StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrWhiteSpace(person))
        {
            var trimmedPerson = person.Trim();
            filtered = filtered.Where(item =>
                GetPeopleSafe(item).Any(p => !string.IsNullOrWhiteSpace(p.Name)
                    && string.Equals(p.Name.Trim(), trimmedPerson, StringComparison.OrdinalIgnoreCase)));
        }

        if (minRating.HasValue)
        {
            var threshold = minRating.Value;
            filtered = filtered.Where(item =>
                item.CommunityRating.HasValue
                && Math.Round((double)item.CommunityRating.Value, 1) >= threshold);
        }

        var filteredArray = filtered.ToArray();
        var sorted = ApplySort(filteredArray, sort, user, GetCachedUserData).ToArray();
        var page = sorted.Skip(safeOffset).Take(safeLimit).ToArray();
        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();
        var albumCache = new Dictionary<Guid, MusicAlbum?>();
        var artistCache = new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);
        var shouldIncludePlayback = includePlayback && normalizedKind == "tracks";

        var builtItems = page
            .Select(item =>
            {
                var summary = BuildSummaryItem(item, user, GetCachedUserData(item), includePlayback: shouldIncludePlayback, seriesCache, seasonCache, albumCache, artistCache);
                if (allowedAlbumsForArtists is not null && item is MusicArtist artistItem)
                {
                    summary.ItemCount = allowedAlbumsForArtists.Count(album => MatchesArtist(album, artistItem));
                }

                return summary;
            })
            .ToArray();

        return new TvCatalogResponse
        {
            Kind = normalizedKind,
            Offset = safeOffset,
            Limit = safeLimit,
            Total = sorted.Length,
            Items = builtItems,
        };
    }

    public TvCardResponse? GetCard(User user, Guid id)
    {
        if (id == Guid.Empty)
        {
            return null;
        }

        return GetOrAddCached(
            user.Id,
            $"card:{user.Id:N}:{id:N}",
            () => GetCardCore(user, id));
    }

    private TvCardResponse? GetCardCore(User user, Guid id)
    {
        var item = _libraryManager.GetItemById(id);
        if (item is not (Movie or Series or Episode or BoxSet or MusicAlbum or MusicArtist or Audio or Playlist))
        {
            return null;
        }

        if (!IsItemAllowedForUser(item, user))
        {
            return null;
        }

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();
        var albumCache = new Dictionary<Guid, MusicAlbum?>();
        var artistCache = new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);
        var userData = GetUserDataSafe(user, item);
        var card = new TvCardResponse();
        PopulateSummary(card, item, user, userData, includePlayback: item is Movie or Episode or Audio, seriesCache, seasonCache, albumCache, artistCache);

        card.Plot = string.IsNullOrWhiteSpace(item.Overview) ? null : item.Overview;
        card.Genres = ExtractDistinctStrings(item.Genres) ?? [];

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

        if (item is Movie or Series or Episode or BoxSet)
        {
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

            var composers = people
                .Where(p => p.Type == PersonKind.Composer && !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => p.Name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (composers.Length > 0)
            {
                card.Composers = composers;
            }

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
        }
        else if (item is MusicAlbum or MusicArtist or Audio)
        {
            var people = GetPeopleSafe(item);
            var composers = people
                .Where(p => p.Type == PersonKind.Composer && !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => p.Name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (composers.Length > 0)
            {
                card.Composers = composers;
            }
        }

        if (item is Movie or Episode)
        {
            card.Streams = BuildStreamsInfo(item);
            var chapters = BuildChapters(item);
            if (chapters is { Count: > 0 })
            {
                card.Chapters = chapters;
                card.Segments = ExtractSegmentsFromChapters(chapters);
            }
        }

        if (item is Series series)
        {
            seriesCache[series.Id] = series;
            card.Seasons = BuildSeasons(series, user);
            card.NextEpisode = FindNextEpisodeForSeries(series, user, seriesCache, seasonCache, albumCache, artistCache);
        }
        else if (item is Episode episode)
        {
            card.NextEpisode = FindNextEpisodeAfter(episode, user, seriesCache, seasonCache, albumCache, artistCache);
        }
        else if (item is BoxSet boxSet)
        {
            card.Items = BuildCollectionItems(boxSet, user, seriesCache, seasonCache, albumCache, artistCache);
        }
        else if (item is MusicAlbum album)
        {
            card.Tracks = BuildAlbumTracks(album, card.Artist, user, out var albumAudioItems);
            if (card.Composers is null or { Count: 0 } && albumAudioItems.Length > 0)
            {
                var trackComposers = albumAudioItems
                    .SelectMany(GetPeopleSafe)
                    .Where(p => p.Type == PersonKind.Composer && !string.IsNullOrWhiteSpace(p.Name))
                    .Select(p => p.Name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (trackComposers.Length > 0)
                {
                    card.Composers = trackComposers;
                }
            }
        }
        else if (item is MusicArtist artist)
        {
            card.Albums = BuildArtistAlbums(artist, user, seriesCache, seasonCache, albumCache, artistCache);
        }
        else if (item is Playlist playlist)
        {
            var (playlistItems, playlistTracks) = BuildPlaylistContent(playlist, user, seriesCache, seasonCache, albumCache, artistCache);
            card.Items = playlistItems;
            card.ItemCount = playlistItems.Count;
            card.Subtitle = playlistItems.Count.ToString(CultureInfo.InvariantCulture);
            if (playlistTracks.Count > 0)
            {
                card.Tracks = playlistTracks;
            }
        }

        return card;
    }

    public TvSeasonEpisodesResponse? GetSeasonEpisodes(User user, Guid seriesId, Guid seasonId)
    {
        if (seriesId == Guid.Empty || seasonId == Guid.Empty)
        {
            return null;
        }

        if (_libraryManager.GetItemById(seriesId) is not Series series || !IsItemAllowedForUser(series, user))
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
            .Where(ep => IsItemAllowedForUser(ep, user))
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

        return GetOrAddCached(
            user.Id,
            $"search:{user.Id:N}:{trimmed.ToLowerInvariant()}:{clampedLimit}",
            () => SearchCore(user, trimmed, clampedLimit));
    }

    private TvSearchResponse SearchCore(User user, string trimmed, int clampedLimit)
    {
        var mediaItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.BoxSet, BaseItemKind.MusicAlbum, BaseItemKind.MusicArtist],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
            SearchTerm = trimmed,
            Limit = Math.Max(clampedLimit * 5, 150),
        }) ?? [];

        var matchedMedia = mediaItems
            .Where(item => IsItemAllowedForUser(item, user) && MatchesSearch(item, trimmed))
            .OrderBy(item => SearchRank(item, trimmed))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var seriesCache = new Dictionary<Guid, Series?>();
        var seasonCache = new Dictionary<Guid, Season?>();
        var albumCache = new Dictionary<Guid, MusicAlbum?>();
        var artistCache = new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);

        var movies = matchedMedia
            .OfType<Movie>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();

        var series = matchedMedia
            .OfType<Series>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();

        var collections = matchedMedia
            .OfType<BoxSet>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();

        var albums = matchedMedia
            .OfType<MusicAlbum>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();

        var artists = matchedMedia
            .OfType<MusicArtist>()
            .Take(clampedLimit)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();

        var peopleRaw = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Person],
            Recursive = true,
            User = user,
            SearchTerm = trimmed,
            Limit = Math.Max(clampedLimit * 3, 60),
        }) ?? [];

        var restrictedUser = HasParentalRestrictions(user);
        var people = peopleRaw
            .OfType<Person>()
            .Where(person => MatchesSearch(person, trimmed))
            .OrderBy(person => SearchRank(person, trimmed))
            .ThenBy(person => person.Name, StringComparer.OrdinalIgnoreCase)
            .GroupBy(person => person.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .Select(group => group.OrderByDescending(p => p.HasImage(ImageType.Primary, 0)).First())
            .Where(best => !restrictedUser || HasAllowedItemsForPerson(user, best))
            .Take(clampedLimit)
            .Select(best => new TvPersonSummary
            {
                Name = best.Name.Trim(),
                Portrait = _artworkResolver.ResolvePortrait(best),
            })
            .ToArray();

        return new TvSearchResponse
        {
            Query = trimmed,
            Movies = movies,
            Series = series,
            Collections = collections,
            People = people,
            Albums = albums,
            Artists = artists,
        };
    }

    private bool HasAllowedItemsForPerson(User user, Person person)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        };

        if (person.Id != Guid.Empty)
        {
            query.PersonIds = [person.Id];
        }
        else if (!string.IsNullOrWhiteSpace(person.Name))
        {
            query.Person = person.Name.Trim();
        }
        else
        {
            return false;
        }

        var items = _libraryManager.GetItemList(query) ?? [];
        return items.Any(item => IsItemAllowedForUser(item, user));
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
            .Where(item => IsItemAllowedForUser(item, user))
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
        if (item is null || !IsItemAllowedForUser(item, user))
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
        InvalidateCache(user.Id);
        _eventHub?.Publish("playback_changed", "playback", item.Id, user.Id);

        return (new TvPlaybackReportResponse
        {
            Ok = true,
            ItemId = item.Id.ToString("N"),
            Played = userData.Played,
            ResumeSeconds = (int)(userData.PlaybackPositionTicks / TimeSpan.TicksPerSecond),
        }, 200, null);
    }

    public (TvUserDataUpdateResponse? Response, int StatusCode, string? Error) UpdateUserData(
        User user,
        Guid itemId,
        TvUserDataUpdateRequest? request,
        CancellationToken cancellationToken)
    {
        if (itemId == Guid.Empty)
        {
            return (null, 400, "A valid item id is required.");
        }

        if (request is null
            || (!request.Played.HasValue && !request.Favorite.HasValue && !request.ResetResume.HasValue))
        {
            return (null, 400, "At least one of played, favorite, or reset_resume must be provided.");
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null || !IsItemAllowedForUser(item, user))
        {
            return (null, 404, "Item not found.");
        }

        var userData = GetUserDataSafe(user, item) ?? new UserItemData
        {
            Key = item.Id.ToString("N"),
        };

        if (request.Played.HasValue)
        {
            userData.Played = request.Played.Value;
            if (request.Played.Value)
            {
                userData.PlaybackPositionTicks = 0;
                if (userData.PlayCount <= 0)
                {
                    userData.PlayCount = 1;
                }

                userData.LastPlayedDate = DateTime.UtcNow;
            }
        }

        if (request.Favorite.HasValue)
        {
            userData.IsFavorite = request.Favorite.Value;
        }

        if (request.ResetResume == true)
        {
            userData.PlaybackPositionTicks = 0;
        }

        var saveReason = request.Played.HasValue
            ? UserDataSaveReason.TogglePlayed
            : request.Favorite.HasValue
                ? UserDataSaveReason.UpdateUserRating
                : UserDataSaveReason.UpdateUserData;

        _userDataManager.SaveUserData(user, item, userData, saveReason, cancellationToken);
        InvalidateCache(user.Id);
        _eventHub?.Publish("playback_changed", "playback", item.Id, user.Id);

        return (new TvUserDataUpdateResponse
        {
            Ok = true,
            ItemId = item.Id.ToString("N"),
            Played = userData.Played,
            IsFavorite = userData.IsFavorite,
            ResumeSeconds = (int)(userData.PlaybackPositionTicks / TimeSpan.TicksPerSecond),
        }, 200, null);
    }

    public TvDiagnosticsResponse GetDiagnostics(User user)
    {
        var config = CompanionPlugin.GetConfiguration();
        var version = typeof(TvCatalogService).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
        var isAdmin = user.HasPermission(PermissionKind.IsAdministrator);

        TvDiagnosticsPathMapping[] pathMappings = [];
        if (isAdmin && config.TvPathMappings is { Count: > 0 })
        {
            pathMappings = config.TvPathMappings
                .Where(m => m is not null
                    && !string.IsNullOrWhiteSpace(m.ServerPrefix)
                    && !string.IsNullOrWhiteSpace(m.ClientPrefix))
                .Select(m =>
                {
                    var serverPrefix = m.ServerPrefix.Trim();
                    var clientPrefix = m.ClientPrefix.Trim();
                    return new TvDiagnosticsPathMapping
                    {
                        ServerPrefix = serverPrefix,
                        ClientPrefix = clientPrefix,
                        ServerPathExists = CheckServerPathExists(serverPrefix),
                    };
                })
                .ToArray();
        }

        var libraries = (_libraryManager.GetVirtualFolders() ?? [])
            .Where(folder => folder is not null)
            .Select(folder => new TvDiagnosticsLibrary
            {
                Name = folder.Name ?? string.Empty,
                CollectionType = folder.CollectionType?.ToString()?.ToLowerInvariant(),
                LocationsCount = folder.Locations?.Count(l => !string.IsNullOrWhiteSpace(l)) ?? 0,
            })
            .ToArray();

        return new TvDiagnosticsResponse
        {
            ApiVersion = 1,
            CompanionVersion = version,
            ServerId = _applicationHost.SystemId ?? string.Empty,
            UserName = user.Username ?? string.Empty,
            IsAdministrator = isAdmin,
            ArtworkAvailable = config.ArtworkEnabled
                && _artworkIndex.RemoteArtworkAvailable
                && !string.IsNullOrWhiteSpace(_artworkIndex.Revision),
            ArtworkRevision = _artworkIndex.Revision ?? string.Empty,
            ActiveSseClients = _eventHub?.ActiveClientCount ?? 0,
            HandoffHintsCount = _handoffRegistry?.ActiveHintCount ?? 0,
            PathMappings = pathMappings,
            Libraries = libraries,
        };
    }

    private static bool CheckServerPathExists(string serverPrefix)
    {
        if (NormalizeForMatching(serverPrefix, out _).Length == 0)
        {
            return false;
        }

        try
        {
            return Directory.Exists(serverPrefix) || File.Exists(serverPrefix);
        }
        catch
        {
            return false;
        }
    }

    public TvLibraryRefreshResponse TriggerRefresh(TvLibraryRefreshRequest? request) =>
        RefreshLibraryAsync(request, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<TvLibraryRefreshResponse> RefreshLibraryAsync(
        TvLibraryRefreshRequest? request,
        CancellationToken cancellationToken = default)
    {
        var config = CompanionPlugin.GetConfiguration();
        var hintRecorded = false;
        string? mappedServerPath = null;

        if (!string.IsNullOrWhiteSpace(request?.Path))
        {
            var candidatePath = request.Path.Trim();
            if (NormalizeForMatching(candidatePath, out _).Length > 0)
            {
                mappedServerPath = ReverseMapClientPath(candidatePath, config.TvPathMappings) ?? candidatePath;

                if (_handoffRegistry is not null
                    && (!string.IsNullOrWhiteSpace(request.TmdbId) || !string.IsNullOrWhiteSpace(request.ImdbId))
                    && CanRegisterHandoffPath(mappedServerPath, config.TvPathMappings))
                {
                    hintRecorded = _handoffRegistry.Register(
                        mappedServerPath,
                        request.TmdbId,
                        request.ImdbId,
                        request.Kind,
                        request.Title);
                }
            }
        }

        var (scope, targetItem, resolvedPath) = ResolveRefreshScope(request, config.TvPathMappings, mappedServerPath);

        if (scope == "item" && targetItem is not null && !targetItem.IsLocked && request is not null)
        {
            var providerUpdated = false;
            if (!string.IsNullOrWhiteSpace(request.TmdbId)
                && string.IsNullOrWhiteSpace(GetProviderIdSafe(targetItem, MetadataProvider.Tmdb)))
            {
                targetItem.SetProviderId(MetadataProvider.Tmdb, request.TmdbId.Trim());
                providerUpdated = true;
            }

            if (!string.IsNullOrWhiteSpace(request.ImdbId)
                && string.IsNullOrWhiteSpace(GetProviderIdSafe(targetItem, MetadataProvider.Imdb)))
            {
                targetItem.SetProviderId(MetadataProvider.Imdb, request.ImdbId.Trim());
                providerUpdated = true;
            }

            if (providerUpdated)
            {
                try
                {
                    var parent = targetItem.ParentId != Guid.Empty ? _libraryManager.GetItemById(targetItem.ParentId) : null;
                    var updateTask = _libraryManager.UpdateItemAsync(targetItem, parent!, ItemUpdateType.MetadataEdit, cancellationToken);
                    if (updateTask is not null)
                    {
                        await updateTask.ConfigureAwait(false);
                    }
                }
                catch (Exception error)
                {
                    _logger.LogWarning(error, "Cowabunga TV API: failed to persist handoff provider IDs for {ItemId}", targetItem.Id);
                }
            }
        }

        var eventScope = TvEventBridge.ResolveLibraryScope(targetItem) ?? "video";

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

                    _eventHub?.Publish("library_changed", eventScope, targetItem.Id);
                    InvalidateCache();
                    _logger.LogInformation("Cowabunga TV API: queued item refresh for {ItemId} (parent {ParentId})", targetItem.Id, targetItem.ParentId);
                }
                else
                {
                    _logger.LogInformation("Cowabunga TV API: starting background library validation (scope={Scope}, path={Path})", scope, resolvedPath ?? "<all>");
                    await _libraryManager.ValidateMediaLibrary(new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
                    InvalidateCache();
                    _eventHub?.Publish("library_changed", eventScope, null);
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
            HintRecorded = hintRecorded,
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

    public string GetCurrentRevision(User user) => GetHome(user, 20).Revision;

    public TvTechnicalInfo? ExtractTechnical(BaseItem item, IReadOnlyList<MediaStream>? streams = null)
    {
        if (item is not (Movie or Episode))
        {
            return null;
        }

        if (streams is not null)
        {
            return ExtractTechnicalFromStreams(item, streams);
        }

        var savedTicks = item.DateLastSaved.Ticks;
        if (item.Id != Guid.Empty
            && _technicalCache.TryGetValue(item.Id, out var cached)
            && cached.SavedTicks == savedTicks)
        {
            return cached.Info;
        }

        var resolvedStreams = GetMediaStreamsSafe(item);
        var computed = ExtractTechnicalFromStreams(item, resolvedStreams);
        if (item.Id != Guid.Empty)
        {
            if (_technicalCache.Count >= 16384)
            {
                _technicalCache.Clear();
            }

            _technicalCache[item.Id] = (savedTicks, computed);
        }

        return computed;
    }

    public static TvTechnicalInfo ExtractTechnicalFromStreams(
        BaseItem item,
        IReadOnlyList<MediaStream> streams,
        string? pathOverride = null,
        string? containerOverride = null,
        long? bitrateOverride = null)
    {
        var videoStream = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var audioStream = streams
            .Where(s => s.Type == MediaStreamType.Audio)
            .OrderByDescending(s => s.IsDefault)
            .ThenByDescending(s => s.Channels ?? 0)
            .ThenByDescending(s => s.BitRate ?? 0)
            .FirstOrDefault();

        var effectivePath = !string.IsNullOrWhiteSpace(pathOverride) ? pathOverride : item.Path;
        var fileName = GetFileNameCrossPlatform(effectivePath) ?? item.Name ?? string.Empty;
        var parentFolder = GetParentFolderNameCrossPlatform(effectivePath) ?? string.Empty;
        var pathHints = string.IsNullOrEmpty(parentFolder) ? fileName : $"{fileName} {parentFolder}";

        var resolution = ExtractResolution(videoStream, item, pathHints);
        var (hdr, dolbyVision) = ExtractHdrAndDolbyVision(videoStream, pathHints);
        var source = ExtractReleaseSource(pathHints);
        var audio = ExtractAudioCodec(audioStream);
        var audioChannels = ExtractAudioChannels(audioStream);
        var container = ExtractContainer(item, effectivePath, containerOverride);
        var bitrate = ExtractBitrate(item, videoStream, audioStream, bitrateOverride);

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

    internal static string FormatMediaSourceLabel(
        TvTechnicalInfo? technical,
        string? sourceName,
        string? fileName)
    {
        var parts = new List<string>(5);
        if (technical is not null)
        {
            if (!string.IsNullOrWhiteSpace(technical.Source))
            {
                parts.Add(technical.Source);
            }

            if (!string.IsNullOrWhiteSpace(technical.Resolution))
            {
                parts.Add(technical.Resolution);
            }

            if (!string.IsNullOrWhiteSpace(technical.DolbyVision))
            {
                parts.Add(technical.DolbyVision);
            }
            else if (!string.IsNullOrWhiteSpace(technical.Hdr))
            {
                parts.Add(technical.Hdr);
            }

            if (!string.IsNullOrWhiteSpace(technical.Audio))
            {
                var audioLabel = !string.IsNullOrWhiteSpace(technical.AudioChannels)
                    ? $"{technical.Audio} {technical.AudioChannels}"
                    : technical.Audio;
                parts.Add(audioLabel);
            }
            else if (!string.IsNullOrWhiteSpace(technical.AudioChannels))
            {
                parts.Add(technical.AudioChannels);
            }
        }

        if (parts.Count > 0)
        {
            return string.Join(" · ", parts);
        }

        if (!string.IsNullOrWhiteSpace(sourceName))
        {
            return sourceName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            return Path.GetFileNameWithoutExtension(fileName);
        }

        return "Default";
    }

    private TvSummaryItem BuildSummaryItem(
        BaseItem item,
        User user,
        UserItemData? cachedUserData,
        bool includePlayback,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?>? albumCache = null,
        Dictionary<string, MusicArtist?>? artistCache = null)
    {
        var summary = new TvSummaryItem();
        PopulateSummary(summary, item, user, cachedUserData, includePlayback, seriesCache, seasonCache, albumCache, artistCache);
        return summary;
    }

    private void PopulateSummary(
        TvSummaryItem target,
        BaseItem item,
        User user,
        UserItemData? cachedUserData,
        bool includePlayback,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?>? albumCache = null,
        Dictionary<string, MusicArtist?>? artistCache = null)
    {
        albumCache ??= new Dictionary<Guid, MusicAlbum?>();
        artistCache ??= new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);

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
        MusicAlbum? parentAlbum = null;
        string? subtitle = null;
        string? seriesId = null;
        string? seriesTitle = null;
        int? seasonNumber = null;
        int? episodeNumber = null;
        string? artistName = null;
        string? artistId = null;
        string? albumName = null;
        string? albumId = null;
        int? trackNumber = null;
        int? discNumber = null;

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
        else if (item is MusicAlbum albumItem)
        {
            artistName = ResolvePrimaryArtistName(albumItem.AlbumArtists, albumItem.Artists);
            artistId = ResolveArtistId(artistName, albumItem.ParentId, artistCache);
            subtitle = artistName;
        }
        else if (item is Audio audioItem)
        {
            artistName = ResolvePrimaryArtistName(audioItem.Artists, audioItem.AlbumArtists);
            parentAlbum = GetCachedAlbum(audioItem, albumCache);
            albumName = !string.IsNullOrWhiteSpace(audioItem.Album) ? audioItem.Album.Trim() : parentAlbum?.Name;
            albumId = parentAlbum is not null
                ? parentAlbum.Id.ToString("N")
                : (audioItem.ParentId != Guid.Empty ? audioItem.ParentId.ToString("N") : null);
            artistId = ResolveArtistId(
                artistName ?? ResolvePrimaryArtistName(audioItem.AlbumArtists, parentAlbum?.AlbumArtists),
                parentAlbum?.ParentId ?? Guid.Empty,
                artistCache);
            trackNumber = audioItem.IndexNumber;
            discNumber = audioItem.ParentIndexNumber;
            subtitle = !string.IsNullOrWhiteSpace(artistName) && !string.IsNullOrWhiteSpace(albumName)
                ? $"{artistName} · {albumName}"
                : artistName ?? albumName;
        }
        else if (item is Playlist playlistItem)
        {
            var children = GetPlaylistChildrenSafe(playlistItem, user);
            var count = HasParentalRestrictions(user)
                ? children.Count(child => IsItemAllowedForUser(child, user, checkCollectionChildren: false))
                : children.Count;
            target.ItemCount = count;
            subtitle = count.ToString(CultureInfo.InvariantCulture);
        }
        else if (item is BoxSet boxSetItem)
        {
            var restricted = HasParentalRestrictions(user);
            var linkedGuids = (boxSetItem.LinkedChildren ?? [])
                .Where(link => link.ItemId.HasValue && link.ItemId.Value != Guid.Empty)
                .Select(link => link.ItemId!.Value)
                .Distinct();
            if (restricted)
            {
                linkedGuids = linkedGuids.Where(id =>
                {
                    var child = _libraryManager.GetItemById(id);
                    return child is not null && IsItemAllowedForUser(child, user, checkCollectionChildren: false);
                });
            }

            var linkedIds = linkedGuids.Select(id => id.ToString("N")).ToArray();
            if (linkedIds.Length > 0)
            {
                target.ItemIds = linkedIds;
                target.ItemCount ??= linkedIds.Length;
            }
        }

        target.Id = item.Id.ToString("N");
        target.Kind = item switch
        {
            Movie => "movie",
            Series => "tv",
            Episode => "episode",
            BoxSet => "collection",
            MusicAlbum => "album",
            MusicArtist => "artist",
            Audio => "track",
            Playlist => "playlist",
            _ => "item",
        };
        target.Title = item is BoxSet ? FormatCollectionTitle(item.Name) : (item.Name ?? string.Empty);
        target.OriginalTitle = string.IsNullOrWhiteSpace(item.OriginalTitle) ? null : item.OriginalTitle;
        target.Year = item.ProductionYear ?? item.PremiereDate?.Year;
        target.Premiered = item.PremiereDate is { } premiered && premiered > DateTime.MinValue
            ? premiered.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
        target.DateAdded = item.DateCreated > DateTime.MinValue
            ? item.DateCreated.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : null;
        target.LastPlayed = userData?.LastPlayedDate is { } lastPlayed && lastPlayed > DateTime.MinValue
            ? lastPlayed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : null;
        target.PlayCount = userData is { PlayCount: > 0 } ? userData.PlayCount : null;
        target.Mpaa = string.IsNullOrWhiteSpace(item.OfficialRating) ? null : item.OfficialRating.Trim();
        target.Studios = ExtractDistinctStrings(item.Studios);
        target.Countries = ExtractDistinctStrings(item.ProductionLocations);
        target.Tagline = string.IsNullOrWhiteSpace(item.Tagline) ? null : item.Tagline.Trim();
        target.SortTitle = GetSortTitleSafe(item);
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
        target.IsFavorite = userData?.IsFavorite ?? false;
        target.TmdbId = GetProviderIdSafe(item, MetadataProvider.Tmdb);
        target.ImdbId = GetProviderIdSafe(item, MetadataProvider.Imdb);
        target.TvdbId = GetProviderIdSafe(item, MetadataProvider.Tvdb);
        target.Art = _artworkResolver.Resolve(item, parentSeries, parentSeason, parentAlbum);
        target.Technical = ExtractTechnical(item);
        target.Artist = artistName;
        target.ArtistId = artistId;
        target.Album = albumName;
        target.AlbumId = albumId;
        target.TrackNumber = trackNumber;
        target.DiscNumber = discNumber;
        target.Plot = TruncateSummaryPlot(item.Overview, 300);
        target.Genres = ExtractDistinctStrings(item.Genres);

        if (includePlayback)
        {
            var config = CompanionPlugin.GetConfiguration();
            if (item is Movie or Episode)
            {
                target.Playback = BuildVideoPlayback(item, config.TvPathMappings);
            }
            else if (item is Audio audioTrack)
            {
                target.Playback = BuildAudioPlayback(audioTrack, config.TvPathMappings);
            }
        }
    }

    private TvPlaybackInfo BuildVideoPlayback(BaseItem item, IReadOnlyList<TvPathMapping>? mappings)
    {
        var rawSources = GetVideoMediaSourcesSafe(item);
        var builtSources = new List<TvMediaSourceItem>(Math.Max(1, rawSources.Count));

        foreach (var source in rawSources)
        {
            var sourceId = !string.IsNullOrWhiteSpace(source.Id) ? source.Id.Trim() : item.Id.ToString("N");
            var sourcePath = !string.IsNullOrWhiteSpace(source.Path) ? source.Path : item.Path;
            var fileName = GetFileNameCrossPlatform(sourcePath);
            var size = source.Size is > 0 ? source.Size : (item.Size is > 0 ? item.Size : null);
            var (directPath, isNetwork) = MapDirectPath(sourcePath, mappings);
            var streamPath = $"/Videos/{item.Id:N}/stream?static=true&MediaSourceId={Uri.EscapeDataString(sourceId)}";

            IReadOnlyList<MediaStream> streams;
            if (source.MediaStreams is { Count: > 0 })
            {
                streams = source.MediaStreams;
            }
            else if (Guid.TryParse(sourceId, out var parsedSourceGuid) && parsedSourceGuid != Guid.Empty && parsedSourceGuid != item.Id)
            {
                streams = GetMediaStreamsSafe(parsedSourceGuid);
            }
            else
            {
                streams = GetMediaStreamsSafe(item);
            }

            var technical = ExtractTechnicalFromStreams(
                item,
                streams,
                pathOverride: sourcePath,
                containerOverride: source.Container,
                bitrateOverride: source.Bitrate is > 0 ? source.Bitrate.Value : null);

            builtSources.Add(new TvMediaSourceItem
            {
                Id = sourceId,
                Name = FormatMediaSourceLabel(technical, source.Name, fileName),
                FileName = fileName,
                Size = size,
                DirectPath = directPath,
                StreamPath = streamPath,
                IsNetworkPath = isNetwork,
                Technical = technical,
            });
        }

        if (builtSources.Count == 0)
        {
            var fallbackId = item.Id.ToString("N");
            var (directPath, isNetwork) = MapDirectPath(item.Path, mappings);
            var fileName = GetFileNameCrossPlatform(item.Path);
            var technical = ExtractTechnical(item);
            builtSources.Add(new TvMediaSourceItem
            {
                Id = fallbackId,
                Name = FormatMediaSourceLabel(technical, item.Name, fileName),
                FileName = fileName,
                Size = item.Size is > 0 ? item.Size : null,
                DirectPath = directPath,
                StreamPath = $"/Videos/{item.Id:N}/stream?static=true&MediaSourceId={fallbackId}",
                IsNetworkPath = isNetwork,
                Technical = technical,
            });
        }

        var primary = builtSources[0];
        return new TvPlaybackInfo
        {
            DirectPath = primary.DirectPath,
            StreamPath = primary.StreamPath,
            IsNetworkPath = primary.IsNetworkPath,
            MediaSourceId = primary.Id,
            Sources = builtSources,
        };
    }

    private static TvPlaybackInfo BuildAudioPlayback(Audio audio, IReadOnlyList<TvPathMapping>? mappings)
    {
        var (directPath, isNetwork) = MapDirectPath(audio.Path, mappings);
        var mediaSourceId = audio.Id.ToString("N");
        return new TvPlaybackInfo
        {
            DirectPath = directPath,
            StreamPath = $"/Audio/{audio.Id:N}/stream?static=true",
            IsNetworkPath = isNetwork,
            MediaSourceId = mediaSourceId,
        };
    }

    private IReadOnlyList<MediaSourceInfo> GetVideoMediaSourcesSafe(BaseItem item)
    {
        if (item is Video video)
        {
            try
            {
                var fromVideo = video.GetMediaSources(false);
                if (fromVideo is { Count: > 0 })
                {
                    return fromVideo;
                }
            }
            catch
            {
                // Fall back to IMediaSourceManager or item properties in tests / stripped items.
            }
        }

        try
        {
            var fromManager = _mediaSourceManager.GetStaticMediaSources(item, false, null);
            if (fromManager is { Count: > 0 })
            {
                return fromManager;
            }
        }
        catch
        {
            // Fall back to single source synthesized from item properties.
        }

        return [];
    }

    private Episode[] LoadSeriesEpisodes(Guid seriesId, User user)
    {
        var episodes = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = [seriesId],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
            IsMissing = false,
        }) ?? [])
            .OfType<Episode>()
            .Where(ep => (ep.SeriesId == Guid.Empty || ep.SeriesId == seriesId) && IsItemAllowedForUser(ep, user))
            .ToArray();

        return episodes;
    }

    private TvSummaryItem? FindNextEpisodeAfter(
        Episode current,
        User user,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?> albumCache,
        Dictionary<string, MusicArtist?> artistCache)
    {
        Season? currentSeason = current.SeasonId != Guid.Empty ? GetCachedSeason(current.SeasonId, seasonCache) : null;
        var seriesId = current.SeriesId != Guid.Empty ? current.SeriesId : (currentSeason?.SeriesId ?? Guid.Empty);
        if (seriesId == Guid.Empty)
        {
            return null;
        }

        var currentSeasonNumber = current.ParentIndexNumber ?? currentSeason?.IndexNumber;
        var currentEpisodeNumber = current.IndexNumber;
        if (!currentSeasonNumber.HasValue || !currentEpisodeNumber.HasValue)
        {
            return null;
        }

        var episodes = LoadSeriesEpisodes(seriesId, user);
        if (episodes.Length == 0)
        {
            return null;
        }

        var candidates = episodes
            .Where(ep => ep.Id != current.Id && (ep.ParentIndexNumber ?? 0) > 0)
            .OrderBy(ep => ep.ParentIndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.IndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.PremiereDate ?? DateTime.MaxValue)
            .ThenBy(ep => ep.Name, StringComparer.OrdinalIgnoreCase);

        Episode? next = null;
        foreach (var ep in candidates)
        {
            var epSeason = ep.ParentIndexNumber ?? 0;
            var epNumber = ep.IndexNumber ?? 0;
            if (epSeason > currentSeasonNumber.Value
                || (epSeason == currentSeasonNumber.Value && epNumber > currentEpisodeNumber.Value))
            {
                next = ep;
                break;
            }
        }

        if (next is null)
        {
            return null;
        }

        return BuildSummaryItem(next, user, null, includePlayback: true, seriesCache, seasonCache, albumCache, artistCache);
    }

    private TvSummaryItem? FindNextEpisodeForSeries(
        Series series,
        User user,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?> albumCache,
        Dictionary<string, MusicArtist?> artistCache)
    {
        var allEpisodes = LoadSeriesEpisodes(series.Id, user);
        if (allEpisodes.Length == 0)
        {
            return null;
        }

        var regularEpisodes = allEpisodes.Where(ep => (ep.ParentIndexNumber ?? 0) > 0).ToArray();
        var pool = regularEpisodes.Length > 0 ? regularEpisodes : allEpisodes;

        var ordered = pool
            .OrderBy(ep => ep.ParentIndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.IndexNumber ?? int.MaxValue)
            .ThenBy(ep => ep.PremiereDate ?? DateTime.MaxValue)
            .ThenBy(ep => ep.Name, StringComparer.OrdinalIgnoreCase)
            .Select(ep => (Episode: ep, Data: GetUserDataSafe(user, ep)))
            .ToArray();

        if (ordered.Length == 0)
        {
            return null;
        }

        // 1. Prefer an in-progress (resumable) unwatched episode.
        var inProgress = ordered
            .Where(entry => entry.Data is { PlaybackPositionTicks: > 0, Played: false })
            .OrderByDescending(entry => entry.Data!.LastPlayedDate ?? DateTime.MinValue)
            .ThenByDescending(entry => entry.Episode.ParentIndexNumber ?? 0)
            .ThenByDescending(entry => entry.Episode.IndexNumber ?? 0)
            .FirstOrDefault();

        if (inProgress.Episode is not null)
        {
            return BuildSummaryItem(inProgress.Episode, user, inProgress.Data, includePlayback: true, seriesCache, seasonCache, albumCache, artistCache);
        }

        // 2. Otherwise pick the first unwatched episode after the latest watched episode.
        var lastPlayedIndex = Array.FindLastIndex(ordered, entry => entry.Data?.Played == true);
        if (lastPlayedIndex >= 0)
        {
            for (var i = lastPlayedIndex + 1; i < ordered.Length; i++)
            {
                if (ordered[i].Data?.Played != true)
                {
                    return BuildSummaryItem(ordered[i].Episode, user, ordered[i].Data, includePlayback: true, seriesCache, seasonCache, albumCache, artistCache);
                }
            }

            // All episodes after the last watched one are also watched -> series completed.
            return null;
        }

        // 3. Series not started yet -> first episode (e.g. S01E01).
        return BuildSummaryItem(ordered[0].Episode, user, ordered[0].Data, includePlayback: true, seriesCache, seasonCache, albumCache, artistCache);
    }

    private (Episode Episode, UserItemData? Data, DateTime LastWatchedUtc)[] ResolveNextUpEpisodes(
        List<BaseItem> episodesRaw,
        (BaseItem Item, UserItemData? Data)[] continueEntries,
        User user,
        int limit,
        Func<BaseItem, UserItemData?>? getUserData = null)
    {
        if (episodesRaw.Count == 0)
        {
            return [];
        }

        var readUserData = getUserData ?? (item => GetUserDataSafe(user, item));
        var continueIds = new HashSet<Guid>(continueEntries.Select(entry => entry.Item.Id));
        var candidates = new List<(Episode Episode, UserItemData? Data, DateTime LastWatchedUtc)>();

        foreach (var group in episodesRaw.OfType<Episode>().Where(ep => ep.SeriesId != Guid.Empty).GroupBy(ep => ep.SeriesId))
        {
            var allEpisodes = group.ToArray();
            var regularEpisodes = allEpisodes.Where(ep => (ep.ParentIndexNumber ?? 0) > 0).ToArray();
            var pool = regularEpisodes.Length > 0 ? regularEpisodes : allEpisodes;

            var ordered = pool
                .OrderBy(ep => ep.ParentIndexNumber ?? int.MaxValue)
                .ThenBy(ep => ep.IndexNumber ?? int.MaxValue)
                .ThenBy(ep => ep.PremiereDate ?? DateTime.MaxValue)
                .ThenBy(ep => ep.Name, StringComparer.OrdinalIgnoreCase)
                .Select(ep => (Episode: ep, Data: readUserData(ep)))
                .ToArray();

            var lastPlayedIndex = Array.FindLastIndex(ordered, entry => entry.Data?.Played == true);
            if (lastPlayedIndex < 0)
            {
                continue;
            }

            var lastWatchedUtc = DateTime.MinValue;
            foreach (var entry in ordered)
            {
                if (entry.Data?.Played == true && entry.Data.LastPlayedDate is DateTime playedDate && playedDate > lastWatchedUtc)
                {
                    lastWatchedUtc = playedDate;
                }
            }

            Episode? nextEpisode = null;
            UserItemData? nextData = null;
            for (var i = lastPlayedIndex + 1; i < ordered.Length; i++)
            {
                if (ordered[i].Data?.Played != true)
                {
                    nextEpisode = ordered[i].Episode;
                    nextData = ordered[i].Data;
                    break;
                }
            }

            if (nextEpisode is null || continueIds.Contains(nextEpisode.Id))
            {
                continue;
            }

            candidates.Add((nextEpisode, nextData, lastWatchedUtc));
        }

        return candidates
            .OrderByDescending(entry => entry.LastWatchedUtc)
            .ThenByDescending(entry => entry.Episode.DateCreated)
            .ThenBy(entry => entry.Episode.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToArray();
    }

    private static string FormatCollectionTitle(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        const string ruSuffix = " (Коллекция)";
        if (trimmed.Length > ruSuffix.Length && trimmed.EndsWith(ruSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^ruSuffix.Length].TrimEnd();
        }

        const string enParenSuffix = " (Collection)";
        if (trimmed.Length > enParenSuffix.Length && trimmed.EndsWith(enParenSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^enParenSuffix.Length].TrimEnd();
        }

        const string enSuffix = " Collection";
        if (trimmed.Length > enSuffix.Length && trimmed.EndsWith(enSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^enSuffix.Length].TrimEnd();
        }

        return trimmed;
    }

    private static string? TruncateSummaryPlot(string? overview, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(overview))
        {
            return null;
        }

        var normalized = overview.Trim();
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        var cut = normalized.LastIndexOf(' ', maxLength);
        if (cut < maxLength / 2)
        {
            cut = maxLength;
        }

        return normalized[..cut].TrimEnd(' ', ',', ';', ':', '-', '—') + "…";
    }

    private static IReadOnlyList<string>? ExtractDistinctStrings(string[]? values)
    {
        if (values is not { Length: > 0 })
        {
            return null;
        }

        var result = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return result.Length > 0 ? result : null;
    }

    private static string? GetSortTitleSafe(BaseItem item)
    {
        try
        {
            var sort = item.SortName;
            return string.IsNullOrWhiteSpace(sort) ? null : sort.Trim();
        }
        catch
        {
            return string.IsNullOrWhiteSpace(item.ForcedSortName) ? null : item.ForcedSortName.Trim();
        }
    }

    private Dictionary<Guid, (int PlayCount, DateTime LastPlayedUtc)> ComputeAlbumPlayStats(
        IReadOnlyList<MusicAlbum> albums,
        IReadOnlyList<Audio> tracks,
        User user,
        Func<BaseItem, UserItemData?>? getUserData = null)
    {
        var readUserData = getUserData ?? (item => GetUserDataSafe(user, item));
        var albumById = new Dictionary<Guid, MusicAlbum>(albums.Count);
        var albumByName = new Dictionary<string, MusicAlbum>(StringComparer.OrdinalIgnoreCase);
        var ownPlays = new Dictionary<Guid, int>(albums.Count);
        var trackPlays = new Dictionary<Guid, int>(albums.Count);
        var latestByAlbumId = new Dictionary<Guid, DateTime>(albums.Count);

        foreach (var album in albums)
        {
            albumById[album.Id] = album;
            if (!string.IsNullOrWhiteSpace(album.Name) && !albumByName.ContainsKey(album.Name))
            {
                albumByName[album.Name] = album;
            }

            var albumData = readUserData(album);
            if (albumData is not null)
            {
                if (albumData.PlayCount > 0)
                {
                    ownPlays[album.Id] = albumData.PlayCount;
                }

                if (albumData.LastPlayedDate is { } albumPlayed && albumPlayed > DateTime.MinValue)
                {
                    latestByAlbumId[album.Id] = albumPlayed;
                }
            }
        }

        foreach (var track in tracks)
        {
            var data = readUserData(track);
            if (data is null || (data.PlayCount <= 0 && (!data.LastPlayedDate.HasValue || data.LastPlayedDate.Value <= DateTime.MinValue)))
            {
                continue;
            }

            MusicAlbum? matchedAlbum = null;
            if (track.ParentId != Guid.Empty && albumById.TryGetValue(track.ParentId, out var byParent))
            {
                matchedAlbum = byParent;
            }
            else if (!string.IsNullOrWhiteSpace(track.Album) && albumByName.TryGetValue(track.Album.Trim(), out var byName))
            {
                matchedAlbum = byName;
            }

            if (matchedAlbum is null)
            {
                continue;
            }

            if (data.PlayCount > 0)
            {
                trackPlays[matchedAlbum.Id] = trackPlays.GetValueOrDefault(matchedAlbum.Id) + data.PlayCount;
            }

            if (data.LastPlayedDate is { } playedAt && playedAt > DateTime.MinValue)
            {
                if (!latestByAlbumId.TryGetValue(matchedAlbum.Id, out var existing) || playedAt > existing)
                {
                    latestByAlbumId[matchedAlbum.Id] = playedAt;
                }
            }
        }

        var result = new Dictionary<Guid, (int PlayCount, DateTime LastPlayedUtc)>(albums.Count);
        foreach (var album in albums)
        {
            var plays = Math.Max(ownPlays.GetValueOrDefault(album.Id), trackPlays.GetValueOrDefault(album.Id));
            var lastPlayed = latestByAlbumId.GetValueOrDefault(album.Id, DateTime.MinValue);
            result[album.Id] = (plays, lastPlayed);
        }

        return result;
    }

    private static T[] ShuffleCopy<T>(IReadOnlyList<T> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        var copy = new T[source.Count];
        for (var i = 0; i < source.Count; i++)
        {
            copy[i] = source[i];
        }

        for (var i = copy.Length - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (copy[i], copy[j]) = (copy[j], copy[i]);
        }

        return copy;
    }

    private static BaseItemKind[] ResolveVideoFacetKinds(string? media) =>
        (media ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "movies" or "movie" => [BaseItemKind.Movie],
            "series" or "tv" or "shows" => [BaseItemKind.Series],
            _ => [BaseItemKind.Movie, BaseItemKind.Series],
        };

    private static BaseItemKind[] ResolveFavoriteItemKinds(string? media) =>
        (media ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "movies" or "movie" => [BaseItemKind.Movie],
            "series" or "tv" or "shows" => [BaseItemKind.Series],
            "music" or "albums" or "album" => [BaseItemKind.MusicAlbum],
            _ => [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.MusicAlbum],
        };

    private IReadOnlyList<BaseItem> LoadVideoFacetSourceItems(User user, string? media) =>
        (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = ResolveVideoFacetKinds(media),
            Recursive = true,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToArray();

    private TvCatalogResponse GetMusicGenresCatalog(User user, int offset, int limit)
    {
        var albums = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToArray();

        var counts = CountFacets(albums, item => item.Genres ?? []);
        var genres = counts
            .OrderBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var page = genres
            .Skip(offset)
            .Take(limit)
            .Select(entry => new TvSummaryItem
            {
                Id = entry.Value,
                Kind = "genre",
                Title = entry.Value,
                Subtitle = entry.Count.ToString(CultureInfo.InvariantCulture),
                ItemCount = entry.Count,
                Art = new TvArtInfo(),
            })
            .ToArray();

        return new TvCatalogResponse
        {
            Kind = "music_genres",
            Offset = offset,
            Limit = limit,
            Total = genres.Length,
            Items = page,
        };
    }

    private TvCatalogResponse GetVideoGenresFacetCatalog(User user, int offset, int limit, string? media)
    {
        var items = LoadVideoFacetSourceItems(user, media);
        var facets = CountFacets(items, item => item.Genres ?? [])
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return BuildFacetResponse("video_genres", facets, offset, limit);
    }

    private TvCatalogResponse GetVideoYearsFacetCatalog(User user, int offset, int limit, string? media)
    {
        var items = LoadVideoFacetSourceItems(user, media);
        return BuildYearFacetResponse("years", items, offset, limit);
    }

    private TvCatalogResponse GetMusicYearsFacetCatalog(User user, int offset, int limit)
    {
        var albums = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? []).Where(item => IsItemAllowedForUser(item, user)).ToArray();

        return BuildYearFacetResponse("music_years", albums, offset, limit);
    }

    private TvCatalogResponse GetStudiosFacetCatalog(User user, int offset, int limit, string? media)
    {
        var items = LoadVideoFacetSourceItems(user, media);
        var facets = CountFacets(items, item => item.Studios ?? [])
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return BuildFacetResponse("studios", facets, offset, limit);
    }

    private TvCatalogResponse GetCountriesFacetCatalog(User user, int offset, int limit, string? media)
    {
        var items = LoadVideoFacetSourceItems(user, media);
        var facets = CountFacets(items, item => item.ProductionLocations ?? [])
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Value, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return BuildFacetResponse("countries", facets, offset, limit);
    }

    private TvCatalogResponse GetPeopleFacetCatalog(
        User user,
        string kind,
        int offset,
        int limit,
        string? media,
        bool directorsOnly)
    {
        var items = LoadVideoFacetSourceItems(user, media);
        var counts = new Dictionary<string, (string DisplayName, int Count, PersonInfo Sample)>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            var people = GetPeopleSafe(item);
            var seenOnItem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var person in people)
            {
                var matchesRole = directorsOnly
                    ? person.Type == PersonKind.Director
                    : person.Type is PersonKind.Actor or PersonKind.GuestStar;
                if (!matchesRole || string.IsNullOrWhiteSpace(person.Name))
                {
                    continue;
                }

                var trimmed = person.Name.Trim();
                if (!seenOnItem.Add(trimmed))
                {
                    continue;
                }

                if (counts.TryGetValue(trimmed, out var existing))
                {
                    var sample = existing.Sample.Id != Guid.Empty ? existing.Sample : person;
                    counts[trimmed] = (existing.DisplayName, existing.Count + 1, sample);
                }
                else
                {
                    counts[trimmed] = (trimmed, 1, person);
                }
            }
        }

        var ordered = counts.Values
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var page = ordered
            .Skip(offset)
            .Take(limit)
            .Select(entry =>
            {
                var entity = ResolvePersonEntity(entry.Sample);
                var portrait = _artworkResolver.ResolvePortrait(entity);
                return new TvSummaryItem
                {
                    Id = entry.DisplayName,
                    Kind = "facet",
                    Title = entry.DisplayName,
                    Subtitle = entry.Count.ToString(CultureInfo.InvariantCulture),
                    ItemCount = entry.Count,
                    Art = portrait is not null ? new TvArtInfo { Poster = portrait } : new TvArtInfo(),
                };
            })
            .ToArray();

        return new TvCatalogResponse
        {
            Kind = kind,
            Offset = offset,
            Limit = limit,
            Total = ordered.Length,
            Items = page,
        };
    }

    private static List<(string Value, int Count)> CountFacets(
        IReadOnlyList<BaseItem> items,
        Func<BaseItem, IEnumerable<string>> selector)
    {
        var counts = new Dictionary<string, (string DisplayName, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var seenOnItem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in selector(item))
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                if (!seenOnItem.Add(trimmed))
                {
                    continue;
                }

                if (counts.TryGetValue(trimmed, out var existing))
                {
                    counts[trimmed] = (existing.DisplayName, existing.Count + 1);
                }
                else
                {
                    counts[trimmed] = (trimmed, 1);
                }
            }
        }

        return counts.Values.Select(v => (v.DisplayName, v.Count)).ToList();
    }

    private static TvCatalogResponse BuildYearFacetResponse(
        string kind,
        IReadOnlyList<BaseItem> items,
        int offset,
        int limit)
    {
        var counts = new Dictionary<int, int>();
        foreach (var item in items)
        {
            var yearValue = item.ProductionYear ?? item.PremiereDate?.Year;
            if (yearValue is > 0)
            {
                counts[yearValue.Value] = counts.GetValueOrDefault(yearValue.Value) + 1;
            }
        }

        var ordered = counts
            .OrderByDescending(pair => pair.Key)
            .Select(pair => (Value: pair.Key.ToString(CultureInfo.InvariantCulture), Count: pair.Value))
            .ToArray();

        return BuildFacetResponse(kind, ordered, offset, limit);
    }

    private static TvCatalogResponse BuildFacetResponse(
        string kind,
        IReadOnlyList<(string Value, int Count)> facets,
        int offset,
        int limit)
    {
        var page = facets
            .Skip(offset)
            .Take(limit)
            .Select(entry => new TvSummaryItem
            {
                Id = entry.Value,
                Kind = "facet",
                Title = entry.Value,
                Subtitle = entry.Count.ToString(CultureInfo.InvariantCulture),
                ItemCount = entry.Count,
                Art = new TvArtInfo(),
            })
            .ToArray();

        return new TvCatalogResponse
        {
            Kind = kind,
            Offset = offset,
            Limit = limit,
            Total = facets.Count,
            Items = page,
        };
    }

    private TvStreamsInfo? BuildStreamsInfo(BaseItem item)
    {
        IReadOnlyList<MediaStream>? streams = null;
        var sources = GetVideoMediaSourcesSafe(item);
        if (sources.Count > 0 && sources[0].MediaStreams is { Count: > 0 })
        {
            streams = sources[0].MediaStreams;
        }

        if (streams is null || streams.Count == 0)
        {
            streams = GetMediaStreamsSafe(item);
        }

        if (streams.Count == 0)
        {
            return null;
        }

        var audio = streams
            .Where(s => s.Type == MediaStreamType.Audio)
            .OrderBy(s => s.Index)
            .Select(s => new TvStreamItem
            {
                Index = s.Index,
                Language = NormalizeOptionalText(s.Language),
                Title = NormalizeOptionalText(s.Title) ?? NormalizeOptionalText(s.DisplayTitle),
                Codec = NormalizeOptionalText(s.Codec),
                Channels = s.Channels is > 0 ? s.Channels : null,
                IsDefault = s.IsDefault,
                IsForced = s.IsForced,
            })
            .ToArray();

        var subtitles = streams
            .Where(s => s.Type == MediaStreamType.Subtitle)
            .OrderBy(s => s.Index)
            .Select(s => new TvStreamItem
            {
                Index = s.Index,
                Language = NormalizeOptionalText(s.Language),
                Title = NormalizeOptionalText(s.Title) ?? NormalizeOptionalText(s.DisplayTitle),
                Codec = NormalizeOptionalText(s.Codec),
                Channels = null,
                IsDefault = s.IsDefault,
                IsForced = s.IsForced,
            })
            .ToArray();

        if (audio.Length == 0 && subtitles.Length == 0)
        {
            return null;
        }

        return new TvStreamsInfo
        {
            Audio = audio,
            Subtitles = subtitles,
        };
    }

    private IReadOnlyList<TvChapterItem>? BuildChapters(BaseItem item)
    {
        if (_chapterRepository is null || item.Id == Guid.Empty)
        {
            return null;
        }

        IReadOnlyList<ChapterInfo>? rawChapters;
        try
        {
            rawChapters = _chapterRepository.GetChapters(item.Id);
        }
        catch
        {
            return null;
        }

        if (rawChapters is null || rawChapters.Count == 0)
        {
            return null;
        }

        return rawChapters
            .OrderBy(c => c.StartPositionTicks)
            .Select((chapter, index) => new TvChapterItem
            {
                StartSeconds = Math.Max(0, (int)(chapter.StartPositionTicks / TimeSpan.TicksPerSecond)),
                Name = string.IsNullOrWhiteSpace(chapter.Name)
                    ? $"Chapter {index + 1}"
                    : chapter.Name.Trim(),
            })
            .ToArray();
    }

    internal static TvSegmentsInfo? ExtractSegmentsFromChapters(IReadOnlyList<TvChapterItem> chapters)
    {
        if (chapters.Count == 0)
        {
            return null;
        }

        int? introStart = null;
        int? introEnd = null;
        int? creditsStart = null;

        for (var i = 0; i < chapters.Count; i++)
        {
            var name = chapters[i].Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (IsClosingCreditsChapter(name))
            {
                creditsStart = chapters[i].StartSeconds;
                continue;
            }

            if (introStart is null && IsIntroChapter(name))
            {
                introStart = chapters[i].StartSeconds;
                if (i + 1 < chapters.Count && chapters[i + 1].StartSeconds > introStart.Value)
                {
                    introEnd = chapters[i + 1].StartSeconds;
                }

                continue;
            }

            if (IsCreditsChapter(name))
            {
                creditsStart = chapters[i].StartSeconds;
            }
        }

        if (introStart is null && introEnd is null && creditsStart is null)
        {
            return null;
        }

        return new TvSegmentsInfo
        {
            IntroStartSeconds = introStart,
            IntroEndSeconds = introEnd,
            CreditsStartSeconds = creditsStart,
        };
    }

    private static bool IsIntroChapter(string name) =>
        name.Contains("intro", StringComparison.OrdinalIgnoreCase)
        || name.Contains("opening", StringComparison.OrdinalIgnoreCase)
        || name.Contains("заставка", StringComparison.OrdinalIgnoreCase)
        || name.Contains("интро", StringComparison.OrdinalIgnoreCase)
        || name.Contains("опенинг", StringComparison.OrdinalIgnoreCase);

    private static bool IsClosingCreditsChapter(string name) =>
        name.Contains("end credits", StringComparison.OrdinalIgnoreCase)
        || name.Contains("closing credits", StringComparison.OrdinalIgnoreCase)
        || name.Contains("финальные титры", StringComparison.OrdinalIgnoreCase);

    private static bool IsCreditsChapter(string name) =>
        name.Contains("credits", StringComparison.OrdinalIgnoreCase)
        || name.Contains("ending", StringComparison.OrdinalIgnoreCase)
        || name.Contains("титры", StringComparison.OrdinalIgnoreCase)
        || name.Contains("outro", StringComparison.OrdinalIgnoreCase)
        || name.Contains("эндинг", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private IReadOnlyList<BaseItem> GetPlaylistChildrenSafe(Playlist playlist, User user)
    {
        try
        {
            var children = playlist.GetChildren(user, true, new InternalItemsQuery(user));
            if (children is { Count: > 0 })
            {
                return children;
            }
        }
        catch
        {
            // Fall back to resolving linked children via ILibraryManager when Folder static dependencies are absent in tests.
        }

        var linkedIds = (playlist.LinkedChildren ?? [])
            .Where(link => link.ItemId.HasValue && link.ItemId.Value != Guid.Empty)
            .Select(link => link.ItemId!.Value)
            .ToArray();

        if (linkedIds.Length > 0)
        {
            var resolved = new List<BaseItem>(linkedIds.Length);
            var byId = (_libraryManager.GetItemList(new InternalItemsQuery
            {
                ItemIds = linkedIds.Distinct().ToArray(),
                User = user,
                CollapseBoxSetItems = false,
                IsVirtualItem = false,
            }) ?? []).ToDictionary(item => item.Id);

            foreach (var linkedId in linkedIds)
            {
                if (byId.TryGetValue(linkedId, out var fromList))
                {
                    resolved.Add(fromList);
                }
                else
                {
                    var single = _libraryManager.GetItemById(linkedId);
                    if (single is not null)
                    {
                        resolved.Add(single);
                    }
                }
            }

            if (resolved.Count > 0)
            {
                return resolved;
            }
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            ParentId = playlist.Id,
            User = user,
            CollapseBoxSetItems = false,
            IsVirtualItem = false,
        }) ?? [];
    }

    private (IReadOnlyList<TvSummaryItem> Items, IReadOnlyList<TvTrackItem> Tracks) BuildPlaylistContent(
        Playlist playlist,
        User user,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?> albumCache,
        Dictionary<string, MusicArtist?> artistCache)
    {
        var children = GetPlaylistChildrenSafe(playlist, user);
        if (children.Count == 0)
        {
            return ([], []);
        }

        var config = CompanionPlugin.GetConfiguration();
        var items = new List<TvSummaryItem>(children.Count);
        var tracks = new List<TvTrackItem>();

        foreach (var child in children.Where(c => IsItemAllowedForUser(c, user)))
        {
            var includePlayback = child is Movie or Episode or Audio;
            items.Add(BuildSummaryItem(child, user, null, includePlayback: includePlayback, seriesCache, seasonCache, albumCache, artistCache));

            if (child is Audio audio)
            {
                var runtimeSeconds = audio.RunTimeTicks is > 0
                    ? (int)Math.Round(audio.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond)
                    : 0;
                tracks.Add(new TvTrackItem
                {
                    Id = audio.Id.ToString("N"),
                    Index = audio.IndexNumber,
                    Disc = audio.ParentIndexNumber,
                    Title = audio.Name ?? string.Empty,
                    Artist = ResolvePrimaryArtistName(audio.Artists, audio.AlbumArtists),
                    RuntimeSeconds = runtimeSeconds,
                    Playback = BuildAudioPlayback(audio, config.TvPathMappings),
                });
            }
        }

        return (items, tracks);
    }

    private IReadOnlyList<TvTrackItem> BuildAlbumTracks(
        MusicAlbum album,
        string? albumArtist,
        User user,
        out Audio[] resolvedTracks)
    {
        var tracks = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            ParentId = album.Id,
            User = user,
            IsVirtualItem = false,
        }) ?? []).OfType<Audio>().ToArray();

        if (tracks.Length == 0)
        {
            tracks = (_libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Audio],
                AncestorIds = [album.Id],
                Recursive = true,
                User = user,
                IsVirtualItem = false,
            }) ?? [])
                .OfType<Audio>()
                .Where(t => t.ParentId == album.Id
                    || (!string.IsNullOrWhiteSpace(album.Name)
                        && string.Equals(t.Album?.Trim(), album.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        }

        var ordered = tracks
            .Where(t => IsItemAllowedForUser(t, user))
            .OrderBy(t => t.ParentIndexNumber ?? 1)
            .ThenBy(t => t.IndexNumber ?? int.MaxValue)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        resolvedTracks = ordered;

        var config = CompanionPlugin.GetConfiguration();
        return ordered
            .Select(track =>
            {
                var runtimeSeconds = track.RunTimeTicks is > 0
                    ? (int)Math.Round(track.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond)
                    : 0;
                var artist = ResolvePrimaryArtistName(track.Artists, track.AlbumArtists) ?? albumArtist;
                return new TvTrackItem
                {
                    Id = track.Id.ToString("N"),
                    Index = track.IndexNumber,
                    Disc = track.ParentIndexNumber,
                    Title = track.Name ?? string.Empty,
                    Artist = artist,
                    RuntimeSeconds = runtimeSeconds,
                    Playback = BuildAudioPlayback(track, config.TvPathMappings),
                };
            })
            .ToArray();
    }

    private IReadOnlyList<TvSummaryItem> BuildArtistAlbums(
        MusicArtist artist,
        User user,
        Dictionary<Guid, Series?> seriesCache,
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?> albumCache,
        Dictionary<string, MusicArtist?> artistCache)
    {
        if (!string.IsNullOrWhiteSpace(artist.Name))
        {
            artistCache[artist.Name] = artist;
        }

        var albums = (_libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            Recursive = true,
            User = user,
            IsVirtualItem = false,
        }) ?? [])
            .OfType<MusicAlbum>()
            .Where(album => IsItemAllowedForUser(album, user) && MatchesArtist(album, artist))
            .OrderByDescending(album => album.ProductionYear ?? album.PremiereDate?.Year ?? 0)
            .ThenBy(album => album.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return albums
            .Select(album => BuildSummaryItem(album, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
    }

    private static bool MatchesArtist(MusicAlbum album, MusicArtist artist)
    {
        if (album.ParentId != Guid.Empty && album.ParentId == artist.Id)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(artist.Name))
        {
            return false;
        }

        var artistName = artist.Name.Trim();
        if (album.AlbumArtists is { Count: > 0 })
        {
            return album.AlbumArtists.Any(a => string.Equals(a?.Trim(), artistName, StringComparison.OrdinalIgnoreCase));
        }

        return album.Artists is { Count: > 0 }
            && album.Artists.Any(a => string.Equals(a?.Trim(), artistName, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolvePrimaryArtistName(IReadOnlyList<string>? primary, IReadOnlyList<string>? fallback)
    {
        var first = primary?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first.Trim();
        }

        var second = fallback?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a));
        return string.IsNullOrWhiteSpace(second) ? null : second.Trim();
    }

    private string? ResolveArtistId(
        string? artistName,
        Guid parentId,
        Dictionary<string, MusicArtist?> artistCache)
    {
        if (parentId != Guid.Empty)
        {
            try
            {
                if (_libraryManager.GetItemById(parentId) is MusicArtist parentArtist && parentArtist.Id != Guid.Empty)
                {
                    if (!string.IsNullOrWhiteSpace(parentArtist.Name))
                    {
                        artistCache[parentArtist.Name] = parentArtist;
                    }

                    return parentArtist.Id.ToString("N");
                }
            }
            catch
            {
                // Ignore lookup failure.
            }
        }

        if (string.IsNullOrWhiteSpace(artistName))
        {
            return null;
        }

        if (artistCache.TryGetValue(artistName, out var cached))
        {
            return cached is not null && cached.Id != Guid.Empty ? cached.Id.ToString("N") : null;
        }

        MusicArtist? resolved = null;
        try
        {
            resolved = _libraryManager.GetArtist(artistName);
        }
        catch
        {
            resolved = null;
        }

        artistCache[artistName] = resolved;
        return resolved is not null && resolved.Id != Guid.Empty ? resolved.Id.ToString("N") : null;
    }

    private MusicAlbum? GetCachedAlbum(Audio audio, Dictionary<Guid, MusicAlbum?> cache)
    {
        if (audio.ParentId != Guid.Empty)
        {
            if (cache.TryGetValue(audio.ParentId, out var existing))
            {
                return existing;
            }

            var loaded = _libraryManager.GetItemById(audio.ParentId) as MusicAlbum;
            cache[audio.ParentId] = loaded;
            if (loaded is not null)
            {
                return loaded;
            }
        }

        try
        {
            return audio.AlbumEntity;
        }
        catch
        {
            return null;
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
        }) ?? []).OfType<Season>().Where(season => IsItemAllowedForUser(season, user)).ToArray();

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
        }) ?? []).OfType<Episode>().Where(ep => IsItemAllowedForUser(ep, user)).ToArray();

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
        Dictionary<Guid, Season?> seasonCache,
        Dictionary<Guid, MusicAlbum?>? albumCache = null,
        Dictionary<string, MusicArtist?>? artistCache = null)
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
            .Where(item => IsItemAllowedForUser(item, user, checkCollectionChildren: false))
            .OrderBy(item => item.PremiereDate ?? (item.ProductionYear.HasValue ? new DateTime(item.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => BuildSummaryItem(item, user, null, includePlayback: false, seriesCache, seasonCache, albumCache, artistCache))
            .ToArray();
    }

    private (string Scope, BaseItem? TargetItem, string? ResolvedPath) ResolveRefreshScope(
        TvLibraryRefreshRequest? request,
        IReadOnlyList<TvPathMapping>? mappings,
        string? mappedServerPath = null)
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

        if (!string.IsNullOrWhiteSpace(request.Path))
        {
            var candidatePath = request.Path.Trim();
            if (NormalizeForMatching(candidatePath, out _).Length > 0)
            {
                var serverPath = mappedServerPath ?? ReverseMapClientPath(candidatePath, mappings) ?? candidatePath;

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

        return ("library", null, null);
    }

    private bool CanRegisterHandoffPath(string serverPath, IReadOnlyList<TvPathMapping>? mappings)
    {
        var normalizedTarget = TvHandoffRegistry.NormalizePath(serverPath);
        if (normalizedTarget.Length == 0 || TvHandoffRegistry.IsBareRootPath(normalizedTarget))
        {
            return false;
        }

        if (mappings is not null)
        {
            foreach (var mapping in mappings)
            {
                if (mapping is null || string.IsNullOrWhiteSpace(mapping.ServerPrefix))
                {
                    continue;
                }

                var normalizedPrefix = TvHandoffRegistry.NormalizePath(mapping.ServerPrefix);
                if (normalizedPrefix.Length > 0
                    && string.Equals(normalizedTarget, normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        var folders = _libraryManager.GetVirtualFolders() ?? [];
        var hasConfiguredLocations = false;
        var strictlyInsideLibrary = false;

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

                hasConfiguredLocations = true;
                var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(normalizedTarget, normalizedRoot, comparison))
                {
                    return false;
                }

                if (IsPrefixMatch(normalizedTarget, normalizedRoot, comparison))
                {
                    strictlyInsideLibrary = true;
                }
            }
        }

        return !hasConfiguredLocations || strictlyInsideLibrary;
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

    private IEnumerable<BaseItem> ApplySort(
        BaseItem[] items,
        string? sort,
        User user,
        Func<BaseItem, UserItemData?> getUserData)
    {
        var normalizedSort = (sort ?? "recent").Trim().ToLowerInvariant();
        if (normalizedSort == "random")
        {
            return ShuffleCopy(items);
        }

        if (normalizedSort == "plays")
        {
            Dictionary<Guid, (int PlayCount, DateTime LastPlayedUtc)>? albumStats = null;
            var albums = items.OfType<MusicAlbum>().ToArray();
            if (albums.Length > 0)
            {
                var tracks = (_libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Audio],
                    Recursive = true,
                    User = user,
                    IsVirtualItem = false,
                }) ?? []).OfType<Audio>().ToArray();
                albumStats = ComputeAlbumPlayStats(albums, tracks, user);
            }

            return items
                .Select(item =>
                {
                    if (albumStats is not null && item is MusicAlbum && albumStats.TryGetValue(item.Id, out var stat))
                    {
                        return (Item: item, stat.PlayCount, stat.LastPlayedUtc);
                    }

                    var data = getUserData(item);
                    return (Item: item, PlayCount: data?.PlayCount ?? 0, LastPlayedUtc: data?.LastPlayedDate ?? DateTime.MinValue);
                })
                .OrderByDescending(entry => entry.PlayCount)
                .ThenByDescending(entry => entry.LastPlayedUtc)
                .ThenBy(entry => entry.Item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Item);
        }

        return normalizedSort switch
        {
            "title" => items
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(item => item.ProductionYear ?? 0),
            "title_desc" => items
                .OrderByDescending(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(item => item.ProductionYear ?? 0),
            "year" or "year_desc" => items
                .OrderByDescending(GetReleaseDateDescSortKey)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            "year_asc" => items
                .OrderBy(GetReleaseDateAscSortKey)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            "rating" => items
                .OrderByDescending(item => item.CommunityRating ?? -1f)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            "rating_asc" => items
                .OrderBy(item => item.CommunityRating ?? float.MaxValue)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            "artist" => items
                .OrderBy(GetArtistSortKey, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.ProductionYear ?? 0)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            "recent_asc" => items
                .OrderBy(item => item.DateCreated)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            _ => items
                .OrderByDescending(item => item.DateCreated)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
        };
    }

    private static DateTime GetReleaseDateAscSortKey(BaseItem item)
    {
        if (item.PremiereDate is DateTime premiere)
        {
            return premiere;
        }

        return item.ProductionYear is int year and >= 1 and <= 9999
            ? new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            : DateTime.MaxValue;
    }

    private static DateTime GetReleaseDateDescSortKey(BaseItem item)
    {
        if (item.PremiereDate is DateTime premiere)
        {
            return premiere;
        }

        return item.ProductionYear is int year and >= 1 and <= 9999
            ? new DateTime(year, 12, 31, 23, 59, 59, DateTimeKind.Utc)
            : DateTime.MinValue;
    }

    private static string GetArtistSortKey(BaseItem item) => item switch
    {
        MusicAlbum album => ResolvePrimaryArtistName(album.AlbumArtists, album.Artists) ?? album.Name ?? string.Empty,
        Audio audio => ResolvePrimaryArtistName(audio.Artists, audio.AlbumArtists) ?? audio.Name ?? string.Empty,
        _ => item.Name ?? string.Empty,
    };

    private static bool MatchesSearch(BaseItem item, string query)
    {
        if ((!string.IsNullOrWhiteSpace(item.Name) && item.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(item.OriginalTitle) && item.OriginalTitle.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (item is MusicAlbum album)
        {
            if (album.AlbumArtists is { Count: > 0 }
                && album.AlbumArtists.Any(a => !string.IsNullOrWhiteSpace(a) && a.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (album.Artists is { Count: > 0 }
                && album.Artists.Any(a => !string.IsNullOrWhiteSpace(a) && a.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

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
        int albumCount,
        int playlistCount,
        (BaseItem Item, UserItemData? Data)[] continueEntries,
        (Episode Episode, UserItemData? Data, DateTime LastWatchedUtc)[] nextUpEntries,
        BaseItem[] latestMovies,
        BaseItem[] latestEpisodes,
        BaseItem[] latestSeries,
        BaseItem[] collections,
        MusicAlbum[] latestAlbums,
        (MusicAlbum Album, DateTime LastPlayedUtc)[] recentlyPlayedAlbums,
        (MusicAlbum Album, int PlayCount, DateTime LastPlayedUtc)[] topAlbums,
        Playlist[] playlists,
        Func<BaseItem, UserItemData?> getUserData,
        User user)
    {
        var sb = new StringBuilder(512);
        sb.Append(artworkRevision).Append('|')
            .Append(user.Id.ToString("N")).Append('|')
            .Append(movieCount).Append(':')
            .Append(episodeCount).Append(':')
            .Append(seriesCount).Append(':')
            .Append(collectionCount).Append(':')
            .Append(albumCount).Append(':')
            .Append(playlistCount);

        long maxSaved = 0;
        foreach (var entry in continueEntries)
        {
            if (entry.Item.DateLastSaved.Ticks > maxSaved) maxSaved = entry.Item.DateLastSaved.Ticks;
            sb.Append("|c:")
                .Append(entry.Item.Id.ToString("N")).Append(':')
                .Append(entry.Data?.PlaybackPositionTicks ?? 0).Append(':')
                .Append(entry.Data?.Played == true ? 1 : 0).Append(':')
                .Append(entry.Data?.IsFavorite == true ? 1 : 0).Append(':')
                .Append(entry.Data?.LastPlayedDate?.Ticks ?? 0);
        }

        foreach (var entry in nextUpEntries)
        {
            if (entry.Episode.DateLastSaved.Ticks > maxSaved) maxSaved = entry.Episode.DateLastSaved.Ticks;
            sb.Append("|nu:")
                .Append(entry.Episode.Id.ToString("N")).Append(':')
                .Append(entry.LastWatchedUtc.Ticks).Append(':')
                .Append(entry.Data?.PlaybackPositionTicks ?? 0);
        }

        void AppendShelf(string tag, BaseItem[] shelf)
        {
            foreach (var item in shelf)
            {
                if (item.DateLastSaved.Ticks > maxSaved) maxSaved = item.DateLastSaved.Ticks;
                var data = getUserData(item);
                sb.Append('|').Append(tag).Append(':')
                    .Append(item.Id.ToString("N")).Append(':')
                    .Append(item.DateLastSaved.Ticks).Append(':')
                    .Append(data?.Played == true ? 1 : 0).Append(':')
                    .Append(data?.IsFavorite == true ? 1 : 0).Append(':')
                    .Append(data?.PlaybackPositionTicks ?? 0);
            }
        }

        AppendShelf("m", latestMovies);
        AppendShelf("e", latestEpisodes);
        AppendShelf("s", latestSeries);
        AppendShelf("b", collections);
        AppendShelf("a", latestAlbums);
        AppendShelf("p", playlists);
        foreach (var entry in recentlyPlayedAlbums)
        {
            if (entry.Album.DateLastSaved.Ticks > maxSaved) maxSaved = entry.Album.DateLastSaved.Ticks;
            sb.Append("|ra:")
                .Append(entry.Album.Id.ToString("N")).Append(':')
                .Append(entry.LastPlayedUtc.Ticks);
        }

        foreach (var entry in topAlbums)
        {
            if (entry.Album.DateLastSaved.Ticks > maxSaved) maxSaved = entry.Album.DateLastSaved.Ticks;
            sb.Append("|ta:")
                .Append(entry.Album.Id.ToString("N")).Append(':')
                .Append(entry.PlayCount).Append(':')
                .Append(entry.LastPlayedUtc.Ticks);
        }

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

    private IReadOnlyList<MediaStream> GetMediaStreamsSafe(BaseItem item) =>
        GetMediaStreamsSafe(item.Id);

    private IReadOnlyList<MediaStream> GetMediaStreamsSafe(Guid itemId)
    {
        try
        {
            return _mediaSourceManager.GetMediaStreams(itemId) ?? [];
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

    private static string? GetFileNameCrossPlatform(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim().TrimEnd('/', '\\');
        if (trimmed.Length == 0)
        {
            return null;
        }

        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        var name = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
        return name.Length == 0 ? null : name;
    }

    private static string? GetParentFolderNameCrossPlatform(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim().TrimEnd('/', '\\');
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        if (lastSep <= 0)
        {
            return null;
        }

        var parent = trimmed[..lastSep].TrimEnd('/', '\\');
        if (parent.Length == 0 || (parent.Length == 2 && parent[1] == ':'))
        {
            return null;
        }

        var prevSep = parent.LastIndexOfAny(['/', '\\']);
        var folder = prevSep >= 0 ? parent[(prevSep + 1)..] : parent;
        return folder.Length == 0 ? null : folder;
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
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
        {
            isWindowsPath = false;
            return string.Empty;
        }

        var trimmed = path.Trim();
        isWindowsPath = IsWindowsStylePath(trimmed);
        var normalized = trimmed.Replace('\\', '/');

        if (TvHandoffRegistry.HasParentTraversalSegment(normalized))
        {
            isWindowsPath = false;
            return string.Empty;
        }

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
            var isDvCodecTag = !string.IsNullOrWhiteSpace(video.CodecTag)
                && (video.CodecTag.Equals("dvh1", StringComparison.OrdinalIgnoreCase)
                    || video.CodecTag.Equals("dvhe", StringComparison.OrdinalIgnoreCase)
                    || video.CodecTag.Equals("dva1", StringComparison.OrdinalIgnoreCase)
                    || video.CodecTag.Equals("dvav", StringComparison.OrdinalIgnoreCase));
            var isDvTitle = (!string.IsNullOrWhiteSpace(video.DisplayTitle) && DolbyVisionFileRegex().IsMatch(video.DisplayTitle))
                || (!string.IsNullOrWhiteSpace(video.Title) && DolbyVisionFileRegex().IsMatch(video.Title));

            var isDv = video.DvProfile is > 0
                || !string.IsNullOrWhiteSpace(video.VideoDoViTitle)
                || isDvCodecTag
                || isDvTitle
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

    private static string? ExtractContainer(BaseItem item, string? effectivePath = null, string? containerOverride = null)
    {
        var rawContainer = !string.IsNullOrWhiteSpace(containerOverride) ? containerOverride : item.Container;
        if (!string.IsNullOrWhiteSpace(rawContainer))
        {
            var first = rawContainer.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
            {
                return first.ToLowerInvariant();
            }
        }

        var path = !string.IsNullOrWhiteSpace(effectivePath) ? effectivePath : item.Path;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var ext = Path.GetExtension(path)?.TrimStart('.');
            if (!string.IsNullOrWhiteSpace(ext))
            {
                return ext.ToLowerInvariant();
            }
        }

        return null;
    }

    private static long ExtractBitrate(BaseItem item, MediaStream? video, MediaStream? audio, long? bitrateOverride = null)
    {
        if (bitrateOverride is > 0)
        {
            return bitrateOverride.Value;
        }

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
