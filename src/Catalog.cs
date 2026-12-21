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
        new("wild-kratts", "Wild Kratts", 1, [new("2065627471", 26)], TvMaze: 9188, Tvdb: 216851),
        new("sesame-street", "Sesame Street", 54, [new("3097350011", 14)], TvMaze: 6544, Tvdb: 78419)
    ];

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    internal static async Task<string?> Poster(Show show, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var url = $"https://api.tvmaze.com/shows/{show.TvMaze}";
            using var data = JsonDocument.Parse(await Client.GetByteArrayAsync(url, timeout.Token));
            return ReadPoster(data.RootElement, show);
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null; // Artwork outages should not hide the series.
        }
    }

    internal static string? ReadPoster(JsonElement data, Show show)
    {
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt32(out var maze) || maze != show.TvMaze
            || !data.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() != show.Title
            || !data.TryGetProperty("externals", out var external) || external.ValueKind != JsonValueKind.Object
            || !external.TryGetProperty("thetvdb", out var tvdb) || tvdb.ValueKind != JsonValueKind.Number
            || !tvdb.TryGetInt32(out var number) || number != show.Tvdb
            || !data.TryGetProperty("image", out var image) || image.ValueKind != JsonValueKind.Object)
            return null;

        var poster = Text(image, "original") ?? Text(image, "medium");
        return poster is not null && Regex.IsMatch(poster,
            @"\Ahttps://static[.]tvmaze[.]com/uploads/images/(original_untouched|medium_portrait)/[0-9]+/[0-9]+[.](jpg|png)\z")
            ? poster : null;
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

            var image = row.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object
                ? Text(images, "mezzanine") : null;
            if (image is not null && !Regex.IsMatch(image, @"\Ahttps://image[.]pbs[.]org/video-assets/[-a-zA-Z0-9_/]+[.](jpg|png)\z"))
                image = null;
            var mp4 = Text(row, "mp4");
            var listing = new Listing(title, seconds, expires, image, Text(row, "short_description"), uri,
                IsRedirect(mp4) ? mp4 : null);
            return listing.Available(now) ? listing : null;
        }

        return null;
    }

    private static async Task<Listing?> GetListing(Show show, Episode episode, CancellationToken token)
    {
        var url = $"https://content.services.pbskids.org/v2/kidspbsorg/programs/{show.Slug}/";
        using var json = JsonDocument.Parse(await Client.GetByteArrayAsync(url, token));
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
