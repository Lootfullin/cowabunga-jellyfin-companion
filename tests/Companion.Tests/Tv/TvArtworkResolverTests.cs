using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Companion.Configuration;
using Jellyfin.Plugin.Companion.Modules.Tv;
using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Companion.Tests.Tv;

public sealed class TvArtworkResolverTests
{
    private static ArtworkPreview Preview(string path) => new()
    {
        Path = path,
        Sha256 = new string('b', 64),
        Size = 1024,
        Width = 600,
        Height = 900,
        Mime = "image/webp",
    };

    private static async Task<ArtworkIndex> BuildIndexAsync(
        CompanionTestContext context,
        BaseItem[] libraryItems,
        ArtworkManifestFile[] manifestFiles,
        string? revision = null)
    {
        MediaBrowser.Controller.Entities.BaseItem.LibraryManager = context.Manager.Object;
        context.Manager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(libraryItems);

        revision ??= new string('a', 64);
        var manifest = new ArtworkManifest
        {
            SchemaVersion = 2,
            PreviewSchemaVersion = 1,
            Revision = revision,
            Files = manifestFiles.ToList(),
        };

        var handler = new ManifestHandler(manifest);
        var client = new HttpClient(handler);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, factory.Object, context.Manager.Object);
        await index.BuildAsync(null, CancellationToken.None);
        return index;
    }

    [Fact]
    public async Task ResolvesCloudWebpPosterAndLogoByPriorityOrder()
    {
        using var context = new CompanionTestContext();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dune", Path = Path.Combine(context.Root, "Movies", "Dune (2021)", "Dune.mkv") };
        movie.SetProviderId(MetadataProvider.Tmdb, "438631");
        movie.ImageInfos =
        [
            new ItemImageInfo { Type = ImageType.Primary, Path = "/img/poster.jpg" },
            new ItemImageInfo { Type = ImageType.Logo, Path = "/img/logo.png" },
            new ItemImageInfo { Type = ImageType.Backdrop, Path = "/img/fanart.jpg" },
        ];

        var posterFile = new ArtworkManifestFile
        {
            Path = "Movies/Dune/poster.jpg",
            Sha256 = new string('1', 64),
            Size = 5000,
            Scope = "item",
            TmdbId = 438631,
            ArtworkType = "poster",
            ReleaseNames = ["Dune (2021)"],
            Previews = new()
            {
                ["poster_small"] = Preview("_Previews/11/h/poster_small.webp"),
                ["poster_mid"] = Preview("_Previews/11/h/poster_mid.webp"),
                ["poster_full"] = Preview("_Previews/11/h/poster_full.webp"),
                ["poster_big"] = Preview("_Previews/11/h/poster_big.webp"),
            },
        };
        var logoFile = new ArtworkManifestFile
        {
            Path = "Movies/Dune/clearlogo.png",
            Sha256 = new string('2', 64),
            Size = 4000,
            Scope = "item",
            TmdbId = 438631,
            ArtworkType = "logo",
            ReleaseNames = ["Dune (2021)"],
            Previews = new()
            {
                ["logo_small"] = Preview("_Previews/22/h/logo_small.webp"),
                ["logo_full"] = Preview("_Previews/22/h/logo_full.webp"),
                ["logo_mid"] = Preview("_Previews/22/h/logo_mid.webp"),
            },
        };

        var index = await BuildIndexAsync(context, [movie], [posterFile, logoFile]);
        var imageProcessor = new Mock<IImageProcessor>();
        imageProcessor.Setup(p => p.GetImageCacheTag(movie, It.IsAny<ItemImageInfo>())).Returns("tag123");

        var resolver = new TvArtworkResolver(index, imageProcessor.Object, context.Manager.Object);
        var art = resolver.Resolve(movie);

        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/11/h/poster_big.webp", art.Poster);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/22/h/logo_full.webp", art.Logo);
        Assert.Equal($"/Items/{movie.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920&tag=tag123", art.Fanart);
    }

    [Fact]
    public async Task PosterPriorityFallsThroughFullThenMidThenSmallWhenHigherVariantsMissingOrInvalid()
    {
        using var context = new CompanionTestContext();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Arrival", Path = Path.Combine(context.Root, "Movies", "Arrival", "Arrival.mkv") };
        movie.SetProviderId(MetadataProvider.Tmdb, "329865");

        var posterFile = new ArtworkManifestFile
        {
            Path = "Movies/Arrival/poster.jpg",
            Sha256 = new string('3', 64),
            Size = 5000,
            Scope = "item",
            TmdbId = 329865,
            ArtworkType = "poster",
            ReleaseNames = ["Arrival"],
            Previews = new()
            {
                ["poster_big"] = new ArtworkPreview { Path = "../bad.webp", Sha256 = new string('b', 64), Size = 100, Width = 100, Height = 100, Mime = "image/webp" },
                ["poster_full"] = Preview("_Previews/33/h/poster_full.webp"),
                ["poster_mid"] = Preview("_Previews/33/h/poster_mid.webp"),
            },
        };

        var index = await BuildIndexAsync(context, [movie], [posterFile]);
        var resolver = new TvArtworkResolver(index, null, context.Manager.Object);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/33/h/poster_full.webp", resolver.ResolvePoster(movie));

        // The index keeps its own deserialized manifest, so rebuild it for every degraded variant set.
        posterFile.Previews.Remove("poster_full");
        index = await BuildIndexAsync(context, [movie], [posterFile], revision: new string('b', 64));
        resolver = new TvArtworkResolver(index, null, context.Manager.Object);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/33/h/poster_mid.webp", resolver.ResolvePoster(movie));

        posterFile.Previews.Remove("poster_mid");
        posterFile.Previews["poster_small"] = Preview("_Previews/33/h/poster_small.webp");
        index = await BuildIndexAsync(context, [movie], [posterFile], revision: new string('c', 64));
        resolver = new TvArtworkResolver(index, null, context.Manager.Object);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/33/h/poster_small.webp", resolver.ResolvePoster(movie));
    }

    [Fact]
    public void FallsBackToJellyfinWebpUrlsWhenCloudHasNoMatch()
    {
        using var context = new CompanionTestContext();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Local Only" };
        movie.ImageInfos =
        [
            new ItemImageInfo { Type = ImageType.Primary, Path = "/local/poster.jpg" },
            new ItemImageInfo { Type = ImageType.Logo, Path = "/local/logo.png" },
            new ItemImageInfo { Type = ImageType.Backdrop, Path = "/local/backdrop.jpg" },
            new ItemImageInfo { Type = ImageType.Thumb, Path = "/local/thumb.jpg" },
        ];

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, new Mock<IHttpClientFactory>().Object, context.Manager.Object);
        var imageProcessor = new Mock<IImageProcessor>();
        imageProcessor.Setup(p => p.GetImageCacheTag(movie, It.Is<ItemImageInfo>(i => i.Type == ImageType.Primary))).Returns("ptag");
        imageProcessor.Setup(p => p.GetImageCacheTag(movie, It.Is<ItemImageInfo>(i => i.Type == ImageType.Logo))).Returns("ltag");

        var resolver = new TvArtworkResolver(index, imageProcessor.Object, context.Manager.Object);
        var art = resolver.Resolve(movie);

        Assert.Equal($"/Items/{movie.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=800&tag=ptag", art.Poster);
        Assert.Equal($"/Items/{movie.Id:N}/Images/Logo?format=Webp&maxWidth=1600&tag=ltag", art.Logo);
        Assert.Equal($"/Items/{movie.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920", art.Fanart);
        Assert.Equal($"/Items/{movie.Id:N}/Images/Thumb?format=Jpg&quality=85&maxWidth=960", art.Thumb);
    }

    [Fact]
    public async Task ResolvesCollectionSeasonEpisodeAndPersonPortrait()
    {
        using var context = new CompanionTestContext();
        context.Config.CollectionArtworkEnabled = true;

        var collection = new BoxSet { Id = Guid.NewGuid(), Name = "The Matrix Collection" };
        collection.SetProviderId(MetadataProvider.Tmdb, "2344");
        collection.ImageInfos = [new ItemImageInfo { Type = ImageType.Backdrop, Path = "/c/bg.jpg" }];

        var series = new Series { Id = Guid.NewGuid(), Name = "Andor", Path = Path.Combine(context.Root, "Shows", "Andor") };
        series.SetProviderId(MetadataProvider.Tmdb, "83867");
        series.ImageInfos =
        [
            new ItemImageInfo { Type = ImageType.Primary, Path = "/s/poster.jpg" },
            new ItemImageInfo { Type = ImageType.Backdrop, Path = "/s/bg.jpg" },
        ];

        var season = new Season { Id = Guid.NewGuid(), Name = "Season 1", IndexNumber = 1, SeriesId = series.Id };
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Kassa",
            SeriesId = series.Id,
            SeasonId = season.Id,
            ParentIndexNumber = 1,
            IndexNumber = 1,
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/e/still.jpg" }],
        };

        var person = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Diego Luna",
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/p/face.jpg" }],
        };

        var collectionFile = new ArtworkManifestFile
        {
            Path = "Collections/Matrix/poster.jpg",
            Sha256 = new string('4', 64),
            Size = 2000,
            Scope = "collection",
            TmdbId = 2344,
            ArtworkType = "poster",
            ReleaseNames = ["The Matrix Collection"],
            Previews = new() { ["poster_big"] = Preview("_Previews/44/h/poster_big.webp") },
        };
        var seriesLogoFile = new ArtworkManifestFile
        {
            Path = "Series/Andor/clearlogo.png",
            Sha256 = new string('5', 64),
            Size = 2000,
            Scope = "series",
            TmdbId = 83867,
            ArtworkType = "logo",
            ReleaseNames = ["Andor"],
            Previews = new() { ["logo_full"] = Preview("_Previews/55/h/logo_full.webp") },
        };

        var index = await BuildIndexAsync(context, [collection, series, season], [collectionFile, seriesLogoFile]);
        context.Manager.Setup(m => m.GetItemById(series.Id)).Returns(series);
        context.Manager.Setup(m => m.GetItemById(season.Id)).Returns(season);

        var resolver = new TvArtworkResolver(index, null, context.Manager.Object);

        var collectionArt = resolver.Resolve(collection);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/44/h/poster_big.webp", collectionArt.Poster);
        Assert.Equal($"/Items/{collection.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920", collectionArt.Fanart);

        var seasonArt = resolver.Resolve(season, parentSeries: series);
        Assert.Equal($"/Items/{series.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=800", seasonArt.Poster);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/55/h/logo_full.webp", seasonArt.Logo);

        var episodeArt = resolver.Resolve(episode);
        Assert.Equal($"/Items/{episode.Id:N}/Images/Primary?format=Jpg&quality=85&maxWidth=960", episodeArt.Thumb);
        Assert.Equal($"/Items/{series.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=800", episodeArt.Poster);
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/55/h/logo_full.webp", episodeArt.Logo);
        Assert.Equal($"/Items/{series.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920", episodeArt.Fanart);

        Assert.Equal($"/Items/{person.Id:N}/Images/Primary?format=Jpg&quality=85&maxWidth=300", resolver.ResolvePortrait(person));
    }

    [Fact]
    public void ResolvesMusicAlbumArtistAndTrackWithAlbumFallback()
    {
        using var context = new CompanionTestContext();
        var artist = new MusicArtist
        {
            Id = Guid.NewGuid(),
            Name = "Pink Floyd",
            ImageInfos =
            [
                new ItemImageInfo { Type = ImageType.Primary, Path = "/music/artist.jpg" },
                new ItemImageInfo { Type = ImageType.Backdrop, Path = "/music/artist_bg.jpg" },
            ],
        };
        var album = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Wish You Were Here",
            ParentId = artist.Id,
            ImageInfos =
            [
                new ItemImageInfo { Type = ImageType.Primary, Path = "/music/album.jpg" },
                new ItemImageInfo { Type = ImageType.Backdrop, Path = "/music/album_bg.jpg" },
            ],
        };
        var trackWithArt = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Shine On You Crazy Diamond",
            ParentId = album.Id,
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/music/track.jpg" }],
        };
        var trackWithoutArt = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Have a Cigar",
            ParentId = album.Id,
        };

        context.Manager.Setup(m => m.GetItemById(album.Id)).Returns(album);

        var index = new ArtworkIndex(NullLogger<ArtworkIndex>.Instance, new Mock<IHttpClientFactory>().Object, context.Manager.Object);
        var resolver = new TvArtworkResolver(index, null, context.Manager.Object);

        var artistArt = resolver.Resolve(artist);
        Assert.Equal($"/Items/{artist.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", artistArt.Poster);
        Assert.Equal($"/Items/{artist.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", artistArt.Thumb);
        Assert.Equal($"/Items/{artist.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920", artistArt.Fanart);

        var albumArt = resolver.Resolve(album);
        Assert.Equal($"/Items/{album.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", albumArt.Poster);
        Assert.Equal($"/Items/{album.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", albumArt.Thumb);
        Assert.Equal($"/Items/{album.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920", albumArt.Fanart);

        var ownTrackArt = resolver.Resolve(trackWithArt);
        Assert.Equal($"/Items/{trackWithArt.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", ownTrackArt.Poster);

        var fallbackTrackArt = resolver.Resolve(trackWithoutArt);
        Assert.Equal($"/Items/{album.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", fallbackTrackArt.Poster);
        Assert.Equal($"/Items/{album.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", fallbackTrackArt.Thumb);
        Assert.Equal($"/Items/{album.Id:N}/Images/Backdrop/0?format=Jpg&quality=85&maxWidth=1920", fallbackTrackArt.Fanart);
    }

    [Fact]
    public async Task RespectsMasterPluginToggleCollectionToggleAndPerLibraryArtworkOptIn()
    {
        using var context = new CompanionTestContext(allLibraries: false);
        var enabledLibId = Guid.NewGuid();
        var disabledLibId = Guid.NewGuid();
        var enabledRoot = Path.Combine(context.Root, "EnabledMovies");
        var disabledRoot = Path.Combine(context.Root, "DisabledMovies");
        Directory.CreateDirectory(enabledRoot);
        Directory.CreateDirectory(disabledRoot);

        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { ItemId = enabledLibId.ToString("N"), Name = "Enabled Movies", Locations = [enabledRoot] },
            new() { ItemId = disabledLibId.ToString("N"), Name = "Disabled Movies", Locations = [disabledRoot] },
        });
        CompanionPlugin.Policy?.Invalidate();

        context.Config.Enabled = true;
        context.Config.ArtworkEnabled = true;
        context.Config.CollectionArtworkEnabled = false;
        context.Config.Libraries =
        [
            new LibraryRule { LibraryId = enabledLibId, Resolver = true, Metadata = true, Artwork = true },
            new LibraryRule { LibraryId = disabledLibId, Resolver = true, Metadata = true, Artwork = false },
        ];

        var enabledMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune",
            Path = Path.Combine(enabledRoot, "Dune (2021)", "Dune.mkv"),
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/local/dune.jpg" }],
        };
        enabledMovie.SetProviderId(MetadataProvider.Tmdb, "438631");

        var disabledMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Arrival",
            Path = Path.Combine(disabledRoot, "Arrival (2016)", "Arrival.mkv"),
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/local/arrival.jpg" }],
        };
        disabledMovie.SetProviderId(MetadataProvider.Tmdb, "329865");

        var collection = new BoxSet
        {
            Id = Guid.NewGuid(),
            Name = "The Matrix Collection",
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/local/matrix.jpg" }],
        };
        collection.SetProviderId(MetadataProvider.Tmdb, "2344");

        var manifestFiles = new[]
        {
            new ArtworkManifestFile
            {
                Path = "Movies/Dune/poster.jpg",
                Sha256 = new string('1', 64),
                Size = 5000,
                Scope = "item",
                TmdbId = 438631,
                ArtworkType = "poster",
                ReleaseNames = ["Dune (2021)"],
                Previews = new() { ["poster_big"] = Preview("_Previews/11/h/dune.webp") },
            },
            new ArtworkManifestFile
            {
                Path = "Movies/Arrival/poster.jpg",
                Sha256 = new string('2', 64),
                Size = 5000,
                Scope = "item",
                TmdbId = 329865,
                ArtworkType = "poster",
                ReleaseNames = ["Arrival (2016)"],
                Previews = new() { ["poster_big"] = Preview("_Previews/22/h/arrival.webp") },
            },
            new ArtworkManifestFile
            {
                Path = "Collections/Matrix/poster.jpg",
                Sha256 = new string('3', 64),
                Size = 5000,
                Scope = "collection",
                TmdbId = 2344,
                ArtworkType = "poster",
                ReleaseNames = ["The Matrix Collection"],
                Previews = new() { ["poster_big"] = Preview("_Previews/33/h/matrix.webp") },
            },
        };

        var index = await BuildIndexAsync(context, [enabledMovie, disabledMovie, collection], manifestFiles);
        var resolver = new TvArtworkResolver(index, null, context.Manager.Object);

        // Per-library opt-in: enabled library gets cloud WebP; disabled library falls back to Jellyfin image.
        Assert.Equal("https://artwork.cowabunga.cc/Media/_Previews/11/h/dune.webp", resolver.ResolvePoster(enabledMovie));
        Assert.Equal($"/Items/{disabledMovie.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=800", resolver.ResolvePoster(disabledMovie));

        // Collection artwork toggle: disabled collection falls back to Jellyfin image.
        Assert.Equal($"/Items/{collection.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=800", resolver.ResolvePoster(collection));

        // Master plugin toggle: disabling Companion stops serving cloud WebP for all libraries.
        context.Config.Enabled = false;
        Assert.Equal($"/Items/{enabledMovie.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=800", resolver.ResolvePoster(enabledMovie));
    }

    private sealed class ManifestHandler(ArtworkManifest manifest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path.Contains("revision", StringComparison.OrdinalIgnoreCase)
                ? JsonSerializer.Serialize(new { revision = manifest.Revision, preview_schema_version = manifest.PreviewSchemaVersion })
                : JsonSerializer.Serialize(manifest);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
