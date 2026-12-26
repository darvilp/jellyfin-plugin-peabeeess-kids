using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace PeabeeessKids;

internal static partial class Catalog
{
    internal const string ChannelName = "PBS KIDS";
    internal static bool EnabledByDefault => false;
    internal static ImageType[] ChannelImages => [];
    internal static DynamicImageResponse ChannelImage(ImageType type) => new();

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    private static async Task<JsonDocument> ProgramFeed(Show show, CancellationToken token)
    {
        var url = $"https://content.services.pbskids.org/v2/kidspbsorg/programs/{show.Slug}/";
        return JsonDocument.Parse(await Client.GetByteArrayAsync(url, token));
    }

    internal static Task<SeriesMetadata?> GetSeries(Show show, CancellationToken token) =>
        Task.FromResult(show.Metadata);

    internal static bool Listed(Episode episode) => episode.Info?.Available(DateTimeOffset.UtcNow) == true;

    internal static Listing? GetEpisode(Show show, Episode episode) => Listed(episode) ? episode.Info : null;

    internal static SeriesMetadata? ReadSeries(JsonElement feed, Show show)
    {
        if (feed.ValueKind != JsonValueKind.Object || !feed.TryGetProperty("object", out var row)
            || row.ValueKind != JsonValueKind.Object || Text(row, "content_type") != "program"
            || Text(row, "slug") != show.Slug || Text(row, "title") != show.Title)
            return null;

        return new(SeriesImage(row), Description(row));
    }

    private static string? SeriesImage(JsonElement row) =>
        Image(row, "poster_2x3", "contentchannels") ?? Image(row, "mezzanine_16x9", "contentchannels");

    private static string? Description(JsonElement row)
    {
        foreach (var key in new[] { "description", "short_description" })
        {
            var text = Text(row, key)?.Trim();
            if (text is { Length: > 0 and <= 4096 })
                return text;
        }
        return null;
    }

    private static string? Image(JsonElement row, string field, string folder)
    {
        if (!row.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object)
            return null;
        var url = Text(images, field);
        return AllowedImage(url, folder) ? url : null;
    }

    private static bool AllowedImage(string? url, string folder) =>
        url is { Length: <= 1024 } && url.StartsWith($"https://image.pbs.org/{folder}/", StringComparison.Ordinal)
        && Regex.IsMatch(url, @"\Ahttps://image[.]pbs[.]org/[-a-zA-Z0-9_/]+[.](jpg|png)\z");

    internal static Task<byte[]> ImageBytes(string url, CancellationToken token)
    {
        if (!AllowedImage(url, "contentchannels") && !AllowedImage(url, "video-assets"))
            throw new InvalidDataException("Unexpected PBS image path.");
        return Client.GetByteArrayAsync(url, token);
    }

    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsRedirect(string? uri) => uri is not null
        && Regex.IsMatch(uri, @"\Ahttps://urs[.]pbs[.]org/redirect/[a-zA-Z0-9_-]+/p/pbs-kids/\z");

    private static bool HasType(JsonElement row, string key, JsonValueKind type) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == type;

