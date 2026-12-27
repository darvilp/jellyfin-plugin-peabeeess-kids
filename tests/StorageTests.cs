using System.Text.Json;
using System.Xml.Serialization;
using PeabeeessKids;
using Xunit;

public sealed class StorageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private static readonly Episode Episode = new("2065627471", 26);

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void DefaultPathAndServerOwnedMoveStateSurviveUpgrades()
    {
        var serializer = new XmlSerializer(typeof(Settings));
        var legacy = (Settings)serializer.Deserialize(new StringReader("<Settings><EnableChannel>true</EnableChannel></Settings>"))!;
        Assert.Equal(string.Empty, legacy.OfflineFolder);
        Assert.Empty(legacy.FavoriteUserIds);
        Assert.False(legacy.KeepAfterExpiry);
        Assert.Equal(new StorageLimits(20L << 30, 2L << 30), legacy.Limits);
        Assert.Equal(_root.FullName, OfflineStorage.Normalize("  ", _root.FullName));
        var settings = new Settings { MoveFrom = "previous", OfflineFolder = "destination", KeepAfterExpiry = true,
            MaximumCacheMiB = 8192, MinimumFreeMiB = 512, FavoriteUserIds = [Guid.NewGuid(), Guid.NewGuid()] };
        var xml = new StringWriter();
        serializer.Serialize(xml, settings);
        var loaded = (Settings)serializer.Deserialize(new StringReader(xml.ToString()))!;
        Assert.Equal("previous", loaded.ActiveOfflineFolder);
        Assert.Equal("destination", loaded.OfflineFolder);
        Assert.True(loaded.KeepAfterExpiry);
        Assert.Equal(settings.Limits, loaded.Limits);
        Assert.DoesNotContain("Downloads", xml.ToString());
        Assert.Equal(settings.FavoriteUserIds, loaded.FavoriteUserIds);
        var client = JsonSerializer.Deserialize<Settings>("""{"MoveFrom":"untrusted","OfflineFolder":"new"}""")!;
        Assert.Null(client.MoveFrom);
        Assert.Equal("new", client.ActiveOfflineFolder);
    }

    [Fact]
    public async Task BudgetIncludesMetadataArtworkAndPartialFilesButCountsOnlyCompleteEpisodes()
    {
        var root = _root.FullName;
        var store = new EpisodeStore(root);
        var now = DateTimeOffset.UtcNow;
        var bytes = "0000ftyp0000"u8.ToArray();
        using var response = new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new("video/mp4");
        var listing = new Listing("Episode", 300, now.AddDays(1));
        var series = new Show("show", "Series", 2, [Episode]);
        await store.Save(Episode, listing, response, default, series);
        var pair = store.Inventory().Bytes;
        Assert.True(pair > bytes.Length);
        File.WriteAllBytes(Path.Combine(root, Episode.Id + "-poster.jpg"), bytes);
        File.WriteAllBytes(Path.Combine(root, "peabeeess-77.mp4.partial"), bytes);
        File.WriteAllBytes(Path.Combine(root, "peabeeess-78.json"), bytes);
        File.WriteAllBytes(Path.Combine(root, "other.mp4"), bytes);
        File.WriteAllBytes(Path.Combine(root, "peabeeess-notes.txt"), bytes);
        var used = pair + 3 * bytes.Length;
        var status = DownloadStatus.Read(store, null);
        Assert.Equal(used, status.UsedBytes);
        Assert.True(status.FreeBytes > 0);
        Assert.Equal(new DownloadedEpisode("Series", 2, 26, "Episode", bytes.Length), Assert.Single(status.Episodes));
        new StorageLimits(used + 1, 0).Check(root, 1);
        Assert.Throws<StorageLimitException>(() => new StorageLimits(used, 0).Check(root, 1));
        var tooSmall = new EpisodeStore(root, limits: new(used + bytes.Length, 0));
        await Assert.ThrowsAsync<StorageLimitException>(() =>
            tooSmall.Save(new Episode("42", 1), listing, response, default, series));
        Assert.Equal(used, store.Inventory().Bytes);
        Assert.NotNull(store.Get(Episode, now.AddDays(2), keepAfterExpiry: true));
    }

    [Fact]
    public async Task LongSpecialsUseTheConfiguredBudgetAndRemainVisibleAfterLoweringIt()
    {
        const long size = 815_458_662;
        var store = new EpisodeStore(_root.FullName, limits: new(768 * StorageLimits.MiB, 0));
        using var response = new HttpResponseMessage { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
        response.Content.Headers.ContentType = new("video/mp4");
        response.Content.Headers.ContentLength = size;
        var now = DateTimeOffset.UtcNow;
        var listing = new Listing("Special", 3100, now.AddDays(1));
        var error = await Assert.ThrowsAsync<StorageLimitException>(() => store.Save(Episode, listing, response, default));
        Assert.Equal(StorageLimitException.Quota, error.Message);
        Assert.Empty(_root.GetFiles());

        // A sparse file exercises the inventory and playback paths without shipping media.
        using (var video = File.Create(Path.Combine(_root.FullName, Episode.Id + ".mp4")))
            video.SetLength(size);
        File.WriteAllText(Path.Combine(_root.FullName, Episode.Id + ".json"),
            JsonSerializer.Serialize(new { listing.Title, listing.Seconds, listing.Expires, Size = size }));
        Assert.Equal(size, Assert.Single(store.Inventory().Episodes).Bytes);
        Assert.Equal(size, store.Get(Episode, now)!.Size);
    }

    [Fact]
    public async Task DeclaredLengthCannotOverflowTheBudgetWithMetadata()
    {
        var store = new EpisodeStore(_root.FullName);
        using var response = new HttpResponseMessage { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
        response.Content.Headers.ContentType = new("video/mp4");
        response.Content.Headers.ContentLength = long.MaxValue;
        var listing = new Listing("Special", 3100, DateTimeOffset.UtcNow.AddDays(1));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.Save(Episode, listing, response, default));
        Assert.Equal("Invalid MP4 size.", error.Message);
        Assert.Empty(_root.GetFiles());
    }

    [Fact]
    public async Task MetadataUpdatesRespectQuota()
    {
        var root = _root.FullName;
        var store = new EpisodeStore(root);
        var now = DateTimeOffset.UtcNow;
        using var response = new HttpResponseMessage { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
        response.Content.Headers.ContentType = new("video/mp4");
        var listing = new Listing("Title", 60, now.AddDays(1));
        await store.Save(Episode, listing, response, default);
        var saved = Assert.IsType<SavedEpisode>(store.Get(Episode, now));
        var capped = new EpisodeStore(root, limits: new(store.Inventory().Bytes, 0));
        await Assert.ThrowsAsync<StorageLimitException>(() => capped.RefreshDescriptions(
            Episode, saved, listing with { Overview = "More information" }, default));
        Assert.Null(store.Get(Episode, now)!.Listing.Overview);
        Assert.Empty(_root.GetFiles("*.partial"));
    }

    [Theory]
    [InlineData("PBS KIDS catalog refresh failed", "listings")]
    [InlineData("Offline sync failed", "episodes")]
    [InlineData("unexpected", "Sync failed")]
    public void StatusReportsErrorsWithoutLinksOrExceptionDetails(string error, string hint)
    {
        var message = DownloadStatus.DescribeError(error + " https://example.org?secret=hidden");
        Assert.Contains(hint, message);
        Assert.DoesNotContain("https://", message);
        Assert.DoesNotContain("secret", message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LimitBlocksMoveAndLeavesSourcePlayable(bool quota)
    {
        var root = _root.FullName;
        var target = _root.CreateSubdirectory("target").FullName;
        var store = new EpisodeStore(root);
        var now = DateTimeOffset.UtcNow;
        using var response = new HttpResponseMessage { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
        response.Content.Headers.ContentType = new("video/mp4");
        var listing = new Listing("Title", 60, now.AddDays(1));
        await store.Save(Episode, listing, response, default);
        var limits = quota ? new StorageLimits(12, 0) : new StorageLimits(0, long.MaxValue);
        var failure = await Assert.ThrowsAsync<StorageLimitException>(() =>
            OfflineStorage.MoveAsync(root, target, [Episode], () => Assert.Fail("Move committed"), default, limits));
        Assert.Equal(quota ? StorageLimitException.Quota : StorageLimitException.Reserve, failure.Message);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.NotNull(store.Get(Episode, now));
    }

    [Fact]
    public void ValidateServerFolderBeforeSwitching()
    {
        var path = Path.Combine(_root.FullName, "Kids Shows");
        Assert.Equal(path, OfflineStorage.Normalize(path + Path.DirectorySeparatorChar, _root.FullName));
        OfflineStorage.Prepare(path);
        Assert.True(OfflineStorage.IsMounted(path));
        foreach (var bad in new[] { "relative", Path.GetPathRoot(path)!, "https://example.org/shows",
            Path.Combine(path, "..", "another"), @"\\server\share", "//server/share" })
            Assert.Throws<ArgumentException>(() => OfflineStorage.Normalize(bad, _root.FullName));

        Assert.Throws<ArgumentException>(() => OfflineStorage.Prepare(Path.Combine(path, "missing", "folder")));
        var conflict = Path.Combine(path, Episode.Id + ".mp4");
        File.WriteAllText(conflict, "owner");
        Assert.Throws<ArgumentException>(() => OfflineStorage.Prepare(path));
        Assert.Throws<ArgumentException>(() => OfflineStorage.Prepare(conflict));
        Assert.Equal("owner", File.ReadAllText(conflict));
    }

    [Fact]
    public async Task MissingVolumeDoesNotRedirectDownloadsToTheMountPoint()
    {
        var path = Path.Combine(_root.FullName, "mount");
        OfflineStorage.Prepare(path);
        var store = new EpisodeStore(path, customFolder: true);
        Assert.True(store.Accessible);
        Directory.Move(path, path + "-disconnected");
        Directory.CreateDirectory(path);
        Assert.False(store.Accessible);
        var status = DownloadStatus.Read(store, null);
        Assert.Null(status.UsedBytes);
        Assert.Null(status.FreeBytes);
        Assert.NotNull(status.StorageWarning);
        using var response = new HttpResponseMessage { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
        response.Content.Headers.ContentType = new("video/mp4");
        await Assert.ThrowsAsync<IOException>(() => store.Save(Episode,
            new Listing("Test", 30, DateTimeOffset.UtcNow.AddDays(1)), response, default));
        Assert.Empty(Directory.GetFileSystemEntries(path));
        Directory.Delete(path);
        Directory.Move(path + "-disconnected", path);
        Assert.True(store.Accessible);
    }

    [Fact]
    public async Task MoveOnlyManagedFilesAndPreserveExpiry()
    {
        var source = _root.CreateSubdirectory("original").FullName;
        var target = _root.CreateSubdirectory("new volume").FullName;
        var old = new EpisodeStore(source);
        var now = DateTimeOffset.UtcNow;
        var listing = new Listing("Test", 300, now.AddHours(2), Overview: "Overview");
        using var response = new HttpResponseMessage { Content = new ByteArrayContent("0000ftyp0000"u8.ToArray()) };
        response.Content.Headers.ContentType = new("video/mp4");
        await old.Save(Episode, listing, response, default);
        File.WriteAllText(Path.Combine(source, Episode.Id + "-thumb.png"), "thumb");
        File.WriteAllText(Path.Combine(source, "unrelated"), "keep");
        var committed = false;
        await OfflineStorage.MoveAsync(source, target, [Episode], () =>
        {
            Assert.NotNull(old.Get(Episode, now));
            var saved = Assert.IsType<SavedEpisode>(new EpisodeStore(target).Get(Episode, now));
            Assert.Equal(listing.Expires, saved.Listing.Expires);
            Assert.Equal("Overview", saved.Listing.Overview);
            Assert.Equal("thumb", File.ReadAllText(saved.Listing.Image!));
            committed = true;
        }, default);
        Assert.True(committed);
        Assert.Null(old.Get(Episode, now));
        Assert.Equal("keep", File.ReadAllText(Assert.Single(Directory.GetFiles(source))));
        Assert.Equal(3, Directory.GetFiles(target).Length);
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("cancel")]
    [InlineData("commit")]
    public async Task FailedMovesPreserveOriginals(string failure)
    {
        var source = _root.CreateSubdirectory("old").FullName;
        var target = _root.CreateSubdirectory("new").FullName;
        var files = new[] { Episode.Id + ".mp4", Episode.Id + ".json" };
        foreach (var name in files)
            File.WriteAllText(Path.Combine(source, name), "source");
        if (failure == "collision")
            File.WriteAllText(Path.Combine(target, files[1]), "owner");

        var invoked = false;
        Task Run() => OfflineStorage.MoveAsync(source, target, [Episode], () =>
        {
            invoked = true;
            throw new IOException("settings save failed");
        }, new CancellationToken(failure == "cancel"));
        if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else
            await Assert.ThrowsAsync<IOException>(Run);
        Assert.Equal(failure == "commit", invoked);
        foreach (var name in files)
            Assert.Equal("source", File.ReadAllText(Path.Combine(source, name)));
        if (failure == "collision")
            Assert.Equal("owner", File.ReadAllText(Assert.Single(Directory.GetFiles(target))));
        else
            Assert.Empty(Directory.GetFiles(target));
    }
}
