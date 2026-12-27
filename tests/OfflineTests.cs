using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using PeabeeessKids;
using Xunit;

public class OfflineTests
{
    private static readonly Episode Item = new("2065627471", 26);
    private static readonly Show First = new("wild-kratts", "Wild Kratts", 1, [Item]);
    private static readonly Show Second = new("sesame-street", "Sesame Street", 54, [new("3097350011", 14)]);

    [Fact]
    public void DefaultInstallDoesNotContactProvidersOrSaveEpisodes()
    {
        var settings = new Settings();
        Assert.False(settings.EnableChannel);
        Assert.Equal(AslMode.All, settings.AslEpisodes);
        Assert.False(settings.KeepAfterExpiry);
        Assert.Empty(settings.OfflineSeries);
        Assert.Empty(settings.FavoriteUserIds);
        Assert.False(new KidsChannel().IsEnabledFor("viewer"));
        Assert.Empty(settings.AvailableSeries);
        settings.EnableChannel = true;
        settings.OfflineSeries = ["wild-kratts"];
        Assert.True(settings.Selected(First, First.Episodes[0]));
        Assert.False(settings.Selected(Second, Second.Episodes[0]));
    }

    [Theory]
    [InlineData("Mystery of the North Pole Penguins?", false)]
    [InlineData("Mystery of the North Pole Penguins? (ASL)", true)]
    [InlineData("Episode (asl)  ", true)]
    [InlineData("Learning ASL", false)]
    [InlineData("ASL in the Classroom", false)]
    public void OnlyEditionLabelsIdentifySignedEpisodes(string title, bool signed)
    {
        Assert.True(AslMode.All.Includes(title));
        Assert.Equal(signed, AslMode.Only.Includes(title));
        Assert.Equal(!signed, AslMode.None.Includes(title));
    }

    [Fact]
    public void ManualSelectionsAndFavoriteSeriesAreIndependent()
    {
        var first = First;
        var second = Second;
        var settings = new Settings { EnableChannel = true, OfflineSeries = [first.Slug] };
        var favorites = new HashSet<FavoriteKey> { FavoriteKey.Series(second) };
        Assert.False(settings.Selected(second, second.Episodes[0], favorites));
        settings.FavoriteUserIds = [Guid.NewGuid()];
        Assert.True(settings.Selected(first, first.Episodes[0], favorites));
        Assert.True(settings.Selected(second, second.Episodes[0], favorites));
        settings.OfflineSeries = [];
        Assert.False(settings.Selected(first, first.Episodes[0], favorites));
        Assert.True(settings.Selected(second, second.Episodes[0], favorites));
        settings.EnableChannel = false;
        Assert.False(settings.Selected(second, second.Episodes[0], favorites));
    }

    [Fact]
    public void HeartsMatchTheExactEpisodeSeasonOrWholeSeries()
    {
        var settings = new Settings { EnableChannel = true, FavoriteUserIds = [Guid.NewGuid()] };
        var other = new Episode("123", Item.Number); // A different edition with the same episode number.
        var next = First with { Season = 2, Episodes = [new("124", 1)] };
        var favorites = new HashSet<FavoriteKey> { FavoriteKey.Episode(Item) };
        Assert.True(settings.Selected(First, Item, favorites));
        Assert.False(settings.Selected(First, other, favorites));
        Assert.False(settings.Selected(next, next.Episodes[0], favorites));

        favorites.Add(FavoriteKey.Season(First));
        Assert.True(settings.Selected(First, other, favorites));
        Assert.False(settings.Selected(next, next.Episodes[0], favorites));
        Assert.False(settings.Selected(Second with { Season = 1 }, Second.Episodes[0], favorites));
        favorites.Add(FavoriteKey.Series(First));
        Assert.True(settings.Selected(next, next.Episodes[0], favorites));
        Assert.False(settings.Selected(Second, Second.Episodes[0], favorites));

        favorites.Remove(FavoriteKey.Season(First));
        Assert.True(settings.Selected(First, other, favorites));
        favorites.Remove(FavoriteKey.Series(First));
        Assert.True(settings.Selected(First, Item, favorites));
        Assert.False(settings.Selected(First, other, favorites));
        settings.FavoriteUserIds = [];
        Assert.False(settings.Selected(First, Item, favorites));
    }

