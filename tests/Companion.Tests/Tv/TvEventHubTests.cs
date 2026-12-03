using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Companion.Modules.Tv;
using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Companion.Tests.Tv;

public sealed class TvEventHubTests
{
    [Fact]
    public async Task SubscribePublishAndUnsubscribeWorkCleanly()
    {
        using var hub = new TvEventHub(TimeSpan.Zero);
        Assert.Equal(0, hub.SubscriberCount);

        var sub = hub.Subscribe();
        Assert.Equal(1, hub.SubscriberCount);

        var itemId = Guid.NewGuid();
        hub.Publish("playback_changed", "playback", itemId);

        Assert.True(await sub.Reader.WaitToReadAsync(CancellationToken.None));
        Assert.True(sub.Reader.TryRead(out var ev));
        Assert.Equal("playback_changed", ev.Kind);
        Assert.Equal("playback", ev.Scope);
        Assert.Equal(itemId.ToString("N"), ev.ItemId);
        Assert.False(string.IsNullOrWhiteSpace(ev.Timestamp));

        sub.Dispose();
        Assert.Equal(0, hub.SubscriberCount);
        Assert.False(await sub.Reader.WaitToReadAsync(CancellationToken.None));
    }

    [Fact]
    public void BoundedChannelDropsOldestEventsWhenSubscriberIsSlow()
    {
        using var hub = new TvEventHub(TimeSpan.Zero);
        using var sub = hub.Subscribe();

        var total = TvEventHub.SubscriberChannelCapacity + 10;
        var ids = Enumerable.Range(0, total).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            hub.Publish("library_changed", "video", id);
        }

        var received = new List<TvEvent>();
        while (sub.Reader.TryRead(out var ev))
        {
            received.Add(ev);
        }

