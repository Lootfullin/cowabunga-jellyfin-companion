namespace Jellyfin.Plugin.Companion.Modules.Tv;

public sealed class TvHandoffHint
{
    public string ServerPath { get; init; } = string.Empty;

    public string? TmdbId { get; init; }

    public string? ImdbId { get; init; }

    public string? Kind { get; init; }

    public string? Title { get; init; }

    public DateTimeOffset RegisteredAtUtc { get; init; }

    public DateTimeOffset ExpiresAtUtc { get; init; }
}

public sealed class TvHandoffRegistry
{
    public const int DefaultMaxEntries = 256;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _sync = new();
    private readonly Dictionary<string, TvHandoffHint> _entries = new(StringComparer.OrdinalIgnoreCase);

    public TvHandoffRegistry()
        : this(DefaultTtl, DefaultMaxEntries, null)
    {
    }

    internal TvHandoffRegistry(
        TimeSpan ttl,
        int maxEntries = DefaultMaxEntries,
        Func<DateTimeOffset>? utcNow = null)
    {
        _ttl = ttl > TimeSpan.Zero ? ttl : DefaultTtl;
        _maxEntries = Math.Max(1, maxEntries);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public int ActiveHintCount
    {
        get
        {
            lock (_sync)
            {
                PruneExpiredLocked(_utcNow());
                return _entries.Count;
            }
        }
    }

    internal int Count => ActiveHintCount;

    public bool Register(
        string serverPath,
        string? tmdbId,
        string? imdbId,
        string? kind,
        string? title)
    {
        var normalizedPath = NormalizePath(serverPath);
        if (normalizedPath.Length == 0 || IsBareRootPath(normalizedPath))
        {
            return false;
        }

        var cleanTmdb = NormalizeOptional(tmdbId);
        var cleanImdb = NormalizeOptional(imdbId);
        if (cleanTmdb is null && cleanImdb is null)
        {
            return false;
        }

        var cleanKind = NormalizeKind(kind);
        var cleanTitle = NormalizeOptional(title);
        var now = _utcNow();

        var hint = new TvHandoffHint
        {
            ServerPath = normalizedPath,
            TmdbId = cleanTmdb,
            ImdbId = cleanImdb,
            Kind = cleanKind,
            Title = cleanTitle,
            RegisteredAtUtc = now,
            ExpiresAtUtc = now + _ttl,
        };

        lock (_sync)
        {
            PruneExpiredLocked(now);

            if (!_entries.ContainsKey(normalizedPath) && _entries.Count >= _maxEntries)
            {
                EvictOldestLocked();
            }

            _entries[normalizedPath] = hint;
            return true;
        }
    }

    public bool TryResolve(string? itemPath, out TvHandoffHint hint)
    {
        hint = default!;
        var normalizedItem = NormalizePath(itemPath);
        if (normalizedItem.Length == 0)
        {
            return false;
        }

        var now = _utcNow();
        lock (_sync)
        {
            PruneExpiredLocked(now);

            if (_entries.TryGetValue(normalizedItem, out var exact))
            {
                hint = exact;
                return true;
            }

            TvHandoffHint? bestMatch = null;
            int bestLength = -1;

            foreach (var pair in _entries)
            {
                var registeredPath = pair.Key;
                if (!IsPathWithinPrefix(normalizedItem, registeredPath))
                {
                    continue;
                }

                if (registeredPath.Length > bestLength)
                {
                    bestLength = registeredPath.Length;
                    bestMatch = pair.Value;
                }
            }

            if (bestMatch is not null)
            {
                hint = bestMatch;
                return true;
            }

            return false;
        }
    }

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
        {
            return string.Empty;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            // Preserve leading UNC prefix //server/share if present.
            if (normalized.StartsWith("//", StringComparison.Ordinal))
            {
                normalized = "//" + normalized[2..].Replace("//", "/", StringComparison.Ordinal);
                break;
            }

            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }

        if (HasParentTraversalSegment(normalized))
        {
            return string.Empty;
        }

        if (normalized.Length > 1 && !(normalized.Length == 3 && normalized[1] == ':' && normalized[2] == '/'))
        {
            normalized = normalized.TrimEnd('/');
        }

        return normalized;
    }

    internal static bool HasParentTraversalSegment(string normalizedForwardSlashPath)
    {
        if (string.IsNullOrEmpty(normalizedForwardSlashPath))
        {
            return false;
        }

        foreach (var segment in normalizedForwardSlashPath.Split('/'))
        {
            if (segment == "..")
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsBareRootPath(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath) || normalizedPath == "/")
        {
            return true;
        }

        // Windows drive root: "C:" or "C:/"
        if ((normalizedPath.Length == 2 && char.IsLetter(normalizedPath[0]) && normalizedPath[1] == ':')
            || (normalizedPath.Length == 3 && char.IsLetter(normalizedPath[0]) && normalizedPath[1] == ':' && normalizedPath[2] == '/'))
        {
            return true;
        }

        // Bare UNC host or share root: "//server" or "//server/share"
        if (normalizedPath.StartsWith("//", StringComparison.Ordinal))
        {
            var rest = normalizedPath[2..].TrimEnd('/');
            var slashIdx = rest.IndexOf('/');
            if (slashIdx < 0 || rest.IndexOf('/', slashIdx + 1) < 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPathWithinPrefix(string normalizedItem, string normalizedPrefix)
    {
        if (normalizedItem.Length <= normalizedPrefix.Length)
        {
            return false;
        }

        if (!normalizedItem.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalizedPrefix.EndsWith('/') || normalizedItem[normalizedPrefix.Length] == '/';
    }

    private static string? NormalizeOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private static string? NormalizeKind(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized switch
        {
            "movie" or "film" => "movie",
            "tv" or "series" or "show" => "tv",
            _ => normalized,
        };
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAtUtc <= now)
            {
                expired ??= [];
                expired.Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _entries.Remove(key);
            }
        }
    }

    private void EvictOldestLocked()
    {
        string? oldestKey = null;
        var oldestTime = DateTimeOffset.MaxValue;

        foreach (var pair in _entries)
        {
            if (pair.Value.RegisteredAtUtc < oldestTime)
            {
                oldestTime = pair.Value.RegisteredAtUtc;
                oldestKey = pair.Key;
            }
        }

        if (oldestKey is not null)
        {
            _entries.Remove(oldestKey);
        }
    }
}
