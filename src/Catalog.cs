using System.Net;
using System.Net.Http.Json;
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

// Only these pre-matched shows and media IDs are eligible. URLs come from their public listings.
internal static class Catalog
{
    internal const string ChannelName = "PBS KIDS";
    internal static bool EnabledByDefault => false;
    internal static ImageType[] ChannelImages => [];
    internal static DynamicImageResponse ChannelImage(ImageType type) => new();

    internal static readonly Show[] Shows =
    [
        new("wild-kratts", "Wild Kratts", 1, [new("2065627471", 26)]),
        new("sesame-street", "Sesame Street", 54, [new("3097350011", 14)])
    ];

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    private static async Task<JsonDocument> ProgramFeed(Show show, CancellationToken token)
    {
        var url = $"https://content.services.pbskids.org/v2/kidspbsorg/programs/{show.Slug}/";
        return JsonDocument.Parse(await Client.GetByteArrayAsync(url, token));
    }

    internal static async Task<SeriesMetadata?> GetSeries(Show show, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var feed = await ProgramFeed(show, timeout.Token);
            return ReadSeries(feed.RootElement, show);
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null; // Keep the folder browsable during a provider outage.
        }
    }

    internal static SeriesMetadata? ReadSeries(JsonElement feed, Show show)
    {
        if (feed.ValueKind != JsonValueKind.Object || !feed.TryGetProperty("object", out var row)
            || row.ValueKind != JsonValueKind.Object || Text(row, "content_type") != "program"
            || Text(row, "slug") != show.Slug || Text(row, "title") != show.Title)
            return null;

        return new(Image(row, "poster_2x3", "contentchannels"), Description(row));
    }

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

    internal static Listing? ReadListing(JsonElement feed, Show show, Episode episode, DateTimeOffset now)
    {
        foreach (var row in feed.GetProperty("collections").GetProperty("episodes").GetProperty("content").EnumerateArray())
        {
            if (row.GetProperty("id").GetString() != episode.MediaId)
                continue;

            var title = row.GetProperty("title").GetString();
            var uri = row.GetProperty("URI").GetString();
            if (row.GetProperty("program").GetProperty("slug").GetString() != show.Slug
                || row.GetProperty("content_type").GetString() != "video"
                || row.GetProperty("video_type").GetString() != "Episode"
                || row.GetProperty("is_movie").ValueKind != JsonValueKind.False
                || string.IsNullOrWhiteSpace(title) || title.Length > 256
                || !row.GetProperty("duration").TryGetInt32(out var seconds) || seconds is <= 0 or > 7200
                || !row.TryGetProperty("expire_date", out var end) || end.ValueKind != JsonValueKind.String
                || !end.TryGetDateTimeOffset(out var expires)
                || !row.TryGetProperty("drm", out var drm) || drm.ValueKind != JsonValueKind.Object
                || !drm.TryGetProperty("fairplay_license", out _) || !drm.TryGetProperty("widevine_license", out _)
                || drm.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.Null)
                || !IsRedirect(uri))
                return null;

            var image = Image(row, "mezzanine", "video-assets");
            var mp4 = Text(row, "mp4");
            var listing = new Listing(title, seconds, expires, image, Description(row), uri,
                IsRedirect(mp4) ? mp4 : null, ReadSeries(feed, show));
            return listing.Available(now) ? listing : null;
        }

        return null;
    }

    private static async Task<Listing?> GetListing(Show show, Episode episode, CancellationToken token)
    {
        using var json = await ProgramFeed(show, token);
        return ReadListing(json.RootElement, show, episode, DateTimeOffset.UtcNow);
    }

    internal static async Task<Listing?> ConfirmEpisode(Show show, Episode episode, CancellationToken token)
    {
        // The REST Episode bucket can contain podcasts or shorts. Check the exact type by media ID.
        var listing = await GetListing(show, episode, token);
        if (listing is null)
            return null;

        var query = $$"""
            query VideoTypes {
                v0: getVideoByTpMediaId(tpMediaId: "{{episode.MediaId}}") {
                    videoType mediaManagerAsset { legacy_tp_media_id season_number episode_number }
                }
            }
            """;
        using var response = await Client.PostAsJsonAsync("https://graph.services.pbskids.org/graphql", new { query }, token);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return MatchesEpisode(result.RootElement, show, episode) ? listing : null;
    }

    internal static bool MatchesEpisode(JsonElement result, Show show, Episode episode)
    {
        // A failed lookup is not evidence of removal. The sync task keeps still-valid files on error.
        if (result.TryGetProperty("errors", out _)
            || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("v0", out var video))
            throw new InvalidDataException("The episode metadata lookup failed.");

        if (video.ValueKind != JsonValueKind.Object
            || !video.TryGetProperty("mediaManagerAsset", out var asset) || asset.ValueKind != JsonValueKind.Object)
            return false;

        return video.GetProperty("videoType").GetString() == "fullEpisode"
            && asset.GetProperty("legacy_tp_media_id").GetString() == episode.MediaId
            && asset.GetProperty("season_number").ValueKind == JsonValueKind.Number
            && asset.GetProperty("season_number").GetInt32() == show.Season
            && asset.GetProperty("episode_number").ValueKind == JsonValueKind.Number
            && asset.GetProperty("episode_number").GetInt32() == episode.Number;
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