    [Fact]
    public void AdminSelectionAndSpecialsHeartCoverNewEpisodesWithoutMatchingOtherSeasons()
    {
        var specials = First with { Season = 0 };
        var settings = new Settings { EnableChannel = true, FavoriteUserIds = [Guid.NewGuid()], OfflineSeries = [First.Slug] };
        var favorites = new HashSet<FavoriteKey> { FavoriteKey.Season(specials) };
        var later = new Episode("1234", 0);
        Assert.True(settings.Selected(First, Item, favorites));
        settings.OfflineSeries = [];
        Assert.True(settings.Selected(specials, later, favorites));
        Assert.False(settings.Selected(First, Item, favorites));
        settings.EnableChannel = false;
        Assert.False(settings.Selected(specials, later, favorites));
    }

    [Fact]
    public void SameExternalIdAtAnotherLevelCannotExpandAnEpisodeRequest()
    {
        var show = First with { Slug = Item.MediaId };
        var settings = new Settings { EnableChannel = true, FavoriteUserIds = [Guid.NewGuid()] };
        var favorites = new HashSet<FavoriteKey> { FavoriteKey.Episode(Item) };
        Assert.True(settings.Selected(show, Item, favorites));
        Assert.False(settings.Selected(show, new Episode("789", 2), favorites));
    }

    [Fact]
    public void FavoritesRequireActiveProfilesWithPlaybackAndDownloadPermissions()
    {
        var user = new User("profile", "auth", "reset");
        user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        Assert.False(ChannelFavorites.Eligible(user));
        user.SetPermission(PermissionKind.EnableContentDownloading, true);
        Assert.True(ChannelFavorites.Eligible(user));
        user.SetPermission(PermissionKind.IsDisabled, true);
        Assert.False(ChannelFavorites.Eligible(user));
        user.SetPermission(PermissionKind.IsDisabled, false);
        user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        Assert.False(ChannelFavorites.Eligible(user));
    }

