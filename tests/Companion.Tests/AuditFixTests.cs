using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Companion.Configuration;
using Jellyfin.Plugin.CustomArtwork;
using Jellyfin.Plugin.SmartResolver.Core;
using Jellyfin.Plugin.SmartResolver.Modules.NestedSeries;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Extensions;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RussianMetadata;

namespace Companion.Tests;

public sealed class AuditFixTests
{
    private const string ValidRevision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ValidHashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    // ───── ArtworkCoordinator ─────

    [Fact]
    public async Task ArtworkCoordinator_RunIterationRecoversFromTransientIoError()
    {
        using var context = new CompanionTestContext();
        var movie = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(context.Root, "movie.mkv"), IsLocked = true };
        var failFirst = true;
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(() =>
        {
            if (failFirst)
            {
                failFirst = false;
                throw new IOException("Transient storage error");
            }

            return movie;
        });

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, Mock.Of<IHttpClientFactory>(), context.Manager.Object);
        using var coordinator = new ArtworkCoordinator(
            context.Manager.Object,
            Mock.Of<IProviderManager>(),
            Mock.Of<IFileSystem>(),
            index,
            NullLogger<ArtworkCoordinator>.Instance);

        context.Config.StorageMode = PluginConfiguration.MediaFolderStorage;
        Directory.CreateDirectory(context.Plugin.DataFolderPath);
        var state = new ArtworkQueueState();
        state.Pending[$"{movie.Id:N}/Primary/Artwork"] = new PendingArtwork
        {
            ItemId = movie.Id,
            Type = ImageType.Primary,
            Module = CompanionModule.Artwork,
        };
        File.WriteAllText(Path.Combine(context.Plugin.DataFolderPath, "companion-artwork.v1.json"), JsonSerializer.Serialize(state));

        // First iteration hits transient IOException in RemoveDelegatedRequests -> does not throw, returns false.
        Assert.False(await coordinator.RunIterationAsync(default));
        Assert.Equal(1, coordinator.PendingCount);

        // Next iteration recovers cleanly and drains the delegated request.
        Assert.True(await coordinator.RunIterationAsync(default));
        Assert.Equal(0, coordinator.PendingCount);
    }

    [Fact]
    public async Task ArtworkCoordinator_ClosesTaskWhenCloudRoleRemovedAndNoFallbackExists()
    {
        using var context = new CompanionTestContext();
        context.Config.ArtworkEnabled = false;
        var movie = new Movie { Id = Guid.NewGuid(), Path = Path.Combine(context.Root, "movie.mkv"), Name = "Test" };
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);

        var emptyProvider = new Mock<IRemoteImageProvider>();
        emptyProvider.SetupGet(p => p.Name).Returns("FallbackProvider");
        emptyProvider.Setup(p => p.Supports(movie)).Returns(true);
        emptyProvider.Setup(p => p.GetImages(movie, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<RemoteImageInfo>());

        var providers = new Mock<IProviderManager>();
        providers.Setup(p => p.GetImageProviders(movie, It.IsAny<ImageRefreshOptions>())).Returns([emptyProvider.Object]);

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, Mock.Of<IHttpClientFactory>(), context.Manager.Object);
        using var coordinator = new ArtworkCoordinator(
            context.Manager.Object,
            providers.Object,
            Mock.Of<IFileSystem>(),
            index,
            NullLogger<ArtworkCoordinator>.Instance);

        Assert.True(coordinator.Queue(movie.Id, [ImageType.Logo], CompanionModule.Metadata));
        Assert.Equal(1, coordinator.PendingCount);

        await coordinator.ProcessBatchAsync(default);
        Assert.Equal(0, coordinator.PendingCount);
    }

    // ───── ArtworkIndex: contract, error separation, concurrency ─────

    [Fact]
    public void ArtworkIndex_CollectionKeyPreservesYoAndRepairsHomoglyphs()
    {
        Assert.Equal("ёжиквтумане", ArtworkIndex.CollectionKey("Ёжик в тумане!"));
        Assert.Equal("ежиквтумане", ArtworkIndex.CollectionKey("Ежик в тумане"));
        Assert.NotEqual(ArtworkIndex.CollectionKey("Ёлка"), ArtworkIndex.CollectionKey("Елка"));
        Assert.Equal("beetlejuicecollection", ArtworkIndex.CollectionKey("Beetlejuice Сollection"));
    }

    [Fact]
    public void ArtworkIndex_ValidateManifestEnforces128CharCollectionKeyLimit()
    {
        static ArtworkManifest Build(string key) => new()
        {
            SchemaVersion = 2,
            Revision = ValidRevision,
            Files =
            [
                new ArtworkManifestFile
                {
                    Path = "Collections/Custom/poster.jpg",
                    Sha256 = ValidRevision,
                    Size = 100,
                    ReleaseNames = ["Custom"],
                    Scope = "collection",
                    CollectionKey = key,
                },
            ],
        };

        ArtworkIndex.ValidateManifest(Build(new string('a', 128)), ValidRevision);
        Assert.Throws<InvalidDataException>(() => ArtworkIndex.ValidateManifest(Build(new string('a', 129)), ValidRevision));
    }

    [Fact]
    public void ArtworkIndex_ReadsArtworkTypeWithFilenameFallback()
    {
        var explicitPoster = new ArtworkManifestFile
        {
            Path = "Movies/Sample/custom-image-name.jpg",
            Sha256 = ValidRevision,
            Size = 100,
            ReleaseNames = ["Sample"],
            Scope = "item",
            ArtworkType = "poster",
        };
        var explicitLogo = new ArtworkManifestFile
        {
            Path = "Movies/Sample/brand-mark.png",
            Sha256 = ValidHashB,
            Size = 100,
            ReleaseNames = ["Sample"],
            Scope = "item",
            ArtworkType = "logo",
        };
        var fallbackPoster = new ArtworkManifestFile
        {
            Path = "Movies/Legacy/poster.jpg",
            Sha256 = ValidRevision,
            Size = 100,
            ReleaseNames = ["Legacy"],
            Scope = "item",
            ArtworkType = null,
        };

        var matched = ArtworkIndex.MatchCandidates(
            ["sample"],
            new Dictionary<string, List<ArtworkManifestFile>>(StringComparer.Ordinal) { ["sample"] = [explicitPoster, explicitLogo] },
            file => file.Scope == "item");
        Assert.NotNull(matched);
        Assert.Same(explicitPoster, matched.Poster);
        Assert.Same(explicitLogo, matched.Logo);

        var legacyMatched = ArtworkIndex.MatchCandidates(
            ["legacy"],
            new Dictionary<string, List<ArtworkManifestFile>>(StringComparer.Ordinal) { ["legacy"] = [fallbackPoster] },
            file => file.Scope == "item");
        Assert.NotNull(legacyMatched);
        Assert.Same(fallbackPoster, legacyMatched.Poster);

        var badManifest = new ArtworkManifest
        {
            SchemaVersion = 2,
            Revision = ValidRevision,
            Files =
            [
                new ArtworkManifestFile
                {
                    Path = "Movies/Bad/poster.jpg",
                    Sha256 = ValidRevision,
                    Size = 100,
                    ReleaseNames = ["Bad"],
                    Scope = "item",
                    ArtworkType = "backdrop",
                },
            ],
        };
        Assert.Throws<InvalidDataException>(() => ArtworkIndex.ValidateManifest(badManifest, ValidRevision));
    }

    [Fact]
    public async Task ArtworkIndex_SingleFileDownloadErrorDoesNotDisableCloudAvailability()
    {
        using var context = new CompanionTestContext();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Example", Path = Path.Combine(context.Root, "Example.mkv") };
        movie.SetProviderId(MetadataProvider.Tmdb, "555");
        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]);

        var manifest = JsonSerializer.Serialize(new
        {
            schema_version = 2,
            preview_schema_version = 1,
            revision = ValidRevision,
            files = new[]
            {
                new
                {
                    path = "Movies/Example/poster.jpg",
                    sha256 = ValidRevision,
                    size = 3,
                    release_names = new[] { "Example" },
                    scope = "item",
                    tmdb_id = 555,
                    artwork_type = "poster",
                    previews = new
                    {
                        poster_full = new { path = "_Previews/aa/full/poster_full.webp", sha256 = ValidHashB, size = 2, width = 1000, height = 1500, mime = "image/webp" },
                        poster_mid = new { path = "_Previews/aa/mid/poster_mid.webp", sha256 = ValidHashB, size = 2, width = 400, height = 600, mime = "image/webp" },
                    },
                },
            },
        });

        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/artwork-index.revision.json" => OkJson(JsonSerializer.Serialize(new { revision = ValidRevision, preview_schema_version = 1 })),
            "/artwork-index.v1.json" => OkJson(manifest),
            "/Media/Movies/Example/poster.jpg" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "/Media/_Previews/aa/full/poster_full.webp" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) },
            _ => throw new HttpRequestException("Simulated timeout"),
        });

        using var client = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, factory.Object, context.Manager.Object);
        await index.BuildAsync(null, default);

        Assert.True(index.RemoteArtworkAvailable);
        Assert.Equal(string.Empty, index.IndexError);

        // 404 on a single file must NOT flip RemoteArtworkAvailable to false!
        using var notFound = await index.GetArtworkResponseAsync(index.GetArtworkUri("Movies/Example/poster.jpg").AbsoluteUri, default);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.True(index.RemoteArtworkAvailable);
        Assert.Equal(string.Empty, index.IndexError);
        Assert.Contains("404", index.LastDownloadError);

        // poster_full stays allowed in _allowedPaths; ArtworkImageProvider still emits original in Url and poster_mid in ThumbnailUrl.
        using var fullPreview = await index.GetArtworkResponseAsync(index.GetArtworkUri("_Previews/aa/full/poster_full.webp").AbsoluteUri, default);
        Assert.Equal(HttpStatusCode.OK, fullPreview.StatusCode);
        Assert.Equal(string.Empty, index.LastDownloadError);

        var imageProvider = new ArtworkImageProvider(index, NullLogger<ArtworkImageProvider>.Instance);
        var images = (await imageProvider.GetImages(movie, default)).ToList();
        var posterInfo = Assert.Single(images);
        Assert.EndsWith("/Media/Movies/Example/poster.jpg", posterInfo.Url);
        Assert.EndsWith("/Media/_Previews/aa/mid/poster_mid.webp", posterInfo.ThumbnailUrl);
    }

    [Fact]
    public async Task ArtworkIndex_ConcurrentBuildFindAndAcknowledgeDoNotThrow()
    {
        using var context = new CompanionTestContext();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Parallel", Path = Path.Combine(context.Root, "Parallel.mkv") };
        movie.SetProviderId(MetadataProvider.Tmdb, "777");
        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]);

        var manifest = JsonSerializer.Serialize(new
        {
            schema_version = 2,
            revision = ValidRevision,
            files = new[]
            {
                new { path = "Movies/Parallel/poster.jpg", sha256 = ValidRevision, size = 3, release_names = new[] { "Parallel" }, scope = "item", tmdb_id = 777 },
            },
        });
        using var client = new HttpClient(new StubHandler(req => req.RequestUri!.AbsolutePath.EndsWith("revision.json")
            ? OkJson(JsonSerializer.Serialize(new { revision = ValidRevision }))
            : OkJson(manifest)));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, factory.Object, context.Manager.Object);
        await index.BuildAsync(null, default);

        var tasks = new List<Task>();
        for (var i = 0; i < 8; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                for (var j = 0; j < 10; j++)
                {
                    await index.BuildAsync(null, default);
                    _ = index.Find(movie);
                    _ = index.Matches.Count;
                    _ = index.ChangedImageTypes.Count;
                    index.AcknowledgeChanges();
                }
            }));
        }

        await Task.WhenAll(tasks);
        Assert.NotNull(index.Find(movie));
    }

    // ───── ArtworkMediaWriter ─────

    [Fact]
    public async Task ArtworkMediaWriter_RejectsOversizedChunkedStreamAndPurgesDeletedItems()
    {
        using var context = new CompanionTestContext();
        context.Config.StorageMode = PluginConfiguration.MediaFolderStorage;
        var mediaDir = Directory.CreateDirectory(Path.Combine(context.Root, "media")).FullName;
        var videoPath = Path.Combine(mediaDir, "Chunked (2025).mkv");
        File.WriteAllBytes(videoPath, [0]);

        var liveMovie = new Movie { Id = Guid.NewGuid(), Name = "Chunked", Path = videoPath };
        liveMovie.SetProviderId(MetadataProvider.Tmdb, "888");
        var deletedItemId = Guid.NewGuid();

        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([liveMovie]);
        context.Manager.Setup(m => m.GetItemById(liveMovie.Id)).Returns(liveMovie);
        context.Manager.Setup(m => m.GetItemById(deletedItemId)).Returns((BaseItem?)null);

        // Pre-seed a dead tracking record for a deleted item in managed-media-files.v1.json.
        Directory.CreateDirectory(context.Plugin.DataFolderPath);
        var statePath = Path.Combine(context.Plugin.DataFolderPath, "managed-media-files.v1.json");
        var initialState = new ManagedMediaState
        {
            StorageMode = PluginConfiguration.MediaFolderStorage,
            Files =
            {
                [Path.Combine(mediaDir, "Deleted-poster.jpg")] = new ManagedMediaFile
                {
                    ItemId = deletedItemId,
                    Role = "poster",
                    Sha256 = ValidRevision,
                },
            },
        };
        File.WriteAllText(statePath, JsonSerializer.Serialize(initialState));

        // Serve a chunked stream with NO Content-Length that sends 100 bytes when manifest declares size=5.
        var manifest = JsonSerializer.Serialize(new
        {
            schema_version = 2,
            revision = ValidRevision,
            files = new[]
            {
                new { path = "Movies/Chunked/poster.jpg", sha256 = ValidRevision, size = 5, release_names = new[] { "Chunked" }, scope = "item", tmdb_id = 888 },
            },
        });
        using var client = new HttpClient(new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/artwork-index.revision.json" => OkJson(JsonSerializer.Serialize(new { revision = ValidRevision })),
            "/artwork-index.v1.json" => OkJson(manifest),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ChunkedStreamContent(new byte[100]),
            },
        }));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, factory.Object, context.Manager.Object);
        await index.BuildAsync(null, default);
        var writer = new ArtworkMediaWriter(index, context.Manager.Object, NullLogger<ArtworkMediaWriter>.Instance);

        var refreshed = await writer.ApplyAsync(context.Config, default);
        Assert.Empty(refreshed);
        Assert.False(File.Exists(Path.Combine(mediaDir, "Chunked (2025)-poster.jpg")));
        Assert.Empty(Directory.GetFiles(mediaDir, "*.tmp"));

        // Verify the deleted item's entry was purged from managed-media-files.v1.json.
        var savedState = JsonSerializer.Deserialize<ManagedMediaState>(File.ReadAllText(statePath))!;
        Assert.Empty(savedState.Files);
    }

    // ───── ReconcilePeopleTask ─────

    [Fact]
    public void ReconcilePeopleTask_CaseOnlyDuplicatesAndNullNamesDoNotLoopOrThrow()
    {
        var lower = new Person { Id = Guid.NewGuid(), Name = "том харди" };
        lower.SetProviderId("Tmdb", "2524");
        var upper = new Person { Id = Guid.NewGuid(), Name = "Том Харди" };
        upper.SetProviderId("Tmdb", "2524");
        var nullName = new Person { Id = Guid.NewGuid(), Name = null! };
        nullName.SetProviderId("Tmdb", "2524");
        var emptyName = new Person { Id = Guid.NewGuid(), Name = "   " };
        emptyName.SetProviderId("Tmdb", "2524");

        var aliases = ReconcilePeopleTask.BuildAliases([lower, upper, nullName, emptyName]);
        Assert.Empty(aliases);

        // Even if a hand-crafted alias dictionary contains a case-only match, Rewrite returns null.
        var manualAliases = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase)
        {
            ["том харди"] = upper,
        };
        var credits = new[]
        {
            new PersonInfo { Name = "Том Харди" },
            new PersonInfo { Name = null! },
        };
        Assert.Null(ReconcilePeopleTask.Rewrite(credits, manualAliases));
    }

    // ───── RussianSeriesProvider ─────

    [Fact]
    public async Task RussianSeriesProvider_EscapesSparqlAndContinuesWhenImdbFails()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = "secret+key/1";
        context.Config.EnableRussianPeople = false;

        var requestedUrls = new List<string>();
        var handler = new StubHandler(req =>
        {
            var rawUrl = req.RequestUri!.ToString();
            requestedUrls.Add(rawUrl);
            if (rawUrl.Contains("/find/"))
            {
                throw new HttpRequestException("IMDb endpoint unavailable");
            }

            if (rawUrl.Contains("/tv/1399"))
            {
                return OkJson(JsonSerializer.Serialize(new
                {
                    id = 1399,
                    name = "Игра престолов",
                    overview = "Русское описание сериала",
                    original_name = "Game of Thrones",
                }));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpFactory = new CompanionHttpClientFactory((_, _) => handler, TimeSpan.Zero);
        var provider = new RussianSeriesProvider(httpFactory, NullLogger<RussianSeriesProvider>.Instance);

        // SPARQL escaping handles quotes, backslashes, CR, LF
        var escaped = RussianSeriesProvider.EscapeSparqlString("tt123\"\\\r\n");
        Assert.Equal("tt123\\\"\\\\\\r\\n", escaped);

        // IMDb failure falls back to knownTmdbId
        var info = new SeriesInfo
        {
            Name = "Game of Thrones",
            Path = Path.Combine(context.Root, "tt123456789 Game of Thrones"),
        };
        info.ProviderIds["Tmdb"] = "1399";
        var result = await provider.GetMetadata(info, default);
        Assert.True(result.HasMetadata);
        Assert.Equal("Игра престолов", result.Item.Name);
        Assert.Contains(requestedUrls, u => u.Contains("/find/tt123456789"));
        Assert.Contains(requestedUrls, u => u.Contains("/tv/1399"));
    }

    [Fact]
    public async Task RussianSeriesProvider_FetchAsyncRespectsLocksRussianOrNullAndReturnsNoneWhenUnchanged()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = "test-key";
        context.Config.EnableRussianPeople = false;

        var handler = new StubHandler(_ => OkJson(JsonSerializer.Serialize(new
        {
            id = 1399,
            name = "Игра престолов",
            overview = "English overview only",
            original_name = "Game of Thrones",
        })));
        using var httpFactory = new CompanionHttpClientFactory((_, _) => handler, TimeSpan.Zero);
        var provider = new RussianSeriesProvider(httpFactory, NullLogger<RussianSeriesProvider>.Instance);
        var options = new MetadataRefreshOptions(Mock.Of<IDirectoryService>());

        // Locked item -> None, untouched
        var locked = new Series { Name = "Original", Path = Path.Combine(context.Root, "s1"), IsLocked = true };
        locked.SetProviderId(MetadataProvider.Tmdb, "1399");
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(locked, options, default));
        Assert.Equal("Original", locked.Name);

        // Locked Name field -> Name stays, English overview rejected by RussianOrNull -> None
        var lockedName = new Series
        {
            Name = "Custom Name",
            Overview = "Старое описание",
            Path = Path.Combine(context.Root, "s2"),
            LockedFields = [MetadataField.Name],
        };
        lockedName.SetProviderId(MetadataProvider.Tmdb, "1399");
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(lockedName, options, default));
        Assert.Equal("Custom Name", lockedName.Name);
        Assert.Equal("Старое описание", lockedName.Overview);

        // Unlocked item -> updates Name once, second pass returns None (no Kodi Sync Queue noise!)
        var series = new Series { Name = "Game of Thrones", Overview = "Существующее описание", Path = Path.Combine(context.Root, "s3") };
        series.SetProviderId(MetadataProvider.Tmdb, "1399");
        Assert.Equal(ItemUpdateType.MetadataEdit, await provider.FetchAsync(series, options, default));
        Assert.Equal("Игра престолов", series.Name);
        Assert.Equal("Существующее описание", series.Overview);
        Assert.Equal(ItemUpdateType.None, await provider.FetchAsync(series, options, default));
    }

    [Fact]
    public async Task RussianSeriesProvider_WikidataQueryEscapesMaliciousImdbId()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = ""; // Force fallback to Wikidata
        string? capturedQuery = null;
        var handler = new StubHandler(req =>
        {
            capturedQuery = Uri.UnescapeDataString(req.RequestUri!.Query);
            return OkJson("""{"results":{"bindings":[]}}""");
        });
        using var httpFactory = new CompanionHttpClientFactory((_, _) => handler, TimeSpan.Zero);
        var provider = new RussianSeriesProvider(httpFactory, NullLogger<RussianSeriesProvider>.Instance);

        var info = new SeriesInfo { Name = "Test", Path = Path.Combine(context.Root, "Test") };
        info.ProviderIds["Imdb"] = "tt123\" . } UNION { ?x ?y ?z\n#";
        await provider.GetMetadata(info, default);

        Assert.NotNull(capturedQuery);
        Assert.Contains("tt123\\\" . } UNION { ?x ?y ?z\\n#", capturedQuery);
    }

    // ───── RussianEpisodeProvider & RussianSeasonProvider ─────

    [Theory]
    [InlineData("Show.1920x1080.WEB-DL.mkv", false, 0, 0)]
    [InlineData("Show.1280x720.BluRay.mkv", false, 0, 0)]
    [InlineData("Show.3840x2160.mkv", false, 0, 0)]
    [InlineData("Show.S999999999999999E01.mkv", false, 0, 0)]
    [InlineData("Show.1x05.mkv", true, 1, 5)]
    [InlineData("Show.12x104.1920x1080.mkv", true, 12, 104)]
    [InlineData("Show.S02E09.1920x1080.mkv", true, 2, 9)]
    public void RussianEpisodeProvider_TryParseSeasonEpisodeIgnoresResolutionsAndOverflow(
        string path,
        bool expected,
        int expectedSeason,
        int expectedEpisode)
    {
        var ok = RussianEpisodeProvider.TryParseSeasonEpisode(path, out var season, out var episode);
        Assert.Equal(expected, ok);
        Assert.Equal(expectedSeason, season);
        Assert.Equal(expectedEpisode, episode);
    }

    // ───── RussianMovieImageProvider ─────

    [Fact]
    public void RussianMovieImageProvider_EnglishFirstPreventsRussianMetadataLanguageOverride()
    {
        var images = new[]
        {
            new RemoteImageInfo { Language = "ru", Type = ImageType.Primary, Url = "https://image.tmdb.org/t/p/original/ru.jpg" },
            new RemoteImageInfo { Language = "en", Type = ImageType.Primary, Url = "https://image.tmdb.org/t/p/original/en.jpg" },
            new RemoteImageInfo { Language = "ru", Type = ImageType.Logo, Url = "https://image.tmdb.org/t/p/original/ru.png" },
        };

        // Without filtering, Jellyfin's Russian metadata language puts Russian first.
        Assert.Equal("ru", images.OrderByLanguageDescending("ru").First().Language);

        // With SelectPreferredLanguages(EnglishFirst, EnglishFirst):
        // Primary keeps English only; Logo has no English so falls back to Russian.
        var filtered = RussianMovieImageProvider.SelectPreferredLanguages(
            images,
            ArtworkLanguagePreference.EnglishFirst,
            ArtworkLanguagePreference.EnglishFirst)
            .OrderByLanguageDescending("ru")
            .ToList();

        Assert.Equal("en", Assert.Single(filtered, i => i.Type == ImageType.Primary).Language);
        Assert.Equal("ru", Assert.Single(filtered, i => i.Type == ImageType.Logo).Language);
    }

    // ───── OuterFolderMatcher & NestedSeriesDetector ─────

    [Fact]
    public void OuterFolderMatcher_HandlesRegexMatchTimeoutGracefully()
    {
        var matcher = new OuterFolderMatcher(NullLogger<OuterFolderMatcher>.Instance);
        // Classic catastrophic backtracking pattern that exceeds the 250ms timeout.
        var evilInput = new string('a', 40) + "!";

        var result = matcher.Match(evilInput, ResolverMode.CustomRegex, @"^(a+)+$");

        Assert.False(result.IsMatch);
        Assert.Equal(ResolverReasonCode.OuterNameRejected, result.ReasonCode);
    }

    [Fact]
    public void NestedSeriesDetector_YearRegexIgnoresTmdbIdsAndResolutions()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "companion-year-test", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var outer = Directory.CreateDirectory(Path.Combine(root, "TV Show [tmdbid-204912] 1920x1080")).FullName;
            var inner = Directory.CreateDirectory(Path.Combine(outer, "Show [tmdbid-2049] 1920x1080")).FullName;
            Directory.CreateDirectory(Path.Combine(inner, "Season 01"));

            var config = new PluginConfiguration { NestedSeriesMode = ResolverMode.AnySingleNestedSeries };
            var decision = new NestedSeriesDetector().Detect(
                outer,
                [new FileSystemMetadata { Exists = true, FullName = inner, IsDirectory = true, Name = Path.GetFileName(inner) }],
                config);

            Assert.True(decision.Accepted);
            Assert.Null(decision.DetectedYear);

            // Real year alongside 1920x1080 and [tmdbid-204912] is still extracted.
            var outerWithYear = Directory.CreateDirectory(Path.Combine(root, "(2024) Show [tmdbid-204912] 1920x1080")).FullName;
            var innerWithYear = Directory.CreateDirectory(Path.Combine(outerWithYear, "Show [tmdbid-204912] 1920x1080")).FullName;
            Directory.CreateDirectory(Path.Combine(innerWithYear, "Season 01"));
            var decisionWithYear = new NestedSeriesDetector().Detect(
                outerWithYear,
                [new FileSystemMetadata { Exists = true, FullName = innerWithYear, IsDirectory = true, Name = Path.GetFileName(innerWithYear) }],
                new PluginConfiguration());

            Assert.True(decisionWithYear.Accepted);
            Assert.Equal(2024, decisionWithYear.DetectedYear);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void NestedSeriesDetector_RequireExactlyOneEligibleChildFalseSelectsUniqueSeriesFolder()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "companion-child-test", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var outer = Directory.CreateDirectory(Path.Combine(root, "(2025) Fallout")).FullName;
            var seriesDir = Directory.CreateDirectory(Path.Combine(outer, "Fallout (2025)")).FullName;
            Directory.CreateDirectory(Path.Combine(seriesDir, "Season 01"));
            var notesDir = Directory.CreateDirectory(Path.Combine(outer, "Notes")).FullName;

            var children = new[]
            {
                new FileSystemMetadata { Exists = true, FullName = seriesDir, IsDirectory = true, Name = "Fallout (2025)" },
                new FileSystemMetadata { Exists = true, FullName = notesDir, IsDirectory = true, Name = "Notes" },
            };

            var strictDecision = new NestedSeriesDetector().Detect(outer, children, new PluginConfiguration { RequireExactlyOneEligibleChild = true });
            Assert.False(strictDecision.Accepted);

            var relaxedDecision = new NestedSeriesDetector().Detect(outer, children, new PluginConfiguration { RequireExactlyOneEligibleChild = false });
            Assert.True(relaxedDecision.Accepted);
            Assert.Equal(seriesDir, relaxedDecision.ResolvedPath);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ───── CompanionHttpClientFactory, Retries, Resolvers, LibraryPolicy, Status ─────

    [Fact]
    public async Task CompanionHttpClientFactory_HandlesBadProxyMasksKeysAndRetries429()
    {
        Assert.False(CompanionHttpClientFactory.TryCreateProxy(new PluginConfiguration { ProxyUrl = "not a valid ::: url" }, out _));
        Assert.False(CompanionHttpClientFactory.TryCreateProxy(new PluginConfiguration { ProxyUrl = "ftp://proxy.local:21" }, out _));
        Assert.True(CompanionHttpClientFactory.TryCreateProxy(new PluginConfiguration { ProxyUrl = "http://proxy.local:3128" }, out _));

        var fp = CompanionHttpClientFactory.ComputeProxyFingerprint(new PluginConfiguration
        {
            ProxyUrl = "http://proxy.local:3128",
            ProxyUsername = "user",
            ProxyPassword = "super-secret-password",
        });
        Assert.DoesNotContain("super-secret-password", fp);

        Assert.Equal(
            "https://api.themoviedb.org/3/movie/1?api_key=***&language=ru-RU",
            CompanionHttpClientFactory.MaskApiKey("https://api.themoviedb.org/3/movie/1?api_key=abc%2B123%2Fxyz&language=ru-RU"));

        var attempts = 0;
        var handler = new StubHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r429.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
                return r429;
            }

            return OkJson("""{"ok":true}""");
        });

        using var factory = new CompanionHttpClientFactory((_, _) => handler, TimeSpan.FromMilliseconds(1));
        using var response = await factory.SendTmdbGetAsync(
            new PluginConfiguration(),
            "https://api.themoviedb.org/3/movie/1?api_key=abc",
            TimeSpan.FromSeconds(5),
            NullLogger.Instance,
            default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void TmdbPeopleLocalization_CapsRetryAfterDeltaAndDateAt60Seconds()
    {
        using var deltaResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        deltaResponse.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(5));
        Assert.Equal(TimeSpan.FromSeconds(60), TmdbPeopleLocalization.GetRetryDelay(deltaResponse, 1));

        using var dateResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        dateResponse.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(TimeSpan.FromSeconds(60), TmdbPeopleLocalization.GetRetryDelay(dateResponse, 1));
    }

    [Fact]
    public void ApiKeyResolvers_ReadStaticReadonlyFields()
    {
        var assemblyName = new AssemblyName("DynamicApiKeyResolverTestAssembly");
        var assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);
        var moduleBuilder = assemblyBuilder.DefineDynamicModule("Main");

        var tmdbType = moduleBuilder.DefineType("MediaBrowser.Providers.Plugins.Tmdb.TmdbUtils", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var tmdbField = tmdbType.DefineField("ApiKey", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.InitOnly);
        var tmdbCctor = tmdbType.DefineConstructor(MethodAttributes.Static | MethodAttributes.Private, CallingConventions.Standard, Type.EmptyTypes);
        var il = tmdbCctor.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "readonly-tmdb-key");
        il.Emit(OpCodes.Stsfld, tmdbField);
        il.Emit(OpCodes.Ret);
        tmdbType.CreateType();

        var fanartType = moduleBuilder.DefineType("Jellyfin.Plugin.Fanart.Plugin", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        var fanartField = fanartType.DefineField("ApiKey", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.InitOnly);
        var fanartCctor = fanartType.DefineConstructor(MethodAttributes.Static | MethodAttributes.Private, CallingConventions.Standard, Type.EmptyTypes);
        var il2 = fanartCctor.GetILGenerator();
        il2.Emit(OpCodes.Ldstr, "readonly-fanart-key");
        il2.Emit(OpCodes.Stsfld, fanartField);
        il2.Emit(OpCodes.Ret);
        fanartType.CreateType();

        Assert.Equal("readonly-tmdb-key", TmdbApiKeyResolver.ResolveFromAssemblies([assemblyBuilder]));
        Assert.Equal("readonly-fanart-key", FanartApiKeyResolver.ResolveFromAssemblies([assemblyBuilder]));
    }

    [Fact]
    public void LibraryPolicy_NormalizesRootsWhenComparingSpecificity()
    {
        using var context = new CompanionTestContext(allLibraries: false);
        var allowedId = Guid.NewGuid();
        var deniedId = Guid.NewGuid();
        var moviesDir = Path.Combine(context.Root, "movies");
        var unnormalizedSameDir = Path.Combine(context.Root, "movies", ".");

        context.Config.Libraries =
        [
            new LibraryRule { LibraryId = allowedId, Metadata = true },
            new LibraryRule { LibraryId = deniedId, Metadata = false },
        ];
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { ItemId = allowedId.ToString(), Locations = [moviesDir] },
            new() { ItemId = deniedId.ToString(), Locations = [unnormalizedSameDir] },
        });

        // Both roots normalize to the exact same path, so shared-path rule requires ALL equally specific libraries to allow it.
        Assert.False(LibraryPolicy.AllowsPath(CompanionModule.Metadata, Path.Combine(moviesDir, "a.mkv")));
    }

    [Fact]
    public void ChooseYourMetaController_GetStatusSeparatesBuiltInAndCustomTmdbKey()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = "my-custom-key";
        var controller = new ChooseYourMetaController(null!, context.Manager.Object, CompanionHttpClientFactory.Shared);
        var ok = Assert.IsType<OkObjectResult>(controller.GetStatus().Result);
        var status = Assert.IsType<ChooseYourMetaStatus>(ok.Value);
        Assert.True(status.CustomTmdbKeyConfigured);
        Assert.True(status.TmdbAvailable);

        context.Config.TmdbApiKey = "";
        var ok2 = Assert.IsType<OkObjectResult>(controller.GetStatus().Result);
        var status2 = Assert.IsType<ChooseYourMetaStatus>(ok2.Value);
        Assert.False(status2.CustomTmdbKeyConfigured);
    }

    private static HttpResponseMessage OkJson(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class ChunkedStreamContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(data, 0, data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
