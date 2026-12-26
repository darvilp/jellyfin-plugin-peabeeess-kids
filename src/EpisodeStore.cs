using System.Net;
using System.Text.Json;

namespace PeabeeessKids;

internal sealed record SavedEpisode(string Path, long Size, Listing Listing);

// Only fixed catalog IDs are used as file names. No redirects or stream URLs go into the sidecar.
internal sealed class EpisodeStore(string root, bool customFolder = false)
{
    private const long Limit = 768L * 1024 * 1024;
    private sealed record Details(string Title, int Seconds, DateTimeOffset Expires, long Size,
        string? Overview = null, string? SeriesOverview = null);

    internal bool Accessible => !customFolder || OfflineStorage.IsMounted(root);
    internal long Revision => Directory.Exists(root) ? Directory.GetLastWriteTimeUtc(root).Ticks : 0;

    private string Movie(Episode episode) => Path.Combine(root, episode.Id + ".mp4");
    private string Info(Episode episode) => Path.Combine(root, episode.Id + ".json");

    private string Art(Episode episode, string kind) => Path.Combine(root, $"{episode.Id}-{kind}");
    internal bool OwnsImage(string? path) => path is not null && Path.GetDirectoryName(path) == root;

    private static string? FindImage(string stem) =>
        File.Exists(stem + ".jpg") ? stem + ".jpg" : File.Exists(stem + ".png") ? stem + ".png" : null;

    internal SavedEpisode? Get(Episode episode, DateTimeOffset now, bool keepAfterExpiry = false)
    {
        if (!Accessible)
            return null;

        var movie = new FileInfo(Movie(episode));
        if (!movie.Exists || movie.Length is < 12 or > Limit)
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
    internal async Task RefreshDescriptions(Episode episode, SavedEpisode saved, Listing listing, CancellationToken token)
    {
        var previous = saved.Listing;
        var overview = listing.Overview ?? previous.Overview;
        var series = listing.Series?.Overview ?? previous.Series?.Overview;
        if (overview == previous.Overview && series == previous.Series?.Overview)
            return;

        var details = new Details(previous.Title, previous.Seconds, previous.Expires, saved.Size, overview, series);
        var temp = Info(episode) + ".partial";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(details), token);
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

    private static async Task CacheImage(string stem, string? url, CancellationToken token)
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
            await File.WriteAllBytesAsync(temp, bytes, token);
            File.Move(temp, stem + extension, true);
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            // Optional artwork must not prevent saving or playing an episode.
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal async Task Save(Episode episode, Listing listing, HttpResponseMessage response, CancellationToken token)
    {
        var headers = response.Content.Headers;
        if (!listing.Available(DateTimeOffset.UtcNow) || response.StatusCode != HttpStatusCode.OK
            || headers.ContentType?.MediaType != "video/mp4" || headers.ContentLength is not long size
            || size is < 12 or > Limit)
            throw new InvalidDataException("Expected an available, bounded MP4 response.");

        if (!Accessible)
            throw new IOException("The offline storage volume is unavailable.");
        if (!customFolder)
            Directory.CreateDirectory(root);
        var temp = Movie(episode) + ".partial";
        var meta = Info(episode) + ".partial";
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
                while (await input.ReadAsync(buffer, token) is var read && read > 0)
                {
                    if (file.Position + read > size)
                        throw new InvalidDataException("Oversized MP4 response.");
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                }
                if (file.Position != size)
                    throw new InvalidDataException("Incomplete MP4 response.");
            }

            var details = new Details(listing.Title, listing.Seconds, listing.Expires, size, listing.Overview, listing.Series?.Overview);
            await File.WriteAllTextAsync(meta, JsonSerializer.Serialize(details), token);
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
