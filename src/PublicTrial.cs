using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace PeabeeessKids;

// An explicit two-item experiment. The normal channel never contacts PBS.
// No arbitrary program IDs, playlist URLs, cookies, login, or offline copies.
internal static class PublicTrial
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("PEABEEESS_PUBLIC_TRIAL") == "1";
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    internal record Sample(string Slug, string Show, string MediaId, int Season, int Number)
    {
        public string SeriesId => "peabeeess-trial-" + Slug;
        public string SeasonId => $"{SeriesId}-s{Season}";
        public string EpisodeId => "peabeeess-pbs-" + MediaId;
    }

    internal static readonly Sample[] Programs =
    [
        new("wild-kratts", "Wild Kratts", "2065627471", 1, 26),
        new("sesame-street", "Sesame Street", "3097350011", 54, 14)
    ];

    internal record Listing(string Title, int Seconds, string Redirect);

    internal static Listing? ReadListing(JsonElement feed, Sample sample, DateTimeOffset now)
    {
        foreach (var row in feed.GetProperty("collections").GetProperty("episodes").GetProperty("content").EnumerateArray())
        {
            if (row.GetProperty("id").GetString() != sample.MediaId)
                continue;

            var title = row.GetProperty("title").GetString();
            var uri = row.GetProperty("URI").GetString();
            if (row.GetProperty("program").GetProperty("slug").GetString() != sample.Slug
                || row.GetProperty("content_type").GetString() != "video"
                || row.GetProperty("video_type").GetString() != "Episode"
                || row.GetProperty("is_movie").ValueKind != JsonValueKind.False
                || string.IsNullOrWhiteSpace(title) || title.Length > 256
                || !row.GetProperty("duration").TryGetInt32(out var seconds) || seconds is <= 0 or > 7200
                || !row.TryGetProperty("expire_date", out var end) || end.ValueKind != JsonValueKind.String
                || !end.TryGetDateTimeOffset(out var expires)
                || expires <= now.AddMinutes(5).AddSeconds(seconds)
                || !row.TryGetProperty("drm", out var drm) || drm.ValueKind != JsonValueKind.Object
                || !drm.TryGetProperty("fairplay_license", out _) || !drm.TryGetProperty("widevine_license", out _)
                || drm.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.Null)
                || uri is null || !Regex.IsMatch(uri, @"\Ahttps://urs[.]pbs[.]org/redirect/[a-zA-Z0-9_-]+/p/pbs-kids/\z"))
                return null;

            return new Listing(title, seconds, uri);
        }

        return null;
    }

    private static async Task<Listing?> GetListing(Sample sample, CancellationToken token)
    {
        var url = $"https://content.services.pbskids.org/v2/kidspbsorg/programs/{sample.Slug}/";
        using var json = JsonDocument.Parse(await Client.GetByteArrayAsync(url, token));
        return ReadListing(json.RootElement, sample, DateTimeOffset.UtcNow);
    }

    internal static async Task<Listing?> ConfirmEpisode(Sample sample, CancellationToken token)
    {
        // The REST Episode bucket can contain podcasts or shorts. Check the exact type by media ID.
        var listing = await GetListing(sample, token);
        if (listing is null)
            return null;

        var query = $$"""
            query VideoTypes {
                v0: getVideoByTpMediaId(tpMediaId: "{{sample.MediaId}}") {
                    videoType mediaManagerAsset { legacy_tp_media_id season_number episode_number }
                }
            }
            """;
        using var response = await Client.PostAsJsonAsync("https://graph.services.pbskids.org/graphql", new { query }, token);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (result.RootElement.TryGetProperty("errors", out _)
            || !result.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("v0", out var video) || video.ValueKind != JsonValueKind.Object
            || !video.TryGetProperty("mediaManagerAsset", out var asset) || asset.ValueKind != JsonValueKind.Object)
            return null;

        return video.GetProperty("videoType").GetString() == "fullEpisode"
            && asset.GetProperty("legacy_tp_media_id").GetString() == sample.MediaId
            && asset.GetProperty("season_number").ValueKind == JsonValueKind.Number
            && asset.GetProperty("season_number").GetInt32() == sample.Season
            && asset.GetProperty("episode_number").ValueKind == JsonValueKind.Number
            && asset.GetProperty("episode_number").GetInt32() == sample.Number ? listing : null;
    }

    internal static async Task<IEnumerable<MediaSourceInfo>> Resolve(
        string id, IMediaEncoder encoder, CancellationToken token)
    {
        var sample = Programs.SingleOrDefault(s => s.EpisodeId == id);
        if (sample is null || await GetListing(sample, token) is not { } listing)
            return [];

        using var redirect = await Client.GetAsync(listing.Redirect, HttpCompletionOption.ResponseHeadersRead, token);
        if (redirect.StatusCode != HttpStatusCode.Found
            || redirect.Headers.Location is not { IsAbsoluteUri: true } url
            || url.Scheme != "https" || url.Authority != "kids.pbs-video.pbs.org"
            || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0
            || !url.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal))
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
            Name = "PBS KIDS streaming sample", RunTimeTicks = TimeSpan.FromSeconds(listing.Seconds).Ticks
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
