using Jellyfin.Plugin.CustomArtwork;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Companion.Modules.Tv;

public sealed class TvArtworkResolver
{
    internal static readonly string[] PosterPreviewPriority =
    [
        "poster_big",
        "poster_full",
        "poster_mid",
        "poster_small",
    ];

    internal static readonly string[] LogoPreviewPriority =
    [
        "logo_full",
        "logo_big",
        "logo_mid",
        "logo_small",
    ];

    private readonly ArtworkIndex _artworkIndex;
    private readonly IImageProcessor? _imageProcessor;
    private readonly ILibraryManager? _libraryManager;

    public TvArtworkResolver(
        ArtworkIndex artworkIndex,
        IImageProcessor? imageProcessor = null,
        ILibraryManager? libraryManager = null)
    {
        _artworkIndex = artworkIndex;
        _imageProcessor = imageProcessor;
        _libraryManager = libraryManager;
    }

    public TvArtInfo Resolve(
        BaseItem item,
        Series? parentSeries = null,
        Season? parentSeason = null,
        MusicAlbum? parentAlbum = null)
    {
        if (item is Episode episode)
        {
            var season = parentSeason ?? ResolveParentSeason(episode);
            var series = parentSeries ?? ResolveParentSeries(episode, season);
            var poster = (season is not null ? ResolvePoster(season) : null)
                ?? (series is not null ? ResolvePoster(series) : null);
            var logo = series is not null ? ResolveLogo(series) : null;
            var fanart = ResolveBackdrop(episode)
                ?? (series is not null ? ResolveBackdrop(series) : null);
            var thumb = ResolveJellyfinImageUrl(episode, ImageType.Primary, 960, quality: 85);

            return new TvArtInfo
            {
                Poster = poster,
                Logo = logo,
                Fanart = fanart,
                Thumb = thumb,
            };
        }

        if (item is Season seasonItem)
        {
            var series = parentSeries ?? ResolveParentSeries(seasonItem);
            return new TvArtInfo
            {
                Poster = ResolvePoster(seasonItem) ?? (series is not null ? ResolvePoster(series) : null),
                Logo = ResolveLogo(seasonItem) ?? (series is not null ? ResolveLogo(series) : null),
                Fanart = ResolveBackdrop(seasonItem) ?? (series is not null ? ResolveBackdrop(series) : null),
                Thumb = ResolveJellyfinImageUrl(seasonItem, ImageType.Thumb, 960, quality: 85),
            };
        }

        if (item is MusicAlbum albumItem)
        {
            var primary = ResolveJellyfinImageUrl(albumItem, ImageType.Primary, 600, quality: 88);
            return new TvArtInfo
            {
                Poster = primary,
                Logo = ResolveJellyfinImageUrl(albumItem, ImageType.Logo, 1600),
                Fanart = ResolveBackdrop(albumItem),
                Thumb = ResolveJellyfinImageUrl(albumItem, ImageType.Thumb, 600, quality: 88) ?? primary,
            };
        }

        if (item is MusicArtist artistItem)
        {
            var primary = ResolveJellyfinImageUrl(artistItem, ImageType.Primary, 600, quality: 88);
            return new TvArtInfo
            {
                Poster = primary,
                Logo = ResolveJellyfinImageUrl(artistItem, ImageType.Logo, 1600),
                Fanart = ResolveBackdrop(artistItem),
                Thumb = ResolveJellyfinImageUrl(artistItem, ImageType.Thumb, 600, quality: 88) ?? primary,
            };
        }

        if (item is Audio audioItem)
        {
            var album = parentAlbum ?? ResolveParentAlbum(audioItem);
            var primary = ResolveJellyfinImageUrl(audioItem, ImageType.Primary, 600, quality: 88)
                ?? (album is not null ? ResolveJellyfinImageUrl(album, ImageType.Primary, 600, quality: 88) : null);
            return new TvArtInfo
            {
                Poster = primary,
                Logo = ResolveJellyfinImageUrl(audioItem, ImageType.Logo, 1600)
                    ?? (album is not null ? ResolveJellyfinImageUrl(album, ImageType.Logo, 1600) : null),
                Fanart = ResolveBackdrop(audioItem)
                    ?? (album is not null ? ResolveBackdrop(album) : null),
                Thumb = primary,
            };
        }

        if (item is Playlist playlistItem)
        {
            var primary = ResolveJellyfinImageUrl(playlistItem, ImageType.Primary, 600, quality: 88);
            return new TvArtInfo
            {
                Poster = primary,
                Logo = ResolveJellyfinImageUrl(playlistItem, ImageType.Logo, 1600),
                Fanart = ResolveBackdrop(playlistItem),
                Thumb = ResolveJellyfinImageUrl(playlistItem, ImageType.Thumb, 600, quality: 88) ?? primary,
            };
        }

        return new TvArtInfo
        {
            Poster = ResolvePoster(item),
            Logo = ResolveLogo(item),
            Fanart = ResolveBackdrop(item),
            Thumb = ResolveJellyfinImageUrl(item, ImageType.Thumb, 960, quality: 85),
        };
    }

    public string? ResolvePoster(BaseItem item)
    {
        if (item is MusicAlbum or MusicArtist)
        {
            return ResolveJellyfinImageUrl(item, ImageType.Primary, 600, quality: 88);
        }

        if (item is Audio audio)
        {
            var own = ResolveJellyfinImageUrl(audio, ImageType.Primary, 600, quality: 88);
            if (own is not null)
            {
                return own;
            }

            var album = ResolveParentAlbum(audio);
            return album is not null ? ResolveJellyfinImageUrl(album, ImageType.Primary, 600, quality: 88) : null;
        }

        var cloud = ResolveCloudWebp(item, isLogo: false);
        if (cloud is not null)
        {
            return cloud;
        }

        return ResolveJellyfinImageUrl(item, ImageType.Primary, 800, quality: 88);
    }

