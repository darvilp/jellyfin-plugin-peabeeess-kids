using System.Net;
using System.Text.Json;
using PeabeeessKids;
using Xunit;

public sealed class CatalogTests
{
    private static readonly Show Series = new("program-a", "Program A", 0, []);
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static object Row(string id, string slug = "program-a", string type = "Episode",
        bool movie = false, string? drm = null, string? expiry = null) => new
    {
        id, program = new { slug }, content_type = "video", video_type = type, is_movie = movie,
        title = "Episode " + id, duration = 1500, expire_date = expiry,
        URI = "https://urs.pbs.org/redirect/sample/p/pbs-kids/",
        mp4 = "https://urs.pbs.org/redirect/file/p/pbs-kids/",
        drm = new { fairplay_license = drm, widevine_license = (string?)null }
    };

    private static JsonElement Feed(object[] rows, object[]? promoted = null) =>
        JsonSerializer.SerializeToElement(new
        {
            @object = new
            {
                content_type = "program", slug = Series.Slug, title = Series.Title,
                images = new { mezzanine_16x9 = "https://image.pbs.org/contentchannels/landscape.jpg" }
            },
            collections = new
            {
                episodes = new { content = rows },
                promoted_content = new { content = promoted ?? [] }
            }
        });

    [Fact]
    public void IndexUsesEveryProgramTierOnlyOnceAndRejectsPaths()
    {
        static object Program(string slug) => new { content_type = "program", slug, title = slug };
        static object Collection(params string[] slugs) => new { content = slugs.Select(Program) };
        var home = JsonSerializer.SerializeToElement(new
        {
            collections = new Dictionary<string, object>
            {
                ["kids-show-spotlight"] = Collection("a"),
                ["kids-programs-tier-1"] = Collection("a", "b", "../../x", "c?arg=1"),
                ["kids-programs-tier-9"] = Collection("c"),
                ["kids-livestream"] = Collection("live"),
                ["kids-promo"] = Collection("ad")
            }
        });
        Assert.Equal(["a", "b", "c"], Catalog.ReadPrograms(home).Select(s => s.Slug));
        var empty = JsonSerializer.SerializeToElement(new { collections = new { } });
        Assert.Throws<InvalidDataException>(() => Catalog.ReadPrograms(empty));
    }

    [Fact]
    public void OnlyExplicitNullCanRepresentAnUndatedEpisode()
    {
        var missing = JsonSerializer.SerializeToNode(Row("1"))!.AsObject();
        missing.Remove("expire_date");
        var rows = Feed([missing, Row("2", expiry: ""), Row("3", expiry: "invalid"), Row("4")]);
        var (id, listing) = Assert.Single(Catalog.ReadListings(rows, Series, Now));
        Assert.Equal("4", id);
        Assert.Equal("https://urs.pbs.org/redirect/file/p/pbs-kids/", listing.Download);
        Assert.Equal(DateTimeOffset.MaxValue, listing.Expires);
    }

    [Fact]
    public async Task BatchesEligibleCandidatesAndKeepsDistinctEditionsAcrossSeasons()
    {
        var rows = Enumerable.Range(1, 21).Select(i => Row(i.ToString()))
            .Concat([Row("22", type: "Clip"), Row("23", slug: "program-b"), Row("24", movie: true),
                     Row("25", drm: "required"), Row("../26"), Row("27", expiry: "invalid")]).ToArray();
        var batches = new List<int>();
        Task<JsonElement> Lookup(string[] ids, CancellationToken token)
        {
            batches.Add(ids.Length);
            var data = ids.Index().ToDictionary(pair => "v" + pair.Index, pair => new
            {
                videoType = pair.Item switch { "1" => "podcast", "2" => "short", _ => "fullEpisode" },
                mediaManagerAsset = new
                {
                    legacy_tp_media_id = pair.Item == "3" ? "999" : pair.Item,
                    season_number = pair.Item == "4" ? 0 : int.Parse(pair.Item) < 10 ? 1 : 2,
                    episode_number = pair.Item is "5" or "6" ? 1 : int.Parse(pair.Item)
                }
            });
            return Task.FromResult(JsonSerializer.SerializeToElement(new { data }));
        }
        var result = await Catalog.ReadSeasons(Series, Feed(rows, [Row("5"), Row("28")]), Now, Lookup, default);
        var seasons = Catalog.Merge(result, [], _ => false);
        Assert.Equal([10, 10, 2], batches);
        Assert.Equal([0, 1, 2], seasons.Select(s => s.Season));
        Assert.Single(seasons.Select(s => s.SeriesId).Distinct());
        Assert.Equal("peabeeess-program-a-s2", seasons[2].SeasonId);
        Assert.Equal("https://image.pbs.org/contentchannels/landscape.jpg", seasons[1].Metadata?.Poster);
        var episodes = seasons.SelectMany(s => s.Episodes).ToArray();
        Assert.Equal(19, episodes.Length);
        Assert.All(episodes, episode => Assert.Equal(Now.AddHours(12), episode.Info!.Expires));
        Assert.Equal(19, episodes.DistinctBy(e => e.Id).Count());
        Assert.Contains(episodes, e => e.Id == "peabeeess-28");
        Assert.Equal(["5", "6"], seasons[1].Episodes.Where(e => e.Number == 1).Select(e => e.MediaId));
        Assert.DoesNotContain("urs.pbs.org", JsonSerializer.Serialize(seasons));
    }

