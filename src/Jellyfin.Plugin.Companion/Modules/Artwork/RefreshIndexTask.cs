using System.Globalization;
using Jellyfin.Plugin.Companion.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomArtwork;

public sealed class RefreshIndexTask : IScheduledTask
{
    private readonly ArtworkIndex _index;
    private readonly ArtworkMediaWriter _mediaWriter;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<RefreshIndexTask> _logger;

    public RefreshIndexTask(
        ArtworkIndex index,
        ArtworkMediaWriter mediaWriter,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        ILogger<RefreshIndexTask> logger)
    {
        _index = index;
        _mediaWriter = mediaWriter;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    public string Name => "Обновить индекс кастомных обложек";

    public string Key => "CustomArtworkRefreshIndex";

    public string Description =>
        "Проверяет ревизию приватного облака и обновляет только изменившиеся постеры и логотипы.";

    public string Category => "Cowabunga Jellyfin Companion";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!LibraryPolicy.Enabled(CompanionModule.Artwork)) return;
        await ArtworkOperations.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!LibraryPolicy.Enabled(CompanionModule.Artwork)) return;
            var plugin = CompanionPlugin.Instance!;
            CompanionPlugin.Libraries?.Apply();
            await _index.BuildAsync(progress, cancellationToken).ConfigureAwait(false);
            var configuration = plugin.Configuration;
            configuration.LastIndexedUtc = _index.BuiltUtc == DateTime.MinValue ? "" : _index.BuiltUtc.ToString("u", CultureInfo.InvariantCulture);
            configuration.LastIndexedCount = _index.Count;
            configuration.LastRevision = _index.Revision;
            configuration.LastError = _index.LastError;
            plugin.SaveConfiguration();
            if (!_index.RemoteArtworkAvailable) return;
            var mediaChanges = await _mediaWriter.ApplyAsync(configuration, cancellationToken).ConfigureAwait(false);
            foreach (var itemId in mediaChanges)
            {
                // Discover verified local files without forcing other remote sources to replace them.
                _providerManager.QueueRefresh(itemId, new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.None,
                    ImageRefreshMode = MetadataRefreshMode.FullRefresh
                }, RefreshPriority.Normal);
            }
            var queued = CompanionPlugin.Images?.QueueArtworkChanges(_index) ?? 0;
            _logger.LogInformation(
                "Custom Artwork: новые задания изображений добавлены для {Count} позиций", queued);
            _index.AcknowledgeChanges();
            progress.Report(100);
        }
        finally { ArtworkOperations.Gate.Release(); }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.StartupTrigger,
        };

        var interval = CompanionPlugin.Instance?.Configuration.RefreshIntervalMinutes ?? 5;
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromMinutes(Math.Max(1, interval)).Ticks,
        };
    }

    internal static IReadOnlyCollection<ImageType> GetRefreshImageTypes(
        ArtworkSet? artwork,
        PluginConfiguration configuration)
    {
        var imageTypes = new List<ImageType>(2);
        if (configuration.Posters && (artwork is null || artwork.Poster is not null))
        {
            imageTypes.Add(ImageType.Primary);
        }

        if (configuration.Logos && (artwork is null || artwork.Logo is not null))
        {
            imageTypes.Add(ImageType.Logo);
        }

        return imageTypes;
    }

    internal static IReadOnlyCollection<ImageType> FilterEnabledImageTypes(
        IEnumerable<ImageType> imageTypes,
        PluginConfiguration configuration)
    {
        return imageTypes
            .Where(imageType => imageType switch
            {
                ImageType.Primary => configuration.Posters,
                ImageType.Logo => configuration.Logos,
                _ => false,
            })
            .Distinct()
            .ToArray();
    }
}