    // Episode rails also contain podcasts, shorts and repeated promotions. Only these
    // candidates can proceed to the exact PBS type check. Never follow a feed-supplied API URL.
    internal static Dictionary<string, Listing> ReadListings(JsonElement feed, Show show, DateTimeOffset now)
    {
        var collections = feed.GetProperty("collections");
        var series = ReadSeries(feed, show);
        var listings = new Dictionary<string, Listing>();
        foreach (var key in new[] { "episodes", "promoted_content", "clips" })
        {
            if (key != "episodes" && !collections.TryGetProperty(key, out _))
                continue;
            foreach (var row in collections.GetProperty(key).GetProperty("content").EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || Text(row, "content_type") != "video"
                    || Text(row, "video_type") != "Episode" || !HasType(row, "is_movie", JsonValueKind.False)
                    || !HasType(row, "program", JsonValueKind.Object)
                    || Text(row.GetProperty("program"), "slug") != show.Slug
                    || Text(row, "id") is not { } id || !ValidId(id) || listings.ContainsKey(id)
                    || Text(row, "title")?.Trim() is not { Length: > 0 and <= 256 } title
                    || !HasType(row, "duration", JsonValueKind.Number)
                    || !row.GetProperty("duration").TryGetInt32(out var seconds) || seconds is <= 0 or > 7200
                    || !row.TryGetProperty("expire_date", out var end)
                    || !HasType(row, "drm", JsonValueKind.Object)
                    || !Clear(row.GetProperty("drm")) || !IsRedirect(Text(row, "URI")))
                    continue;

                // PBS uses an explicit null for some currently listed episodes. They can
                // stream after revalidation but have no known offline availability window.
                var expires = now.AddHours(12);
                if (end.ValueKind != JsonValueKind.Null &&
                    (end.ValueKind != JsonValueKind.String || !end.TryGetDateTimeOffset(out expires)))
                    continue;
                var mp4 = Text(row, "mp4");
                var listing = new Listing(title, seconds, expires, Image(row, "mezzanine", "video-assets"),
                    Description(row), Text(row, "URI"), end.ValueKind != JsonValueKind.Null && IsRedirect(mp4) ? mp4 : null, series);
                if (listing.Available(now))
                    listings.Add(id, listing);
            }
        }
        return listings;
    }

    private static bool Clear(JsonElement drm) =>
        drm.TryGetProperty("fairplay_license", out _) && drm.TryGetProperty("widevine_license", out _)
        && drm.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.Null);

    internal static async Task<Dictionary<string, Listing>> CurrentListings(Show show, CancellationToken token)
    {
        using var feed = await ProgramFeed(show, token);
        if (ReadSeries(feed.RootElement, show) is null)
            throw new InvalidDataException("PBS program identity changed.");
        return ReadListings(feed.RootElement, show, DateTimeOffset.UtcNow);
    }

    // Recheck the same media ID and the current PBS listing at playback time.
    private static async Task<Listing?> GetListing(Show show, Episode episode, CancellationToken token)
    {
        if (episode.Info is null)
            return null;
        var listings = await CurrentListings(show, token);
        return listings.GetValueOrDefault(episode.MediaId);
    }

    internal static bool AllowedTarget(Uri url, string extension) =>
        url.IsAbsoluteUri && url.Scheme == "https" && url.Authority == "kids.pbs-video.pbs.org"
        && url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0
        && url.AbsolutePath.EndsWith(extension, StringComparison.Ordinal);

    private static async Task<Uri?> Redirect(string? link, string extension, CancellationToken token)
    {
        if (!IsRedirect(link))
            return null;
        using var redirect = await Client.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, token);
        return redirect.StatusCode == HttpStatusCode.Found && redirect.Headers.Location is { } url
            && AllowedTarget(url, extension) ? url : null;
    }

    internal static async Task<HttpResponseMessage> OpenDownload(Listing listing, CancellationToken token)
    {
        var url = await Redirect(listing.Download, ".mp4", token)
            ?? throw new InvalidDataException("No eligible PBS MP4 redirect.");
        return await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
    }

    internal static async Task<IEnumerable<MediaSourceInfo>> Resolve(
        Show show, Episode episode, IMediaEncoder? encoder, CancellationToken token)
    {
        if (encoder is null || await GetListing(show, episode, token) is not { } listing
            || !Plugin.AslEpisodes.Includes(listing.Title)
            || await Redirect(listing.Redirect, ".m3u8", token) is not { } url)
            return [];

        var master = await Client.GetStringAsync(url, token);
        if (!master.StartsWith("#EXTM3U", StringComparison.Ordinal)
            || !master.Contains("#EXT-X-STREAM-INF:") || master.Contains("#EXT-X-KEY:")
            || master.Contains("#EXT-X-SESSION-KEY:"))
            return [];

        var source = new MediaSourceInfo
        {
            Protocol = MediaProtocol.Http, Path = url.AbsoluteUri, Container = "hls",
            IsRemote = true, SupportsDirectPlay = false, SupportsDirectStream = false,
            Name = "PBS KIDS", RunTimeTicks = TimeSpan.FromSeconds(listing.Seconds).Ticks
        };
        var media = await encoder.GetMediaInfo(new MediaInfoRequest
        {
            MediaType = DlnaProfileType.Video, MediaSource = source
        }, token);
        // Jellyfin 12.4 maps by position within the source, even when Index is set.
        // Removing another rendition or a subtitle would shift the video and audio maps.
        if (!media.MediaStreams.Any(s => s.Type == MediaStreamType.Video && s.Codec == "h264")
            || !media.MediaStreams.Any(s => s.Type == MediaStreamType.Audio && s.Codec == "aac"))
            return [];

        source.MediaStreams = media.MediaStreams.OrderBy(s => s.Index).ToArray();
        return [source];
    }
}