        Assert.Equal(TvEventHub.SubscriberChannelCapacity, received.Count);
        Assert.Equal(ids[10].ToString("N"), received[0].ItemId);
        Assert.Equal(ids[^1].ToString("N"), received[^1].ItemId);
    }

    [Fact]
    public async Task DebounceCoalescesBurstPerScopeWithoutMixingScopes()
    {
        using var hub = new TvEventHub(TimeSpan.FromMilliseconds(80));
        using var sub = hub.Subscribe();

        var movie1 = Guid.NewGuid();
        var movie2 = Guid.NewGuid();
        var album1 = Guid.NewGuid();

        // Rapid burst in "video" scope + single event in "music" scope
        for (var i = 0; i < 15; i++)
        {
            hub.Publish("library_changed", "video", i % 2 == 0 ? movie1 : movie2);
        }

        hub.Publish("library_changed", "music", album1);

        var received = new List<TvEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (received.Count < 2 && await sub.Reader.WaitToReadAsync(cts.Token))
        {
            while (sub.Reader.TryRead(out var ev))
            {
                received.Add(ev);
            }
        }

        // Give a brief window to ensure no extra duplicate events follow
        await Task.Delay(120);
        while (sub.Reader.TryRead(out var extra))
        {
            received.Add(extra);
        }

        Assert.Equal(2, received.Count);
        var videoEvent = Assert.Single(received, e => e.Scope == "video");
        Assert.Equal("library_changed", videoEvent.Kind);
        Assert.Null(videoEvent.ItemId); // Coalesced across multiple distinct item IDs

        var musicEvent = Assert.Single(received, e => e.Scope == "music");
        Assert.Equal("library_changed", musicEvent.Kind);
        Assert.Equal(album1.ToString("N"), musicEvent.ItemId);
    }

    [Fact]
    public async Task BridgeSubscribesAndUnsubscribesFromLibraryAndArtworkEvents()
    {
        using var context = new CompanionTestContext();
        using var hub = new TvEventHub(TimeSpan.Zero);
        using var sub = hub.Subscribe();

        var artworkIndex = new ArtworkIndex(
            NullLogger<ArtworkIndex>.Instance,
            new Mock<IHttpClientFactory>().Object,
            context.Manager.Object);

        var bridge = new TvEventBridge(
            context.Manager.Object,
            artworkIndex,
            hub,
            NullLogger<TvEventBridge>.Instance);

        await bridge.StartAsync(CancellationToken.None);

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dune" };
        var track = new Audio { Id = Guid.NewGuid(), Name = "Time" };
        var person = new Person { Id = Guid.NewGuid(), Name = "Ignored Person" };

        context.Manager.Raise(m => m.ItemAdded += null, context.Manager.Object, new ItemChangeEventArgs { Item = movie });
        context.Manager.Raise(m => m.ItemUpdated += null, context.Manager.Object, new ItemChangeEventArgs { Item = track });
        context.Manager.Raise(m => m.ItemRemoved += null, context.Manager.Object, new ItemChangeEventArgs { Item = person });

        var events = new List<TvEvent>();
        while (sub.Reader.TryRead(out var ev))
        {
            events.Add(ev);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("video", events[0].Scope);
        Assert.Equal(movie.Id.ToString("N"), events[0].ItemId);
        Assert.Equal("music", events[1].Scope);
        Assert.Equal(track.Id.ToString("N"), events[1].ItemId);

        // StopAsync must detach event handlers so subsequent events are not forwarded
        await bridge.StopAsync(CancellationToken.None);
        context.Manager.Raise(m => m.ItemAdded += null, context.Manager.Object, new ItemChangeEventArgs { Item = movie });
        Assert.False(sub.Reader.TryRead(out _));
    }

    [Fact]
    public async Task EventsEndpointStreamsConnectedPayloadEventsKeepaliveAndRespectsEnableFlag()
    {
        using var context = new CompanionTestContext();
        using var hub = new TvEventHub(TimeSpan.Zero);

        var user = new User("Viewer", "Default", "Default");
        user.Permissions.Add(new Permission(PermissionKind.IsAdministrator, false));

        var userData = new Mock<IUserDataManager>();
        var mediaSources = new Mock<IMediaSourceManager>();
        var providerManager = new Mock<IProviderManager>();
        var fileSystem = new Mock<IFileSystem>();
        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.SystemId).Returns("srv-sse");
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
            hub);

        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        var controller = new TvController(service, userManager.Object, hub)
        {
            SseKeepaliveInterval = TimeSpan.FromMilliseconds(75),
        };

        // Disabled TV API returns 404
        context.Config.EnableTvApi = false;
        var disabledContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString("N"))], "Jellyfin")),
        };
        controller.ControllerContext = new ControllerContext { HttpContext = disabledContext };
        await controller.GetEvents();
        Assert.Equal(StatusCodes.Status404NotFound, disabledContext.Response.StatusCode);

        // Enabled TV API streams SSE frames
        context.Config.EnableTvApi = true;
        using var bodyStream = new MemoryStream();
        using var abortCts = new CancellationTokenSource();
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString("N"))], "Jellyfin")),
            RequestAborted = abortCts.Token,
        };
        httpContext.Response.Body = bodyStream;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var itemId = Guid.NewGuid();
        var sseTask = controller.GetEvents();

        // Wait until the controller subscribes, then publish an event and allow one keepalive ping
        var waitStart = DateTime.UtcNow;
        while (hub.SubscriberCount == 0 && (DateTime.UtcNow - waitStart).TotalSeconds < 2)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1, hub.SubscriberCount);
        hub.Publish("library_changed", "video", itemId);
        await Task.Delay(160);
        abortCts.Cancel();
        await sseTask;

        Assert.Equal(0, hub.SubscriberCount);
        Assert.Equal("text/event-stream; charset=utf-8", httpContext.Response.ContentType);
        Assert.Equal("no-cache", httpContext.Response.Headers.CacheControl.ToString());
        Assert.Equal("no", httpContext.Response.Headers["X-Accel-Buffering"].ToString());

        var output = Encoding.UTF8.GetString(bodyStream.ToArray());
        Assert.Contains("event: connected\n", output);
        Assert.Contains("event: library_changed\n", output);
        Assert.Contains(": ping\n\n", output);

        // Parse connected and library_changed JSON payloads to validate strict snake_case schema
        var frames = output.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var connectedData = frames[0].Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        using (var doc = JsonDocument.Parse(connectedData))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("api_version").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("revision").GetString()));
        }

        var eventFrame = frames.First(f => f.StartsWith("event: library_changed\n", StringComparison.Ordinal));
        var eventData = eventFrame.Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        using (var doc = JsonDocument.Parse(eventData))
        {
            Assert.Equal("library_changed", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("video", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(itemId.ToString("N"), doc.RootElement.GetProperty("item_id").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("timestamp").GetString()));
        }
    }
}