    public string? ResolveLogo(BaseItem item)
    {
        var cloud = ResolveCloudWebp(item, isLogo: true);
        if (cloud is not null)
        {
            return cloud;
        }

        return ResolveJellyfinImageUrl(item, ImageType.Logo, 1600);
    }

    public string? ResolveBackdrop(BaseItem item) =>
        ResolveJellyfinBackdropUrl(item, 1920, quality: 85);

    public string? ResolvePortrait(Person? person) =>
        person is null ? null : ResolveJellyfinImageUrl(person, ImageType.Primary, 300, quality: 85);

    private string? ResolveCloudWebp(BaseItem item, bool isLogo)
    {
        var policyItem = item;
        if (policyItem is Season season && string.IsNullOrWhiteSpace(season.Path) && season.SeriesId != Guid.Empty)
        {
            policyItem = _libraryManager?.GetItemById(season.SeriesId) ?? policyItem;
        }

        if (!LibraryPolicy.Allows(CompanionModule.Artwork, policyItem))
        {
            return null;
        }

        var config = CompanionPlugin.GetConfiguration();
        if (!_artworkIndex.RemoteArtworkAvailable)
        {
            return null;
        }

        if (isLogo && !config.Logos)
        {
            return null;
        }

        if (!isLogo && !config.Posters)
        {
            return null;
        }

        var artwork = _artworkIndex.Find(item);
        var file = isLogo ? artwork?.Logo : artwork?.Poster;
        if (file?.Previews is null || file.Previews.Count == 0)
        {
            return null;
        }

        var priority = isLogo ? LogoPreviewPriority : PosterPreviewPriority;
        foreach (var key in priority)
        {
            if (file.Previews.TryGetValue(key, out var preview)
                && ArtworkIndex.IsUsablePreview(preview))
            {
                return _artworkIndex.GetArtworkUri(preview!.Path).AbsoluteUri;
            }
        }

        return null;
    }

    private string? ResolveJellyfinImageUrl(BaseItem item, ImageType imageType, int maxWidth, int quality = 85)
    {
        if (item.Id == Guid.Empty)
        {
            return null;
        }

        var info = item.GetImageInfo(imageType, 0);
        if (info is null)
        {
            return null;
        }

        var segment = imageType switch
        {
            ImageType.Primary => "Primary",
            ImageType.Logo => "Logo",
            ImageType.Thumb => "Thumb",
            _ => imageType.ToString(),
        };

        var tag = GetCacheTag(item, info);
        var formatParams = imageType == ImageType.Logo
            ? $"format=Webp&maxWidth={maxWidth}"
            : $"format=Jpg&quality={quality}&maxWidth={maxWidth}";
        var url = $"/Items/{item.Id:N}/Images/{segment}?{formatParams}";
        return string.IsNullOrEmpty(tag) ? url : $"{url}&tag={Uri.EscapeDataString(tag)}";
    }

    private string? ResolveJellyfinBackdropUrl(BaseItem item, int maxWidth, int quality = 85)
    {
        if (item.Id == Guid.Empty)
        {
            return null;
        }

        var info = item.GetImageInfo(ImageType.Backdrop, 0);
        if (info is null)
        {
            return null;
        }

        var tag = GetCacheTag(item, info);
        var url = $"/Items/{item.Id:N}/Images/Backdrop/0?format=Jpg&quality={quality}&maxWidth={maxWidth}";
        return string.IsNullOrEmpty(tag) ? url : $"{url}&tag={Uri.EscapeDataString(tag)}";
    }

    private string? GetCacheTag(BaseItem item, ItemImageInfo info)
    {
        if (_imageProcessor is null)
        {
            return null;
        }

        try
        {
            var tag = _imageProcessor.GetImageCacheTag(item, info);
            return string.IsNullOrWhiteSpace(tag) ? null : tag;
        }
        catch
        {
            return null;
        }
    }

    private Season? ResolveParentSeason(Episode episode)
    {
        if (_libraryManager is not null && episode.SeasonId != Guid.Empty)
        {
            return _libraryManager.GetItemById(episode.SeasonId) as Season;
        }

        try
        {
            return episode.Season;
        }
        catch
        {
            return null;
        }
    }

    private Series? ResolveParentSeries(Episode episode, Season? season)
    {
        var seriesId = episode.SeriesId != Guid.Empty ? episode.SeriesId : (season?.SeriesId ?? Guid.Empty);
        if (_libraryManager is not null && seriesId != Guid.Empty)
        {
            return _libraryManager.GetItemById(seriesId) as Series;
        }

        try
        {
            return episode.Series;
        }
        catch
        {
            return null;
        }
    }

    private Series? ResolveParentSeries(Season season)
    {
        if (_libraryManager is not null && season.SeriesId != Guid.Empty)
        {
            return _libraryManager.GetItemById(season.SeriesId) as Series;
        }

        try
        {
            return season.Series;
        }
        catch
        {
            return null;
        }
    }

    private MusicAlbum? ResolveParentAlbum(Audio audio)
    {
        if (_libraryManager is not null && audio.ParentId != Guid.Empty)
        {
            var byParent = _libraryManager.GetItemById(audio.ParentId) as MusicAlbum;
            if (byParent is not null)
            {
                return byParent;
            }
        }

        try
        {
            return audio.AlbumEntity;
        }
        catch
        {
            return null;
        }
    }
}
