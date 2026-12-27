using System.Net;
using System.Text.Json;

namespace PeabeeessKids;

internal sealed record SavedEpisode(string Path, long Size, Listing Listing);

// Only validated catalog IDs are used as file names. No redirects or stream URLs go into the sidecar.
internal sealed class EpisodeStore(string root, bool customFolder = false, StorageLimits limits = default)
{
    private sealed record Details(string Title, int Seconds, DateTimeOffset Expires, long Size,
        string? Overview = null, string? SeriesOverview = null, string? Slug = null, string? SeriesTitle = null,
        int Season = 0, int Number = 0);

    internal bool Accessible => !customFolder || OfflineStorage.IsMounted(root);
    internal string Root => root;
    internal StorageLimits Limits => limits;

    internal (long Bytes, DownloadedEpisode[] Episodes) Inventory()
    {
        var files = StorageLimits.Files(root).ToArray();
        var episodes = new List<DownloadedEpisode>();
        foreach (var file in files.Where(f => f.Extension == ".json"))
        {
            var video = new FileInfo(Path.ChangeExtension(file.FullName, ".mp4"));
            if (!video.Exists || video.LinkTarget is not null || video.Length < 12)
                continue;
            try
            {
                var info = JsonSerializer.Deserialize<Details>(File.ReadAllText(file.FullName));
                if (info is not null && info.Size == video.Length && !string.IsNullOrWhiteSpace(info.Title))
                    episodes.Add(new(info.SeriesTitle ?? string.Empty, info.Season, info.Number, info.Title, info.Size));
            }
            catch (Exception e) when (e is JsonException or FileNotFoundException)
            {
                // An incomplete pair still counts toward usage, but isn't a completed episode.
            }
        }
        return (files.Sum(f => f.Length), episodes.OrderBy(e => e.Series).ThenBy(e => e.Season)
            .ThenBy(e => e.Number).ThenBy(e => e.Title).ToArray());
    }
    internal long Revision => Directory.Exists(root) ? Directory.GetLastWriteTimeUtc(root).Ticks : 0;

    private string Movie(Episode episode) => Path.Combine(root, episode.Id + ".mp4");
    private string Info(Episode episode) => Path.Combine(root, episode.Id + ".json");
    internal bool HasCopy(Episode episode) => File.Exists(Movie(episode)) && File.Exists(Info(episode));