    [Fact]
    public async Task ProviderFailuresNeverBecomeEmptySeasons()
    {
        var feed = Feed([Row("11")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Catalog.ReadSeasons(Series, feed, Now,
            (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(new { errors = new[] { "busy" } })), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Catalog.ReadSeasons(Series, feed, Now,
            (_, _) => throw new InvalidOperationException(), new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Catalog.ReadSeasons(Series with { Slug = "unrelated" },
            feed, Now, (_, _) => throw new InvalidOperationException(), default));
    }

    [Fact]
    public void RemovedCopiesHaveNoRemoteSourceAndReappearingIdsAreUnique()
    {
        var old = Series with { Season = 2, Episodes = [new("123", 4, new("Old", 600, Now.AddHours(2)))] };
        var kept = Assert.Single(Catalog.Merge([], [old], _ => true));
        Assert.False(Catalog.Listed(Assert.Single(kept.Episodes)));
        Assert.Empty(Catalog.Merge([], [old], _ => false));
        var current = old with { Season = 3 };
        var restored = Assert.Single(Catalog.Merge([current], [kept], _ => true));
        Assert.Equal(3, restored.Season);
        Assert.True(Catalog.Listed(Assert.Single(restored.Episodes)));
    }

    [Fact]
    public async Task OfflineIndexCanRecoverFromSidecarsWithoutRemoteUrls()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new EpisodeStore(root.FullName);
            var item = new Episode("8123456789", 17);
            var info = new Listing("A", 600, Now.AddHours(2), Redirect: "stream", Download: "download");
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
            response.Content.Headers.ContentType = new("video/mp4");
            await store.Save(item, info, response, default, Series with { Season = 3 });
            var restored = Assert.Single(store.SavedSeasons());
            Assert.Equal("peabeeess-program-a-s3", restored.SeasonId);
            Assert.Equal(item, Assert.Single(restored.Episodes));
            var saved = Assert.IsType<SavedEpisode>(store.Get(item, Now));
            Assert.Null(saved.Listing.Redirect);
            Assert.Null(saved.Listing.Download);
        }
        finally
        {
            root.Delete(true);
        }
    }
}

// The production index belongs to the Jellyfin process, so isolate this restart test.
[CollectionDefinition("Catalog restart", DisableParallelization = true)]
public sealed class CatalogRestartCollection { }

[Collection("Catalog restart")]
public sealed class CatalogRestartTests
{
    [Fact]
    public void PartialRefreshSurvivesRestartWithoutAuthorizingRemoval()
    {
        var root = Directory.CreateTempSubdirectory();
        var store = new EpisodeStore(root.FullName);
        var file = Path.Combine(root.FullName, "catalog.json");
        var now = DateTimeOffset.UtcNow;
        var first = new Show("one", "One", 1, [new("123", 1, new("Title", 900, now.AddDays(1)))]);
        var other = new Show("two", "Two", 3, [new("456", 2)]);
        try
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                Updated = now, Seasons = new[] { first, other }, Unavailable = new[] { other.Slug }
            }));
            Catalog.Initialize(root.FullName, store);
            Assert.Equal(now.UtcTicks, Catalog.Revision);
            Assert.Equal(2, Catalog.Shows.Length);
            Assert.True(Catalog.Confirmed(first));
            Assert.False(Catalog.Confirmed(other));
            Assert.True(Catalog.Listed(Catalog.Shows[0].Episodes[0]));
            File.WriteAllText(file, "incomplete");
            Catalog.Initialize(root.FullName, store);
            Assert.Empty(Catalog.Shows);
            Assert.False(Catalog.Confirmed(first));
        }
        finally
        {
            File.Delete(file);
            Catalog.Initialize(root.FullName, store);
            root.Delete(true);
        }
    }
}
