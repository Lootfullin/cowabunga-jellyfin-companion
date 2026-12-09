using System.Security.Claims;
using System.Text.Json;
using System.Xml.Serialization;
using Jellyfin.Data.Enums;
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
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Companion.Tests.Tv;

public sealed class TvCatalogServiceTests
{
    private static User CreateUser(string name = "Alice", bool isAdmin = false)
    {
        var user = new User(name, "Default", "Default");
        user.Permissions.Add(new Permission(PermissionKind.IsAdministrator, isAdmin));
        return user;
    }

    private static (
        TvCatalogService Service,
        TvController Controller,
        Mock<IUserDataManager> UserData,
        Mock<IMediaSourceManager> MediaSources,
        Mock<IProviderManager> ProviderManager,
        Mock<IUserManager> UserManager,
        Mock<IServerApplicationHost> AppHost)
        CreateHarness(CompanionTestContext context, User user)
    {
        MediaBrowser.Controller.Entities.BaseItem.LibraryManager = context.Manager.Object;
        var userData = new Mock<IUserDataManager>();
        var mediaSources = new Mock<IMediaSourceManager>();
        mediaSources.Setup(m => m.GetMediaStreams(It.IsAny<Guid>())).Returns([]);
        var providerManager = new Mock<IProviderManager>();
        var fileSystem = new Mock<IFileSystem>();
        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.SystemId).Returns("srv-12345");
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
            NullLogger<TvCatalogService>.Instance);

        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        var controller = new TvController(service, userManager.Object);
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

        return (service, controller, userData, mediaSources, providerManager, userManager, appHost);
    }

    [Fact]
    public void MapDirectPathHandlesWindowsToSmbSegmentBoundaryAndMostSpecificPrefix()
    {
        var mappings = new List<TvPathMapping>
        {
            new() { ServerPrefix = @"P:\Mov", ClientPrefix = "smb://nas/Wrong" },
            new() { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" },
            new() { ServerPrefix = @"P:\Movies\4K", ClientPrefix = "smb://nas/Movies4K/" },
            new() { ServerPrefix = "/mnt/series", ClientPrefix = "nfs://192.168.1.10/export/series" },
            new() { ServerPrefix = "/local/data", ClientPrefix = "/mnt/local-data" },
        };

        // Must match P:\Movies (case-insensitive) and NOT P:\Mov
        var (direct1, isNet1) = TvCatalogService.MapDirectPath(@"p:\movies\Dune (2021)\Dune.mkv", mappings);
        Assert.Equal("smb://nas/Movies/Dune (2021)/Dune.mkv", direct1);
        Assert.True(isNet1);

        // Most specific prefix P:\Movies\4K wins over P:\Movies
        var (direct2, isNet2) = TvCatalogService.MapDirectPath(@"P:\Movies\4K\Blade Runner 2049.mkv", mappings);
        Assert.Equal("smb://nas/Movies4K/Blade Runner 2049.mkv", direct2);
        Assert.True(isNet2);

        // Segment boundary protection: P:\Mov does not match P:\MovieExtra
        var (direct3, isNet3) = TvCatalogService.MapDirectPath(@"P:\MovieExtra\Test.mkv", mappings);
        Assert.Null(direct3);
        Assert.False(isNet3);

        // POSIX -> NFS
        var (direct4, isNet4) = TvCatalogService.MapDirectPath("/mnt/series/Andor/S01E01.mkv", mappings);
        Assert.Equal("nfs://192.168.1.10/export/series/Andor/S01E01.mkv", direct4);
        Assert.True(isNet4);

        // Local mount mapping is not a network URI
        var (direct5, isNet5) = TvCatalogService.MapDirectPath("/local/data/clip.mp4", mappings);
        Assert.Equal("/mnt/local-data/clip.mp4", direct5);
        Assert.False(isNet5);
    }

    [Fact]
    public void MapDirectPathAndReverseMapSupportCoreElecKernelCifsMount()
    {
        var mappings = new List<TvPathMapping>
        {
            new() { ServerPrefix = @"P:\", ClientPrefix = "/storage/media/P" },
        };

        var (direct, isNet) = TvCatalogService.MapDirectPath(@"P:\Movies\Dune (2021)\Dune.mkv", mappings);
        Assert.Equal("/storage/media/P/Movies/Dune (2021)/Dune.mkv", direct);
        Assert.False(isNet);

        var reversed = TvCatalogService.ReverseMapClientPath("/storage/media/P/Movies/Dune (2021)/Dune.mkv", mappings);
        Assert.Equal(@"P:\Movies\Dune (2021)\Dune.mkv", reversed);
    }

    [Fact]
    public void ExtractTechnicalParses4kDolbyVisionHdrAtmosRemuxAndHeuristics()
    {
        var remuxMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune: Part Two",
            Path = @"P:\Movies\Dune.Part.Two.2024.2160p.UHD.BDRemux.DV.HDR10.TrueHD.mkv",
            Container = "mkv,webm",
            TotalBitrate = 68_500_000,
        };
        var streams = new List<MediaStream>
        {
            new()
            {
                Type = MediaStreamType.Video,
                Width = 3840,
                Height = 2160,
                ColorTransfer = "smpte2084",
                ColorPrimaries = "bt2020",
                DvProfile = 7,
                DvVersionMajor = 1,
                DvVersionMinor = 0,
                RpuPresentFlag = 1,
                ElPresentFlag = 1,
                BlPresentFlag = 1,
                DvBlSignalCompatibilityId = 6,
                BitRate = 62_000_000,
            },
            new()
            {
                Type = MediaStreamType.Audio,
                Codec = "truehd",
                Profile = "Dolby TrueHD + Dolby Atmos",
                Channels = 8,
                ChannelLayout = "7.1(wide)",
                IsDefault = true,
                BitRate = 5_000_000,
            },
        };

        var tech = TvCatalogService.ExtractTechnicalFromStreams(remuxMovie, streams);
        Assert.Equal("BDRemux", tech.Source);
        Assert.Equal("4K", tech.Resolution);
        Assert.Equal("HDR10", tech.Hdr);
        Assert.Equal("Dolby Vision P7", tech.DolbyVision);
        Assert.Equal("TrueHD Atmos", tech.Audio);
        Assert.Equal("7.1", tech.AudioChannels);
        Assert.Equal("mkv", tech.Container);
        Assert.Equal(68_500_000, tech.Bitrate);

        // Filename fallback when streams lack HDR/DV metadata
        var webDl = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Fallback",
            Path = @"P:\Movies\Show.2025.1080p.WEB-DL.DV.HDR10+.mp4",
        };
        var webStreams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Video, Width = 1920, Height = 1080, BitRate = 8_000_000 },
            new() { Type = MediaStreamType.Audio, Codec = "eac3", Profile = "Dolby Digital Plus + Dolby Atmos", Channels = 6, BitRate = 768_000 },
        };

        var webTech = TvCatalogService.ExtractTechnicalFromStreams(webDl, webStreams);
        Assert.Equal("WEB-DL", webTech.Source);
        Assert.Equal("1080p", webTech.Resolution);
        Assert.Equal("Dolby Vision", webTech.DolbyVision);
        Assert.Equal("HDR10+", webTech.Hdr);
        Assert.Equal("EAC3 Atmos", webTech.Audio);
        Assert.Equal("5.1", webTech.AudioChannels);
        Assert.Equal("mp4", webTech.Container);
        Assert.Equal(8_768_000, webTech.Bitrate);
    }

    [Fact]
    public async Task StatusEndpointReturnsSnakeCaseAndRespectsEnableTvApiFlag()
    {
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings = [new TvPathMapping { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" }];
        var admin = CreateUser("Admin", isAdmin: true);
        var (_, controller, _, _, _, _, _) = CreateHarness(context, admin);

        var okResult = Assert.IsType<OkObjectResult>((await controller.GetStatus()).Result);
        var status = Assert.IsType<TvStatusResponse>(okResult.Value);
        Assert.Equal(1, status.ApiVersion);
        Assert.Equal("1.5.10", status.CompanionVersion);
        Assert.True(status.Enabled);
        Assert.Equal("srv-12345", status.ServerId);
        Assert.Equal(admin.Id.ToString("N"), status.UserId);
        Assert.Equal("Admin", status.UserName);
        Assert.True(status.IsAdministrator);
        Assert.Equal(1, status.PathMappingsCount);

        // Verify strict snake_case JSON serialization
        var json = JsonSerializer.Serialize(status);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("api_version", out _));
        Assert.True(doc.RootElement.TryGetProperty("companion_version", out _));
        Assert.True(doc.RootElement.TryGetProperty("is_administrator", out _));
        Assert.True(doc.RootElement.TryGetProperty("artwork_available", out _));
        Assert.True(doc.RootElement.TryGetProperty("artwork_revision", out _));
        Assert.True(doc.RootElement.TryGetProperty("path_mappings_count", out _));
        Assert.False(doc.RootElement.TryGetProperty("ApiVersion", out _));
        Assert.False(doc.RootElement.TryGetProperty("apiVersion", out _));

        // Disabling TV API returns 404 on every endpoint
        context.Config.EnableTvApi = false;
        Assert.IsType<NotFoundResult>((await controller.GetStatus()).Result);
        Assert.IsType<NotFoundResult>((await controller.GetHome()).Result);
        Assert.IsType<NotFoundResult>((await controller.GetCatalog("movies")).Result);
        Assert.IsType<NotFoundResult>((await controller.Search("dune")).Result);
    }

    [Fact]
    public void HomeShelvesPopulateAllCategoriesClampLimitAndTrackRevision()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser("Viewer");
        var (service, _, userData, _, _, _, _) = CreateHarness(context, user);

        var movieA = new Movie { Id = Guid.NewGuid(), Name = "Old Movie", DateCreated = new DateTime(2025, 1, 1), RunTimeTicks = TimeSpan.FromMinutes(100).Ticks };
        var movieB = new Movie { Id = Guid.NewGuid(), Name = "New Movie", DateCreated = new DateTime(2026, 2, 1), RunTimeTicks = TimeSpan.FromMinutes(120).Ticks };
        var series = new Series { Id = Guid.NewGuid(), Name = "Severance", DateCreated = new DateTime(2025, 6, 1) };
        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Hello, Ms. Cobel",
            SeriesId = series.Id,
            ParentIndexNumber = 2,
            IndexNumber = 1,
            DateCreated = new DateTime(2026, 2, 5),
            RunTimeTicks = TimeSpan.FromMinutes(48).Ticks,
        };
        var collection = new BoxSet { Id = Guid.NewGuid(), Name = "Sci-Fi", DateCreated = new DateTime(2026, 1, 10) };

        context.Manager.Setup(m => m.GetItemById(series.Id)).Returns(series);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IsResumable == true)))
            .Returns([movieB, ep]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IsResumable != true && q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([movieA, movieB]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IsResumable != true && q.IncludeItemTypes.Contains(BaseItemKind.Episode))))
            .Returns([ep]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Series))))
            .Returns([series]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.BoxSet))))
            .Returns([collection]);

        var resumeData = new UserItemData { Key = movieB.Id.ToString("N"), PlaybackPositionTicks = TimeSpan.FromMinutes(15).Ticks, Played = false, LastPlayedDate = new DateTime(2026, 2, 6, 12, 0, 0, DateTimeKind.Utc) };
        userData.Setup(u => u.GetUserData(user, movieB)).Returns(resumeData);
        userData.Setup(u => u.GetUserData(user, ep)).Returns(new UserItemData { Key = ep.Id.ToString("N"), PlaybackPositionTicks = TimeSpan.FromMinutes(5).Ticks, Played = false, LastPlayedDate = new DateTime(2026, 2, 6, 14, 0, 0, DateTimeKind.Utc) });

        var home1 = service.GetHome(user, limit: 20);
        var home2 = service.GetHome(user, limit: 20);
        Assert.Equal(home1.Revision, home2.Revision);
        Assert.Equal(2, home1.Shelves.ContinueWatching.Count);
        Assert.Equal(ep.Id.ToString("N"), home1.Shelves.ContinueWatching[0].Id);
        Assert.Equal("Severance · S02E01", home1.Shelves.ContinueWatching[0].Subtitle);
        Assert.Equal(300, home1.Shelves.ContinueWatching[0].ResumeSeconds);
        Assert.Equal(movieB.Id.ToString("N"), home1.Shelves.LatestMovies[0].Id);
        Assert.Single(home1.Shelves.LatestSeries);
        Assert.Single(home1.Shelves.Collections);

        // Changing playback position changes revision
        resumeData.PlaybackPositionTicks = TimeSpan.FromMinutes(30).Ticks;
        service.InvalidateCache(user.Id);
        var home3 = service.GetHome(user, limit: 20);
        Assert.NotEqual(home1.Revision, home3.Revision);

        // Limit clamped to 1
        var homeClamped = service.GetHome(user, limit: 0);
        Assert.Single(homeClamped.Shelves.LatestMovies);
    }

    [Fact]
    public void CatalogSupportsFilteringSortingAndPagination()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, _, _) = CreateHarness(context, user);

        var m1 = new Movie { Id = Guid.NewGuid(), Name = "Charlie", ProductionYear = 2020, CommunityRating = 7.2f, Genres = ["Drama"], DateCreated = new DateTime(2025, 1, 1) };
        var m2 = new Movie { Id = Guid.NewGuid(), Name = "Alpha", ProductionYear = 2024, CommunityRating = 8.9f, Genres = ["Sci-Fi", "Drama"], DateCreated = new DateTime(2025, 3, 1) };
        var m3 = new Movie { Id = Guid.NewGuid(), Name = "Bravo", ProductionYear = 2022, CommunityRating = 8.1f, Genres = ["Sci-Fi"], DateCreated = new DateTime(2025, 2, 1) };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([m1, m2, m3]);

        // Sort by title + paginate
        var byTitle = service.GetCatalog(user, "movies", offset: 1, limit: 1, sort: "title")!;
        Assert.Equal(3, byTitle.Total);
        Assert.Equal(1, byTitle.Offset);
        Assert.Equal("Bravo", Assert.Single(byTitle.Items).Title);

        // Sort by rating + genre filter
        var scifiByRating = service.GetCatalog(user, "movies", sort: "rating", genre: "sci-fi")!;
        Assert.Equal(2, scifiByRating.Total);
        Assert.Equal(["Alpha", "Bravo"], scifiByRating.Items.Select(i => i.Title).ToArray());

        // Filter by year
        var year2020 = service.GetCatalog(user, "movies", year: 2020)!;
        Assert.Equal("Charlie", Assert.Single(year2020.Items).Title);

        // Invalid kind returns null
        Assert.Null(service.GetCatalog(user, "invalid"));
    }

    [Fact]
    public void CardAndSeasonEpisodesIncludePlaybackFallbackAndSeasons()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, _, _) = CreateHarness(context, user);

        // Movie without matching mapping falls back to stream_path only
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Interstellar",
            Overview = "Space travel",
            Tagline = "Mankind was born on Earth.",
            Genres = ["Sci-Fi"],
            CommunityRating = 8.6f,
            Path = @"D:\Unmapped\Interstellar.mkv",
        };
        var nolan = new Person { Id = Guid.NewGuid(), Name = "Christopher Nolan" };
        var mcconaughey = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Matthew McConaughey",
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/p/matt.jpg" }],
        };
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        context.Manager.Setup(m => m.GetPeople(movie)).Returns(
        [
            new PersonInfo { Name = "Christopher Nolan", Type = PersonKind.Director },
            new PersonInfo { Id = mcconaughey.Id, Name = "Matthew McConaughey", Role = "Cooper", Type = PersonKind.Actor, SortOrder = 1 },
        ]);
        context.Manager.Setup(m => m.GetItemById(mcconaughey.Id)).Returns(mcconaughey);
        context.Manager.Setup(m => m.GetPerson("Christopher Nolan")).Returns(nolan);

        var card = service.GetCard(user, movie.Id)!;
        Assert.NotNull(card.Playback);
        Assert.Null(card.Playback!.DirectPath);
        Assert.False(card.Playback.IsNetworkPath);
        Assert.Equal($"/Videos/{movie.Id:N}/stream?static=true&MediaSourceId={movie.Id:N}", card.Playback.StreamPath);
        Assert.Equal(8.6, card.Ratings["tmdb"]);
        Assert.Equal(["Christopher Nolan"], card.Director);
        Assert.Equal("Cooper", Assert.Single(card.Cast).Role);
        Assert.Equal($"/Items/{mcconaughey.Id:N}/Images/Primary?format=Jpg&quality=85&maxWidth=300", card.Cast[0].Portrait);

        // Series card + Season episodes with playback
        context.Config.TvPathMappings = [new TvPathMapping { ServerPrefix = @"P:\Series", ClientPrefix = "smb://nas/Series" }];
        var series = new Series { Id = Guid.NewGuid(), Name = "Andor" };
        var season = new Season { Id = Guid.NewGuid(), Name = "Сезон 1", IndexNumber = 1, SeriesId = series.Id };
        var ep1 = new Episode { Id = Guid.NewGuid(), Name = "Kassa", SeriesId = series.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = @"P:\Series\Andor\S01E01.mkv" };
        var ep2 = new Episode { Id = Guid.NewGuid(), Name = "That Would Be Me", SeriesId = series.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = @"P:\Series\Andor\S01E02.mkv" };

        context.Manager.Setup(m => m.GetItemById(series.Id)).Returns(series);
        context.Manager.Setup(m => m.GetItemById(season.Id)).Returns(season);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Season))))
            .Returns([season]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Episode))))
            .Returns([ep2, ep1]);

        var seriesCard = service.GetCard(user, series.Id)!;
        var seasonSummary = Assert.Single(seriesCard.Seasons!);
        Assert.Equal(1, seasonSummary.Number);
        Assert.Equal(2, seasonSummary.EpisodeCount);

        var seasonEpisodes = service.GetSeasonEpisodes(user, series.Id, season.Id)!;
        Assert.Equal(2, seasonEpisodes.Items.Count);
        Assert.Equal("Kassa", seasonEpisodes.Items[0].Title);
        Assert.Equal("smb://nas/Series/Andor/S01E01.mkv", seasonEpisodes.Items[0].Playback!.DirectPath);
    }

    [Fact]
    public void SearchMatchesLocalizedAndOriginalTitlesAcrossMediaAndPeople()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, _, _) = CreateHarness(context, user);

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Дюна", OriginalTitle = "Dune" };
        var series = new Series { Id = Guid.NewGuid(), Name = "Дюна: Пророчество", OriginalTitle = "Dune: Prophecy" };
        var box = new BoxSet { Id = Guid.NewGuid(), Name = "Коллекция Дюна" };
        var person = new Person
        {
            Id = Guid.NewGuid(),
            Name = "Дени Вильнёв",
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/p/dv.jpg" }],
        };

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([movie, series, box]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Person))))
            .Returns([person]);

        var byOriginal = service.Search(user, "dune", 20);
        Assert.Single(byOriginal.Movies);
        Assert.Single(byOriginal.Series);
        Assert.Empty(byOriginal.Collections);

        var byCyrillic = service.Search(user, "дюна", 20);
        Assert.Single(byCyrillic.Movies);
        Assert.Single(byCyrillic.Series);
        Assert.Single(byCyrillic.Collections);

        var byPerson = service.Search(user, "вильнёв", 20);
        var foundPerson = Assert.Single(byPerson.People);
        Assert.Equal("Дени Вильнёв", foundPerson.Name);
        Assert.Equal($"/Items/{person.Id:N}/Images/Primary?format=Jpg&quality=85&maxWidth=300", foundPerson.Portrait);
    }

    [Fact]
    public void PlaybackReportHandlesStartProgressAndStopWithPlayedThreshold()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, userDataMock, _, _, _, _) = CreateHarness(context, user);

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Test Film", RunTimeTicks = TimeSpan.FromSeconds(1000).Ticks };
        var stored = new UserItemData { Key = movie.Id.ToString("N"), Played = false, PlayCount = 0, PlaybackPositionTicks = 0 };
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        userDataMock.Setup(u => u.GetUserData(user, movie)).Returns(stored);

        // Start at 0s -> records LastPlayedDate, resume_seconds = 0
        var (rStart, cStart, _) = service.ReportPlayback(user, new TvPlaybackReportRequest
        {
            ItemId = movie.Id.ToString("N"),
            Event = "start",
            PositionSeconds = 0,
            RuntimeSeconds = 1000,
        }, CancellationToken.None);
        Assert.Equal(200, cStart);
        Assert.False(rStart!.Played);
        Assert.Equal(0, rStart.ResumeSeconds);
        Assert.NotNull(stored.LastPlayedDate);
        userDataMock.Verify(u => u.SaveUserData(user, movie, stored, UserDataSaveReason.PlaybackStart, It.IsAny<CancellationToken>()), Times.Once);

        // Progress at 450s -> saved as resume position
        var (rProg, cProg, _) = service.ReportPlayback(user, new TvPlaybackReportRequest
        {
            ItemId = movie.Id.ToString("N"),
            Event = "progress",
            PositionSeconds = 450,
            RuntimeSeconds = 1000,
        }, CancellationToken.None);
        Assert.Equal(200, cProg);
        Assert.False(rProg!.Played);
        Assert.Equal(450, rProg.ResumeSeconds);

        // Stop at 500s (50%) -> keeps resume_seconds, still not played
        var (rStopMid, _, _) = service.ReportPlayback(user, new TvPlaybackReportRequest
        {
            ItemId = movie.Id.ToString("N"),
            Event = "stop",
            PositionSeconds = 500,
            RuntimeSeconds = 1000,
        }, CancellationToken.None);
        Assert.False(rStopMid!.Played);
        Assert.Equal(500, rStopMid.ResumeSeconds);
        Assert.Equal(0, stored.PlayCount);

        // Stop at 920s (92% >= 90%) -> resets position to 0, marks Played = true, increments PlayCount
        var (rStopEnd, _, _) = service.ReportPlayback(user, new TvPlaybackReportRequest
        {
            ItemId = movie.Id.ToString("N"),
            Event = "stop",
            PositionSeconds = 920,
            RuntimeSeconds = 1000,
        }, CancellationToken.None);
        Assert.True(rStopEnd!.Played);
        Assert.Equal(0, rStopEnd.ResumeSeconds);
        Assert.True(stored.Played);
        Assert.Equal(1, stored.PlayCount);
        Assert.Equal(0, stored.PlaybackPositionTicks);
    }

    [Fact]
    public async Task LibraryRefreshRequiresAdminAndReturns202WithCorrectScope()
    {
        using var context = new CompanionTestContext();
        var viewer = CreateUser("Viewer", isAdmin: false);
        var (_, viewerController, _, _, _, _, _) = CreateHarness(context, viewer);
        Assert.IsType<ForbidResult>((await viewerController.RefreshLibrary(null)).Result);

        var admin = CreateUser("Admin", isAdmin: true);
        var (service, adminController, _, _, providerManager, _, _) = CreateHarness(context, admin);

        var parentId = Guid.NewGuid();
        var movie = new Movie { Id = Guid.NewGuid(), ParentId = parentId, Name = "Blade Runner", Path = Path.Combine(context.Root, "blade.mkv") };
        context.Manager.Setup(m => m.GetItemById(movie.Id)).Returns(movie);
        context.Manager.Setup(m => m.ValidateMediaLibrary(It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Item scope
        var itemResult = Assert.IsType<AcceptedResult>((await adminController.RefreshLibrary(new TvLibraryRefreshRequest { ItemId = movie.Id.ToString("N") })).Result);
        var itemBody = Assert.IsType<TvLibraryRefreshResponse>(itemResult.Value);
        Assert.True(itemBody.Accepted);
        Assert.Equal("item", itemBody.Scope);
        await service.LastRefreshTask!;
        providerManager.Verify(p => p.QueueRefresh(parentId, It.IsAny<MetadataRefreshOptions>(), RefreshPriority.High), Times.Once);

        // Path scope (existing file inside configured library location)
        var existingFile = Path.Combine(context.Root, "new-download.mkv");
        await File.WriteAllTextAsync(existingFile, "data");
        var pathResult = Assert.IsType<AcceptedResult>((await adminController.RefreshLibrary(new TvLibraryRefreshRequest { Path = existingFile })).Result);
        var pathBody = Assert.IsType<TvLibraryRefreshResponse>(pathResult.Value);
        Assert.Equal("path", pathBody.Scope);
        await service.LastRefreshTask!;
        context.Manager.Verify(m => m.ValidateMediaLibrary(It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()), Times.Once);

        // Library scope when body is null
        var libResult = Assert.IsType<AcceptedResult>((await adminController.RefreshLibrary(null)).Result);
        var libBody = Assert.IsType<TvLibraryRefreshResponse>(libResult.Value);
        Assert.Equal("library", libBody.Scope);
        await service.LastRefreshTask!;
    }

    [Fact]
    public void BoxSetCardAndPersonItemsAndClaimExtractionWorkAsExpected()
    {
        using var context = new CompanionTestContext();
        var user = CreateUser();
        var (service, _, _, _, _, _, _) = CreateHarness(context, user);

        var m1 = new Movie { Id = Guid.NewGuid(), Name = "The Matrix", ProductionYear = 1999 };
        var m2 = new Movie { Id = Guid.NewGuid(), Name = "The Matrix Reloaded", ProductionYear = 2003 };
        var box = new BoxSet
        {
            Id = Guid.NewGuid(),
            Name = "Матрица",
            LinkedChildren = [new LinkedChild { ItemId = m2.Id }, new LinkedChild { ItemId = m1.Id }],
        };
        context.Manager.Setup(m => m.GetItemById(box.Id)).Returns(box);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.ItemIds.Length == 2)))
            .Returns([m2, m1]);

        var card = service.GetCard(user, box.Id)!;
        Assert.Equal("collection", card.Kind);
        Assert.Equal(["The Matrix", "The Matrix Reloaded"], card.Items!.Select(i => i.Title).ToArray());

        // Verify strict snake_case on TvCardResponse
        var cardJson = JsonSerializer.Serialize(card);
        using var doc = JsonDocument.Parse(cardJson);
        Assert.True(doc.RootElement.TryGetProperty("original_title", out _));
        Assert.True(doc.RootElement.TryGetProperty("runtime_minutes", out _));
        Assert.True(doc.RootElement.TryGetProperty("resume_seconds", out _));
        Assert.False(doc.RootElement.TryGetProperty("RuntimeMinutes", out _));

        // Person items
        var person = new Person { Id = Guid.NewGuid(), Name = "Киану Ривз" };
        context.Manager.Setup(m => m.GetPerson("Киану Ривз")).Returns(person);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.PersonIds.Contains(person.Id))))
            .Returns([m1, m2]);
        var personItems = service.GetPersonItems(user, "Киану Ривз", 40);
        Assert.Equal("Киану Ривз", personItems.Name);
        Assert.Equal(["The Matrix Reloaded", "The Matrix"], personItems.Items.Select(i => i.Title).ToArray());

        // Claims extraction supports Jellyfin-UserId, NameIdentifier, and sub
        var uid = Guid.NewGuid();
        Assert.True(TvController.TryGetUserIdFromClaims(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, uid.ToString("D"))])), out var fromNameId));
        Assert.Equal(uid, fromNameId);
        Assert.True(TvController.TryGetUserIdFromClaims(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", uid.ToString("N"))])), out var fromSub));
        Assert.Equal(uid, fromSub);
    }

    [Fact]
    public void TvConfigurationRoundTripsThroughXmlSerializer()
    {
        var config = new PluginConfiguration
        {
            EnableTvApi = false,
            TvPathMappings =
            [
                new TvPathMapping { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" },
                new TvPathMapping { ServerPrefix = @"P:\Series", ClientPrefix = "smb://nas/Series" },
            ],
        };

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        serializer.Serialize(writer, config);
        using var reader = new StringReader(writer.ToString());
        var copy = (PluginConfiguration)serializer.Deserialize(reader)!;

        Assert.False(copy.EnableTvApi);
        Assert.Equal(2, copy.TvPathMappings.Count);
        Assert.Equal(@"P:\Movies", copy.TvPathMappings[0].ServerPrefix);
        Assert.Equal("smb://nas/Movies", copy.TvPathMappings[0].ClientPrefix);
    }

    [Fact]
    public void CardBuildsMultipleMediaSourcesWithReadableLabelsAndKeepsV1Fields()
    {
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings = [new TvPathMapping { ServerPrefix = @"P:\Movies", ClientPrefix = "smb://nas/Movies" }];
        var user = CreateUser();
        var (service, _, _, mediaSources, _, _, _) = CreateHarness(context, user);

        var movieId = Guid.NewGuid();
        var movie = new Movie
        {
            Id = movieId,
            Name = "Dune: Part Two",
            Path = @"P:\Movies\Dune 2\Dune.Part.Two.2024.2160p.BDRemux.DV.mkv",
        };
        context.Manager.Setup(m => m.GetItemById(movieId)).Returns(movie);

        var src4k = new MediaSourceInfo
        {
            Id = "src4k",
            Name = "4K Remux",
            Path = @"P:\Movies\Dune 2\Dune.Part.Two.2024.2160p.BDRemux.DV.mkv",
            Container = "mkv",
            Size = 75_000_000_000,
            Bitrate = 68_000_000,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Width = 3840, Height = 2160, DvProfile = 7, BitRate = 60_000_000 },
                new MediaStream { Type = MediaStreamType.Audio, Codec = "truehd", Channels = 8, IsDefault = true, BitRate = 5_000_000 },
            ],
        };
        var src1080 = new MediaSourceInfo
        {
            Id = "src1080",
            Name = "1080p WEB-DL",
            Path = @"P:\Movies\Dune 2\Dune.Part.Two.2024.1080p.WEB-DL.mp4",
            Container = "mp4",
            Size = 8_500_000_000,
            Bitrate = 9_000_000,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Width = 1920, Height = 1080, BitRate = 8_000_000 },
                new MediaStream { Type = MediaStreamType.Audio, Codec = "eac3", Channels = 6, IsDefault = true, BitRate = 768_000 },
            ],
        };

        mediaSources.Setup(m => m.GetStaticMediaSources(movie, false, null)).Returns([src4k, src1080]);

        var card = service.GetCard(user, movieId)!;
        Assert.NotNull(card.Playback);
        Assert.Equal("src4k", card.Playback!.MediaSourceId);
        Assert.Equal("smb://nas/Movies/Dune 2/Dune.Part.Two.2024.2160p.BDRemux.DV.mkv", card.Playback.DirectPath);
        Assert.Equal($"/Videos/{movieId:N}/stream?static=true&MediaSourceId=src4k", card.Playback.StreamPath);
        Assert.True(card.Playback.IsNetworkPath);

        Assert.NotNull(card.Playback.Sources);
        Assert.Equal(2, card.Playback.Sources!.Count);

        var first = card.Playback.Sources[0];
        Assert.Equal("src4k", first.Id);
        Assert.Equal("BDRemux · 4K · Dolby Vision P7 · TrueHD 7.1", first.Name);
        Assert.Equal("Dune.Part.Two.2024.2160p.BDRemux.DV.mkv", first.FileName);
        Assert.Equal(75_000_000_000, first.Size);
        Assert.Equal("smb://nas/Movies/Dune 2/Dune.Part.Two.2024.2160p.BDRemux.DV.mkv", first.DirectPath);
        Assert.Equal($"/Videos/{movieId:N}/stream?static=true&MediaSourceId=src4k", first.StreamPath);
        Assert.True(first.IsNetworkPath);
        Assert.Equal("4K", first.Technical!.Resolution);

        var second = card.Playback.Sources[1];
        Assert.Equal("src1080", second.Id);
        Assert.Equal("WEB-DL · 1080p · EAC3 5.1", second.Name);
        Assert.Equal("Dune.Part.Two.2024.1080p.WEB-DL.mp4", second.FileName);
        Assert.Equal(8_500_000_000, second.Size);
        Assert.Equal($"/Videos/{movieId:N}/stream?static=true&MediaSourceId=src1080", second.StreamPath);

        // Verify snake_case serialization of playback.sources and playback report media_source_id
        var json = JsonSerializer.Serialize(card.Playback);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("sources", out var sourcesJson));
        Assert.Equal(2, sourcesJson.GetArrayLength());
        Assert.True(sourcesJson[0].TryGetProperty("file_name", out _));
        Assert.True(sourcesJson[0].TryGetProperty("direct_path", out _));
        Assert.True(sourcesJson[0].TryGetProperty("stream_path", out _));
        Assert.True(sourcesJson[0].TryGetProperty("is_network_path", out _));

        var reportRequest = JsonSerializer.Deserialize<TvPlaybackReportRequest>(
            $$"""{"item_id":"{{movieId:N}}","event":"progress","position_seconds":60,"runtime_seconds":600,"media_source_id":"src1080"}""");
        Assert.Equal("src1080", reportRequest!.MediaSourceId);
    }

    [Fact]
    public void CardPopulatesNextEpisodeForEpisodeAcrossSeasonAndForSeriesNextUp()
    {
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings = [new TvPathMapping { ServerPrefix = @"P:\Series", ClientPrefix = "smb://nas/Series" }];
        var user = CreateUser();
        var (service, _, userData, _, _, _, _) = CreateHarness(context, user);

        var series = new Series { Id = Guid.NewGuid(), Name = "Severance" };
        var special = new Episode { Id = Guid.NewGuid(), Name = "Special", SeriesId = series.Id, ParentIndexNumber = 0, IndexNumber = 1, Path = @"P:\Series\Severance\S00E01.mkv" };
        var s1e1 = new Episode { Id = Guid.NewGuid(), Name = "Good News About Hell", SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = @"P:\Series\Severance\S01E01.mkv" };
        var s1e2 = new Episode { Id = Guid.NewGuid(), Name = "Half Loop", SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = @"P:\Series\Severance\S01E02.mkv" };
        var s2e1 = new Episode { Id = Guid.NewGuid(), Name = "Hello, Ms. Cobel", SeriesId = series.Id, ParentIndexNumber = 2, IndexNumber = 1, Path = @"P:\Series\Severance\S02E01.mkv" };

        context.Manager.Setup(m => m.GetItemById(series.Id)).Returns(series);
        context.Manager.Setup(m => m.GetItemById(s1e1.Id)).Returns(s1e1);
        context.Manager.Setup(m => m.GetItemById(s1e2.Id)).Returns(s1e2);
        context.Manager.Setup(m => m.GetItemById(s2e1.Id)).Returns(s2e1);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Episode))))
            .Returns([s2e1, special, s1e2, s1e1]);

        // Episode S01E02 crosses season boundary to S02E01 (ignoring S00E01 special) and includes playback
        var epCard = service.GetCard(user, s1e2.Id)!;
        Assert.NotNull(epCard.NextEpisode);
        Assert.Equal(s2e1.Id.ToString("N"), epCard.NextEpisode!.Id);
        Assert.Equal(2, epCard.NextEpisode.SeasonNumber);
        Assert.Equal(1, epCard.NextEpisode.EpisodeNumber);
        Assert.NotNull(epCard.NextEpisode.Playback);
        Assert.Equal("smb://nas/Series/Severance/S02E01.mkv", epCard.NextEpisode.Playback!.DirectPath);

        // Final episode has no next_episode
        var lastEpCard = service.GetCard(user, s2e1.Id)!;
        Assert.Null(lastEpCard.NextEpisode);

        // Series Next Up: 1) Unstarted -> S01E01 with playback
        var unstartedCard = service.GetCard(user, series.Id)!;
        Assert.NotNull(unstartedCard.NextEpisode);
        Assert.Equal(s1e1.Id.ToString("N"), unstartedCard.NextEpisode!.Id);
        Assert.NotNull(unstartedCard.NextEpisode.Playback);

        // 2) S01E01 & S01E02 watched -> Next Up is S02E01
        userData.Setup(u => u.GetUserData(user, s1e1)).Returns(new UserItemData { Key = "1", Played = true });
        userData.Setup(u => u.GetUserData(user, s1e2)).Returns(new UserItemData { Key = "2", Played = true });
        service.InvalidateCache(user.Id);
        var afterS1Card = service.GetCard(user, series.Id)!;
        Assert.Equal(s2e1.Id.ToString("N"), afterS1Card.NextEpisode!.Id);

        // 3) S01E02 in-progress (resume_seconds > 0) takes priority
        userData.Setup(u => u.GetUserData(user, s1e2)).Returns(new UserItemData
        {
            Key = "2",
            Played = false,
            PlaybackPositionTicks = TimeSpan.FromMinutes(12).Ticks,
            LastPlayedDate = DateTime.UtcNow,
        });
        service.InvalidateCache(user.Id);
        var inProgressCard = service.GetCard(user, series.Id)!;
        Assert.Equal(s1e2.Id.ToString("N"), inProgressCard.NextEpisode!.Id);
        Assert.Equal(720, inProgressCard.NextEpisode.ResumeSeconds);

        // 4) All episodes watched -> null
        userData.Setup(u => u.GetUserData(user, s1e2)).Returns(new UserItemData { Key = "2", Played = true });
        userData.Setup(u => u.GetUserData(user, s2e1)).Returns(new UserItemData { Key = "3", Played = true });
        service.InvalidateCache(user.Id);
        var finishedCard = service.GetCard(user, series.Id)!;
        Assert.Null(finishedCard.NextEpisode);
    }

    [Fact]
    public void MusicHomeShelvesCatalogCardsAndSearchWorkEndToEnd()
    {
        using var context = new CompanionTestContext();
        context.Config.TvPathMappings = [new TvPathMapping { ServerPrefix = @"P:\Music", ClientPrefix = "smb://nas/Music" }];
        var user = CreateUser();
        var (service, _, userData, _, _, _, _) = CreateHarness(context, user);

        var pinkFloyd = new MusicArtist
        {
            Id = Guid.NewGuid(),
            Name = "Pink Floyd",
            Overview = "Progressive rock band",
            Genres = ["Progressive Rock"],
            DateCreated = new DateTime(2025, 1, 1),
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/art/pf.jpg" }],
        };
        var daftPunk = new MusicArtist
        {
            Id = Guid.NewGuid(),
            Name = "Daft Punk",
            Genres = ["Electronic"],
            DateCreated = new DateTime(2025, 2, 1),
        };

        var albumOld = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Dark Side of the Moon",
            ParentId = pinkFloyd.Id,
            AlbumArtists = ["Pink Floyd"],
            ProductionYear = 1973,
            Genres = ["Progressive Rock", "Rock"],
            DateCreated = new DateTime(2025, 1, 10),
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/art/dsotm.jpg" }],
        };
        var albumNew = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Random Access Memories",
            ParentId = daftPunk.Id,
            AlbumArtists = ["Daft Punk"],
            ProductionYear = 2013,
            Genres = ["Electronic"],
            DateCreated = new DateTime(2026, 2, 10),
        };
        var albumPf2 = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Wish You Were Here",
            ParentId = pinkFloyd.Id,
            AlbumArtists = ["Pink Floyd"],
            ProductionYear = 1975,
            Genres = ["Progressive Rock"],
            DateCreated = new DateTime(2025, 6, 10),
        };

        var track1 = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Speak to Me",
            ParentId = albumOld.Id,
            Album = albumOld.Name,
            Artists = ["Pink Floyd"],
            ParentIndexNumber = 1,
            IndexNumber = 1,
            RunTimeTicks = TimeSpan.FromSeconds(67).Ticks,
            Path = @"P:\Music\Pink Floyd\DSOTM\01 - Speak to Me.flac",
        };
        var track2 = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Time",
            ParentId = albumOld.Id,
            Album = albumOld.Name,
            Artists = ["Pink Floyd"],
            ParentIndexNumber = 1,
            IndexNumber = 4,
            RunTimeTicks = TimeSpan.FromSeconds(413).Ticks,
            Path = @"P:\Music\Pink Floyd\DSOTM\04 - Time.flac",
        };
        var disc2Track = new Audio
        {
            Id = Guid.NewGuid(),
            Name = "Bonus Live",
            ParentId = albumOld.Id,
            Album = albumOld.Name,
            Artists = ["Pink Floyd"],
            ParentIndexNumber = 2,
            IndexNumber = 1,
            RunTimeTicks = TimeSpan.FromSeconds(240).Ticks,
            Path = @"P:\Music\Pink Floyd\DSOTM\CD2\01 - Bonus Live.flac",
        };

        context.Manager.Setup(m => m.GetItemById(pinkFloyd.Id)).Returns(pinkFloyd);
        context.Manager.Setup(m => m.GetItemById(daftPunk.Id)).Returns(daftPunk);
        context.Manager.Setup(m => m.GetItemById(albumOld.Id)).Returns(albumOld);
        context.Manager.Setup(m => m.GetItemById(albumNew.Id)).Returns(albumNew);
        context.Manager.Setup(m => m.GetItemById(track1.Id)).Returns(track1);
        context.Manager.Setup(m => m.GetArtist("Pink Floyd")).Returns(pinkFloyd);
        context.Manager.Setup(m => m.GetArtist("Daft Punk")).Returns(daftPunk);

        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum) && !q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([albumOld, albumNew, albumPf2]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.MusicArtist) && !q.IncludeItemTypes.Contains(BaseItemKind.Movie))))
            .Returns([pinkFloyd, daftPunk]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Audio))))
            .Returns([disc2Track, track2, track1]);
        context.Manager.Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Contains(BaseItemKind.Movie) && q.IncludeItemTypes.Contains(BaseItemKind.MusicAlbum))))
            .Returns([albumOld, albumNew, albumPf2, pinkFloyd, daftPunk]);

        userData.Setup(u => u.GetUserData(user, track2)).Returns(new UserItemData
        {
            Key = track2.Id.ToString("N"),
            LastPlayedDate = new DateTime(2026, 3, 1, 18, 0, 0, DateTimeKind.Utc),
        });

        // 1. Home shelves: latest_albums & recently_played_albums
        var home = service.GetHome(user, limit: 20);
        Assert.Equal(3, home.Shelves.LatestAlbums.Count);
        Assert.Equal(albumNew.Id.ToString("N"), home.Shelves.LatestAlbums[0].Id);
        Assert.Equal("album", home.Shelves.LatestAlbums[0].Kind);
        Assert.Equal("Daft Punk", home.Shelves.LatestAlbums[0].Artist);
        Assert.Equal(daftPunk.Id.ToString("N"), home.Shelves.LatestAlbums[0].ArtistId);

        var recentAlbum = Assert.Single(home.Shelves.RecentlyPlayedAlbums);
        Assert.Equal(albumOld.Id.ToString("N"), recentAlbum.Id);

        // 2. Catalog: albums (with genre filter & artist sort), artists, tracks, music_genres
        var albumsByArtist = service.GetCatalog(user, "albums", sort: "artist")!;
        Assert.Equal(["Random Access Memories", "Dark Side of the Moon", "Wish You Were Here"], albumsByArtist.Items.Select(i => i.Title).ToArray());

        var electronicAlbums = service.GetCatalog(user, "albums", genre: "electronic")!;
        Assert.Equal("Random Access Memories", Assert.Single(electronicAlbums.Items).Title);

        var artistsCatalog = service.GetCatalog(user, "artists", sort: "title")!;
        Assert.Equal(["Daft Punk", "Pink Floyd"], artistsCatalog.Items.Select(i => i.Title).ToArray());
        Assert.All(artistsCatalog.Items, a => Assert.Equal("artist", a.Kind));

        var tracksCatalog = service.GetCatalog(user, "tracks")!;
        Assert.Equal(3, tracksCatalog.Total);
        Assert.All(tracksCatalog.Items, t =>
        {
            Assert.Equal("track", t.Kind);
            Assert.NotNull(t.Playback);
            Assert.StartsWith("/Audio/", t.Playback!.StreamPath);
        });

        var genresCatalog = service.GetCatalog(user, "music_genres")!;
        Assert.Equal(["Electronic", "Progressive Rock", "Rock"], genresCatalog.Items.Select(g => g.Title).ToArray());
        Assert.All(genresCatalog.Items, g => Assert.Equal("genre", g.Kind));

        // 3. Album card with sorted tracks and audio playback
        var albumCard = service.GetCard(user, albumOld.Id)!;
        Assert.Equal("album", albumCard.Kind);
        Assert.Equal("Pink Floyd", albumCard.Artist);
        Assert.Equal(pinkFloyd.Id.ToString("N"), albumCard.ArtistId);
        Assert.NotNull(albumCard.Tracks);
        Assert.Equal(["Speak to Me", "Time", "Bonus Live"], albumCard.Tracks!.Select(t => t.Title).ToArray());
        Assert.Equal(1, albumCard.Tracks[0].Disc);
        Assert.Equal(1, albumCard.Tracks[0].Index);
        Assert.Equal(67, albumCard.Tracks[0].RuntimeSeconds);
        Assert.Equal("smb://nas/Music/Pink Floyd/DSOTM/01 - Speak to Me.flac", albumCard.Tracks[0].Playback.DirectPath);
        Assert.Equal($"/Audio/{track1.Id:N}/stream?static=true", albumCard.Tracks[0].Playback.StreamPath);
        Assert.True(albumCard.Tracks[0].Playback.IsNetworkPath);

        // 4. Artist card with albums sorted by year descending
        var artistCard = service.GetCard(user, pinkFloyd.Id)!;
        Assert.Equal("artist", artistCard.Kind);
        Assert.NotNull(artistCard.Albums);
        Assert.Equal(["Wish You Were Here", "Dark Side of the Moon"], artistCard.Albums!.Select(a => a.Title).ToArray());

        // 5. Search finds albums and artists
        var search = service.Search(user, "pink", limit: 20);
        Assert.Single(search.Artists);
        Assert.Equal("Pink Floyd", search.Artists[0].Title);
        Assert.Equal(2, search.Albums.Count);
    }
}