    // A missing catalog cache must not make an authorized offline copy unreachable.
    internal IEnumerable<Show> SavedSeasons()
    {
        if (!Accessible || !Directory.Exists(root))
            yield break;
        foreach (var file in Directory.EnumerateFiles(root, "peabeeess-*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file)["peabeeess-".Length..];
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[0-9]{1,20}\z"))
                continue;
            Details? info;
            try
            {
                info = JsonSerializer.Deserialize<Details>(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                continue;
            }
            if (info is null || !HasCopy(new Episode(id, 0)))
                continue;
            if (info.Slug is { } slug && System.Text.RegularExpressions.Regex.IsMatch(slug, @"\A[a-zA-Z0-9_-]{1,128}\z")
                && info.SeriesTitle is { Length: > 0 and <= 256 } title && info.Season is >= 0 and <= 9999)
                yield return new Show(slug, title, info.Season, [new(id, info.Number)]);
            // Original versions saved only these two media IDs and omitted series identity.
            else if (id == "2065627471")
                yield return new Show("wild-kratts", "Wild Kratts", 1, [new(id, 26)]);
            else if (id == "3097350011")
                yield return new Show("sesame-street", "Sesame Street", 54, [new(id, 14)]);
        }
    }

    private string Art(Episode episode, string kind) => Path.Combine(root, $"{episode.Id}-{kind}");
    internal bool OwnsImage(string? path) => path is not null && Path.GetDirectoryName(path) == root;

    private static string? FindImage(string stem) =>
        File.Exists(stem + ".jpg") ? stem + ".jpg" : File.Exists(stem + ".png") ? stem + ".png" : null;

    internal SavedEpisode? Get(Episode episode, DateTimeOffset now, bool keepAfterExpiry = false)
    {
        if (!Accessible)
            return null;

        var movie = new FileInfo(Movie(episode));
        if (!movie.Exists || movie.Length < 12)
            return null;

        try
        {
            var details = JsonSerializer.Deserialize<Details>(File.ReadAllText(Info(episode)));
            if (details is null || details.Size != movie.Length || string.IsNullOrWhiteSpace(details.Title)
                || details.Seconds is <= 0 or > 7200 || details.Expires == default)
                return null;
            var poster = FindImage(Art(episode, "poster"));
            var series = poster is null && details.SeriesOverview is null
                ? null : new SeriesMetadata(poster, details.SeriesOverview);
            var listing = new Listing(details.Title, details.Seconds, details.Expires,
                FindImage(Art(episode, "thumb")), details.Overview, Series: series);
            // Retention applies only to complete local copies. Keep the original expiry
            // so switching back to catalog cleanup takes effect without a network request.
            return keepAfterExpiry || listing.Available(now) ? new(movie.FullName, movie.Length, listing) : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    internal static IEnumerable<string> FileNames(Episode episode)
    {
        yield return episode.Id + ".mp4";
        foreach (var kind in new[] { "poster", "thumb" })
        {
            yield return $"{episode.Id}-{kind}.jpg";
            yield return $"{episode.Id}-{kind}.png";
        }
        yield return episode.Id + ".json";
    }

    internal bool Remove(Episode episode)
    {
        if (!Accessible || !Directory.Exists(root))
            return false;
        var hadVideo = File.Exists(Movie(episode));
        foreach (var name in FileNames(episode))
            File.Delete(Path.Combine(root, name));
        File.Delete(Info(episode) + ".partial");
        File.Delete(Movie(episode) + ".partial");
        File.Delete(Art(episode, "poster") + ".partial");
        File.Delete(Art(episode, "thumb") + ".partial");
        return hadVideo;
    }

    // Older sidecars contain only playback data. A successful sync can fill the gaps
    // without replacing the MP4 or extending its availability.
    internal async Task RefreshDescriptions(Episode episode, SavedEpisode saved, Listing listing, CancellationToken token, Show? show = null)
    {
        var previous = saved.Listing;
        var overview = listing.Overview ?? previous.Overview;
        var series = listing.Series?.Overview ?? previous.Series?.Overview;
        if (overview == previous.Overview && series == previous.Series?.Overview)
            return;

        var details = new Details(previous.Title, previous.Seconds, previous.Expires, saved.Size, overview, series,
            show?.Slug, show?.Title, show?.Season ?? 0, episode.Number);
        var temp = Info(episode) + ".partial";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(details);
            limits.Check(root, bytes.Length, new FileInfo(Info(episode)).Length);
            await File.WriteAllBytesAsync(temp, bytes, token);
            limits.CheckFree(root, 0);
            File.Move(temp, Info(episode), true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    // Retry missing artwork on later syncs without downloading the video again.
    internal async Task CacheArtwork(Episode episode, Listing listing, CancellationToken token)
    {
        await CacheImage(Art(episode, "poster"), listing.Series?.Poster, token);
        await CacheImage(Art(episode, "thumb"), listing.Image, token);
    }

    private async Task CacheImage(string stem, string? url, CancellationToken token)
    {
        if (url is null || FindImage(stem) is not null)
            return;
        var temp = stem + ".partial";
        try
        {
            var bytes = await Catalog.ImageBytes(url, token);
            var extension = bytes is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] ? ".png"
                : bytes is [0xff, 0xd8, 0xff, ..] ? ".jpg" : null;
            if (extension is null)
                return;
            limits.Check(root, bytes.Length);
            await File.WriteAllBytesAsync(temp, bytes, token);
            limits.CheckFree(root, 0);
            File.Move(temp, stem + extension, true);
        }
        catch (Exception e) when (e is not StorageLimitException && !token.IsCancellationRequested &&
            e is (HttpRequestException or OperationCanceledException or IOException or InvalidDataException))
        {
            // Optional artwork must not prevent saving or playing an episode.
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal async Task Save(Episode episode, Listing listing, HttpResponseMessage response, CancellationToken token, Show? show = null)
    {
        var headers = response.Content.Headers;
        if (!listing.Available(DateTimeOffset.UtcNow) || response.StatusCode != HttpStatusCode.OK
            || headers.ContentType?.MediaType != "video/mp4" || headers.ContentLength is not long size
            || size < 12)
            throw new InvalidDataException("Expected an available, bounded MP4 response.");

        if (!Accessible)
            throw new IOException("The offline storage volume is unavailable.");
        if (!customFolder)
            Directory.CreateDirectory(root);
        var temp = Movie(episode) + ".partial";
        var meta = Info(episode) + ".partial";
        var details = new Details(listing.Title, listing.Seconds, listing.Expires, size, listing.Overview,
            listing.Series?.Overview, show?.Slug, show?.Title, show?.Season ?? 0, episode.Number);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(details);
        // Bound every transfer by its declared length and the volume budget.
        // Reject an overflowing response before adding the sidecar to the total.
        if (size > long.MaxValue - metadata.Length)
            throw new InvalidDataException("Invalid MP4 size.");
        limits.Check(root, size + metadata.Length);
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                await input.ReadExactlyAsync(buffer.AsMemory(0, 12), token);
                if (!buffer.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                    throw new InvalidDataException("Unexpected MP4 header.");
                await file.WriteAsync(buffer.AsMemory(0, 12), token);
                await limits.CopyAsync(root, input, file, buffer, size, metadata.Length, token);
            }

            await File.WriteAllBytesAsync(meta, metadata, token);
            limits.CheckFree(root, 0);
            token.ThrowIfCancellationRequested();
            if (!listing.Available(DateTimeOffset.UtcNow))
                throw new InvalidDataException("Availability window ended during transfer.");
            File.Move(temp, Movie(episode), true);
            File.Move(meta, Info(episode), true);
        }
        finally
        {
            File.Delete(temp);
            File.Delete(meta);
        }
    }
}
