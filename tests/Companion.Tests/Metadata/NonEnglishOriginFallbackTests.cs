using System.Net;
using System.Text.Json;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using RussianMetadata;

public sealed class NonEnglishOriginFallbackTests
{
    [Fact]
    public async Task MovieProvider_ResolvesNonEnglishOriginTitleViaEnglishSearchFallback()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = "test";
        context.Config.EnableRussianPeople = false;

        var handler = new NonEnglishFallbackHandler();
        var provider = new RussianMovieProvider(
            new CompanionHttpClientFactory((_, _) => handler, TimeSpan.Zero),
            NullLogger<RussianMovieProvider>.Instance);

        var info = new MovieInfo
        {
            Name = "Princess Mononoke",
            Year = 1997,
            Path = Path.Combine(context.Root, "Princess Mononoke (1997) [UHD FEL].mkv"),
        };

        var result = await provider.GetMetadata(info, default);

        Assert.True(result.HasMetadata);
        Assert.Equal("128", result.Item.GetProviderId("Tmdb"));
        Assert.Equal("tt0119698", result.Item.GetProviderId("Imdb"));
        Assert.Equal("Принцесса Мононоке", result.Item.Name);
        Assert.Equal("もののけ姫", result.Item.OriginalTitle);
        Assert.Equal(1997, result.Item.ProductionYear);
        Assert.Equal("Юный принц Аситака отправляется на запад.", result.Item.Overview);

        Assert.Contains(handler.RequestedUrls, u => u.Contains("/search/movie") && u.Contains("language=ru-RU") && u.Contains("year=1997"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/search/movie") && u.Contains("language=en-US") && u.Contains("year=1997"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/movie/128") && u.Contains("language=ru-RU"));
    }

    [Fact]
    public async Task SeriesProvider_ResolvesNonEnglishOriginTitleViaEnglishSearchFallback()
    {
        using var context = new CompanionTestContext();
        context.Config.TmdbApiKey = "test";
        context.Config.EnableRussianPeople = false;

        var handler = new NonEnglishFallbackHandler();
        var provider = new RussianSeriesProvider(
            new CompanionHttpClientFactory((_, _) => handler, TimeSpan.Zero),
            NullLogger<RussianSeriesProvider>.Instance);

        var info = new SeriesInfo
        {
            Name = "Attack on Titan",
            Year = 2013,
            Path = Path.Combine(context.Root, "Attack on Titan (2013)"),
        };

        var result = await provider.GetMetadata(info, default);

        Assert.True(result.HasMetadata);
        Assert.Equal("1429", result.Item.GetProviderId("Tmdb"));
        Assert.Equal("Атака титанов", result.Item.Name);
        Assert.Equal("進撃の巨人", result.Item.OriginalTitle);
        Assert.Equal("Человечество живёт за огромными стенами.", result.Item.Overview);

        Assert.Contains(handler.RequestedUrls, u => u.Contains("/search/tv") && u.Contains("language=ru-RU"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/search/tv") && u.Contains("language=en-US"));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("/tv/1429") && u.Contains("language=ru-RU"));
    }

    private sealed class NonEnglishFallbackHandler : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            RequestedUrls.Add(url);

            string json;
            if (url.Contains("/search/movie"))
            {
                var localizedTitle = url.Contains("language=en-US") ? "Princess Mononoke" : "Принцесса Мононоке";
                json = JsonSerializer.Serialize(new
                {
                    results = new[]
                    {
                        new
                        {
                            id = 128,
                            title = localizedTitle,
                            original_title = "もののけ姫",
                            release_date = "1997-07-12",
                        },
                    },
                });
            }
            else if (url.Contains("/movie/128"))
            {
                json = JsonSerializer.Serialize(new
                {
                    id = 128,
                    title = "Принцесса Мононоке",
                    original_title = "もののけ姫",
                    imdb_id = "tt0119698",
                    release_date = "1997-07-12",
                    overview = "Юный принц Аситака отправляется на запад.",
                });
            }
            else if (url.Contains("/search/tv"))
            {
                var localizedName = url.Contains("language=en-US") ? "Attack on Titan" : "Атака титанов";
                json = JsonSerializer.Serialize(new
                {
                    results = new[]
                    {
                        new
                        {
                            id = 1429,
                            name = localizedName,
                            original_name = "進撃の巨人",
                            first_air_date = "2013-04-07",
                        },
                    },
                });
            }
            else if (url.Contains("/tv/1429"))
            {
                json = JsonSerializer.Serialize(new
                {
                    id = 1429,
                    name = "Атака титанов",
                    original_name = "進撃の巨人",
                    first_air_date = "2013-04-07",
                    overview = "Человечество живёт за огромными стенами.",
                });
            }
            else
            {
                json = """{"results":[]}""";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json),
            });
        }
    }
}
