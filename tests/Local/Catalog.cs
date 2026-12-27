using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace PeabeeessKids;

// This provider exists only in the non-publishable local project.
internal static class Catalog
{
    private const string Root = "/fixtures";
    internal const string ChannelName = "PBS KIDS (fixtures)";
    internal static bool EnabledByDefault => true;
    internal static long Revision => 1;
    internal static bool Listed(Episode episode) => true;
    internal static bool Confirmed(Show show) => true;
    internal static void Initialize(string folder, EpisodeStore store) { }
    internal static Task Refresh(Plugin plugin, IProgress<double> progress, CancellationToken token) => Task.CompletedTask;
    internal static bool ProviderError(Exception ex) => ex is IOException or InvalidDataException;
    internal static ImageType[] ChannelImages => [ImageType.Primary];

    private static readonly (string Id, string Title, int Number, string Type)[] Rows =
    [
        ("orbit-rings", "Counting Rings", 2, "fullEpisode"),
        ("orbit-moons", "Many Moons", 1, "fullEpisode"),
        ("orbit-moons", "Many Moons (featured)", 1, "fullEpisode"),
        ("orbit-preview", "Sneak Peek", 3, "clip"),
        ("reef-tide", "High Tide", 1, "fullEpisode"),
        ("reef-kelp", "Kelp Forest (ASL)", 2, "fullEpisode")
    ];
    private static Episode[] Episodes(string slug) => Rows
        .Where(row => row.Id.StartsWith(slug + "-") && row.Type == "fullEpisode")
        .DistinctBy(row => row.Id).OrderBy(row => row.Number)
        .Select(row => new Episode(row.Id, row.Number, new Listing(row.Title, 360, DateTimeOffset.MaxValue))).ToArray();

    internal static readonly Show[] Shows =
    [
        new("orbit", "Orbit Workshop", 1, Episodes("orbit")),
        new("reef", "Reef Rangers", 1, Episodes("reef")),
        new("reef", "Reef Rangers", 2, [
            new("reef-cove", 1, new Listing("Coral Cove", 360, DateTimeOffset.MaxValue)),
            new("reef-open", 2, new Listing("Open Water", 360, DateTimeOffset.MaxValue))
        ])
    ];

    internal static DynamicImageResponse ChannelImage(ImageType type) =>
        type == ImageType.Primary && File.Exists(Root + "/channel.png")
            ? new() { HasImage = true, Stream = File.OpenRead(Root + "/channel.png"), Format = ImageFormat.Png }
            : new();

    private static SeriesMetadata Series(Show show) => new($"{Root}/{show.Slug}.png", $"Explore {show.Title}.");

    internal static Task<SeriesMetadata?> GetSeries(Show show, CancellationToken token) =>
        Task.FromResult<SeriesMetadata?>(Series(show));

    internal static Task<byte[]> ImageBytes(string path, CancellationToken token) =>
        File.ReadAllBytesAsync(path, token);

    internal static Listing? GetEpisode(Show show, Episode episode) =>
        File.Exists($"{Root}/{show.Slug}.unlisted") ? null :
            new(episode.Info!.Title, 360, DateTimeOffset.UtcNow.AddDays(1),
            $"{Root}/{show.Slug}.png", "Six-minute synthetic playback test.", Download: episode.Id + ".mp4", Series: Series(show));

    internal static Task<Dictionary<string, Listing>> CurrentListings(Show show, CancellationToken token)
    {
        var listings = new Dictionary<string, Listing>();
        foreach (var episode in Shows.Where(s => s.Slug == show.Slug).SelectMany(s => s.Episodes))
            if (GetEpisode(show, episode) is { } listing)
                listings.Add(episode.MediaId, listing);
        return Task.FromResult(listings);
    }

    private static readonly HttpClient Origin = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:8088/")
    };

    internal static Task<HttpResponseMessage> OpenDownload(Listing listing, CancellationToken token) =>
        Origin.GetAsync(listing.Download, HttpCompletionOption.ResponseHeadersRead, token);

    internal static Task<IEnumerable<MediaSourceInfo>> Resolve(Show show, Episode episode, IMediaEncoder? encoder, CancellationToken token)
    {
        foreach (var variant in new[] { "v2", "v1" })
        {
            var playlist = $"{episode.Id}-{variant}.m3u8";
            if (File.Exists($"{Root}/{playlist}"))
                return Task.FromResult<IEnumerable<MediaSourceInfo>>([new MediaSourceInfo
                {
                    Protocol = MediaProtocol.Http, Path = $"http://127.0.0.1:8088/{playlist}",
                    Name = "Synthetic HLS", Container = "hls", RunTimeTicks = TimeSpan.FromMinutes(6).Ticks,
                    IsRemote = true, SupportsDirectPlay = false, SupportsDirectStream = false,
                    MediaStreams =
                    [
                        new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264",
                            Width = 480, Height = 270, AverageFrameRate = 12, PixelFormat = "yuv420p" },
                        new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac",
                            Channels = 2, SampleRate = 48000, IsDefault = true }
                    ]
                }]);
        }
        return Task.FromResult<IEnumerable<MediaSourceInfo>>([]);
    }
}
