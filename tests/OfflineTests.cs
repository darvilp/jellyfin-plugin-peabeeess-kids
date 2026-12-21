using System.Security.Cryptography;
using System.Text.Json;
using PeabeeessKids;
using Xunit;

public class OfflineTests
{
    [Fact]
    public void OnlySyntheticEpisodesAreCacheable()
    {
        var settings = new Settings { KeepOrbit = true };
        var ids = KidsChannel.FixtureIds.Where(item => settings.Selected(item.Series)).Select(e => e.Id);
        Assert.Equal(["peabeeess-orbit-moons", "peabeeess-orbit-rings"], ids);
        Assert.DoesNotContain(KidsChannel.FixtureIds, item => PublicTrial.Programs.Any(p => p.EpisodeId == item.Id));
        Assert.False(settings.Selected("wild-kratts"));
    }

    [Fact]
    public async Task InvalidOrCancelledWritePreservesTheLastGoodCopy()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(temp.FullName, "saved.mp4");
            byte[] original = "0000ftyp0000"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(original));
            await OfflineTask.SaveVerified(path, original, hash, default);
            await Assert.ThrowsAsync<InvalidDataException>(() => OfflineTask.SaveVerified(path, original, "bad", default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OfflineTask.SaveVerified(path, original, hash, new CancellationToken(true)));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".partial"));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [Theory]
    [InlineData("ok", true)]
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
        var sample = PublicTrial.Programs.First();
        var now = DateTimeOffset.UtcNow;
        var row = new
        {
            id = scenario == "wrong-id" ? "other" : sample.MediaId,
            program = new { slug = scenario == "wrong-show" ? "other" : sample.Slug },
            title = "Test", content_type = "video", video_type = scenario == "clip" ? "Clip" : "Episode",
            is_movie = false, duration = 1500,
            expire_date = scenario == "unknown-expiry" ? (DateTimeOffset?)null : now.AddMinutes(scenario switch { "expired" => -10, "near-expiry" => 10, _ => 60 }),
            drm = scenario == "no-drm-info" ? null : new
            {
                fairplay_license = (string?)null, widevine_license = scenario == "drm" ? "present" : null
            },
            URI = scenario == "other-host" ? "https://example.org/redirect/x/p/pbs-kids/" :
                "https://urs.pbs.org/redirect/x/p/pbs-kids/"
        };
        var data = JsonSerializer.SerializeToElement(new { collections = new { episodes = new { content = new[] { row } } } });
        Assert.Equal(available, PublicTrial.ReadListing(data, sample, now) is not null);
    }
}