    private static HttpResponseMessage Mp4(string content)
    {
        var response = new HttpResponseMessage { Content = new ByteArrayContent(System.Text.Encoding.ASCII.GetBytes(content)) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        return response;
    }

    [Fact]
    public async Task RetentionAppliesOnlyToCompletedCopiesAndPreservesOriginalExpiry()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var store = new EpisodeStore(temp.FullName);
            var now = DateTimeOffset.UtcNow;
            var listing = new Listing("Test", 300, now.AddHours(2));
            using var response = Mp4("0000ftyp0000");
            await store.Save(Item, listing, response, default);
            var later = now.AddYears(1);
            var retained = Assert.IsType<SavedEpisode>(store.Get(Item, later, keepAfterExpiry: true));
            Assert.Equal(listing.Expires, retained.Listing.Expires);
            Assert.Null(store.Get(Item, later));
            using var expired = Mp4("0000ftyp0000");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.Save(Item, listing with { Expires = now.AddDays(-1) }, expired, default));
            File.AppendAllText(retained.Path, "wrong size");
            Assert.Null(store.Get(Item, later, keepAfterExpiry: true));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(7201, true)]
    [InlineData(300, false)]
    public void RetentionRejectsInvalidSavedMetadata(int seconds, bool hasExpiry)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var store = new EpisodeStore(temp.FullName);
            File.WriteAllText(Path.Combine(temp.FullName, Item.Id + ".mp4"), "0000ftyp0000");
            var metadata = new { Title = "Title", Seconds = seconds, Size = 12,
                Expires = hasExpiry ? DateTimeOffset.UtcNow.AddDays(-1) : default };
            File.WriteAllText(Path.Combine(temp.FullName, Item.Id + ".json"), JsonSerializer.Serialize(metadata));
            Assert.Null(store.Get(Item, DateTimeOffset.UtcNow, keepAfterExpiry: true));
        }
        finally
        {
            temp.Delete(true);
        }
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
    [InlineData("program", "wild-kratts", "Wild Kratts", true)]
    [InlineData("program", "sesame-street", "Wild Kratts", false)]
    [InlineData("program", "wild-kratts", "Other", false)]
    [InlineData("video", "wild-kratts", "Wild Kratts", false)]
    public void ProgramMetadataRequiresExactPbsMatch(string type, string slug, string title, bool accepted)
    {
        const string poster = "https://image.pbs.org/contentchannels/865/portrait.jpg";
        var feed = JsonSerializer.SerializeToElement(new
        {
            @object = new { content_type = type, slug, title, images = new { poster_2x3 = poster },
                description = " Full description ", short_description = "Short" }
        });
        var metadata = Catalog.ReadSeries(feed, First);
        Assert.Equal(accepted ? new SeriesMetadata(poster, "Full description") : null, metadata);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://image.pbs.org/contentchannels/865/demo.jpg")]
    [InlineData("https://image.pbs.org.other.example/contentchannels/test.png")]
    [InlineData("https://image.pbs.org/contentchannels/../demo.jpg")]
    [InlineData("https://image.pbs.org/contentchannels/demo.jpg?token=123")]
    [InlineData("https://image.pbs.org/video-assets/wrong.png")]
    public void BadOrMissingPosterPreservesShortDescription(string? poster)
    {
        var feed = JsonSerializer.SerializeToElement(new
        {
            @object = new { content_type = "program", slug = "wild-kratts", title = "Wild Kratts",
                images = new { poster_2x3 = poster }, description = " ", short_description = "Summary" }
        });
        Assert.Equal(new SeriesMetadata(null, "Summary"), Catalog.ReadSeries(feed, First));
    }

    [Fact]
    public async Task OlderCopyAcquiresDescriptionsWithoutRetainingLinksOrExtendingExpiry()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var expires = now.AddHours(2);
            var store = new EpisodeStore(temp.FullName);
            File.WriteAllText(Path.Combine(temp.FullName, Item.Id + ".mp4"), "0000ftyp0000");
            var path = Path.Combine(temp.FullName, Item.Id + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(new { Title = "Title", Seconds = 300, Expires = expires, Size = 12 }));
            var saved = Assert.IsType<SavedEpisode>(store.Get(Item, now));
            var listing = new Listing("Title", 300, now.AddDays(1), "invalid-image", "Episode overview",
                "secret-link", "secret-download", new SeriesMetadata("invalid-poster", "Series overview"));
            await store.RefreshDescriptions(Item, saved, listing, default);
            await store.CacheArtwork(Item, listing, default);
            var restored = Assert.IsType<SavedEpisode>(new EpisodeStore(temp.FullName).Get(Item, now));
            Assert.Equal(expires, restored.Listing.Expires);
            Assert.Equal("Episode overview", restored.Listing.Overview);
            Assert.Equal(new SeriesMetadata(null, "Series overview"), restored.Listing.Series);
            Assert.DoesNotContain("secret", File.ReadAllText(path));
            Assert.DoesNotContain("invalid", File.ReadAllText(path));
            Assert.Equal(2, temp.GetFiles().Length);
            store.Remove(Item);
            Assert.Empty(temp.GetFiles());
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Fact]
    public void GraphErrorsAreDifferentFromRemovedEpisodes()
    {
        var show = First;
        var error = JsonSerializer.SerializeToElement(new { errors = new[] { "timeout" } });
        var gone = JsonSerializer.SerializeToElement(new { data = new { v0 = (string?)null } });
        Assert.Throws<InvalidDataException>(() => Catalog.ReadNumber(error, "v0", Item.MediaId));
        Assert.Null(Catalog.ReadNumber(gone, "v0", Item.MediaId));
        var asset = new { legacy_tp_media_id = Item.MediaId, season_number = show.Season, episode_number = Item.Number };
        var record = new { videoType = "fullEpisode", mediaManagerAsset = asset };
        var match = JsonSerializer.SerializeToElement(new { data = new { v0 = record } });
        Assert.Equal((show.Season, Item.Number), Catalog.ReadNumber(match, "v0", Item.MediaId));
        Assert.Null(Catalog.ReadNumber(match, "v0", "999"));
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("no-download", true)]
    [InlineData("wrong-id", false)]
    [InlineData("wrong-show", false)]
    [InlineData("drm", false)]
    [InlineData("no-drm-info", false)]
    [InlineData("expired", false)]
    [InlineData("unknown-expiry", true)]
    [InlineData("near-expiry", false)]
    [InlineData("clip", false)]
    [InlineData("other-host", false)]
    public void PlaybackRequiresMatchingPublicEpisode(string scenario, bool available)
    {
        var show = First;
        var now = DateTimeOffset.UtcNow;
        var row = new
        {
            id = scenario == "wrong-id" ? "other" : Item.MediaId,
            program = new { slug = scenario == "wrong-show" ? "other" : show.Slug },
            title = "Test", description = "Full", short_description = "Short",
            images = new { mezzanine = "https://image.pbs.org/video-assets/file-name.png" },
            content_type = "video", video_type = scenario == "clip" ? "Clip" : "Episode",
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
        var listing = Catalog.ReadListings(data, show, now).GetValueOrDefault(Item.MediaId);
        Assert.Equal(available, listing is not null);
        if (available)
        {
            Assert.Equal("Full", listing!.Overview);
            Assert.Equal("https://image.pbs.org/video-assets/file-name.png", listing.Image);
        }
        Assert.Equal(available && scenario != "no-download", listing?.Download is not null);
        if (scenario == "unknown-expiry")
            Assert.Equal(DateTimeOffset.MaxValue, listing!.Expires);
    }
}
