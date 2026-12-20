using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace PeabeeessKids;

public sealed class Settings : BasePluginConfiguration;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer xml) : BasePlugin<Settings>(paths, xml)
{
    public override Guid Id => new("c10c8181-0f53-41c4-b3c6-1e6dc1edb760");
    public override string Name => "Peabeeess Kids";
    public override string Description => "Private channel experiment using synthetic fixtures.";
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost) =>
        services.AddSingleton<IChannel, KidsChannel>();
}

public sealed class KidsChannel : IChannel, IRequiresMediaInfoCallback
{
    // The name participates in Jellyfin's item IDs. Keep it and the fixture keys stable.
    public string Name => "PBS KIDS (fixtures)";
    public string Description => "Fictional shows and locally generated test video.";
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

    public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = Children(query.FolderId).ToList();
        return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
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
        return Task.FromResult(Resolve(id));
    }

    private static IEnumerable<MediaSourceInfo> Resolve(string id)
    {
        if (!Shows.Any(s => s.Episodes.Any(e => id == s.EpisodeId(e))))
        {
            return [];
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
                    MediaStreams =
                    [
                        new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264",
                            Width = 480, Height = 270, AverageFrameRate = 12, PixelFormat = "yuv420p" },
                        new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac",
                            Channels = 2, SampleRate = 48000, IsDefault = true }
                    ]
                }];
            }
        }

        return [];
    }
}
