using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Jellyfin.Data.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Companion.Modules.Tv;

public sealed class TvEvent
{
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonPropertyName("scope")]
    public string Scope { get; init; } = string.Empty;

    [JsonPropertyName("item_id")]
    public string? ItemId { get; init; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; init; } = string.Empty;
}

public sealed class TvEventSubscription : IDisposable
{
    private readonly Action _unsubscribe;
    private int _disposed;

    internal TvEventSubscription(ChannelReader<TvEvent> reader, Action unsubscribe)
    {
        Reader = reader;
        _unsubscribe = unsubscribe;
    }

    public ChannelReader<TvEvent> Reader { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _unsubscribe();
        }
    }
}

public sealed class TvEventHub : IDisposable
{
    public const int SubscriberChannelCapacity = 32;
    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(450);

    private readonly TimeSpan _debounceInterval;
    private readonly ConcurrentDictionary<Guid, (Channel<TvEvent> Channel, Guid? UserId)> _subscribers = new();
    private readonly object _debounceLock = new();
    private readonly Dictionary<string, PendingScopeEvent> _pendingByScope = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public TvEventHub()
        : this(DefaultDebounceInterval)
    {
    }

    internal TvEventHub(TimeSpan debounceInterval)
    {
        _debounceInterval = debounceInterval < TimeSpan.Zero ? TimeSpan.Zero : debounceInterval;
    }

    public int ActiveClientCount => _subscribers.Count;

    internal int SubscriberCount => _subscribers.Count;

    public TvEventSubscription Subscribe(Guid? userId = null)
    {
        var id = Guid.NewGuid();
        var scopedUserId = userId.HasValue && userId.Value != Guid.Empty ? userId.Value : (Guid?)null;
        var channel = Channel.CreateBounded<TvEvent>(new BoundedChannelOptions(SubscriberChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        if (Volatile.Read(ref _disposed))
        {
            channel.Writer.TryComplete();
            return new TvEventSubscription(channel.Reader, static () => { });
        }

        _subscribers[id] = (channel, scopedUserId);
        return new TvEventSubscription(channel.Reader, () => Unsubscribe(id));
    }

    public void Publish(string kind, string scope, Guid? itemId = null, Guid? targetUserId = null)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(scope) || Volatile.Read(ref _disposed))
        {
            return;
        }

        var normalizedKind = kind.Trim();
        var normalizedScope = scope.Trim();
        var itemIdText = itemId.HasValue && itemId.Value != Guid.Empty ? itemId.Value.ToString("N") : null;
        var scopedTargetUserId = targetUserId.HasValue && targetUserId.Value != Guid.Empty ? targetUserId.Value : (Guid?)null;

        if (_debounceInterval == TimeSpan.Zero)
        {
            Broadcast(new TvEvent
            {
                Kind = normalizedKind,
                Scope = normalizedScope,
                ItemId = itemIdText,
                Timestamp = DateTimeOffset.UtcNow.ToString("O"),
            }, scopedTargetUserId);
            return;
        }

        var debounceKey = scopedTargetUserId.HasValue
            ? $"{normalizedScope}:{scopedTargetUserId.Value:N}"
            : normalizedScope;

        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_pendingByScope.TryGetValue(debounceKey, out var existing))
            {
                existing.Kind = normalizedKind;
                existing.Timestamp = DateTimeOffset.UtcNow;
                if (!string.Equals(existing.ItemId, itemIdText, StringComparison.OrdinalIgnoreCase))
                {
                    existing.ItemId = null;
                }

                return;
            }

