using System.Text.Json;
using System.Xml.Serialization;
using PeabeeessKids;
using Xunit;

public sealed class StorageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private static readonly Episode Episode = Catalog.Shows[0].Episodes[0];

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void DefaultPathAndServerOwnedMoveStateSurviveUpgrades()
    {
        var serializer = new XmlSerializer(typeof(Settings));
        var legacy = (Settings)serializer.Deserialize(new StringReader("<Settings><EnableChannel>true</EnableChannel></Settings>"))!;
        Assert.Equal(string.Empty, legacy.OfflineFolder);
        Assert.Empty(legacy.FavoriteUserIds);
        Assert.False(legacy.KeepAfterExpiry);
        Assert.Equal(_root.FullName, OfflineStorage.Normalize("  ", _root.FullName));
        var settings = new Settings { MoveFrom = "previous", OfflineFolder = "destination", KeepAfterExpiry = true,
            FavoriteUserIds = [Guid.NewGuid(), Guid.NewGuid()] };
        var xml = new StringWriter();
        serializer.Serialize(xml, settings);
        var loaded = (Settings)serializer.Deserialize(new StringReader(xml.ToString()))!;
        Assert.Equal("previous", loaded.ActiveOfflineFolder);
        Assert.Equal("destination", loaded.OfflineFolder);
        Assert.True(loaded.KeepAfterExpiry);
        Assert.Equal(settings.FavoriteUserIds, loaded.FavoriteUserIds);
        var client = JsonSerializer.Deserialize<Settings>("""{"MoveFrom":"untrusted","OfflineFolder":"new"}""")!;
        Assert.Null(client.MoveFrom);
        Assert.Equal("new", client.ActiveOfflineFolder);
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
