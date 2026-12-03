using System.Net;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Companion.Configuration;
using Jellyfin.Plugin.Companion.Modules.Tv;
using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RussianMetadata;

namespace Companion.Tests.Tv;

public sealed class TvHandoffRegistryTests
{
    [Fact]
    public void RegisterAndResolveMatchesExactFileNestedFolderSegmentBoundaryAndTtl()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var registry = new TvHandoffRegistry(TimeSpan.FromHours(24), maxEntries: 256, utcNow: () => now);

        Assert.True(registry.Register(@"P:\Movies\Dune (2021)\", "438631", "tt1160419", "movie", "Дюна"));
        Assert.True(registry.Register(@"P:\Series\Andor", "83867", null, "tv", "Андор"));

        // Exact folder match (case-insensitive, trailing slash normalized)
        Assert.True(registry.TryResolve(@"p:\movies\dune (2021)", out var exactHint));
        Assert.Equal("438631", exactHint.TmdbId);
        Assert.Equal("tt1160419", exactHint.ImdbId);
        Assert.Equal("movie", exactHint.Kind);

        // Nested file inside registered torrent folder
        Assert.True(registry.TryResolve(@"P:\Movies\Dune (2021)\Dune.2021.2160p.BDRemux.mkv", out var nestedHint));
        Assert.Equal("438631", nestedHint.TmdbId);

        // Segment boundary protection: P:\Series\Andor must NOT match P:\Series\AndorExtra
        Assert.False(registry.TryResolve(@"P:\Series\AndorExtra\S01E01.mkv", out _));

        // Nested series episode folder matches registered series folder
        Assert.True(registry.TryResolve(@"P:\Series\Andor\Season 1\S01E01.mkv", out var seriesHint));
        Assert.Equal("83867", seriesHint.TmdbId);
        Assert.Equal("tv", seriesHint.Kind);

        // Rejects empty IDs
        Assert.False(registry.Register(@"P:\Movies\Empty", null, "   ", "movie", "No IDs"));

        // TTL expiration after 24 hours
        now = now.AddHours(24).AddSeconds(1);
        Assert.False(registry.TryResolve(@"P:\Movies\Dune (2021)\Dune.2021.2160p.BDRemux.mkv", out _));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void EnforcesMaxEntriesByEvictingOldest()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var registry = new TvHandoffRegistry(TimeSpan.FromHours(24), maxEntries: 2, utcNow: () => now);

        Assert.True(registry.Register(@"P:\Movies\First", "1", null, "movie", "First"));
        now = now.AddMinutes(1);
        Assert.True(registry.Register(@"P:\Movies\Second", "2", null, "movie", "Second"));
        now = now.AddMinutes(1);
        Assert.True(registry.Register(@"P:\Movies\Third", "3", null, "movie", "Third"));

        Assert.Equal(2, registry.Count);
        Assert.False(registry.TryResolve(@"P:\Movies\First", out _));
        Assert.True(registry.TryResolve(@"P:\Movies\Second", out _));
        Assert.True(registry.TryResolve(@"P:\Movies\Third", out _));
    }

    [Fact]
    public async Task RejectsTraversalNullBytesBareRootsAndLibraryOrMappingRoots()
    {
        var registry = new TvHandoffRegistry();

        // Bare roots must never be registered
        Assert.False(registry.Register("/", "1", null, "movie", "Root"));
        Assert.False(registry.Register(@"P:\", "1", null, "movie", "DriveRoot"));
        Assert.False(registry.Register("P:/", "1", null, "movie", "DriveRootSlash"));
        Assert.False(registry.Register("C:", "1", null, "movie", "DriveOnly"));
        Assert.False(registry.Register(@"\\nas\Movies", "1", null, "movie", "UncShareRoot"));

        // Path traversal & NUL bytes must be rejected in Register and TryResolve
        Assert.False(registry.Register(@"P:\Movies\..\..\Windows\win.ini", "1", null, "movie", "Traversal"));
        Assert.False(registry.Register("P:\\Movies\\bad\0.mkv", "1", null, "movie", "NullByte"));
        Assert.True(registry.Register(@"P:\Movies\Dune (2021)", "438631", null, "movie", "Dune"));
        Assert.False(registry.TryResolve(@"P:\Movies\Dune (2021)\..\Other\file.mkv", out _));
        Assert.False(registry.TryResolve("P:\\Movies\\Dune (2021)\\file\0.mkv", out _));

        // RefreshLibraryAsync guards against traversal, NUL, mapping root, library root, and out-of-library paths
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings =
        [
            new TvPathMapping { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" },
            new TvPathMapping { ServerPrefix = @"P:\Downloads", ClientPrefix = "smb://nas/Downloads" },
        ];
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { ItemId = Guid.NewGuid().ToString(), Name = "Movies", Locations = [@"P:\Movies", @"P:\Downloads"] },
        });
        context.Manager.Setup(m => m.ValidateMediaLibrary(It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var serviceRegistry = new TvHandoffRegistry();
        var artworkIndex = new ArtworkIndex(
            NullLogger<ArtworkIndex>.Instance,
            new Mock<IHttpClientFactory>().Object,
            context.Manager.Object);
        var service = new TvCatalogService(
            context.Manager.Object,
            new Mock<IUserDataManager>().Object,
            new Mock<IMediaSourceManager>().Object,
            new Mock<IProviderManager>().Object,
            new Mock<IFileSystem>().Object,
            new Mock<IServerApplicationHost>().Object,
            artworkIndex,
            new TvArtworkResolver(artworkIndex, null, context.Manager.Object),
            NullLogger<TvCatalogService>.Instance,
            handoffRegistry: serviceRegistry);

        // 1. Traversal path is rejected before FindByPath / File.Exists and never records a hint
        var traversalResp = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = @"P:\Movies\..\..\Windows\win.ini",
            TmdbId = "123",
            Kind = "movie",
        });
        Assert.False(traversalResp.HintRecorded);
        Assert.Equal("library", traversalResp.Scope);
        await service.LastRefreshTask!;
        context.Manager.Verify(m => m.FindByPath(It.Is<string>(p => p.Contains("..")), null), Times.Never);

        // 2. NUL byte path rejected
        var nulResp = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = "P:\\Movies\\bad\0.mkv",
            TmdbId = "123",
        });
        Assert.False(nulResp.HintRecorded);
        Assert.Equal("library", nulResp.Scope);
        await service.LastRefreshTask!;

        // 3. Bare mapping root (smb://nas/Downloads -> P:\Downloads) must NOT poison the downloads root
        var rootResp = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = "smb://nas/Downloads",
            TmdbId = "438631",
            Kind = "movie",
        });
        Assert.False(rootResp.HintRecorded);
        Assert.Equal(0, serviceRegistry.Count);
        await service.LastRefreshTask!;

        // 4. Bare library root (P:\Movies) must NOT be registered
        var libRootResp = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = @"P:\Movies\",
            TmdbId = "438631",
            Kind = "movie",
        });
        Assert.False(libRootResp.HintRecorded);
        Assert.Equal(0, serviceRegistry.Count);
        await service.LastRefreshTask!;

        // 5. Path outside configured libraries must NOT be registered
        var outsideResp = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = @"D:\Outside\Movie.mkv",
            TmdbId = "438631",
            Kind = "movie",
        });
        Assert.False(outsideResp.HintRecorded);
        Assert.Equal(0, serviceRegistry.Count);
        await service.LastRefreshTask!;

        // 6. Specific release path inside library IS accepted
        var validResp = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = "smb://nas/Downloads/Dune (2021)/Dune.mkv",
            TmdbId = "438631",
            Kind = "movie",
        });
        Assert.True(validResp.HintRecorded);
        Assert.True(serviceRegistry.TryResolve(@"P:\Downloads\Dune (2021)\Dune.mkv", out _));
        await service.LastRefreshTask!;
    }

    [Fact]
    public async Task RefreshLibraryReverseMapsClientPathRecordsHintAndUpdatesExistingUnlockedItem()
    {
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings =
        [
            new TvPathMapping { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" },
        ];
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { ItemId = Guid.NewGuid().ToString(), Name = "Movies", Locations = [@"P:\Movies"] },
        });

        using var hub = new TvEventHub(TimeSpan.Zero);
        using var sub = hub.Subscribe();
        var registry = new TvHandoffRegistry();

        var userData = new Mock<IUserDataManager>();
        var mediaSources = new Mock<IMediaSourceManager>();
        var providerManager = new Mock<IProviderManager>();
        var fileSystem = new Mock<IFileSystem>();
        var appHost = new Mock<IServerApplicationHost>();
        var artworkIndex = new ArtworkIndex(
            NullLogger<ArtworkIndex>.Instance,
            new Mock<IHttpClientFactory>().Object,
            context.Manager.Object);
        var resolver = new TvArtworkResolver(artworkIndex, null, context.Manager.Object);

        var service = new TvCatalogService(
            context.Manager.Object,
            userData.Object,
            mediaSources.Object,
            providerManager.Object,
            fileSystem.Object,
            appHost.Object,
            artworkIndex,
            resolver,
            NullLogger<TvCatalogService>.Instance,
            hub,
            registry);

        context.Manager.Setup(m => m.ValidateMediaLibrary(It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // 1. New download not yet in library: reverse-maps SMB -> Windows path and records hint
        var newResponse = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = "smb://nas/Movies/Dune (2021)/Dune.mkv",
            TmdbId = "438631",
            ImdbId = "tt1160419",
            Kind = "movie",
            Title = "Дюна",
        });

        Assert.True(newResponse.Accepted);
        Assert.True(newResponse.HintRecorded);
        Assert.True(registry.TryResolve(@"P:\Movies\Dune (2021)\Dune.mkv", out var hint));
        Assert.Equal("438631", hint.TmdbId);
        Assert.Equal("tt1160419", hint.ImdbId);
        await service.LastRefreshTask!;

        // 2. Existing unlocked item found by FindByPath without ProviderIds: writes IDs, queues refresh, publishes event
        var existingMovie = new Movie
        {
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Name = "Unknown Release",
            Path = @"P:\Movies\Arrival (2016)\Arrival.mkv",
            IsLocked = false,
        };
        context.Manager.Setup(m => m.FindByPath(@"P:\Movies\Arrival (2016)\Arrival.mkv", null)).Returns(existingMovie);
        context.Manager.Setup(m => m.UpdateItemAsync(existingMovie, It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var itemResponse = await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = "smb://nas/Movies/Arrival (2016)/Arrival.mkv",
            TmdbId = "329865",
            ImdbId = "tt2543164",
            Kind = "movie",
        });

        Assert.True(itemResponse.Accepted);
        Assert.Equal("item", itemResponse.Scope);
        Assert.True(itemResponse.HintRecorded);
        Assert.Equal("329865", existingMovie.GetProviderId(MetadataProvider.Tmdb));
        Assert.Equal("tt2543164", existingMovie.GetProviderId(MetadataProvider.Imdb));
        await service.LastRefreshTask!;

        providerManager.Verify(p => p.QueueRefresh(existingMovie.Id, It.IsAny<MetadataRefreshOptions>(), RefreshPriority.High), Times.Once);

        var published = new List<TvEvent>();
        while (sub.Reader.TryRead(out var ev))
        {
            published.Add(ev);
        }

        Assert.Contains(published, e => e.Kind == "library_changed" && e.Scope == "video" && e.ItemId == existingMovie.Id.ToString("N"));

        // 3. Locked item must NOT have ProviderIds overwritten
        var lockedMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Locked Film",
            Path = @"P:\Movies\Locked\Locked.mkv",
            IsLocked = true,
        };
        context.Manager.Setup(m => m.FindByPath(@"P:\Movies\Locked\Locked.mkv", null)).Returns(lockedMovie);
        await service.RefreshLibraryAsync(new TvLibraryRefreshRequest
        {
            Path = "smb://nas/Movies/Locked/Locked.mkv",
            TmdbId = "999",
            Kind = "movie",
        });
        Assert.Null(lockedMovie.GetProviderId(MetadataProvider.Tmdb));
        await service.LastRefreshTask!;
    }

    [Fact]
    public async Task RussianMovieAndSeriesProvidersUseHandoffRegistryWhenProviderIdsAreMissing()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = "test-key";
        context.Config.EnableRussianPeople = false;

        var registry = new TvHandoffRegistry();
        var movieFolder = Path.Combine(context.Root, "ObscureReleaseFolder");
        var seriesFolder = Path.Combine(context.Root, "ObscureShowFolder");
        registry.Register(movieFolder, "438631", "tt1160419", "movie", "Дюна");
        registry.Register(seriesFolder, "83867", "tt9253284", "tv", "Андор");

        var handler = new HandoffTmdbHandler();
        var httpFactory = new CompanionHttpClientFactory((_, _) => handler, TimeSpan.Zero);

        // Movie provider picks up hint for nested file without guessing from obscure name
        var movieProvider = new RussianMovieProvider(httpFactory, NullLogger<RussianMovieProvider>.Instance, registry);
        var movieInfo = new MovieInfo
        {
            Name = "x265_rip_final_v2",
            Path = Path.Combine(movieFolder, "x265_rip_final_v2.mkv"),
        };
        var movieResult = await movieProvider.GetMetadata(movieInfo, CancellationToken.None);
        Assert.True(movieResult.HasMetadata);
        Assert.Equal("Дюна", movieResult.Item.Name);
        Assert.Equal("438631", movieResult.Item.GetProviderId(MetadataProvider.Tmdb));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/movie/438631"));
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("/search/movie"));

        // Series provider picks up hint for series folder and skips movie hint if kind mismatches
        var seriesProvider = new RussianSeriesProvider(httpFactory, NullLogger<RussianSeriesProvider>.Instance, registry);
        var seriesInfo = new SeriesInfo
        {
            Name = "obscure_show_rip",
            Path = seriesFolder,
        };
        var seriesResult = await seriesProvider.GetMetadata(seriesInfo, CancellationToken.None);
        Assert.True(seriesResult.HasMetadata);
        Assert.Equal("Андор", seriesResult.Item.Name);
        Assert.Equal("83867", seriesResult.Item.GetProviderId(MetadataProvider.Tmdb));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/tv/83867"));
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("/search/tv"));

        // Kind mismatch: movie hint is ignored by SeriesProvider
        var wrongKindSeriesInfo = new SeriesInfo
        {
            Name = "NoMatch",
            Path = movieFolder,
        };
        var wrongKindResult = await seriesProvider.GetMetadata(wrongKindSeriesInfo, CancellationToken.None);
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("/tv/438631"));
        Assert.False(wrongKindResult.HasMetadata);
    }

    private sealed class HandoffTmdbHandler : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            RequestedUrls.Add(url);

            if (url.Contains("/movie/438631"))
            {
                var json = JsonSerializer.Serialize(new
                {
                    id = 438631,
                    title = "Дюна",
                    original_title = "Dune",
                    imdb_id = "tt1160419",
                    release_date = "2021-09-15",
                    overview = "Наследник знаменитого дома Атрейдесов отправляется на Арракис.",
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }

            if (url.Contains("/tv/83867"))
            {
                var json = JsonSerializer.Serialize(new
                {
                    id = 83867,
                    name = "Андор",
                    original_name = "Andor",
                    first_air_date = "2022-09-21",
                    overview = "История Кассиана Андора в эпоху становления Повстанцев.",
                    external_ids = new { imdb_id = "tt9253284" },
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }

            if (url.Contains("/search/"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"results":[]}""") });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
