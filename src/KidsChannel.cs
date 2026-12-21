using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace PeabeeessKids;

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<IChannel, KidsChannel>();
        services.Configure<MvcOptions>(options => options.Filters.Add<ChannelAccess>());
    }
}

public sealed class KidsChannel(IMediaEncoder? encoder = null) : IChannel, IRequiresMediaInfoCallback
{
    // The name participates in Jellyfin's item IDs. Keep it and the fixture keys stable.
    public string Name => ChannelName;
    internal static string ChannelName => PublicTrial.Enabled ? "PBS KIDS (streaming test)" : "PBS KIDS (fixtures)";
    public string Description => PublicTrial.Enabled ? "Two streaming samples." : "Fictional shows and locally generated test video.";
    public string DataVersion => "1";
    public string HomePageUrl => string.Empty;
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
    // The provider is shared. Jellyfin applies channel policy to the normal user views.
    public bool IsEnabledFor(string userId) => true;

    private const string Root = "/fixtures";
    private static readonly long Duration = TimeSpan.FromMinutes(6).Ticks;

    private sealed record Video(string MediaId, string Title, int Number, string Type = "fullEpisode");

    private sealed record Show(string Key, string Name, Video[] Listings)
    {
        public string Id => "peabeeess-" + Key;
        public string EpisodeId(Video video) => $"{Id}-{video.MediaId}";

        // A promoted episode can appear in multiple collections. Keep the playback
        // allowlist and the season view in sync, even if the listing order changes.
        public IEnumerable<Video> Episodes => Listings
            .Where(v => v.Type == "fullEpisode")
            .DistinctBy(v => v.MediaId)
            .OrderBy(v => v.Number);
    }

    private static readonly Show[] Shows =
    [
        new("orbit", "Orbit Workshop", [
            new("rings", "Counting Rings", 2),
            new("moons", "Many Moons", 1),
            new("moons", "Many Moons (featured)", 1),
            new("preview", "Sneak Peek", 3, "clip")
        ]),
        new("reef", "Reef Rangers", [
            new("tide", "High Tide", 1),
            new("kelp", "Kelp Forest", 2)
        ])
    ];

    internal static IEnumerable<(string Series, string Id)> FixtureIds =>
        Shows.SelectMany(show => show.Episodes.Select(episode => (show.Key, show.EpisodeId(episode))));

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Episode]
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary];

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const string path = Root + "/channel.png";
        return Task.FromResult(type == ImageType.Primary && File.Exists(path)
            ? new DynamicImageResponse { HasImage = true, Stream = File.OpenRead(path), Format = ImageFormat.Png }
            : new DynamicImageResponse());
    }

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = PublicTrial.Enabled
            ? await TrialItems(query.FolderId, cancellationToken)
            : Children(query.FolderId).ToList();
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    private static async Task<List<ChannelItemInfo>> TrialItems(string? parent, CancellationToken token)
    {
        var items = new List<ChannelItemInfo>();
        foreach (var sample in PublicTrial.Programs)
        {
            if (string.IsNullOrEmpty(parent))
                items.Add(new() { Id = sample.SeriesId, Name = sample.Show, Type = ChannelItemType.Folder,
                    FolderType = ChannelFolderType.Series });
            else if (parent == sample.SeriesId)
                items.Add(new() { Id = sample.SeasonId, SeriesName = sample.Show, Name = $"Season {sample.Season}",
                    Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Season, IndexNumber = sample.Season });
            else if (parent == sample.SeasonId && await PublicTrial.ConfirmEpisode(sample, token) is { } episode)
                items.Add(new() { Id = sample.EpisodeId, Name = episode.Title, SeriesName = sample.Show,
                    Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
                    ContentType = ChannelMediaContentType.Episode, ParentIndexNumber = sample.Season,
                    IndexNumber = sample.Number, RunTimeTicks = TimeSpan.FromSeconds(episode.Seconds).Ticks,
                    MediaSources = [new MediaSourceInfo { Type = MediaSourceType.Placeholder }] });
        }

        return items;
    }

    private static IEnumerable<ChannelItemInfo> Children(string? parent)
    {
        foreach (var show in Shows)
        {
            var id = show.Id;
            var seasonId = id + "-s1";
            var art = $"{Root}/{show.Key}.png";

            if (string.IsNullOrEmpty(parent))
            {
                yield return new ChannelItemInfo
                {
                    Id = id, Name = show.Name, Type = ChannelItemType.Folder,
                    FolderType = ChannelFolderType.Series, ImageUrl = art, OfficialRating = "TV-Y"
                };
            }
            else if (parent == id)
            {
                yield return new ChannelItemInfo
                {
                    Id = seasonId, Name = "Season 1", SeriesName = show.Name, IndexNumber = 1,
                    Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Season,
                    ImageUrl = art, OfficialRating = "TV-Y"
                };
            }
            else if (parent == seasonId)
            {
                foreach (var episode in show.Episodes)
                {
                    yield return new ChannelItemInfo
                    {
                        Id = show.EpisodeId(episode), Name = episode.Title, SeriesName = show.Name,
                        ParentIndexNumber = 1, IndexNumber = episode.Number, Type = ChannelItemType.Media,
                        MediaType = ChannelMediaType.Video, ContentType = ChannelMediaContentType.Episode,
                        RunTimeTicks = Duration, OfficialRating = "TV-Y", ImageUrl = art,
                        Overview = "Six-minute synthetic playback test.",
                        // Avoid persisting a short-lived URL in Jellyfin's browse cache.
                        MediaSources = [new MediaSourceInfo { Type = MediaSourceType.Placeholder }]
                    };
                }
            }
        }
    }

    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!PublicTrial.Enabled)
            return Task.FromResult(Resolve(id));

        return encoder is null
            ? Task.FromResult<IEnumerable<MediaSourceInfo>>([])
            : PublicTrial.Resolve(id, encoder, cancellationToken);
    }

    private static IEnumerable<MediaSourceInfo> Resolve(string id)
    {
        var fixture = FixtureIds.FirstOrDefault(item => item.Id == id);
        if (fixture.Id is null)
        {
            return [];
        }

        if (Plugin.Instance is { } plugin && plugin.Configuration.Selected(fixture.Series))
        {
            var path = Path.Combine(plugin.OfflineRoot, id + ".mp4");
            if (File.Exists(path))
            {
                return [new MediaSourceInfo
                {
                    Protocol = MediaProtocol.File, Path = path, Container = "mp4", Name = "Offline copy",
                    Size = new FileInfo(path).Length, RunTimeTicks = Duration, MediaStreams = FixtureStreams()
                }];
            }
        }

        // The disposable origin and Jellyfin share the same read-only fixtures.
        // Rotate by replacing v1 with v2. Missing both means unavailable.
        foreach (var variant in new[] { "v2", "v1" })
        {
            var playlist = $"{id}-{variant}.m3u8";
            if (File.Exists($"{Root}/{playlist}"))
            {
                return [new MediaSourceInfo
                {
                    Protocol = MediaProtocol.Http, Path = $"http://127.0.0.1:8088/{playlist}",
                    Name = "Synthetic HLS", Container = "hls", RunTimeTicks = Duration,
                    IsRemote = true, SupportsDirectPlay = false, SupportsDirectStream = false,
                    MediaStreams = FixtureStreams()
                }];
            }
        }

        return [];
    }

    private static MediaStream[] FixtureStreams() =>
    [
        new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264",
            Width = 480, Height = 270, AverageFrameRate = 12, PixelFormat = "yuv420p" },
        new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac",
            Channels = 2, SampleRate = 48000, IsDefault = true }
    ];
}
