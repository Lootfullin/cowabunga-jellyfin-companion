using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Companion.Modules.Tv;

public sealed class TvStatusResponse
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; set; } = 1;

    [JsonPropertyName("companion_version")]
    public string CompanionVersion { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("server_id")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = string.Empty;

    [JsonPropertyName("user_name")]
    public string UserName { get; set; } = string.Empty;

    [JsonPropertyName("is_administrator")]
    public bool IsAdministrator { get; set; }

    [JsonPropertyName("artwork_available")]
    public bool ArtworkAvailable { get; set; }

    [JsonPropertyName("artwork_revision")]
    public string ArtworkRevision { get; set; } = string.Empty;

    [JsonPropertyName("path_mappings_count")]
    public int PathMappingsCount { get; set; }

    [JsonPropertyName("server_name")]
    public string ServerName { get; set; } = string.Empty;

    [JsonPropertyName("user_avatar_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserAvatarUrl { get; set; }

    [JsonPropertyName("max_parental_rating")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxParentalRating { get; set; }

    [JsonPropertyName("max_parental_rating_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaxParentalRatingLabel { get; set; }

    [JsonPropertyName("is_kids_profile")]
    public bool IsKidsProfile { get; set; }

    [JsonPropertyName("block_unrated_items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? BlockUnratedItems { get; set; }

    [JsonPropertyName("qbit_configured")]
    public bool QbitConfigured { get; set; }
}

public sealed class TvQbitConfigResponse
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; set; } = 1;

    [JsonPropertyName("configured")]
    public bool Configured { get; set; }

    [JsonPropertyName("url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; set; }

    [JsonPropertyName("api_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiKey { get; set; }

    [JsonPropertyName("username")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Username { get; set; }

    [JsonPropertyName("password")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Password { get; set; }

    [JsonPropertyName("download_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DownloadPath { get; set; }

    [JsonPropertyName("client_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientPath { get; set; }

    [JsonPropertyName("save_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SaveMode { get; set; }

    [JsonPropertyName("movie_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MoviePath { get; set; }

    [JsonPropertyName("animation_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnimationPath { get; set; }

    [JsonPropertyName("series_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeriesPath { get; set; }

    [JsonPropertyName("movie_template")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MovieTemplate { get; set; }

    [JsonPropertyName("series_template")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeriesTemplate { get; set; }

    [JsonPropertyName("movie_category")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MovieCategory { get; set; }

    [JsonPropertyName("animation_category")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnimationCategory { get; set; }

    [JsonPropertyName("series_category")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeriesCategory { get; set; }

    [JsonPropertyName("ask_folder")]
    public bool AskFolder { get; set; }

    [JsonPropertyName("path_mappings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvQbitPathMappingItem>? PathMappings { get; set; }

    [JsonPropertyName("library_folders")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvQbitLibraryFolderItem>? LibraryFolders { get; set; }
}

public sealed class TvQbitPathMappingItem
{
    [JsonPropertyName("server_prefix")]
    public string ServerPrefix { get; init; } = string.Empty;

    [JsonPropertyName("client_prefix")]
    public string ClientPrefix { get; init; } = string.Empty;
}

public sealed class TvQbitLibraryFolderItem
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("collection_type")]
    public string? CollectionType { get; init; }

    [JsonPropertyName("paths")]
    public IReadOnlyList<string> Paths { get; init; } = [];
}

public sealed class TvProfileItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("is_administrator")]
    public bool IsAdministrator { get; set; }

    [JsonPropertyName("is_current")]
    public bool IsCurrent { get; set; }

    [JsonPropertyName("has_password")]
    public bool HasPassword { get; set; }

    [JsonPropertyName("avatar_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AvatarUrl { get; set; }

    [JsonPropertyName("max_parental_rating")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxParentalRating { get; set; }

    [JsonPropertyName("max_parental_rating_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaxParentalRatingLabel { get; set; }

    [JsonPropertyName("is_kids_profile")]
    public bool IsKidsProfile { get; set; }
}

public sealed class TvProfilesResponse
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; set; } = 1;

    [JsonPropertyName("server_id")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("server_name")]
    public string ServerName { get; set; } = string.Empty;

    [JsonPropertyName("current_user_id")]
    public string CurrentUserId { get; set; } = string.Empty;

    [JsonPropertyName("profiles")]
    public IReadOnlyList<TvProfileItem> Profiles { get; set; } = [];
}

public sealed class TvUserSummary
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("avatar_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AvatarUrl { get; set; }

    [JsonPropertyName("max_parental_rating")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxParentalRating { get; set; }

    [JsonPropertyName("max_parental_rating_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaxParentalRatingLabel { get; set; }

    [JsonPropertyName("is_kids_profile")]
    public bool IsKidsProfile { get; set; }
}

public sealed class TvHomeResponse
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; set; } = 1;

    [JsonPropertyName("revision")]
    public string Revision { get; set; } = string.Empty;

    [JsonPropertyName("user")]
    public TvUserSummary User { get; set; } = new();

    [JsonPropertyName("shelves")]
    public TvHomeShelves Shelves { get; set; } = new();
}

public sealed class TvHomeShelves
{
    [JsonPropertyName("continue_watching")]
    public IReadOnlyList<TvSummaryItem> ContinueWatching { get; set; } = [];

    [JsonPropertyName("next_up")]
    public IReadOnlyList<TvSummaryItem> NextUp { get; set; } = [];

    [JsonPropertyName("latest_movies")]
    public IReadOnlyList<TvSummaryItem> LatestMovies { get; set; } = [];

    [JsonPropertyName("latest_episodes")]
    public IReadOnlyList<TvSummaryItem> LatestEpisodes { get; set; } = [];

    [JsonPropertyName("latest_series")]
    public IReadOnlyList<TvSummaryItem> LatestSeries { get; set; } = [];

    [JsonPropertyName("collections")]
    public IReadOnlyList<TvSummaryItem> Collections { get; set; } = [];

    [JsonPropertyName("latest_albums")]
    public IReadOnlyList<TvSummaryItem> LatestAlbums { get; set; } = [];

    [JsonPropertyName("recently_played_albums")]
    public IReadOnlyList<TvSummaryItem> RecentlyPlayedAlbums { get; set; } = [];

    [JsonPropertyName("random_albums")]
    public IReadOnlyList<TvSummaryItem> RandomAlbums { get; set; } = [];

    [JsonPropertyName("top_albums")]
    public IReadOnlyList<TvSummaryItem> TopAlbums { get; set; } = [];

    [JsonPropertyName("playlists")]
    public IReadOnlyList<TvSummaryItem> Playlists { get; set; } = [];
}

public sealed class TvArtInfo
{
    [JsonPropertyName("poster")]
    public string? Poster { get; set; }

    [JsonPropertyName("logo")]
    public string? Logo { get; set; }

    [JsonPropertyName("fanart")]
    public string? Fanart { get; set; }

    [JsonPropertyName("thumb")]
    public string? Thumb { get; set; }
}

public sealed class TvTechnicalInfo
{
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("resolution")]
    public string? Resolution { get; set; }

    [JsonPropertyName("hdr")]
    public string? Hdr { get; set; }

    [JsonPropertyName("dolby_vision")]
    public string? DolbyVision { get; set; }

    [JsonPropertyName("audio")]
    public string? Audio { get; set; }

    [JsonPropertyName("audio_channels")]
    public string? AudioChannels { get; set; }

    [JsonPropertyName("container")]
    public string? Container { get; set; }

    [JsonPropertyName("bitrate")]
    public long Bitrate { get; set; }
}

public sealed class TvMediaSourceItem
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("file_name")]
    public string? FileName { get; init; }

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("direct_path")]
    public string? DirectPath { get; init; }

    [JsonPropertyName("stream_path")]
    public string StreamPath { get; init; } = string.Empty;

    [JsonPropertyName("is_network_path")]
    public bool IsNetworkPath { get; init; }

    [JsonPropertyName("technical")]
    public TvTechnicalInfo? Technical { get; init; }
}

public sealed class TvPlaybackInfo
{
    [JsonPropertyName("direct_path")]
    public string? DirectPath { get; set; }

    [JsonPropertyName("stream_path")]
    public string StreamPath { get; set; } = string.Empty;

    [JsonPropertyName("is_network_path")]
    public bool IsNetworkPath { get; set; }

    [JsonPropertyName("media_source_id")]
    public string MediaSourceId { get; set; } = string.Empty;

    [JsonPropertyName("sources")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvMediaSourceItem>? Sources { get; init; }
}

public class TvSummaryItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("original_title")]
    public string? OriginalTitle { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("series_id")]
    public string? SeriesId { get; set; }

    [JsonPropertyName("series_title")]
    public string? SeriesTitle { get; set; }

    [JsonPropertyName("season_number")]
    public int? SeasonNumber { get; set; }

    [JsonPropertyName("episode_number")]
    public int? EpisodeNumber { get; set; }

    [JsonPropertyName("rating")]
    public double? Rating { get; set; }

    [JsonPropertyName("runtime_minutes")]
    public int RuntimeMinutes { get; set; }

    [JsonPropertyName("runtime_seconds")]
    public int RuntimeSeconds { get; set; }

    [JsonPropertyName("resume_seconds")]
    public int ResumeSeconds { get; set; }

    [JsonPropertyName("played")]
    public bool Played { get; set; }

    [JsonPropertyName("is_favorite")]
    public bool IsFavorite { get; set; }

    [JsonPropertyName("item_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ItemCount { get; set; }

    [JsonPropertyName("tmdb_id")]
    public string? TmdbId { get; set; }

    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("tvdb_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TvdbId { get; set; }

    [JsonPropertyName("premiered")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Premiered { get; set; }

    [JsonPropertyName("date_added")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DateAdded { get; set; }

    [JsonPropertyName("last_played")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastPlayed { get; set; }

    [JsonPropertyName("play_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PlayCount { get; set; }

    [JsonPropertyName("mpaa")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mpaa { get; set; }

    [JsonPropertyName("studios")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Studios { get; set; }

    [JsonPropertyName("countries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Countries { get; set; }

    [JsonPropertyName("tagline")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tagline { get; set; }

    [JsonPropertyName("sort_title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SortTitle { get; set; }

    [JsonPropertyName("item_ids")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ItemIds { get; set; }

    [JsonPropertyName("art")]
    public TvArtInfo Art { get; set; } = new();

    [JsonPropertyName("technical")]
    public TvTechnicalInfo? Technical { get; set; }

    [JsonPropertyName("playback")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TvPlaybackInfo? Playback { get; set; }

    [JsonPropertyName("artist")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Artist { get; set; }

    [JsonPropertyName("artist_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtistId { get; set; }

    [JsonPropertyName("album")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Album { get; set; }

    [JsonPropertyName("album_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AlbumId { get; set; }

    [JsonPropertyName("track_number")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TrackNumber { get; set; }

    [JsonPropertyName("disc_number")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DiscNumber { get; set; }

    [JsonPropertyName("plot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Plot { get; set; }

    [JsonPropertyName("genres")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Genres { get; set; }
}

public sealed class TvTrackItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("index")]
    public int? Index { get; set; }

    [JsonPropertyName("disc")]
    public int? Disc { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("runtime_seconds")]
    public int RuntimeSeconds { get; set; }

    [JsonPropertyName("playback")]
    public TvPlaybackInfo Playback { get; set; } = new();
}

public sealed class TvCatalogResponse
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("offset")]
    public int Offset { get; set; }

    [JsonPropertyName("limit")]
    public int Limit { get; set; }

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("items")]
    public IReadOnlyList<TvSummaryItem> Items { get; set; } = [];
}

public sealed class TvCastMember
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("portrait")]
    public string? Portrait { get; set; }
}

public sealed class TvSeasonSummary
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("number")]
    public int Number { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }

    [JsonPropertyName("art")]
    public TvArtInfo Art { get; set; } = new();
}

public sealed class TvCardResponse : TvSummaryItem
{
    [JsonPropertyName("ratings")]
    public Dictionary<string, double> Ratings { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("director")]
    public IReadOnlyList<string> Director { get; set; } = [];

    [JsonPropertyName("creator")]
    public IReadOnlyList<string> Creator { get; set; } = [];

    [JsonPropertyName("cast")]
    public IReadOnlyList<TvCastMember> Cast { get; set; } = [];

    [JsonPropertyName("seasons")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvSeasonSummary>? Seasons { get; set; }

    [JsonPropertyName("items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvSummaryItem>? Items { get; set; }

    [JsonPropertyName("next_episode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TvSummaryItem? NextEpisode { get; set; }

    [JsonPropertyName("tracks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvTrackItem>? Tracks { get; set; }

    [JsonPropertyName("albums")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvSummaryItem>? Albums { get; set; }

    [JsonPropertyName("composers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Composers { get; set; }

    [JsonPropertyName("streams")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TvStreamsInfo? Streams { get; set; }

    [JsonPropertyName("chapters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TvChapterItem>? Chapters { get; set; }

    [JsonPropertyName("segments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TvSegmentsInfo? Segments { get; set; }
}

public sealed class TvStreamItem
{
    [JsonPropertyName("index")]
    public int Index { get; init; }

    [JsonPropertyName("language")]
    public string? Language { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("codec")]
    public string? Codec { get; init; }

    [JsonPropertyName("channels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Channels { get; init; }

    [JsonPropertyName("is_default")]
    public bool IsDefault { get; init; }

    [JsonPropertyName("is_forced")]
    public bool IsForced { get; init; }
}

public sealed class TvStreamsInfo
{
    [JsonPropertyName("audio")]
    public IReadOnlyList<TvStreamItem> Audio { get; init; } = [];

    [JsonPropertyName("subtitles")]
    public IReadOnlyList<TvStreamItem> Subtitles { get; init; } = [];
}

public sealed class TvChapterItem
{
    [JsonPropertyName("start_seconds")]
    public int StartSeconds { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;
}

public sealed class TvSegmentsInfo
{
    [JsonPropertyName("intro_start_seconds")]
    public int? IntroStartSeconds { get; init; }

    [JsonPropertyName("intro_end_seconds")]
    public int? IntroEndSeconds { get; init; }

    [JsonPropertyName("credits_start_seconds")]
    public int? CreditsStartSeconds { get; init; }
}

public sealed class TvSeasonEpisodesResponse
{
    [JsonPropertyName("series_id")]
    public string SeriesId { get; set; } = string.Empty;

    [JsonPropertyName("season_id")]
    public string SeasonId { get; set; } = string.Empty;

    [JsonPropertyName("items")]
    public IReadOnlyList<TvSummaryItem> Items { get; set; } = [];
}

public sealed class TvPersonSummary
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("portrait")]
    public string? Portrait { get; set; }
}

public sealed class TvSearchResponse
{
    [JsonPropertyName("query")]
    public string Query { get; set; } = string.Empty;

    [JsonPropertyName("movies")]
    public IReadOnlyList<TvSummaryItem> Movies { get; set; } = [];

    [JsonPropertyName("series")]
    public IReadOnlyList<TvSummaryItem> Series { get; set; } = [];

    [JsonPropertyName("collections")]
    public IReadOnlyList<TvSummaryItem> Collections { get; set; } = [];

    [JsonPropertyName("people")]
    public IReadOnlyList<TvPersonSummary> People { get; set; } = [];

    [JsonPropertyName("albums")]
    public IReadOnlyList<TvSummaryItem> Albums { get; set; } = [];

    [JsonPropertyName("artists")]
    public IReadOnlyList<TvSummaryItem> Artists { get; set; } = [];
}

public sealed class TvPersonItemsResponse
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("items")]
    public IReadOnlyList<TvSummaryItem> Items { get; set; } = [];
}

public sealed class TvPlaybackReportRequest
{
    [JsonPropertyName("item_id")]
    public string ItemId { get; set; } = string.Empty;

    [JsonPropertyName("event")]
    public string Event { get; set; } = string.Empty;

    [JsonPropertyName("position_seconds")]
    public double PositionSeconds { get; set; }

    [JsonPropertyName("runtime_seconds")]
    public double RuntimeSeconds { get; set; }

    [JsonPropertyName("is_paused")]
    public bool IsPaused { get; set; }

    [JsonPropertyName("media_source_id")]
    public string? MediaSourceId { get; set; }
}

public sealed class TvPlaybackReportResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("item_id")]
    public string ItemId { get; set; } = string.Empty;

    [JsonPropertyName("played")]
    public bool Played { get; set; }

    [JsonPropertyName("resume_seconds")]
    public int ResumeSeconds { get; set; }
}

public sealed class TvLibraryRefreshRequest
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("item_id")]
    public string? ItemId { get; set; }

    [JsonPropertyName("tmdb_id")]
    public string? TmdbId { get; set; }

    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class TvLibraryRefreshResponse
{
    [JsonPropertyName("accepted")]
    public bool Accepted { get; set; }

    [JsonPropertyName("scope")]
    public string Scope { get; set; } = string.Empty;

    [JsonPropertyName("hint_recorded")]
    public bool HintRecorded { get; set; }
}

public sealed class TvConnectedEvent
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; init; } = 1;

    [JsonPropertyName("revision")]
    public string Revision { get; init; } = string.Empty;
}

public sealed class TvUserDataUpdateRequest
{
    [JsonPropertyName("played")]
    public bool? Played { get; set; }

    [JsonPropertyName("favorite")]
    public bool? Favorite { get; set; }

    [JsonPropertyName("reset_resume")]
    public bool? ResetResume { get; set; }
}

public sealed class TvUserDataUpdateResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("item_id")]
    public string ItemId { get; set; } = string.Empty;

    [JsonPropertyName("played")]
    public bool Played { get; set; }

    [JsonPropertyName("is_favorite")]
    public bool IsFavorite { get; set; }

    [JsonPropertyName("resume_seconds")]
    public int ResumeSeconds { get; set; }
}

public sealed class TvDiagnosticsPathMapping
{
    [JsonPropertyName("server_prefix")]
    public string ServerPrefix { get; init; } = string.Empty;

    [JsonPropertyName("client_prefix")]
    public string ClientPrefix { get; init; } = string.Empty;

    [JsonPropertyName("server_path_exists")]
    public bool ServerPathExists { get; init; }
}

public sealed class TvDiagnosticsLibrary
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("collection_type")]
    public string? CollectionType { get; init; }

    [JsonPropertyName("locations_count")]
    public int LocationsCount { get; init; }
}

public sealed class TvDiagnosticsResponse
{
    [JsonPropertyName("api_version")]
    public int ApiVersion { get; init; } = 1;

    [JsonPropertyName("companion_version")]
    public string CompanionVersion { get; init; } = string.Empty;

    [JsonPropertyName("server_id")]
    public string ServerId { get; init; } = string.Empty;

    [JsonPropertyName("user_name")]
    public string UserName { get; init; } = string.Empty;

    [JsonPropertyName("is_administrator")]
    public bool IsAdministrator { get; init; }

    [JsonPropertyName("artwork_available")]
    public bool ArtworkAvailable { get; init; }

    [JsonPropertyName("artwork_revision")]
    public string ArtworkRevision { get; init; } = string.Empty;

    [JsonPropertyName("active_sse_clients")]
    public int ActiveSseClients { get; init; }

    [JsonPropertyName("handoff_hints_count")]
    public int HandoffHintsCount { get; init; }

    [JsonPropertyName("path_mappings")]
    public IReadOnlyList<TvDiagnosticsPathMapping> PathMappings { get; init; } = [];

    [JsonPropertyName("libraries")]
    public IReadOnlyList<TvDiagnosticsLibrary> Libraries { get; init; } = [];
}
