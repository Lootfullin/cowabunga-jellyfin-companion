using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Companion.Configuration;
using Jellyfin.Plugin.Companion.Modules.Tv;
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
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Companion.Tests.Tv;

public sealed class TvCatalogExpandedTests
{
    private static User CreateUser(string name = "Alice", bool isAdmin = false)
    {
        var user = new User(name, "Default", "Default");
        user.Permissions.Add(new Permission(PermissionKind.IsAdministrator, isAdmin));
        return user;
    }

    private sealed class TestPlaylist : Playlist
    {
        private readonly IReadOnlyList<BaseItem> _children;

        public TestPlaylist(IReadOnlyList<BaseItem> children)
        {
            _children = children;
        }

        public override IReadOnlyList<BaseItem> GetChildren(User user, bool includeLinkedChildren, InternalItemsQuery? query = null) =>
            _children;
    }

    private static (
        TvCatalogService Service,
        TvController Controller,
        Mock<IUserDataManager> UserData,
        Mock<IMediaSourceManager> MediaSources,
        Mock<IChapterRepository> Chapters,
        TvEventHub EventHub,
        TvHandoffRegistry HandoffRegistry)
        CreateHarness(CompanionTestContext context, User user, CompanionHttpClientFactory? httpClientFactory = null)
    {
        BaseItem.LibraryManager = context.Manager.Object;
        var userData = new Mock<IUserDataManager>();
        var mediaSources = new Mock<IMediaSourceManager>();
        mediaSources.Setup(m => m.GetMediaStreams(It.IsAny<Guid>())).Returns([]);
        var providerManager = new Mock<IProviderManager>();
        var fileSystem = new Mock<IFileSystem>();
        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.SystemId).Returns("srv-99999");
        var artworkIndex = new ArtworkIndex(
            NullLogger<ArtworkIndex>.Instance,
            new Mock<IHttpClientFactory>().Object,
            context.Manager.Object);
        var resolver = new TvArtworkResolver(artworkIndex, null, context.Manager.Object);
        var eventHub = new TvEventHub(TimeSpan.Zero);
        var handoffRegistry = new TvHandoffRegistry();
        var chapters = new Mock<IChapterRepository>();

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
            eventHub,
            handoffRegistry,
            chapters.Object,
            userManager: null,
            httpClientFactory: httpClientFactory);

        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        var controller = new TvController(service, userManager.Object, eventHub);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("Jellyfin-UserId", user.Id.ToString("N")),
                ], "Jellyfin")),
            },
        };

        return (service, controller, userData, mediaSources, chapters, eventHub, handoffRegistry);
    }

    [Fact]
    public async Task CatalogRichFiltersAndRandomAndPlaysSortsWorkCorrectly()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, controller, userData, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var m1 = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune",
            ProductionYear = 2021,
            CommunityRating = 8.1f,
            Genres = ["Sci-Fi"],
            Studios = ["Legendary Pictures", "Warner Bros."],
            ProductionLocations = ["USA", "Canada"],
            DateCreated = new DateTime(2025, 1, 1),
        };
        var m2 = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Past Lives",
            ProductionYear = 2023,
            CommunityRating = 7.8f,
            Genres = ["Drama"],
            Studios = ["A24"],
            ProductionLocations = ["USA", "South Korea"],
            DateCreated = new DateTime(2025, 2, 1),
        };
        var m3 = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Blade Runner 2049",
            ProductionYear = 2017,
            CommunityRating = 8.0f,
            Genres = ["Sci-Fi", "Drama"],
            Studios = ["Warner Bros.", "Alcon Entertainment"],
            ProductionLocations = ["USA", "UK"],
            DateCreated = new DateTime(2025, 3, 1),
        };
        var m4 = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Cheap Flick",
            ProductionYear = 2020,
            CommunityRating = 5.4f,
            Genres = ["Action"],
            Studios = ["Indie"],
            ProductionLocations = ["France"],
            DateCreated = new DateTime(2025, 4, 1),
        };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([m1, m2, m3, m4]);

        context.Manager.Setup(m => m.GetPeople(m1)).Returns([new PersonInfo { Name = "Denis Villeneuve", Type = PersonKind.Director }]);
        context.Manager.Setup(m => m.GetPeople(m2)).Returns([new PersonInfo { Name = "Celine Song", Type = PersonKind.Director }]);
        context.Manager.Setup(m => m.GetPeople(m3)).Returns([new PersonInfo { Name = "Denis Villeneuve", Type = PersonKind.Director }]);
        context.Manager.Setup(m => m.GetPeople(m4)).Returns([]);

        userData.Setup(u => u.GetUserData(user, m1)).Returns(new UserItemData { Key = "1", Played = true, IsFavorite = true, PlayCount = 5 });
        userData.Setup(u => u.GetUserData(user, m2)).Returns(new UserItemData { Key = "2", Played = false, IsFavorite = true, PlayCount = 0 });
        userData.Setup(u => u.GetUserData(user, m3)).Returns(new UserItemData { Key = "3", Played = true, IsFavorite = false, PlayCount = 9 });
        userData.Setup(u => u.GetUserData(user, m4)).Returns(new UserItemData { Key = "4", Played = false, IsFavorite = false, PlayCount = 1 });

        // unwatched=true
        var unwatched = service.GetCatalog(user, "movies", unwatched: true, sort: "title")!;
        Assert.Equal(["Cheap Flick", "Past Lives"], unwatched.Items.Select(i => i.Title).ToArray());
        Assert.All(unwatched.Items, i => Assert.False(i.Played));

        // unwatched=false (watched only)
        var watched = service.GetCatalog(user, "movies", unwatched: false, sort: "title")!;
        Assert.Equal(["Blade Runner 2049", "Dune"], watched.Items.Select(i => i.Title).ToArray());

        // favorite=true + is_favorite populated on TvSummaryItem
        var favs = service.GetCatalog(user, "movies", favorite: true, sort: "title")!;
        Assert.Equal(["Dune", "Past Lives"], favs.Items.Select(i => i.Title).ToArray());
        Assert.All(favs.Items, i => Assert.True(i.IsFavorite));

        // studio filter (case-insensitive)
        var wb = service.GetCatalog(user, "movies", studio: "warner bros.", sort: "title")!;
        Assert.Equal(["Blade Runner 2049", "Dune"], wb.Items.Select(i => i.Title).ToArray());

        // country filter
        var korea = service.GetCatalog(user, "movies", country: "south korea")!;
        Assert.Equal("Past Lives", Assert.Single(korea.Items).Title);

        // person filter
        var villeneuve = service.GetCatalog(user, "movies", person: "denis villeneuve", sort: "year")!;
        Assert.Equal(["Dune", "Blade Runner 2049"], villeneuve.Items.Select(i => i.Title).ToArray());

        // min_rating filter (including boundary float 7.8f vs double 7.8)
        var highRated = service.GetCatalog(user, "movies", minRating: 7.8, sort: "rating")!;
        Assert.Equal(["Dune", "Blade Runner 2049", "Past Lives"], highRated.Items.Select(i => i.Title).ToArray());

        // sort=plays (descending by PlayCount)
        var byPlays = service.GetCatalog(user, "movies", sort: "plays")!;
        Assert.Equal(["Blade Runner 2049", "Dune", "Cheap Flick", "Past Lives"], byPlays.Items.Select(i => i.Title).ToArray());

        // sort=random returns all items without losing or duplicating elements
        var randomRes = service.GetCatalog(user, "movies", sort: "random")!;
        Assert.Equal(4, randomRes.Total);
        Assert.Equal(4, randomRes.Items.Select(i => i.Id).Distinct().Count());

        // Controller forwards all new query params
        var ctrlResult = Assert.IsType<OkObjectResult>(
            (await controller.GetCatalog("movies", studio: "A24", favorite: true, unwatched: true, country: "USA", person: "Celine Song", minRating: 7.5)).Result);
        var ctrlCatalog = Assert.IsType<TvCatalogResponse>(ctrlResult.Value);
        Assert.Equal("Past Lives", Assert.Single(ctrlCatalog.Items).Title);
    }

    [Fact]
    public void CatalogFacetsFavoritesAndPlaylistsWorkWithMediaFiltering()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, userData, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var movie1 = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Movie A",
            ProductionYear = 2024,
            Genres = ["Sci-Fi", "Drama"],
            Studios = ["A24", "Warner Bros."],
            ProductionLocations = ["USA", "UK"],
        };
        var movie2 = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Movie B",
            ProductionYear = 2022,
            Genres = ["Sci-Fi"],
            Studios = ["A24"],
            ProductionLocations = ["USA"],
        };
        var series1 = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Series X",
            ProductionYear = 2025,
            Genres = ["Thriller"],
            Studios = ["HBO"],
            ProductionLocations = ["UK"],
        };
        var album1 = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Album 2020",
            ProductionYear = 2020,
            Genres = ["Rock"],
        };
        var album2 = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Album 2024",
            ProductionYear = 2024,
            Genres = ["Rock"],
        };
        var playlist = new TestPlaylist([movie1, movie2])
        {
            Id = Guid.NewGuid(),
            Name = "Weekend Watch",
            DateCreated = new DateTime(2026, 2, 1),
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/art/pl.jpg" }],
        };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Contains(BaseItemKind.Movie)
                && q.IncludeItemTypes.Contains(BaseItemKind.Series)
                && !q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))))
            .Returns([movie1, movie2, series1]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Movie)))
            .Returns([movie1, movie2]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Series)))
            .Returns([series1]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.MusicAlbum)))
            .Returns([album1, album2]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Contains(BaseItemKind.Movie)
                && q.IncludeItemTypes.Contains(BaseItemKind.Series)
                && q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))))
            .Returns([movie1, movie2, series1, album1, album2]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Playlist)))
            .Returns([playlist]);

        context.Manager.Setup(m => m.GetPeople(movie1)).Returns(
        [
            new PersonInfo { Name = "Denis Villeneuve", Type = PersonKind.Director },
            new PersonInfo { Name = "Timothee Chalamet", Type = PersonKind.Actor },
        ]);
        context.Manager.Setup(m => m.GetPeople(movie2)).Returns(
        [
            new PersonInfo { Name = "Denis Villeneuve", Type = PersonKind.Director },
            new PersonInfo { Name = "Timothee Chalamet", Type = PersonKind.Actor },
            new PersonInfo { Name = "Rebecca Ferguson", Type = PersonKind.Actor },
        ]);
        context.Manager.Setup(m => m.GetPeople(series1)).Returns(
        [
            new PersonInfo { Name = "Ben Stiller", Type = PersonKind.Director },
            new PersonInfo { Name = "Adam Scott", Type = PersonKind.Actor },
        ]);

        userData.Setup(u => u.GetUserData(user, movie1)).Returns(new UserItemData { Key = "m1", IsFavorite = true });
        userData.Setup(u => u.GetUserData(user, album2)).Returns(new UserItemData { Key = "a2", IsFavorite = true });

        // video_genres (all vs ?media=series)
        var allVideoGenres = service.GetCatalog(user, "video_genres")!;
        Assert.Equal("Sci-Fi", allVideoGenres.Items[0].Title);
        Assert.Equal("facet", allVideoGenres.Items[0].Kind);
        Assert.Equal("2", allVideoGenres.Items[0].Subtitle);
        Assert.Equal(2, allVideoGenres.Items[0].ItemCount);

        var seriesGenres = service.GetCatalog(user, "video_genres", media: "series")!;
        var onlyThriller = Assert.Single(seriesGenres.Items);
        Assert.Equal("Thriller", onlyThriller.Id);
        Assert.Equal("1", onlyThriller.Subtitle);

        // years (descending) & ?media=movies
        var allYears = service.GetCatalog(user, "years")!;
        Assert.Equal(["2025", "2024", "2022"], allYears.Items.Select(y => y.Title).ToArray());
        var movieYears = service.GetCatalog(user, "years", media: "movies")!;
        Assert.Equal(["2024", "2022"], movieYears.Items.Select(y => y.Title).ToArray());

        // music_years (descending)
        var musicYears = service.GetCatalog(user, "music_years")!;
        Assert.Equal(["2024", "2020"], musicYears.Items.Select(y => y.Title).ToArray());
        Assert.All(musicYears.Items, y => Assert.Equal("facet", y.Kind));

        // studios (descending frequency)
        var studios = service.GetCatalog(user, "studios")!;
        Assert.Equal("A24", studios.Items[0].Title);
        Assert.Equal("2", studios.Items[0].Subtitle);

        // countries
        var countries = service.GetCatalog(user, "countries")!;
        Assert.Equal(["UK", "USA"], countries.Items.Select(c => c.Title).ToArray()); // both count=2, alpha tie-break
        Assert.Equal("2", countries.Items[0].Subtitle);

        // directors & actors
        var directors = service.GetCatalog(user, "directors")!;
        Assert.Equal("Denis Villeneuve", directors.Items[0].Title);
        Assert.Equal("2", directors.Items[0].Subtitle);

        var actors = service.GetCatalog(user, "actors")!;
        Assert.Equal("Timothee Chalamet", actors.Items[0].Title);
        Assert.Equal("2", actors.Items[0].Subtitle);

        // favorites (across movies, series, albums)
        var favorites = service.GetCatalog(user, "favorites", sort: "title")!;
        Assert.Equal(["Album 2024", "Movie A"], favorites.Items.Select(f => f.Title).ToArray());
        Assert.All(favorites.Items, f => Assert.True(f.IsFavorite));

        // playlists
        var playlists = service.GetCatalog(user, "playlists")!;
        var plItem = Assert.Single(playlists.Items);
        Assert.Equal("playlist", plItem.Kind);
        Assert.Equal(playlist.Id.ToString("N"), plItem.Id);
        Assert.Equal("Weekend Watch", plItem.Title);
        Assert.Equal(2, plItem.ItemCount);
        Assert.Equal("2", plItem.Subtitle);
        Assert.Equal($"/Items/{playlist.Id:N}/Images/Primary?format=Jpg&quality=88&maxWidth=600", plItem.Art.Poster);
    }

    [Fact]
    public void HomeIncludesRandomAlbumsTopAlbumsAndPlaylistsWithStableRevision()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, userData, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var albumA = new MusicAlbum { Id = Guid.NewGuid(), Name = "Album A", DateCreated = new DateTime(2025, 1, 1) };
        var albumB = new MusicAlbum { Id = Guid.NewGuid(), Name = "Album B", DateCreated = new DateTime(2025, 2, 1) };
        var albumC = new MusicAlbum { Id = Guid.NewGuid(), Name = "Album C", DateCreated = new DateTime(2025, 3, 1) };
        var trackB1 = new Audio { Id = Guid.NewGuid(), Name = "T1", ParentId = albumB.Id, Album = "Album B" };
        var trackB2 = new Audio { Id = Guid.NewGuid(), Name = "T2", ParentId = albumB.Id, Album = "Album B" };
        var playlist = new TestPlaylist([trackB1]) { Id = Guid.NewGuid(), Name = "Chill Mix", DateCreated = new DateTime(2026, 1, 1) };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))))
            .Returns([albumA, albumB, albumC]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Audio))))
            .Returns([trackB1, trackB2]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Playlist))))
            .Returns([playlist]);

        // Album A has direct PlayCount = 3; Album B has track plays 4 + 6 = 10; Album C has 0 plays
        userData.Setup(u => u.GetUserData(user, albumA)).Returns(new UserItemData { Key = "a", PlayCount = 3 });
        userData.Setup(u => u.GetUserData(user, trackB1)).Returns(new UserItemData { Key = "tb1", PlayCount = 4 });
        userData.Setup(u => u.GetUserData(user, trackB2)).Returns(new UserItemData { Key = "tb2", PlayCount = 6 });

        var home1 = service.GetHome(user, limit: 10);
        var home2 = service.GetHome(user, limit: 10);

        Assert.Equal(home1.Revision, home2.Revision);
        Assert.Equal(3, home1.Shelves.RandomAlbums.Count);
        Assert.Equal(["Album B", "Album A"], home1.Shelves.TopAlbums.Select(a => a.Title).ToArray());
        var homePlaylist = Assert.Single(home1.Shelves.Playlists);
        Assert.Equal("playlist", homePlaylist.Kind);
        Assert.Equal("Chill Mix", homePlaylist.Title);
        Assert.Equal(1, homePlaylist.ItemCount);

        // Verify snake_case keys on TvHomeShelves
        var json = JsonSerializer.Serialize(home1.Shelves);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("random_albums", out _));
        Assert.True(doc.RootElement.TryGetProperty("top_albums", out _));
        Assert.True(doc.RootElement.TryGetProperty("playlists", out _));
        Assert.True(doc.RootElement.TryGetProperty("latest_albums", out _));

        // Catalog sort=plays on albums also aggregates track plays
        var topCatalog = service.GetCatalog(user, "albums", sort: "plays")!;
        Assert.Equal(["Album B", "Album A", "Album C"], topCatalog.Items.Select(a => a.Title).ToArray());
    }

    [Fact]
    public void CardSupportsPlaylistStreamsChaptersSegmentsAndExtendedMetadata()
    {
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings =
        [
            new TvPathMapping { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" },
            new TvPathMapping { ServerPrefix = @"P:\Music", ClientPrefix = "smb://nas/Music" },
        ];
        var user = CreateUser();
        var (service, _, userData, mediaSources, chapters, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        // 1. Movie card with streams, chapters, segments (intro + credits), countries, studios, is_favorite
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Severance Special",
            Path = @"P:\Movies\Severance.mkv",
            ProductionLocations = ["USA", "UK"],
            Studios = ["Red Hour", "Apple TV+"],
            RunTimeTicks = TimeSpan.FromMinutes(50).Ticks,
        };
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        userData.Setup(u => u.GetUserData(user, movie)).Returns(new UserItemData { Key = "m", IsFavorite = true, Played = false });
        mediaSources.Setup(m => m.GetMediaStreams(movie.Id)).Returns(
        [
            new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 },
            new MediaStream { Index = 1, Type = MediaStreamType.Audio, Language = "rus", Title = "Русский дубляж", Codec = "eac3", Channels = 6, IsDefault = true, IsForced = false },
            new MediaStream { Index = 2, Type = MediaStreamType.Audio, Language = "eng", Codec = "truehd", Channels = 8, ChannelLayout = "7.1", IsDefault = false, IsForced = false },
            new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Language = "rus", Title = "Форсированные", Codec = "subrip", IsDefault = true, IsForced = true },
            new MediaStream { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Title = "Full", Codec = "pgssub", IsDefault = false, IsForced = false },
        ]);
        chapters.Setup(c => c.GetChapters(movie.Id)).Returns(
        [
            new ChapterInfo { StartPositionTicks = 0, Name = "Cold Open" },
            new ChapterInfo { StartPositionTicks = TimeSpan.FromSeconds(120).Ticks, Name = "Заставка" },
            new ChapterInfo { StartPositionTicks = TimeSpan.FromSeconds(205).Ticks, Name = "Part 1" },
            new ChapterInfo { StartPositionTicks = TimeSpan.FromSeconds(2820).Ticks, Name = "Титры" },
        ]);

        var movieCard = service.GetCard(user, movie.Id)!;
        Assert.True(movieCard.IsFavorite);
        Assert.Equal(["USA", "UK"], movieCard.Countries);
        Assert.Equal(["Red Hour", "Apple TV+"], movieCard.Studios);

        Assert.NotNull(movieCard.Streams);
        Assert.Equal(2, movieCard.Streams!.Audio.Count);
        Assert.Equal(1, movieCard.Streams.Audio[0].Index);
        Assert.Equal("rus", movieCard.Streams.Audio[0].Language);
        Assert.Equal("Русский дубляж", movieCard.Streams.Audio[0].Title);
        Assert.Equal("eac3", movieCard.Streams.Audio[0].Codec);
        Assert.Equal(6, movieCard.Streams.Audio[0].Channels);
        Assert.True(movieCard.Streams.Audio[0].IsDefault);
        Assert.False(string.IsNullOrWhiteSpace(movieCard.Streams.Audio[1].Title));

        Assert.Equal(2, movieCard.Streams.Subtitles.Count);
        Assert.Equal(3, movieCard.Streams.Subtitles[0].Index);
        Assert.True(movieCard.Streams.Subtitles[0].IsForced);
        Assert.True(movieCard.Streams.Subtitles[0].IsDefault);
        Assert.Null(movieCard.Streams.Subtitles[0].Channels);

        Assert.NotNull(movieCard.Chapters);
        Assert.Equal(4, movieCard.Chapters!.Count);
        Assert.Equal(120, movieCard.Chapters[1].StartSeconds);
        Assert.Equal("Заставка", movieCard.Chapters[1].Name);

        Assert.NotNull(movieCard.Segments);
        Assert.Equal(120, movieCard.Segments!.IntroStartSeconds);
        Assert.Equal(205, movieCard.Segments.IntroEndSeconds);
        Assert.Equal(2820, movieCard.Segments.CreditsStartSeconds);

        // Also test English intro/opening/credits keywords directly
        var engSegments = TvCatalogService.ExtractSegmentsFromChapters(
        [
            new TvChapterItem { StartSeconds = 30, Name = "Opening Credits" },
            new TvChapterItem { StartSeconds = 115, Name = "Scene 1" },
            new TvChapterItem { StartSeconds = 2500, Name = "End Credits" },
        ]);
        Assert.Equal(30, engSegments!.IntroStartSeconds);
        Assert.Equal(115, engSegments.IntroEndSeconds);
        Assert.Equal(2500, engSegments.CreditsStartSeconds);

        // 2. Music album card with composers (PersonKind.Composer)
        var album = new MusicAlbum { Id = Guid.NewGuid(), Name = "Interstellar OST", AlbumArtists = ["Hans Zimmer"] };
        context.Manager.Setup(m => m.GetItemById(album.Id)).Returns(album);
        context.Manager.Setup(m => m.GetPeople(album)).Returns(
        [
            new PersonInfo { Name = "Hans Zimmer", Type = PersonKind.Composer },
        ]);
        var albumCard = service.GetCard(user, album.Id)!;
        Assert.Equal(["Hans Zimmer"], albumCard.Composers);

        // 3. Playlist card with mixed video + audio children and playback populated
        var track = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Cornfield Chase",
            Artists = ["Hans Zimmer"],
            RunTimeTicks = TimeSpan.FromSeconds(126).Ticks,
            Path = @"P:\Music\Zimmer\01.flac",
        };
        var playlist = new TestPlaylist([movie, track])
        {
            Id = Guid.NewGuid(),
            Name = "Favorites Mix",
        };
        context.Manager.Setup(m => m.GetItemById(playlist.Id)).Returns(playlist);

        var playlistCard = service.GetCard(user, playlist.Id)!;
        Assert.Equal("playlist", playlistCard.Kind);
        Assert.Equal(2, playlistCard.ItemCount);
        Assert.Equal("2", playlistCard.Subtitle);
        Assert.NotNull(playlistCard.Items);
        Assert.Equal(2, playlistCard.Items!.Count);
        Assert.Equal("smb://nas/Movies/Severance.mkv", playlistCard.Items[0].Playback!.DirectPath);
        Assert.Equal("smb://nas/Music/Zimmer/01.flac", playlistCard.Items[1].Playback!.DirectPath);
        Assert.Equal($"/Audio/{track.Id:N}/stream?static=true", playlistCard.Items[1].Playback!.StreamPath);
        var plTrack = Assert.Single(playlistCard.Tracks!);
        Assert.Equal("Cornfield Chase", plTrack.Title);
        Assert.Equal("smb://nas/Music/Zimmer/01.flac", plTrack.Playback.DirectPath);

        // Verify snake_case JSON keys
        var cardJson = JsonSerializer.Serialize(movieCard);
        using var doc = JsonDocument.Parse(cardJson);
        Assert.True(doc.RootElement.TryGetProperty("is_favorite", out _));
        Assert.True(doc.RootElement.TryGetProperty("countries", out _));
        Assert.True(doc.RootElement.TryGetProperty("studios", out _));
        Assert.True(doc.RootElement.TryGetProperty("streams", out var streamsJson));
        Assert.True(streamsJson.TryGetProperty("audio", out _));
        Assert.True(streamsJson.TryGetProperty("subtitles", out _));
        Assert.True(doc.RootElement.TryGetProperty("chapters", out _));
        Assert.True(doc.RootElement.TryGetProperty("segments", out var segJson));
        Assert.True(segJson.TryGetProperty("intro_start_seconds", out _));
        Assert.True(segJson.TryGetProperty("intro_end_seconds", out _));
        Assert.True(segJson.TryGetProperty("credits_start_seconds", out _));
    }

    [Fact]
    public async Task UserDataEndpointTogglesPlayedFavoriteResetResumeAndPublishesSseEvent()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (_, controller, userDataMock, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;
        using var sub = eventHub.Subscribe();

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Matrix" };
        var stored = new UserItemData
        {
            Key = movie.Id.ToString("N"),
            Played = false,
            PlayCount = 0,
            IsFavorite = false,
            PlaybackPositionTicks = TimeSpan.FromMinutes(25).Ticks,
        };
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        userDataMock.Setup(u => u.GetUserData(user, movie)).Returns(stored);

        // 1. Toggle favorite = true
        var favResult = Assert.IsType<OkObjectResult>(
            (await controller.UpdateUserData(movie.Id.ToString("N"), new TvUserDataUpdateRequest { Favorite = true })).Result);
        var favBody = Assert.IsType<TvUserDataUpdateResponse>(favResult.Value);
        Assert.True(favBody.Ok);
        Assert.Equal(movie.Id.ToString("N"), favBody.ItemId);
        Assert.True(favBody.IsFavorite);
        Assert.False(favBody.Played);
        Assert.Equal(1500, favBody.ResumeSeconds);
        userDataMock.Verify(u => u.SaveUserData(user, movie, stored, UserDataSaveReason.UpdateUserRating, It.IsAny<CancellationToken>()), Times.Once);

        Assert.True(sub.Reader.TryRead(out var favEvent));
        Assert.Equal("playback_changed", favEvent.Kind);
        Assert.Equal("playback", favEvent.Scope);
        Assert.Equal(movie.Id.ToString("N"), favEvent.ItemId);

        // 2. Mark played = true -> resets resume position to 0, increments PlayCount from 0 to 1, sets LastPlayedDate
        var playedResult = Assert.IsType<OkObjectResult>(
            (await controller.UpdateUserData(movie.Id.ToString("N"), new TvUserDataUpdateRequest { Played = true })).Result);
        var playedBody = Assert.IsType<TvUserDataUpdateResponse>(playedResult.Value);
        Assert.True(playedBody.Played);
        Assert.Equal(0, playedBody.ResumeSeconds);
        Assert.Equal(1, stored.PlayCount);
        Assert.NotNull(stored.LastPlayedDate);
        userDataMock.Verify(u => u.SaveUserData(user, movie, stored, UserDataSaveReason.TogglePlayed, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(sub.Reader.TryRead(out _));

        // 3. Reset resume explicitly
        stored.PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks;
        var resetResult = Assert.IsType<OkObjectResult>(
            (await controller.UpdateUserData(movie.Id.ToString("N"), new TvUserDataUpdateRequest { ResetResume = true })).Result);
        var resetBody = Assert.IsType<TvUserDataUpdateResponse>(resetResult.Value);
        Assert.Equal(0, resetBody.ResumeSeconds);
        Assert.Equal(0, stored.PlaybackPositionTicks);

        // 4. Error cases: invalid GUID -> 400, empty request -> 400, missing item -> 404, EnableTvApi=false -> 404
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateUserData("not-a-guid", new TvUserDataUpdateRequest { Favorite = true })).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateUserData(movie.Id.ToString("N"), new TvUserDataUpdateRequest())).Result);
        Assert.IsType<NotFoundObjectResult>((await controller.UpdateUserData(Guid.NewGuid().ToString("N"), new TvUserDataUpdateRequest { Played = false })).Result);

        context.Config.EnableTvApi = false;
        Assert.IsType<NotFoundResult>((await controller.UpdateUserData(movie.Id.ToString("N"), new TvUserDataUpdateRequest { Favorite = false })).Result);

        // Verify snake_case JSON on response
        var json = JsonSerializer.Serialize(favBody);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("ok", out _));
        Assert.True(doc.RootElement.TryGetProperty("item_id", out _));
        Assert.True(doc.RootElement.TryGetProperty("played", out _));
        Assert.True(doc.RootElement.TryGetProperty("is_favorite", out _));
        Assert.True(doc.RootElement.TryGetProperty("resume_seconds", out _));
    }

    [Fact]
    public async Task DiagnosticsEndpointReturnsAdminDetailsHidesMappingsForNonAdminAndTracksCounts()
    {
        using var context = new CompanionTestContext();
        var existingDir = Path.Combine(context.Root, "ExistingMovies");
        Directory.CreateDirectory(existingDir);
        var missingDir = Path.Combine(context.Root, "MissingSeries");

        context.Config.TvPathMappings =
        [
            new TvPathMapping { ServerPrefix = existingDir, ClientPrefix = "smb://nas/Movies" },
            new TvPathMapping { ServerPrefix = missingDir, ClientPrefix = "smb://nas/Series" },
        ];
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { Name = "Фильмы", CollectionType = CollectionTypeOptions.movies, Locations = [existingDir] },
            new() { Name = "Музыка", CollectionType = CollectionTypeOptions.music, Locations = ["/mnt/m1", "/mnt/m2"] },
        });

        // Admin user
        var admin = CreateUser("Admin", isAdmin: true);
        var (_, adminController, _, _, _, adminHub, adminRegistry) = CreateHarness(context, admin);
        using var _adminHub = adminHub;
        using var sse1 = adminHub.Subscribe();
        using var sse2 = adminHub.Subscribe();
        Assert.Equal(2, adminHub.ActiveClientCount);

        adminRegistry.Register(Path.Combine(existingDir, "Dune (2021)"), "438631", null, "movie", "Дюна");
        Assert.Equal(1, adminRegistry.ActiveHintCount);

        var adminOk = Assert.IsType<OkObjectResult>((await adminController.GetDiagnostics()).Result);
        var adminDiag = Assert.IsType<TvDiagnosticsResponse>(adminOk.Value);
        Assert.Equal(1, adminDiag.ApiVersion);
        Assert.Equal("1.5.10", adminDiag.CompanionVersion);
        Assert.Equal("srv-99999", adminDiag.ServerId);
        Assert.Equal("Admin", adminDiag.UserName);
        Assert.True(adminDiag.IsAdministrator);
        Assert.Equal(2, adminDiag.ActiveSseClients);
        Assert.Equal(1, adminDiag.HandoffHintsCount);

        Assert.Equal(2, adminDiag.PathMappings.Count);
        Assert.Equal(existingDir, adminDiag.PathMappings[0].ServerPrefix);
        Assert.Equal("smb://nas/Movies", adminDiag.PathMappings[0].ClientPrefix);
        Assert.True(adminDiag.PathMappings[0].ServerPathExists);
        Assert.False(adminDiag.PathMappings[1].ServerPathExists);

        Assert.Equal(2, adminDiag.Libraries.Count);
        Assert.Equal("Фильмы", adminDiag.Libraries[0].Name);
        Assert.Equal("movies", adminDiag.Libraries[0].CollectionType);
        Assert.Equal(1, adminDiag.Libraries[0].LocationsCount);
        Assert.Equal(2, adminDiag.Libraries[1].LocationsCount);

        // Non-admin user must NOT see server_prefix / path_mappings
        var viewer = CreateUser("Viewer", isAdmin: false);
        var (_, viewerController, _, _, _, viewerHub, _) = CreateHarness(context, viewer);
        using var _viewerHub = viewerHub;

        var viewerOk = Assert.IsType<OkObjectResult>((await viewerController.GetDiagnostics()).Result);
        var viewerDiag = Assert.IsType<TvDiagnosticsResponse>(viewerOk.Value);
        Assert.False(viewerDiag.IsAdministrator);
        Assert.Empty(viewerDiag.PathMappings);
        Assert.Equal(2, viewerDiag.Libraries.Count);

        // Verify strict snake_case JSON
        var json = JsonSerializer.Serialize(adminDiag);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("api_version", out _));
        Assert.True(doc.RootElement.TryGetProperty("companion_version", out _));
        Assert.True(doc.RootElement.TryGetProperty("server_id", out _));
        Assert.True(doc.RootElement.TryGetProperty("user_name", out _));
        Assert.True(doc.RootElement.TryGetProperty("is_administrator", out _));
        Assert.True(doc.RootElement.TryGetProperty("artwork_available", out _));
        Assert.True(doc.RootElement.TryGetProperty("artwork_revision", out _));
        Assert.True(doc.RootElement.TryGetProperty("active_sse_clients", out _));
        Assert.True(doc.RootElement.TryGetProperty("handoff_hints_count", out _));
        Assert.True(doc.RootElement.TryGetProperty("path_mappings", out var pmJson));
        Assert.True(pmJson[0].TryGetProperty("server_prefix", out _));
        Assert.True(pmJson[0].TryGetProperty("client_prefix", out _));
        Assert.True(pmJson[0].TryGetProperty("server_path_exists", out _));
        Assert.True(doc.RootElement.TryGetProperty("libraries", out var libJson));
        Assert.True(libJson[0].TryGetProperty("collection_type", out _));
        Assert.True(libJson[0].TryGetProperty("locations_count", out _));

        // Disabled TV API returns 404
        context.Config.EnableTvApi = false;
        Assert.IsType<NotFoundResult>((await adminController.GetDiagnostics()).Result);
    }

    [Fact]
    public void PlaylistLinkedChildrenFallbackEventScopeAndNullChapterRepositoryWorkSafely()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Linked Movie", Path = "/movies/linked.mkv" };
        var audio = new Audio { Id = Guid.NewGuid(), Name = "Linked Track", Path = "/music/track.flac" };
        var plainPlaylist = new Playlist
        {
            Id = Guid.NewGuid(),
            Name = "Plain Linked Playlist",
            PlaylistMediaType = MediaType.Audio,
            LinkedChildren = [new LinkedChild { ItemId = movie.Id }, new LinkedChild { ItemId = audio.Id }],
        };
        var videoPlaylist = new Playlist { Id = Guid.NewGuid(), Name = "Video Playlist", PlaylistMediaType = MediaType.Video };

        Assert.Equal("music", TvEventBridge.ResolveLibraryScope(plainPlaylist));
        Assert.Equal("video", TvEventBridge.ResolveLibraryScope(videoPlaylist));

        // Construct service with chapterRepository = null to verify optional DI safety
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
            chapterRepository: null);

        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        context.Manager.Setup(m => m.GetItemById(audio.Id)).Returns(audio);
        context.Manager.Setup(m => m.GetItemById(plainPlaylist.Id)).Returns(plainPlaylist);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.ItemIds.Length == 2)))
            .Returns([movie, audio]);

        var movieCard = service.GetCard(user, movie.Id)!;
        Assert.Null(movieCard.Chapters);
        Assert.Null(movieCard.Segments);

        var plCard = service.GetCard(user, plainPlaylist.Id)!;
        Assert.Equal("playlist", plCard.Kind);
        Assert.Equal(2, plCard.Items!.Count);
        Assert.Single(plCard.Tracks!);
    }

    [Fact]
    public async Task ProfilesEndpointAndStrictParentalFilteringWorkEndToEnd()
    {
        using var context = new CompanionTestContext();
        var admin = CreateUser("Alex", isAdmin: true);
        admin.Password = "hashed-pw";
        admin.ProfileImage = new Jellyfin.Database.Implementations.Entities.ImageInfo("/avatars/alex.jpg");

        var kid = CreateUser("Masha", isAdmin: false);
        kid.MaxParentalRatingScore = 6;
        kid.Preferences.Add(new Preference(PreferenceKind.BlockedTags, "horror"));
        kid.Preferences.Add(new Preference(PreferenceKind.BlockUnratedItems, "Movie"));

        var hiddenUser = CreateUser("Secret", isAdmin: false);
        hiddenUser.Permissions.Add(new Permission(PermissionKind.IsHidden, true));

        var disabledUser = CreateUser("OldGuest", isAdmin: false);
        disabledUser.Permissions.Add(new Permission(PermissionKind.IsDisabled, true));

        var (service, _, _, _, _, _, _) = CreateHarness(context, kid);
        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(kid.Id)).Returns(kid);
        userManager.Setup(m => m.GetUsers()).Returns([admin, kid, hiddenUser, disabledUser]);
        var controller = new TvController(service, userManager.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("Jellyfin-UserId", kid.Id.ToString("N")),
                    ], "Jellyfin")),
                },
            },
        };

        // 1. /status exposes kids profile metadata & rating label
        var status = service.GetStatus(kid);
        Assert.True(status.IsKidsProfile);
        Assert.Equal(6, status.MaxParentalRating);
        Assert.Equal("6+", status.MaxParentalRatingLabel);
        Assert.Contains("Movie", status.BlockUnratedItems!);

        var adminStatus = service.GetStatus(admin);
        Assert.False(adminStatus.IsKidsProfile);
        Assert.Null(adminStatus.MaxParentalRating);
        Assert.Contains("/Users/", adminStatus.UserAvatarUrl);

        // 2. /profiles hides disabled and hidden accounts for non-admin callers, puts current user first
        var profilesResult = await controller.GetProfiles();
        var okProfiles = Assert.IsType<OkObjectResult>(profilesResult.Result);
        var profilesPayload = Assert.IsType<TvProfilesResponse>(okProfiles.Value);
        Assert.Equal(2, profilesPayload.Profiles.Count);
        Assert.Equal("Masha", profilesPayload.Profiles[0].Name);
        Assert.True(profilesPayload.Profiles[0].IsCurrent);
        Assert.True(profilesPayload.Profiles[0].IsKidsProfile);
        Assert.Equal("6+", profilesPayload.Profiles[0].MaxParentalRatingLabel);
        Assert.False(profilesPayload.Profiles[0].HasPassword);
        Assert.Equal("Alex", profilesPayload.Profiles[1].Name);
        Assert.True(profilesPayload.Profiles[1].HasPassword);
        Assert.False(profilesPayload.Profiles[1].IsKidsProfile);

        // 3. Strict parental filtering across Home, Catalog, Search, Card, and Collections
        var cartoon = new Movie { Id = Guid.NewGuid(), Name = "Paddington", OfficialRating = "6+", DateCreated = DateTime.UtcNow };
        var thriller = new Movie { Id = Guid.NewGuid(), Name = "Deadpool", OfficialRating = "18+", DateCreated = DateTime.UtcNow };
        var tagged = new Movie { Id = Guid.NewGuid(), Name = "Spooky Tale", OfficialRating = "6+", Tags = ["Horror"], DateCreated = DateTime.UtcNow };
        var unrated = new Movie { Id = Guid.NewGuid(), Name = "Unknown Indie", DateCreated = DateTime.UtcNow };
        var mixedCol = new BoxSet
        {
            Id = Guid.NewGuid(),
            Name = "Family & Adult Mix",
            LinkedChildren = [new LinkedChild { ItemId = cartoon.Id }, new LinkedChild { ItemId = thriller.Id }],
            DateCreated = DateTime.UtcNow,
        };
        var adultCol = new BoxSet
        {
            Id = Guid.NewGuid(),
            Name = "Adult Only Saga",
            LinkedChildren = [new LinkedChild { ItemId = thriller.Id }],
            DateCreated = DateTime.UtcNow,
        };

        foreach (var item in new BaseItem[] { cartoon, thriller, tagged, unrated, mixedCol, adultCol })
        {
            context.Manager.Setup(m => m.GetItemById(item.Id)).Returns(item);
        }

        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                var all = new BaseItem[] { cartoon, thriller, tagged, unrated, mixedCol, adultCol };
                if (q.ItemIds is { Length: > 0 })
                {
                    return all.Where(i => q.ItemIds.Contains(i.Id)).ToList();
                }

                if (q.IncludeItemTypes is { Length: > 0 })
                {
                    return all.Where(i =>
                        (i is Movie && q.IncludeItemTypes.Contains(BaseItemKind.Movie))
                        || (i is BoxSet && q.IncludeItemTypes.Contains(BaseItemKind.BoxSet))).ToList();
                }

                return all.ToList();
            });

        // Direct Card access blocked for thriller, tagged, unrated, and adult-only collection
        Assert.NotNull(service.GetCard(kid, cartoon.Id));
        Assert.Null(service.GetCard(kid, thriller.Id));
        Assert.Null(service.GetCard(kid, tagged.Id));
        Assert.Null(service.GetCard(kid, unrated.Id));
        Assert.Null(service.GetCard(kid, adultCol.Id));

        // Mixed collection card keeps ONLY the allowed cartoon and strips the 18+ thriller
        var mixedCard = service.GetCard(kid, mixedCol.Id);
        Assert.NotNull(mixedCard);
        Assert.Single(mixedCard!.Items!);
        Assert.Equal("Paddington", mixedCard.Items![0].Title);

        // Home, Catalog, and Search only expose allowed content for kid, while admin sees everything
        var kidHome = service.GetHome(kid, limit: 20);
        Assert.Single(kidHome.Shelves.LatestMovies);
        Assert.Equal("Paddington", kidHome.Shelves.LatestMovies[0].Title);
        Assert.Single(kidHome.Shelves.Collections);
        Assert.Equal("Family & Adult Mix", kidHome.Shelves.Collections[0].Title);

        var kidCatalog = service.GetCatalog(kid, "movies", 0, 20, "recent")!;
        Assert.Equal(1, kidCatalog.Total);

        var kidSearch = service.Search(kid, "Deadpool", 10);
        Assert.Empty(kidSearch.Movies);

        var adminCatalog = service.GetCatalog(admin, "movies", 0, 20, "recent")!;
        Assert.Equal(4, adminCatalog.Total);
    }

    [Fact]
    public void GetQbitConfig_AutoMapsClientPath_AndBlocksKidsProfiles()
    {
        using var context = new CompanionTestContext();
        context.Config.TvQbitUrl = "http://192.168.1.127:8080";
        context.Config.TvQbitApiKey = "secret-key";
        context.Config.TvQbitDownloadPath = "/media/downloads/movies";
        context.Config.TvQbitClientPath = string.Empty;
        context.Config.TvQbitSaveMode = "folders";
        context.Config.TvQbitMoviePath = "/media/movies";
        context.Config.TvQbitAnimationPath = "/media/animation";
        context.Config.TvQbitSeriesPath = "/media/shows";
        context.Config.TvQbitMovieTemplate = "({year}) {original_title}";
        context.Config.TvQbitSeriesTemplate = "({year}) {original_title}";
        context.Config.TvQbitAskFolder = true;
        context.Config.TvPathMappings =
        [
            new TvPathMapping { ServerPrefix = "/media", ClientPrefix = "smb://nas/Media" },
        ];

        var admin = CreateUser("Admin", isAdmin: true);
        var kid = CreateUser("Masha", isAdmin: false);
        kid.MaxParentalRatingScore = 6;
        var (service, _, _, _, _, _, _) = CreateHarness(context, admin);

        var statusAdmin = service.GetStatus(admin);
        Assert.True(statusAdmin.QbitConfigured);
        var cfgAdmin = service.GetQbitConfig(admin);
        Assert.True(cfgAdmin.Configured);
        Assert.Equal("http://192.168.1.127:8080", cfgAdmin.Url);
        Assert.Equal("secret-key", cfgAdmin.ApiKey);
        Assert.Equal("/media/downloads/movies", cfgAdmin.DownloadPath);
        Assert.Equal("smb://nas/Media/downloads/movies", cfgAdmin.ClientPath);
        Assert.Equal("folders", cfgAdmin.SaveMode);
        Assert.Equal("/media/movies", cfgAdmin.MoviePath);
        Assert.Equal("/media/animation", cfgAdmin.AnimationPath);
        Assert.Equal("/media/shows", cfgAdmin.SeriesPath);
        Assert.Equal("({year}) {original_title}", cfgAdmin.MovieTemplate);
        Assert.Equal("({year}) {original_title}", cfgAdmin.SeriesTemplate);
        Assert.True(cfgAdmin.AskFolder);
        Assert.NotNull(cfgAdmin.PathMappings);
        Assert.Single(cfgAdmin.PathMappings!);
        Assert.Equal("/media", cfgAdmin.PathMappings![0].ServerPrefix);

        var statusKid = service.GetStatus(kid);
        Assert.False(statusKid.QbitConfigured);
        var cfgKid = service.GetQbitConfig(kid);
        Assert.False(cfgKid.Configured);
        Assert.Null(cfgKid.Url);
        Assert.Null(cfgKid.ApiKey);
        Assert.Null(cfgKid.PathMappings);
    }

    [Fact]
    public void CatalogYearAscDescAndDirectionalSortsOrderItemsCorrectly()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var mOld = new Movie { Id = Guid.NewGuid(), Name = "Metropolis", ProductionYear = 1927, CommunityRating = 8.3f, DateCreated = new DateTime(2025, 3, 1) };
        var mMid = new Movie { Id = Guid.NewGuid(), Name = "Princess Mononoke", ProductionYear = 1997, CommunityRating = 8.4f, DateCreated = new DateTime(2025, 1, 1) };
        var mNew = new Movie { Id = Guid.NewGuid(), Name = "Dune: Part Two", ProductionYear = 2024, CommunityRating = 8.5f, DateCreated = new DateTime(2025, 4, 1) };
        var mNoYear = new Movie { Id = Guid.NewGuid(), Name = "Unknown Era", ProductionYear = null, CommunityRating = null, DateCreated = new DateTime(2025, 2, 1) };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([mMid, mNoYear, mNew, mOld]);

        var yearAsc = service.GetCatalog(user, "movies", sort: "year_asc")!;
        Assert.Equal(["Metropolis", "Princess Mononoke", "Dune: Part Two", "Unknown Era"], yearAsc.Items.Select(i => i.Title).ToArray());

        var yearDesc = service.GetCatalog(user, "movies", sort: "year_desc")!;
        Assert.Equal(["Dune: Part Two", "Princess Mononoke", "Metropolis", "Unknown Era"], yearDesc.Items.Select(i => i.Title).ToArray());

        var titleDesc = service.GetCatalog(user, "movies", sort: "title_desc")!;
        Assert.Equal(["Unknown Era", "Princess Mononoke", "Metropolis", "Dune: Part Two"], titleDesc.Items.Select(i => i.Title).ToArray());

        var ratingAsc = service.GetCatalog(user, "movies", sort: "rating_asc")!;
        Assert.Equal(["Metropolis", "Princess Mononoke", "Dune: Part Two", "Unknown Era"], ratingAsc.Items.Select(i => i.Title).ToArray());

        var recentAsc = service.GetCatalog(user, "movies", sort: "recent_asc")!;
        Assert.Equal(["Princess Mononoke", "Unknown Era", "Metropolis", "Dune: Part Two"], recentAsc.Items.Select(i => i.Title).ToArray());
    }

    [Fact]
    public void HomePopulatesNextUpOrderedByMostRecentWatchAndStripsCollectionSuffixes()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, userData, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        // Series A: S01E01 watched earlier -> S01E02 should be NextUp (2nd)
        var seriesA = new Series { Id = Guid.NewGuid(), Name = "Andor" };
        var a1 = new Episode { Id = Guid.NewGuid(), Name = "Kassa", SeriesId = seriesA.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var a2 = new Episode { Id = Guid.NewGuid(), Name = "That Would Be Me", SeriesId = seriesA.Id, ParentIndexNumber = 1, IndexNumber = 2 };

        // Series B: S01E01 watched most recently -> S02E01 crosses season boundary -> NextUp (1st)
        var seriesB = new Series { Id = Guid.NewGuid(), Name = "Severance" };
        var b1 = new Episode { Id = Guid.NewGuid(), Name = "Good News About Hell", SeriesId = seriesB.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var b2 = new Episode { Id = Guid.NewGuid(), Name = "Hello, Ms. Cobel", SeriesId = seriesB.Id, ParentIndexNumber = 2, IndexNumber = 1 };

        // Series C: S01E01 watched, S01E02 in Continue Watching -> excluded from NextUp
        var seriesC = new Series { Id = Guid.NewGuid(), Name = "Silo" };
        var c1 = new Episode { Id = Guid.NewGuid(), Name = "Freedom Day", SeriesId = seriesC.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var c2 = new Episode { Id = Guid.NewGuid(), Name = "Holston's Pick", SeriesId = seriesC.Id, ParentIndexNumber = 1, IndexNumber = 2 };
        var c3 = new Episode { Id = Guid.NewGuid(), Name = "Machines", SeriesId = seriesC.Id, ParentIndexNumber = 1, IndexNumber = 3 };

        // Series D: never watched -> excluded from NextUp
        var seriesD = new Series { Id = Guid.NewGuid(), Name = "Unstarted" };
        var d1 = new Episode { Id = Guid.NewGuid(), Name = "Pilot", SeriesId = seriesD.Id, ParentIndexNumber = 1, IndexNumber = 1 };

        var colRu = new BoxSet { Id = Guid.NewGuid(), Name = "Ип Ман (Коллекция)", DateCreated = new DateTime(2026, 2, 1) };
        var colEn = new BoxSet { Id = Guid.NewGuid(), Name = "The Matrix Collection", DateCreated = new DateTime(2026, 1, 1) };
        var colKeep = new BoxSet { Id = Guid.NewGuid(), Name = "Властелин Колец (Гоблин)", DateCreated = new DateTime(2025, 12, 1) };

        context.Manager.Setup(m => m.GetItemById(seriesA.Id)).Returns(seriesA);
        context.Manager.Setup(m => m.GetItemById(seriesB.Id)).Returns(seriesB);
        context.Manager.Setup(m => m.GetItemById(seriesC.Id)).Returns(seriesC);
        context.Manager.Setup(m => m.GetItemById(seriesD.Id)).Returns(seriesD);

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IsResumable == true)))
            .Returns([c2]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IsResumable != true && q.IncludeItemTypes.Contains(BaseItemKind.Episode))))
            .Returns([a1, a2, b1, b2, c1, c2, c3, d1]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Series))))
            .Returns([seriesA, seriesB, seriesC, seriesD]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.BoxSet))))
            .Returns([colRu, colEn, colKeep]);

        userData.Setup(u => u.GetUserData(user, a1)).Returns(new UserItemData { Key = "a1", Played = true, LastPlayedDate = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc) });
        userData.Setup(u => u.GetUserData(user, a2)).Returns(new UserItemData { Key = "a2", Played = false });
        userData.Setup(u => u.GetUserData(user, b1)).Returns(new UserItemData { Key = "b1", Played = true, LastPlayedDate = new DateTime(2026, 2, 5, 18, 0, 0, DateTimeKind.Utc) });
        userData.Setup(u => u.GetUserData(user, b2)).Returns(new UserItemData { Key = "b2", Played = false });
        userData.Setup(u => u.GetUserData(user, c1)).Returns(new UserItemData { Key = "c1", Played = true, LastPlayedDate = new DateTime(2026, 2, 6, 12, 0, 0, DateTimeKind.Utc) });
        userData.Setup(u => u.GetUserData(user, c2)).Returns(new UserItemData { Key = "c2", Played = false, PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks, LastPlayedDate = new DateTime(2026, 2, 6, 13, 0, 0, DateTimeKind.Utc) });
        userData.Setup(u => u.GetUserData(user, c3)).Returns(new UserItemData { Key = "c3", Played = false });
        userData.Setup(u => u.GetUserData(user, d1)).Returns(new UserItemData { Key = "d1", Played = false });

        var home = service.GetHome(user, limit: 20);
        Assert.Equal([c2.Id.ToString("N")], home.Shelves.ContinueWatching.Select(i => i.Id).ToArray());
        Assert.Equal([b2.Id.ToString("N"), a2.Id.ToString("N")], home.Shelves.NextUp.Select(i => i.Id).ToArray());
        Assert.Equal("Severance · S02E01", home.Shelves.NextUp[0].Subtitle);
        Assert.Equal("Andor · S01E02", home.Shelves.NextUp[1].Subtitle);

        // Verify snake_case JSON property name "next_up"
        var json = JsonSerializer.Serialize(home);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("shelves").TryGetProperty("next_up", out var nextUpProp));
        Assert.Equal(2, nextUpProp.GetArrayLength());

        // Collection display titles strip "(Коллекция)" and "Collection" while preserving other parentheticals
        Assert.Equal(["Ип Ман", "The Matrix", "Властелин Колец (Гоблин)"], home.Shelves.Collections.Select(c => c.Title).ToArray());
        var colCatalog = service.GetCatalog(user, "collections", sort: "title")!;
        Assert.Equal(["The Matrix", "Властелин Колец (Гоблин)", "Ип Ман"], colCatalog.Items.Select(c => c.Title).ToArray());
    }

    [Fact]
    public void ArtistsCatalogReturnsOnlyAlbumArtistsAndExcludesTrackOnlyGuests()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var daftPunk = new MusicArtist { Id = Guid.NewGuid(), Name = "Daft Punk" };
        var pinkFloyd = new MusicArtist { Id = Guid.NewGuid(), Name = "Pink Floyd" };
        var guestVocalist = new MusicArtist { Id = Guid.NewGuid(), Name = "Pharrell Williams" };
        var trackOnlyGuest = new MusicArtist { Id = Guid.NewGuid(), Name = "Clare Torry" };

        var ram = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Random Access Memories",
            ParentId = daftPunk.Id,
            AlbumArtists = ["Daft Punk"],
            Artists = ["Daft Punk", "Pharrell Williams"],
            ProductionYear = 2013,
        };
        var discovery = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Discovery",
            ParentId = daftPunk.Id,
            AlbumArtists = ["Daft Punk"],
            ProductionYear = 2001,
        };
        var dsotm = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "The Dark Side of the Moon",
            ParentId = pinkFloyd.Id,
            AlbumArtists = ["Pink Floyd"],
            Artists = ["Pink Floyd", "Clare Torry"],
            ProductionYear = 1973,
        };

        context.Manager.Setup(m => m.GetItemById(daftPunk.Id)).Returns(daftPunk);
        context.Manager.Setup(m => m.GetItemById(guestVocalist.Id)).Returns(guestVocalist);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.MusicArtist))))
            .Returns([daftPunk, pinkFloyd, guestVocalist, trackOnlyGuest]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))))
            .Returns([ram, discovery, dsotm]);

        var artistsCatalog = service.GetCatalog(user, "artists", sort: "title")!;
        Assert.Equal(2, artistsCatalog.Total);
        Assert.Equal(["Daft Punk", "Pink Floyd"], artistsCatalog.Items.Select(a => a.Title).ToArray());
        Assert.Equal([2, 1], artistsCatalog.Items.Select(a => a.ItemCount).ToArray());

        // Guest vocalist listed only in album.Artists (not AlbumArtists) gets no albums as Album Artist
        var guestCard = service.GetCard(user, guestVocalist.Id)!;
        Assert.Empty(guestCard.Albums!);

        var daftCard = service.GetCard(user, daftPunk.Id)!;
        Assert.Equal(["Random Access Memories", "Discovery"], daftCard.Albums!.Select(a => a.Title).ToArray());
    }

    [Fact]
    public void CacheServesHomeCatalogCardAndSearchFromMemoryAndInvalidatesOnEvents()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, userData, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Матрица",
            OriginalTitle = "The Matrix",
            ProductionYear = 1999,
            DateCreated = new DateTime(2025, 1, 1),
        };
        var person = new Person { Id = Guid.NewGuid(), Name = "Киану Ривз" };

        var movieQueryCount = 0;
        var personSearchTerms = new List<string?>();
        var mediaSearchTerms = new List<string?>();
        var cardLookupCount = 0;

        context.Manager.Setup(m => m.GetItemById(movie.Id))
            .Returns(() =>
            {
                cardLookupCount++;
                return movie;
            });

        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (q.IncludeItemTypes.Contains(BaseItemKind.Person))
                {
                    personSearchTerms.Add(q.SearchTerm);
                    Assert.True(q.Limit is > 0);
                    return [person];
                }

                if (!string.IsNullOrEmpty(q.SearchTerm))
                {
                    mediaSearchTerms.Add(q.SearchTerm);
                    Assert.True(q.Limit is > 0);
                    return [movie];
                }

                if (q.IncludeItemTypes.Length == 1 && q.IncludeItemTypes[0] == BaseItemKind.Movie)
                {
                    movieQueryCount++;
                    return [movie];
                }

                return [];
            });

        // First GetHome + GetCurrentRevision (which calls GetHome(user, 20)) -> only ONE movie query!
        var home1 = service.GetHome(user, limit: 20);
        var rev = service.GetCurrentRevision(user);
        Assert.Equal(home1.Revision, rev);
        Assert.Equal(1, movieQueryCount);

        // Catalog hits cache on second call
        _ = service.GetCatalog(user, "movies", sort: "year_asc");
        Assert.Equal(2, movieQueryCount);
        _ = service.GetCatalog(user, "movies", sort: "year_asc");
        Assert.Equal(2, movieQueryCount);

        // Card hits cache on second call
        _ = service.GetCard(user, movie.Id);
        Assert.Equal(1, cardLookupCount);
        _ = service.GetCard(user, movie.Id);
        Assert.Equal(1, cardLookupCount);

        // Search uses SearchTerm + Limit and hits cache on second call
        var s1 = service.Search(user, "matrix", limit: 20);
        Assert.Single(s1.Movies);
        Assert.Single(mediaSearchTerms);
        Assert.Equal("matrix", mediaSearchTerms[0]);
        Assert.Single(personSearchTerms);
        Assert.Equal("matrix", personSearchTerms[0]);

        var s2 = service.Search(user, "matrix", limit: 20);
        Assert.Single(s2.Movies);
        Assert.Single(mediaSearchTerms);
        Assert.Single(personSearchTerms);

        // Library event invalidates cache
        context.Manager.Raise(m => m.ItemUpdated += null, context.Manager.Object, new ItemChangeEventArgs { Item = movie });
        _ = service.GetCatalog(user, "movies", sort: "year_asc");
        Assert.Equal(3, movieQueryCount);

        // UserDataSaved event invalidates per-user cache
        userData.Raise(u => u.UserDataSaved += null, userData.Object, new UserDataSaveEventArgs { UserId = user.Id });
        _ = service.GetCard(user, movie.Id);
        Assert.Equal(2, cardLookupCount);
    }

    [Fact]
    public void SummaryItemsIncludeTruncatedPlotAndFullGenresWhileCardKeepsFullOverview()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var longOverview = string.Join(' ', Enumerable.Repeat("Аситака отправляется в опасное путешествие на запад.", 10));
        Assert.True(longOverview.Length > 350);

        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Принцесса Мононоке",
            ProductionYear = 1997,
            Overview = longOverview,
            Genres = ["Приключения", "Фэнтези", "Мультфильм", "Боевик", "Драма"],
            DateCreated = new DateTime(2025, 1, 1),
        };

        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([movie]);

        var home = service.GetHome(user, limit: 20);
        var summary = Assert.Single(home.Shelves.LatestMovies);
        Assert.NotNull(summary.Plot);
        Assert.EndsWith("…", summary.Plot);
        Assert.True(summary.Plot!.Length <= 301);
        Assert.Equal(["Приключения", "Фэнтези", "Мультфильм", "Боевик", "Драма"], summary.Genres);

        var catalog = service.GetCatalog(user, "movies", sort: "year_asc")!;
        var catItem = Assert.Single(catalog.Items);
        Assert.Equal(summary.Plot, catItem.Plot);
        Assert.Equal(["Приключения", "Фэнтези", "Мультфильм", "Боевик", "Драма"], catItem.Genres);

        // Card keeps FULL untruncated overview and ALL genres
        var card = service.GetCard(user, movie.Id)!;
        Assert.Equal(longOverview, card.Plot);
        Assert.Equal(["Приключения", "Фэнтези", "Мультфильм", "Боевик", "Драма"], card.Genres);
    }

    [Fact]
    public void YearSortOrdersByFullPremiereDateChronologicallyWithinSameYear()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var febMovie = new Movie { Id = Guid.NewGuid(), Name = "Zebra", ProductionYear = 2024, PremiereDate = new DateTime(2024, 2, 15, 0, 0, 0, DateTimeKind.Utc) };
        var novMovie = new Movie { Id = Guid.NewGuid(), Name = "Alpha", ProductionYear = 2024, PremiereDate = new DateTime(2024, 11, 20, 0, 0, 0, DateTimeKind.Utc) };
        var yearOnly = new Movie { Id = Guid.NewGuid(), Name = "Middle", ProductionYear = 2023 };
        var undated = new Movie { Id = Guid.NewGuid(), Name = "No Date" };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([novMovie, undated, febMovie, yearOnly]);

        var asc = service.GetCatalog(user, "movies", sort: "year_asc")!;
        Assert.Equal(["Middle", "Zebra", "Alpha", "No Date"], asc.Items.Select(i => i.Title).ToArray());

        var desc = service.GetCatalog(user, "movies", sort: "year_desc")!;
        Assert.Equal(["Alpha", "Zebra", "Middle", "No Date"], desc.Items.Select(i => i.Title).ToArray());

        var yearAlias = service.GetCatalog(user, "movies", sort: "year")!;
        Assert.Equal(["Alpha", "Zebra", "Middle", "No Date"], yearAlias.Items.Select(i => i.Title).ToArray());
    }

    [Fact]
    public void CatalogLimitZeroReturnsFullLibraryUpTo10000AndCachesTechnicalInfoAcrossSorts()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, mediaSources, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var movies = Enumerable.Range(1, 250)
            .Select(i => new Movie
            {
                Id = Guid.NewGuid(),
                Name = $"Movie {i:D3}",
                ProductionYear = 2000 + (i % 25),
                DateLastSaved = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            })
            .Cast<BaseItem>()
            .ToList();

        var streamCalls = 0;
        mediaSources.Setup(m => m.GetMediaStreams(It.IsAny<Guid>()))
            .Returns(() =>
            {
                streamCalls++;
                return [];
            });

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns(movies);

        var fullAsc = service.GetCatalog(user, "movies", limit: 0, sort: "year_asc")!;
        Assert.Equal(250, fullAsc.Total);
        Assert.Equal(250, fullAsc.Items.Count);
        Assert.Equal(10000, fullAsc.Limit);
        Assert.Equal(250, streamCalls);

        // Different sort reuses cached TvTechnicalInfo without calling GetMediaStreams again
        var fullDesc = service.GetCatalog(user, "movies", limit: 0, sort: "year_desc")!;
        Assert.Equal(250, fullDesc.Items.Count);
        Assert.Equal(250, streamCalls);
        Assert.Equal(TimeSpan.FromMinutes(30), TvCatalogService.CacheTtl);
    }

    [Fact]
    public async Task QbitStreamServesValidVideoWithRangeProcessingAndConcurrentWriterAccess()
    {
        using var context = new CompanionTestContext();
        var qbitMoviesDir = Path.Combine(context.Root, "qbit-movies");
        var libSeriesDir = Path.Combine(context.Root, "library-series");
        Directory.CreateDirectory(qbitMoviesDir);
        Directory.CreateDirectory(libSeriesDir);

        context.Config.TvQbitMoviePath = qbitMoviesDir;
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new() { Name = "Сериалы", Locations = [libSeriesDir] },
        });

        var qbitVideoPath = Path.Combine(qbitMoviesDir, "Street Fighter (2026).mkv");
        var libVideoPath = Path.Combine(libSeriesDir, "Episode01.mp4");
        var payload = "MATROSKA-LIVE-DOWNLOAD-CHUNK"u8.ToArray();
        await File.WriteAllBytesAsync(libVideoPath, "MP4-DATA"u8.ToArray());

        var user = CreateUser();
        var (_, controller, _, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        // Simulate qBittorrent holding the file open for writing while Kodi reads via HTTP range stream.
        using (var writer = new FileStream(
            qbitVideoPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete))
        {
            await writer.WriteAsync(payload);
            await writer.FlushAsync();

            var result = await controller.StreamQbitFile(qbitVideoPath);
            var fileResult = Assert.IsType<FileStreamResult>(result);
            using (fileResult.FileStream)
            {
                Assert.True(fileResult.EnableRangeProcessing);
                Assert.Equal("video/x-matroska", fileResult.ContentType);

                var buffer = new byte[payload.Length];
                var read = await fileResult.FileStream.ReadAsync(buffer);
                Assert.Equal(payload.Length, read);
                Assert.Equal(payload, buffer);
            }
        }

        // Also allow streaming video files from configured Jellyfin library Locations roots.
        var libResult = await controller.StreamQbitFile(libVideoPath);
        var libFileResult = Assert.IsType<FileStreamResult>(libResult);
        using (libFileResult.FileStream)
        {
            Assert.True(libFileResult.EnableRangeProcessing);
            Assert.Equal("video/mp4", libFileResult.ContentType);
        }
    }

    [Fact]
    public async Task QbitStreamRejectsTraversalOutsideRootsKidsAndNonVideoExtensions()
    {
        using var context = new CompanionTestContext();
        var qbitMoviesDir = Path.Combine(context.Root, "qbit-movies");
        var siblingDir = Path.Combine(context.Root, "qbit-movies-evil");
        var outsideDir = Path.Combine(context.Root, "outside");
        Directory.CreateDirectory(qbitMoviesDir);
        Directory.CreateDirectory(siblingDir);
        Directory.CreateDirectory(outsideDir);

        context.Config.TvQbitMoviePath = qbitMoviesDir;
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>());

        var validVideo = Path.Combine(qbitMoviesDir, "valid.mkv");
        var nonVideo = Path.Combine(qbitMoviesDir, "notes.txt");
        var siblingVideo = Path.Combine(siblingDir, "escape.mkv");
        var outsideVideo = Path.Combine(outsideDir, "secret.mkv");
        var missingVideo = Path.Combine(qbitMoviesDir, "missing.mkv");

        await File.WriteAllBytesAsync(validVideo, [1, 2, 3]);
        await File.WriteAllTextAsync(nonVideo, "not a video");
        await File.WriteAllBytesAsync(siblingVideo, [1, 2, 3]);
        await File.WriteAllBytesAsync(outsideVideo, [1, 2, 3]);

        var adult = CreateUser("Adult");
        var (_, adultController, _, _, _, adultHub, _) = CreateHarness(context, adult);
        using var _adultHub = adultHub;

        // Path traversal ("..") returns 403
        var traversalPath = Path.Combine(qbitMoviesDir, "..", "outside", "secret.mkv");
        var traversalResult = Assert.IsType<ObjectResult>(await adultController.StreamQbitFile(traversalPath));
        Assert.Equal(StatusCodes.Status403Forbidden, traversalResult.StatusCode);

        // Sibling prefix bypass ("qbit-movies-evil") returns 403
        var siblingResult = Assert.IsType<ObjectResult>(await adultController.StreamQbitFile(siblingVideo));
        Assert.Equal(StatusCodes.Status403Forbidden, siblingResult.StatusCode);

        // Arbitrary path outside allowed roots returns 403
        var outsideResult = Assert.IsType<ObjectResult>(await adultController.StreamQbitFile(outsideVideo));
        Assert.Equal(StatusCodes.Status403Forbidden, outsideResult.StatusCode);

        // Non-video extension inside allowed root returns 403
        var nonVideoResult = Assert.IsType<ObjectResult>(await adultController.StreamQbitFile(nonVideo));
        Assert.Equal(StatusCodes.Status403Forbidden, nonVideoResult.StatusCode);

        // Missing valid video inside allowed root returns 404
        var missingResult = Assert.IsType<ObjectResult>(await adultController.StreamQbitFile(missingVideo));
        Assert.Equal(StatusCodes.Status404NotFound, missingResult.StatusCode);

        // Empty/whitespace path returns 400
        var emptyResult = Assert.IsType<ObjectResult>(await adultController.StreamQbitFile("   "));
        Assert.Equal(StatusCodes.Status400BadRequest, emptyResult.StatusCode);

        // Kids profile returns 403 even for a valid video inside allowed root
        var kid = CreateUser("Kid");
        kid.MaxParentalRatingScore = 6;
        var (_, kidController, _, _, _, kidHub, _) = CreateHarness(context, kid);
        using var _kidHub = kidHub;

        var kidResult = Assert.IsType<ObjectResult>(await kidController.StreamQbitFile(validVideo));
        Assert.Equal(StatusCodes.Status403Forbidden, kidResult.StatusCode);
    }

    [Fact]
    public async Task SummaryExposesSyncMetadataBoxSetItemIdsAndOptionalTrackPlayback()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, controller, userData, _, _, eventHub, _) = CreateHarness(context, user);
        using var _hub = eventHub;

        var movieId = Guid.NewGuid();
        var movie = new Movie
        {
            Id = movieId,
            Name = "Интерстеллар",
            ForcedSortName = "interstellar",
            ProductionYear = 2014,
            PremiereDate = new DateTime(2014, 11, 5, 0, 0, 0, DateTimeKind.Utc),
            DateCreated = new DateTime(2026, 2, 10, 14, 30, 0, DateTimeKind.Utc),
            OfficialRating = "12+",
            Studios = ["Syncopy", "Paramount Pictures"],
            ProductionLocations = ["USA", "UK"],
            Tagline = "Следующий шаг человечества станет величайшим.",
            Genres = ["Фантастика", "Драма", "Приключения", "Триллер"],
        };
        movie.SetProviderId(MetadataProvider.Tmdb, "157336");
        movie.SetProviderId(MetadataProvider.Imdb, "tt0816692");
        movie.SetProviderId(MetadataProvider.Tvdb, "999111");

        userData.Setup(u => u.GetUserData(user, movie)).Returns(new UserItemData
        {
            Key = movieId.ToString("N"),
            Played = true,
            PlayCount = 3,
            LastPlayedDate = new DateTime(2026, 3, 1, 20, 15, 0, DateTimeKind.Utc),
        });

        var boxSet = new BoxSet
        {
            Id = Guid.NewGuid(),
            Name = "Кристофер Нолан (Коллекция)",
            LinkedChildren = [new LinkedChild { ItemId = movieId }],
        };

        var track = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Cornfield Chase",
            Album = "Interstellar OST",
            Artists = ["Hans Zimmer"],
            IndexNumber = 2,
            ParentIndexNumber = 1,
            RunTimeTicks = TimeSpan.FromSeconds(126).Ticks,
            Path = "/music/cornfield.flac",
        };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([movie]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.BoxSet))))
            .Returns([boxSet]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Audio))))
            .Returns([track]);

        var movieItem = Assert.Single(service.GetCatalog(user, "movies")!.Items);
        Assert.Equal("2014-11-05", movieItem.Premiered);
        Assert.Equal("2026-02-10 14:30:00", movieItem.DateAdded);
        Assert.Equal("2026-03-01 20:15:00", movieItem.LastPlayed);
        Assert.Equal(3, movieItem.PlayCount);
        Assert.Equal("12+", movieItem.Mpaa);
        Assert.Equal(["Syncopy", "Paramount Pictures"], movieItem.Studios);
        Assert.Equal(["USA", "UK"], movieItem.Countries);
        Assert.Equal("Следующий шаг человечества станет величайшим.", movieItem.Tagline);
        Assert.Equal("interstellar", movieItem.SortTitle);
        Assert.Equal("999111", movieItem.TvdbId);
        Assert.Equal(["Фантастика", "Драма", "Приключения", "Триллер"], movieItem.Genres);

        // Verify JSON serialization succeeds cleanly on both TvSummaryItem and TvCardResponse (no duplicate props)
        context.Manager.Setup(m => m.GetItemById(movieId)).Returns(movie);
        var cardJson = JsonSerializer.Serialize(service.GetCard(user, movieId));
        Assert.Contains("\"premiered\":\"2014-11-05\"", cardJson);
        Assert.Contains("\"tvdb_id\":\"999111\"", cardJson);

        var collectionItem = Assert.Single(service.GetCatalog(user, "collections")!.Items);
        Assert.Equal([movieId.ToString("N")], collectionItem.ItemIds);
        Assert.Equal(1, collectionItem.ItemCount);

        // Tracks catalog includes playback by default, and omits playback when include_playback=false
        var tracksWithPlayback = Assert.IsType<OkObjectResult>((await controller.GetCatalog("tracks")).Result);
        var trackWithPlayback = Assert.Single(Assert.IsType<TvCatalogResponse>(tracksWithPlayback.Value).Items);
        Assert.NotNull(trackWithPlayback.Playback);

        var tracksNoPlayback = Assert.IsType<OkObjectResult>((await controller.GetCatalog("tracks", includePlayback: false)).Result);
        var trackNoPlayback = Assert.Single(Assert.IsType<TvCatalogResponse>(tracksNoPlayback.Value).Items);
        Assert.Null(trackNoPlayback.Playback);
    }

    [Fact]
    public void CacheInvalidatesImmediatelyOnUserUpdatedAndPluginConfigurationUpdate()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser("Kid");
        BaseItem.LibraryManager = context.Manager.Object;

        var userData = new Mock<IUserDataManager>();
        var mediaSources = new Mock<IMediaSourceManager>();
        mediaSources.Setup(m => m.GetMediaStreams(It.IsAny<Guid>())).Returns([]);
        var providerManager = new Mock<IProviderManager>();
        var fileSystem = new Mock<IFileSystem>();
        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.SystemId).Returns("srv-99999");
        var artworkIndex = new ArtworkIndex(
            NullLogger<ArtworkIndex>.Instance,
            new Mock<IHttpClientFactory>().Object,
            context.Manager.Object);
        var resolver = new TvArtworkResolver(artworkIndex, null, context.Manager.Object);
        var userManager = new Mock<IUserManager>();

        using var service = new TvCatalogService(
            context.Manager.Object,
            userData.Object,
            mediaSources.Object,
            providerManager.Object,
            fileSystem.Object,
            appHost.Object,
            artworkIndex,
            resolver,
            NullLogger<TvCatalogService>.Instance,
            userManager: userManager.Object);

        CompanionPlugin.Catalog = service;

        var adultMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Deadpool",
            ProductionYear = 2016,
            OfficialRating = "18+",
        };
        var movieQueries = 0;
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns(() =>
            {
                movieQueries++;
                return [adultMovie];
            });

        // Initially unrestricted -> 1 movie cached
        Assert.Single(service.GetCatalog(user, "movies")!.Items);
        Assert.Equal(1, movieQueries);
        Assert.Single(service.GetCatalog(user, "movies")!.Items);
        Assert.Equal(1, movieQueries);

        // Admin restricts user to 6+ and OnUserUpdated fires -> cache invalidates immediately
        user.MaxParentalRatingScore = 6;
        userManager.Raise(u => u.OnUserUpdated += null, userManager.Object, new GenericEventArgs<User>(user));
        Assert.Empty(service.GetCatalog(user, "movies")!.Items);
        Assert.Equal(2, movieQueries);

        // Admin updates plugin configuration (e.g. TvPathMappings) -> cache invalidates immediately
        context.Plugin.UpdateConfiguration(context.Config);
        Assert.Empty(service.GetCatalog(user, "movies")!.Items);
        Assert.Equal(3, movieQueries);
    }

    [Fact]
    public void KidsRestrictionsGuardPlaybackMutationMusicEpisodesBoxSetAndUserScopedSse()
    {
        using var context = new CompanionTestContext();
        var adult = CreateUser("Adult", isAdmin: true);
        var kid = CreateUser("Kid");
        kid.MaxParentalRatingScore = 6;
        kid.Preferences.Add(new Preference(PreferenceKind.BlockedTags, "explicit"));

        var (service, _, userData, _, _, eventHub, _) = CreateHarness(context, kid);
        using var _hub = eventHub;

        var adultMovie = new Movie { Id = Guid.NewGuid(), Name = "Deadpool", OfficialRating = "18+", ProductionYear = 2016 };
        var kidsMovie = new Movie { Id = Guid.NewGuid(), Name = "Totoro", OfficialRating = "0+", ProductionYear = 1988 };
        var boxSet = new BoxSet
        {
            Id = Guid.NewGuid(),
            Name = "Mixed Collection",
            LinkedChildren = [new LinkedChild { ItemId = kidsMovie.Id }, new LinkedChild { ItemId = adultMovie.Id }],
        };

        var artist = new MusicArtist { Id = Guid.NewGuid(), Name = "Mixed Artist" };
        var cleanAlbum = new MusicAlbum { Id = Guid.NewGuid(), Name = "Lullabies", ProductionYear = 2020, Genres = ["Kids"], ParentId = artist.Id, AlbumArtists = ["Mixed Artist"] };
        var explicitAlbum = new MusicAlbum { Id = Guid.NewGuid(), Name = "Parental Advisory", ProductionYear = 2021, Genres = ["ExplicitRap"], Tags = ["explicit"], ParentId = artist.Id, AlbumArtists = ["Mixed Artist"] };
        var cleanTrack = new Audio { Id = Guid.NewGuid(), Name = "Clean Song", ParentId = cleanAlbum.Id, IndexNumber = 1, Path = "/m/1.flac" };
        var explicitTrack = new Audio { Id = Guid.NewGuid(), Name = "Explicit Song", ParentId = cleanAlbum.Id, IndexNumber = 2, Tags = ["explicit"], Path = "/m/2.flac" };
        var explicitPlaylist = new TestPlaylist([explicitTrack]) { Id = Guid.NewGuid(), Name = "Explicit Mix", Tags = ["explicit"] };

        var series = new Series { Id = Guid.NewGuid(), Name = "Family Show", OfficialRating = "6+" };
        var season = new Season { Id = Guid.NewGuid(), Name = "Season 1", SeriesId = series.Id, IndexNumber = 1 };
        var safeEp = new Episode { Id = Guid.NewGuid(), Name = "Safe Ep", SeriesId = series.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 1, OfficialRating = "6+" };
        var adultEp = new Episode { Id = Guid.NewGuid(), Name = "Adult Ep", SeriesId = series.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 2, OfficialRating = "18+" };

        var adultActor = new Person { Id = Guid.NewGuid(), Name = "Adult Only Actor" };

        context.Manager.Setup(m => m.GetItemById(adultMovie.Id)).Returns(adultMovie);
        context.Manager.Setup(m => m.GetItemById(kidsMovie.Id)).Returns(kidsMovie);
        context.Manager.Setup(m => m.GetItemById(boxSet.Id)).Returns(boxSet);
        context.Manager.Setup(m => m.GetItemById(artist.Id)).Returns(artist);
        context.Manager.Setup(m => m.GetItemById(cleanAlbum.Id)).Returns(cleanAlbum);
        context.Manager.Setup(m => m.GetItemById(series.Id)).Returns(series);
        context.Manager.Setup(m => m.GetItemById(season.Id)).Returns(season);

        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (q.IncludeItemTypes.Contains(BaseItemKind.Person))
                {
                    return [adultActor];
                }

                if (q.PersonIds is { Length: > 0 } && q.PersonIds.Contains(adultActor.Id))
                {
                    return [adultMovie];
                }

                var list = new List<BaseItem>();
                if (q.IncludeItemTypes.Contains(BaseItemKind.Movie)) list.AddRange([adultMovie, kidsMovie]);
                if (q.IncludeItemTypes.Contains(BaseItemKind.BoxSet)) list.Add(boxSet);
                if (q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum)) list.AddRange([cleanAlbum, explicitAlbum]);
                if (q.IncludeItemTypes.Contains(BaseItemKind.Audio)) list.AddRange([cleanTrack, explicitTrack]);
                if (q.IncludeItemTypes.Contains(BaseItemKind.Playlist)) list.Add(explicitPlaylist);
                if (q.IncludeItemTypes.Contains(BaseItemKind.Series)) list.Add(series);
                if (q.IncludeItemTypes.Contains(BaseItemKind.Season)) list.Add(season);
                if (q.IncludeItemTypes.Contains(BaseItemKind.Episode)) list.AddRange([safeEp, adultEp]);
                return list;
            });

        // 1. ReportPlayback & UpdateUserData reject restricted 18+ movie for kids
        var (_, pbCode, _) = service.ReportPlayback(kid, new TvPlaybackReportRequest { ItemId = adultMovie.Id.ToString("N"), Event = "start", PositionSeconds = 60, RuntimeSeconds = 6000 }, CancellationToken.None);
        Assert.Equal(404, pbCode);
        var (_, udCode, _) = service.UpdateUserData(kid, adultMovie.Id, new TvUserDataUpdateRequest { Favorite = true }, CancellationToken.None);
        Assert.Equal(404, udCode);
        userData.Verify(u => u.SaveUserData(kid, adultMovie, It.IsAny<UserItemData>(), It.IsAny<UserDataSaveReason>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. Home, music facets, artist card, and album card exclude explicit-tagged music & playlists
        var home = service.GetHome(kid);
        Assert.Equal(["Lullabies"], home.Shelves.LatestAlbums.Select(a => a.Title).ToArray());
        Assert.Empty(home.Shelves.Playlists);
        Assert.Equal(["Kids"], service.GetCatalog(kid, "music_genres")!.Items.Select(g => g.Title).ToArray());
        Assert.Equal(["2020"], service.GetCatalog(kid, "music_years")!.Items.Select(y => y.Title).ToArray());
        Assert.Equal(["Lullabies"], service.GetCard(kid, artist.Id)!.Albums!.Select(a => a.Title).ToArray());
        Assert.Equal(["Clean Song"], service.GetCard(kid, cleanAlbum.Id)!.Tracks!.Select(t => t.Title).ToArray());

        // 3. Series card Seasons count & NextEpisode exclude 18+ episode
        userData.Setup(u => u.GetUserData(kid, safeEp)).Returns(new UserItemData { Key = safeEp.Id.ToString("N"), Played = true });
        var seriesCard = service.GetCard(kid, series.Id)!;
        Assert.Equal(1, Assert.Single(seriesCard.Seasons!).EpisodeCount);
        Assert.Null(seriesCard.NextEpisode);

        // 4. BoxSet ItemIds excludes 18+ child ID for kids
        var colItem = Assert.Single(service.GetCatalog(kid, "collections")!.Items);
        Assert.Equal([kidsMovie.Id.ToString("N")], colItem.ItemIds);

        // 5. Search People hides actors with zero allowed titles for kids
        Assert.Empty(service.Search(kid, "Adult Only").People);

        // 6. SSE playback_changed is scoped to owning user (never leaks adult's playback to kids subscriber)
        using var adultSub = eventHub.Subscribe(adult.Id);
        using var kidSub = eventHub.Subscribe(kid.Id);
        var (_, adultPbCode, _) = service.ReportPlayback(adult, new TvPlaybackReportRequest { ItemId = adultMovie.Id.ToString("N"), Event = "progress", PositionSeconds = 120, RuntimeSeconds = 6000 }, CancellationToken.None);
        Assert.Equal(200, adultPbCode);
        Assert.True(adultSub.Reader.TryRead(out var adultEv));
        Assert.Equal("playback_changed", adultEv!.Kind);
        Assert.False(kidSub.Reader.TryRead(out _));

        // Global library_changed still reaches both subscribers
        eventHub.Publish("library_changed", "video", kidsMovie.Id);
        Assert.True(adultSub.Reader.TryRead(out _));
        Assert.True(kidSub.Reader.TryRead(out _));
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public async Task QbitStreamAllowsDynamicQbitSaveTempAndCategoryPathsWithApiKeyAndCookieAuth()
    {
        using var context = new CompanionTestContext();
        var qbitDefaultDir = Path.Combine(context.Root, "qbit-default");
        var qbitTempDir = Path.Combine(context.Root, "qbit-temp");
        var qbitCategoryDir = Path.Combine(context.Root, "qbit-category-movies");
        var qbitRelCategoryDir = Path.Combine(qbitDefaultDir, "shows-rel");
        var outsideDir = Path.Combine(context.Root, "outside");
        Directory.CreateDirectory(qbitDefaultDir);
        Directory.CreateDirectory(qbitTempDir);
        Directory.CreateDirectory(qbitCategoryDir);
        Directory.CreateDirectory(qbitRelCategoryDir);
        Directory.CreateDirectory(outsideDir);

        var defaultFile = Path.Combine(qbitDefaultDir, "default.mkv");
        var tempFile = Path.Combine(qbitTempDir, "downloading.mkv");
        var catFile = Path.Combine(qbitCategoryDir, "category.mp4");
        var relCatFile = Path.Combine(qbitRelCategoryDir, "s01e01.mkv");
        var outsideFile = Path.Combine(outsideDir, "secret.mkv");
        await File.WriteAllBytesAsync(defaultFile, [1, 2, 3]);
        await File.WriteAllBytesAsync(tempFile, [4, 5, 6]);
        await File.WriteAllBytesAsync(catFile, [7, 8, 9]);
        await File.WriteAllBytesAsync(relCatFile, [10, 11, 12]);
        await File.WriteAllBytesAsync(outsideFile, [13, 14, 15]);

        // Categories / default mode: no static TvQbit*Path and no matching library VirtualFolders.
        context.Config.TvQbitUrl = "http://qbit.local:8080";
        context.Config.TvQbitApiKey = "secret-api-key";
        context.Config.TvQbitSaveMode = "categories";
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>());

        var prefsRequests = 0;
        var loginRequests = 0;
        var requireCookieAuth = false;

        using var httpFactory = new CompanionHttpClientFactory((_, _) => new DelegateHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v2/auth/login", StringComparison.OrdinalIgnoreCase))
            {
                loginRequests++;
                var loginResp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Ok.") };
                loginResp.Headers.TryAddWithoutValidation("Set-Cookie", "SID=qbit-sid-123; HttpOnly; path=/");
                return loginResp;
            }

            if (requireCookieAuth)
            {
                var hasCookie = req.Headers.TryGetValues("Cookie", out var cookies)
                    && cookies.Any(c => c.Contains("SID=qbit-sid-123", StringComparison.Ordinal));
                if (!hasCookie)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }
            }
            else if (req.Headers.Authorization?.Scheme != "Bearer"
                || req.Headers.Authorization?.Parameter != "secret-api-key")
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (path.EndsWith("/api/v2/app/preferences", StringComparison.OrdinalIgnoreCase))
            {
                prefsRequests++;
                var prefs = JsonSerializer.Serialize(new
                {
                    save_path = qbitDefaultDir,
                    temp_path_enabled = true,
                    temp_path = qbitTempDir,
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(prefs) };
            }

            if (path.EndsWith("/api/v2/torrents/categories", StringComparison.OrdinalIgnoreCase))
            {
                var cats = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["movies"] = new { name = "movies", savePath = qbitCategoryDir },
                    ["shows"] = new { name = "shows", savePath = "shows-rel" },
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(cats) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var adult = CreateUser("Adult");
        var (service, controller, _, _, _, hub, _) = CreateHarness(context, adult, httpFactory);
        using var _hub = hub;

        foreach (var allowed in new[] { defaultFile, tempFile, catFile, relCatFile })
        {
            var res = await controller.StreamQbitFile(allowed);
            var streamRes = Assert.IsType<FileStreamResult>(res);
            await streamRes.FileStream.DisposeAsync();
        }

        // Dynamic roots were cached after the first fetch.
        Assert.Equal(1, prefsRequests);

        // Outside path still rejected with 403 even with dynamic qBit roots active.
        var denied = Assert.IsType<ObjectResult>(await controller.StreamQbitFile(outsideFile));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);

        // Switch to cookie login auth and verify InvalidateCache clears cached qBit roots.
        requireCookieAuth = true;
        context.Config.TvQbitApiKey = string.Empty;
        context.Config.TvQbitUsername = "admin";
        context.Config.TvQbitPassword = "secret";
        service.InvalidateCache();

        var cookieStream = Assert.IsType<FileStreamResult>(await controller.StreamQbitFile(catFile));
        await cookieStream.FileStream.DisposeAsync();
        Assert.Equal(1, loginRequests);
        Assert.Equal(2, prefsRequests);
    }

    [Fact]
    public async Task QbitStreamRejectsIntermediateDirectorySymlinkEscape()
    {
        using var context = new CompanionTestContext();
        var qbitMoviesDir = Path.Combine(context.Root, "qbit-movies");
        var outsideDir = Path.Combine(context.Root, "outside");
        Directory.CreateDirectory(qbitMoviesDir);
        Directory.CreateDirectory(outsideDir);

        var secretFile = Path.Combine(outsideDir, "secret.mkv");
        await File.WriteAllBytesAsync(secretFile, [1, 2, 3, 4]);

        var linkDir = Path.Combine(qbitMoviesDir, "escape-link");
        var symlinkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, outsideDir);
            symlinkCreated = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Unprivileged Windows environment without SeCreateSymbolicLinkPrivilege.
        }

        if (!symlinkCreated)
        {
            Assert.Equal(Path.GetFullPath(secretFile), TvCatalogService.ResolveCanonicalRealPath(secretFile));
            return;
        }

        context.Config.TvQbitMoviePath = qbitMoviesDir;
        context.Manager.Setup(m => m.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>());

        var adult = CreateUser("Adult");
        var (_, controller, _, _, _, hub, _) = CreateHarness(context, adult);
        using var _hub = hub;

        var escapedPath = Path.Combine(linkDir, "secret.mkv");
        var result = Assert.IsType<ObjectResult>(await controller.StreamQbitFile(escapedPath));
        Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
    }

    [Fact]
    public void ExtractTechnicalFromStreamsPopulatesDolbyVisionForDvOnlyStreams()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Severance", Path = "/media/shows/Severance/S01E01.mkv", Container = "mkv" };

        // Dolby Vision Profile 5 (DV-only, no HDR10 fallback)
        var dvP5Stream = new MediaStream
        {
            Type = MediaStreamType.Video,
            Width = 3840,
            Height = 2160,
            DvProfile = 5,
            DvVersionMajor = 1,
            DvVersionMinor = 0,
            RpuPresentFlag = 1,
            ElPresentFlag = 0,
            BlPresentFlag = 1,
            DvBlSignalCompatibilityId = 0,
        };
        Assert.Equal(VideoRangeType.DOVI, dvP5Stream.VideoRangeType);
        var dvP5 = TvCatalogService.ExtractTechnicalFromStreams(movie, [dvP5Stream]);
        Assert.Equal("Dolby Vision P5", dvP5.DolbyVision);
        Assert.Null(dvP5.Hdr);
        Assert.Contains("Dolby Vision P5", TvCatalogService.FormatMediaSourceLabel(dvP5, null, null));

        // Dolby Vision Profile 8.2 (DV + SDR)
        var dvSdrStream = new MediaStream
        {
            Type = MediaStreamType.Video,
            Width = 3840,
            Height = 2160,
            DvProfile = 8,
            DvVersionMajor = 1,
            DvVersionMinor = 0,
            RpuPresentFlag = 1,
            ElPresentFlag = 0,
            BlPresentFlag = 1,
            DvBlSignalCompatibilityId = 2,
        };
        Assert.Equal(VideoRangeType.DOVIWithSDR, dvSdrStream.VideoRangeType);
        var dvSdr = TvCatalogService.ExtractTechnicalFromStreams(movie, [dvSdrStream]);
        Assert.Equal("Dolby Vision P8", dvSdr.DolbyVision);
        Assert.Null(dvSdr.Hdr);

        // MP4/MOV Dolby Vision codec tag without DvProfile
        var dvCodecTag = TvCatalogService.ExtractTechnicalFromStreams(
            movie,
            [new MediaStream { Type = MediaStreamType.Video, Width = 3840, Height = 2160, CodecTag = "dvh1" }]);
        Assert.Equal("Dolby Vision", dvCodecTag.DolbyVision);
        Assert.Null(dvCodecTag.Hdr);

        // Stream title fallback without DvProfile
        var dvTitle = TvCatalogService.ExtractTechnicalFromStreams(
            movie,
            [new MediaStream { Type = MediaStreamType.Video, Width = 3840, Height = 2160, Title = "4K Dolby Vision" }]);
        Assert.Equal("Dolby Vision", dvTitle.DolbyVision);

        // Dolby Vision Profile 8.1 (DV + HDR10)
        var dvHdr10Stream = new MediaStream
        {
            Type = MediaStreamType.Video,
            Width = 3840,
            Height = 2160,
            ColorSpace = "bt2020nc",
            ColorTransfer = "smpte2084",
            ColorPrimaries = "bt2020",
            DvProfile = 8,
            DvVersionMajor = 1,
            DvVersionMinor = 0,
            RpuPresentFlag = 1,
            ElPresentFlag = 0,
            BlPresentFlag = 1,
            DvBlSignalCompatibilityId = 1,
        };
        Assert.Equal(VideoRangeType.DOVIWithHDR10, dvHdr10Stream.VideoRangeType);
        var dvHdr10 = TvCatalogService.ExtractTechnicalFromStreams(movie, [dvHdr10Stream]);
        Assert.Equal("Dolby Vision P8", dvHdr10.DolbyVision);
        Assert.Equal("HDR10", dvHdr10.Hdr);
    }

    [Fact]
    public void KidsPlaylistFilteringHidesAllRestrictedPlaylistsAndFiltersMixedCounts()
    {
        using var context = new CompanionTestContext();
        var adult = CreateUser("Adult");
        var kid = CreateUser("Kid");
        kid.MaxParentalRatingScore = 6;

        var (service, _, _, _, _, hub, _) = CreateHarness(context, kid);
        using var _hub = hub;

        var adultMovie = new Movie { Id = Guid.NewGuid(), Name = "Deadpool", OfficialRating = "18+", ProductionYear = 2016 };
        var kidsMovie = new Movie { Id = Guid.NewGuid(), Name = "Totoro", OfficialRating = "0+", ProductionYear = 1988 };

        // Neither playlist carries explicit tags or ratings itself; filtering must inspect children.
        var adultOnlyPlaylist = new TestPlaylist([adultMovie]) { Id = Guid.NewGuid(), Name = "Action Night" };
        var mixedPlaylist = new TestPlaylist([kidsMovie, adultMovie]) { Id = Guid.NewGuid(), Name = "Weekend Mix" };

        context.Manager.Setup(m => m.GetItemById(adultMovie.Id)).Returns(adultMovie);
        context.Manager.Setup(m => m.GetItemById(kidsMovie.Id)).Returns(kidsMovie);
        context.Manager.Setup(m => m.GetItemById(adultOnlyPlaylist.Id)).Returns(adultOnlyPlaylist);
        context.Manager.Setup(m => m.GetItemById(mixedPlaylist.Id)).Returns(mixedPlaylist);
        context.Manager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (q.IncludeItemTypes.Contains(BaseItemKind.Playlist))
                {
                    return [adultOnlyPlaylist, mixedPlaylist];
                }

                return [];
            });

        // Kids sees only mixedPlaylist with filtered allowed child count = 1.
        var kidHome = service.GetHome(kid);
        var kidHomePl = Assert.Single(kidHome.Shelves.Playlists);
        Assert.Equal("Weekend Mix", kidHomePl.Title);
        Assert.Equal(1, kidHomePl.ItemCount);
        Assert.Equal("1", kidHomePl.Subtitle);

        var kidCatalogPl = Assert.Single(service.GetCatalog(kid, "playlists")!.Items);
        Assert.Equal("Weekend Mix", kidCatalogPl.Title);
        Assert.Equal(1, kidCatalogPl.ItemCount);

        Assert.Null(service.GetCard(kid, adultOnlyPlaylist.Id));
        var kidMixedCard = service.GetCard(kid, mixedPlaylist.Id)!;
        Assert.Equal(1, kidMixedCard.ItemCount);
        Assert.Equal(["Totoro"], kidMixedCard.Items!.Select(i => i.Title).ToArray());

        // Adult sees both playlists and full unfiltered count = 2.
        var adultHome = service.GetHome(adult);
        Assert.Equal(2, adultHome.Shelves.Playlists.Count);
        var adultMixed = Assert.Single(adultHome.Shelves.Playlists, p => p.Title == "Weekend Mix");
        Assert.Equal(2, adultMixed.ItemCount);
    }
}
