using System.Net.Http.Headers;
using System.Text.Json;
using PeabeeessKids;
using Xunit;

public class OfflineTests
{
    private static readonly Episode Item = Catalog.Shows[0].Episodes[0];

    [Fact]
    public void DefaultInstallDoesNotContactProvidersOrSaveEpisodes()
    {
        var settings = new Settings();
        Assert.False(settings.EnableChannel);
        Assert.Empty(settings.OfflineSeries);
        Assert.False(new KidsChannel().IsEnabledFor("viewer"));
        Assert.Equal(["wild-kratts", "sesame-street"], settings.AvailableSeries.Keys);
        settings.EnableChannel = true;
        settings.OfflineSeries = ["wild-kratts"];
        Assert.True(settings.Selected(Catalog.Shows[0]));
        Assert.False(settings.Selected(Catalog.Shows[1]));
    }

    private static HttpResponseMessage Mp4(string content)
    {
        var response = new HttpResponseMessage { Content = new ByteArrayContent(System.Text.Encoding.ASCII.GetBytes(content)) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        return response;
    }

    [Fact]
    public async Task SavedFileWorksUntilExpiryAndOnlyStoresLocalMetadata()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var store = new EpisodeStore(temp.FullName);
            var now = DateTimeOffset.UtcNow;
            var listing = new Listing("Test", 300, now.AddHours(2), Redirect: "secret-redirect", Download: "secret-link");
            using var good = Mp4("0000ftyp0000");
            await store.Save(Item, listing, good, default);
            Assert.NotNull(new EpisodeStore(temp.FullName).Get(Item, now));
            Assert.Null(store.Get(Item, now.AddMinutes(111)));
            Assert.Null(store.Get(Item, now.AddHours(2)));
            var meta = Assert.Single(temp.GetFiles("*.json"));
            Assert.DoesNotContain("secret", File.ReadAllText(meta.FullName));
            using var bad = Mp4("invalid-file");
            await Assert.ThrowsAsync<InvalidDataException>(() => store.Save(Item, listing, bad, default));
            using var interrupted = Mp4("0000ftyp0000");
            interrupted.Content.Headers.ContentLength = 123;
            await Assert.ThrowsAsync<InvalidDataException>(() => store.Save(Item, listing, interrupted, default));
            using var cancelled = Mp4("0000ftyp0000");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.Save(Item, listing, cancelled, new CancellationToken(true)));
            Assert.NotNull(store.Get(Item, now));
            Assert.Empty(temp.GetFiles("*.partial"));
            store.Remove(Item);
            Assert.Empty(temp.GetFiles());
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData("https://kids.pbs-video.pbs.org/a.mp4", true)]
    [InlineData("http://kids.pbs-video.pbs.org/a.mp4", false)]
    [InlineData("https://kids.pbs-video.pbs.org/a.mp4?token=foo", false)]
    [InlineData("https://kids.pbs-video.pbs.org/a.m3u8", false)]
    [InlineData("https://other.example/a.mp4", false)]
    public void DownloadRequiresPlainPbsMp4(string url, bool accepted) =>
        Assert.Equal(accepted, Catalog.AllowedTarget(new Uri(url), ".mp4"));

    [Theory]
    [InlineData(216851, "Wild Kratts", "static.tvmaze.com", true)]
    [InlineData(78419, "Wild Kratts", "static.tvmaze.com", false)]
    [InlineData(216851, "Other", "static.tvmaze.com", false)]
    [InlineData(216851, "Wild Kratts", "example.org", false)]
    public void ArtworkRequiresMatchedSeries(int tvdb, string title, string host, bool accepted)
    {
        var row = JsonSerializer.SerializeToElement(new
        {
            id = 9188, name = title, externals = new { thetvdb = tvdb },
            image = new { original = $"https://{host}/uploads/images/original_untouched/32/81100.jpg" }
        });
        Assert.Equal(accepted, Catalog.ReadPoster(row, Catalog.Shows[0]) is not null);
    }

    [Fact]
    public void GraphErrorsAreDifferentFromRemovedEpisodes()
    {
        var show = Catalog.Shows[0];
        var error = JsonSerializer.SerializeToElement(new { errors = new[] { "timeout" } });
        var gone = JsonSerializer.SerializeToElement(new { data = new { v0 = (string?)null } });
        Assert.Throws<InvalidDataException>(() => Catalog.MatchesEpisode(error, show, Item));
        Assert.False(Catalog.MatchesEpisode(gone, show, Item));
        var asset = new { legacy_tp_media_id = Item.MediaId, season_number = show.Season, episode_number = Item.Number };
        var record = new { videoType = "fullEpisode", mediaManagerAsset = asset };
        var match = JsonSerializer.SerializeToElement(new { data = new { v0 = record } });
        Assert.True(Catalog.MatchesEpisode(match, show, Item));
        Assert.False(Catalog.MatchesEpisode(match, show, Item with { Number = 100 }));
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("no-download", true)]
    [InlineData("wrong-id", false)]
    [InlineData("wrong-show", false)]
    [InlineData("drm", false)]
    [InlineData("no-drm-info", false)]
    [InlineData("expired", false)]
    [InlineData("unknown-expiry", false)]
    [InlineData("near-expiry", false)]
    [InlineData("clip", false)]
    [InlineData("other-host", false)]
    public void PlaybackRequiresMatchingPublicEpisode(string scenario, bool available)
    {
        var show = Catalog.Shows[0];
        var now = DateTimeOffset.UtcNow;
        var row = new
        {
            id = scenario == "wrong-id" ? "other" : Item.MediaId,
            program = new { slug = scenario == "wrong-show" ? "other" : show.Slug },
            title = "Test", content_type = "video", video_type = scenario == "clip" ? "Clip" : "Episode",
            is_movie = false, duration = 1500,
            expire_date = scenario == "unknown-expiry" ? (DateTimeOffset?)null : now.AddMinutes(scenario switch { "expired" => -10, "near-expiry" => 10, _ => 60 }),
            drm = scenario == "no-drm-info" ? null : new
            {
                fairplay_license = (string?)null, widevine_license = scenario == "drm" ? "present" : null
            },
            mp4 = scenario == "no-download" ? "https://other.example/video.mp4" : "https://urs.pbs.org/redirect/y/p/pbs-kids/",
            URI = scenario == "other-host" ? "https://example.org/redirect/x/p/pbs-kids/" :
                "https://urs.pbs.org/redirect/x/p/pbs-kids/"
        };
        var data = JsonSerializer.SerializeToElement(new { collections = new { episodes = new { content = new[] { row } } } });
        var listing = Catalog.ReadListing(data, show, Item, now);
        Assert.Equal(available, listing is not null);
        Assert.Equal(available && scenario != "no-download", listing?.Download is not null);
    }
}