            var pending = new PendingScopeEvent
            {
                Kind = normalizedKind,
                Scope = normalizedScope,
                ItemId = itemIdText,
                TargetUserId = scopedTargetUserId,
                Timestamp = DateTimeOffset.UtcNow,
            };
            pending.Timer = new Timer(OnDebounceElapsed, debounceKey, _debounceInterval, Timeout.InfiniteTimeSpan);
            _pendingByScope[debounceKey] = pending;
        }
    }

    public void Dispose()
    {
        PendingScopeEvent[] pendingToDispose;
        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pendingToDispose = [.. _pendingByScope.Values];
            _pendingByScope.Clear();
        }

        foreach (var pending in pendingToDispose)
        {
            pending.Timer?.Dispose();
        }

        foreach (var pair in _subscribers)
        {
            if (_subscribers.TryRemove(pair.Key, out var entry))
            {
                entry.Channel.Writer.TryComplete();
            }
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        if (state is not string debounceKey)
        {
            return;
        }

        PendingScopeEvent? ready = null;
        lock (_debounceLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_pendingByScope.TryGetValue(debounceKey, out var pending))
            {
                _pendingByScope.Remove(debounceKey);
                ready = pending;
            }
        }

        if (ready is null)
        {
            return;
        }

        ready.Timer?.Dispose();
        Broadcast(new TvEvent
        {
            Kind = ready.Kind,
            Scope = ready.Scope,
            ItemId = ready.ItemId,
            Timestamp = ready.Timestamp.ToString("O"),
        }, ready.TargetUserId);
    }

    private void Broadcast(TvEvent tvEvent, Guid? targetUserId)
    {
        foreach (var entry in _subscribers.Values)
        {
            if (targetUserId.HasValue && entry.UserId.HasValue && entry.UserId.Value != targetUserId.Value)
            {
                continue;
            }

            entry.Channel.Writer.TryWrite(tvEvent);
        }
    }

    private void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var entry))
        {
            entry.Channel.Writer.TryComplete();
        }
    }

    private sealed class PendingScopeEvent
    {
        public string Kind { get; set; } = string.Empty;
        public string Scope { get; init; } = string.Empty;
        public string? ItemId { get; set; }
        public Guid? TargetUserId { get; init; }
        public DateTimeOffset Timestamp { get; set; }
        public Timer? Timer { get; set; }
    }
}

public sealed class TvEventBridge : IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly ArtworkIndex _artworkIndex;
    private readonly TvEventHub _eventHub;
    private readonly ILogger<TvEventBridge> _logger;
    private int _started;

    public TvEventBridge(
        ILibraryManager libraryManager,
        ArtworkIndex artworkIndex,
        TvEventHub eventHub,
        ILogger<TvEventBridge> logger)
    {
        _libraryManager = libraryManager;
        _artworkIndex = artworkIndex;
        _eventHub = eventHub;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _libraryManager.ItemAdded += OnLibraryItemChanged;
            _libraryManager.ItemUpdated += OnLibraryItemChanged;
            _libraryManager.ItemRemoved += OnLibraryItemChanged;
            _artworkIndex.IndexUpdated += OnArtworkIndexUpdated;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 0) == 1)
        {
            _libraryManager.ItemAdded -= OnLibraryItemChanged;
            _libraryManager.ItemUpdated -= OnLibraryItemChanged;
            _libraryManager.ItemRemoved -= OnLibraryItemChanged;
            _artworkIndex.IndexUpdated -= OnArtworkIndexUpdated;
        }

        return Task.CompletedTask;
    }

    internal static string? ResolveLibraryScope(BaseItem? item) => item switch
    {
        Audio or MusicAlbum or MusicArtist => "music",
        Movie or Series or Season or Episode or BoxSet => "video",
        Playlist playlist => playlist.PlaylistMediaType == MediaType.Audio ? "music" : "video",
        _ => null,
    };

    private void OnLibraryItemChanged(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var item = e?.Item;
            var scope = ResolveLibraryScope(item);
            if (scope is null)
            {
                return;
            }

            _eventHub.Publish("library_changed", scope, item!.Id);
        }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Cowabunga TV API: failed to publish library change event");
        }
    }

    private void OnArtworkIndexUpdated(object? sender, EventArgs e)
    {
        try
        {
            _eventHub.Publish("artwork_changed", "artwork", null);
        }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Cowabunga TV API: failed to publish artwork change event");
        }
    }
}
