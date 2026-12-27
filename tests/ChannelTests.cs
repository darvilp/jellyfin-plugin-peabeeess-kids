extern alias local;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using KidsChannel = local::PeabeeessKids.KidsChannel;
using Xunit;

public class ChannelTests
{
    private static async Task<IReadOnlyList<ChannelItemInfo>> Children(string? id)
    {
        var result = await new KidsChannel().GetChannelItems(
            new InternalChannelItemQuery { FolderId = id, UserId = Guid.NewGuid() }, default);
        Assert.Equal(result.Items.Count, result.TotalRecordCount);
        return result.Items;
    }

    [Fact]
    public async Task CatalogHasStableKeysAndNativeTypes()
    {
        var shows = await Children(null);
        Assert.Equal(["peabeeess-orbit", "peabeeess-reef"], shows.Select(s => s.Id));
        var keys = new HashSet<string>();
        foreach (var show in shows)
        {
            Assert.Equal(ChannelFolderType.Series, show.FolderType);
            Assert.Empty(show.ProviderIds);
            Assert.Equal($"Explore {show.Name}.", show.Overview);
            Assert.True(keys.Add(show.Id));
            var seasons = await Children(show.Id);
            Assert.Equal(show.Id == "peabeeess-reef" ? new[] { 1, 2 } : new[] { 1 },
                seasons.Select(season => season.IndexNumber!.Value));
            foreach (var season in seasons)
            {
                Assert.True(keys.Add(season.Id));
                Assert.Equal(ChannelFolderType.Season, season.FolderType);
                Assert.Equal(show.ImageUrl, season.ImageUrl);
                var episodes = await Children(season.Id);
                Assert.Equal([1, 2], episodes.Select(e => e.IndexNumber));
                Assert.Equal(episodes.Select(e => e.Id), (await Children(season.Id)).Select(e => e.Id));
                foreach (var episode in episodes)
                {
                    Assert.True(keys.Add(episode.Id));
                    Assert.Equal(ChannelMediaContentType.Episode, episode.ContentType);
                    Assert.Equal(ChannelMediaType.Video, episode.MediaType);
                    Assert.Equal(show.Name, episode.SeriesName);
                    Assert.Equal(season.IndexNumber, episode.ParentIndexNumber);
                    Assert.Equal(TimeSpan.FromMinutes(6).Ticks, episode.RunTimeTicks);
                    var source = Assert.Single(episode.MediaSources);
                    Assert.Equal(MediaSourceType.Placeholder, source.Type);
                    Assert.Null(source.Path);
                }
            }
        }
    }

    [Fact]
    public async Task PromotedDuplicatesAndClipsDoNotChangeEpisodeOrder()
    {
        var episodes = await Children("peabeeess-orbit-s1");
        Assert.Equal(["peabeeess-orbit-moons", "peabeeess-orbit-rings"], episodes.Select(e => e.Id));
        Assert.Equal(["Many Moons", "Counting Rings"], episodes.Select(e => e.Name));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("../video1")]
    [InlineData("https://example.org/video.m3u8")]
    public async Task UnknownIdIsNeitherAFolderNorAStream(string id)
    {
        Assert.Empty(await Children(id));
        Assert.Empty(await new KidsChannel().GetChannelItemMediaInfo(id, default));
    }

    [Fact]
    public async Task CancelledRequestsStop()
    {
        var channel = new KidsChannel();
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => channel.GetChannelItems(new InternalChannelItemQuery(), cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => channel.GetChannelItemMediaInfo("peabeeess-orbit-moons", cancelled));
    }
}
