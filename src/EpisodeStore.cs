using System.Net;
using System.Text.Json;

namespace PeabeeessKids;

internal sealed record SavedEpisode(string Path, long Size, Listing Listing);

// Only fixed catalog IDs are used as file names. No redirects or stream URLs go into the sidecar.
internal sealed class EpisodeStore(string root)
{
    private const long Limit = 768L * 1024 * 1024;
    private sealed record Details(string Title, int Seconds, DateTimeOffset Expires, long Size);

    private string Movie(Episode episode) => Path.Combine(root, episode.Id + ".mp4");
    private string Info(Episode episode) => Path.Combine(root, episode.Id + ".json");

    internal SavedEpisode? Get(Episode episode, DateTimeOffset now)
    {
        var movie = new FileInfo(Movie(episode));
        if (!movie.Exists || movie.Length is < 12 or > Limit)
            return null;

        try
        {
            var details = JsonSerializer.Deserialize<Details>(File.ReadAllText(Info(episode)));
            if (details is null || details.Size != movie.Length || string.IsNullOrWhiteSpace(details.Title))
                return null;
            var listing = new Listing(details.Title, details.Seconds, details.Expires);
            return listing.Available(now) ? new(movie.FullName, movie.Length, listing) : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    internal void Remove(Episode episode)
    {
        if (!Directory.Exists(root))
            return;
        File.Delete(Info(episode));
        File.Delete(Movie(episode));
        File.Delete(Info(episode) + ".partial");
        File.Delete(Movie(episode) + ".partial");
    }

    internal async Task Save(Episode episode, Listing listing, HttpResponseMessage response, CancellationToken token)
    {
        var headers = response.Content.Headers;
        if (!listing.Available(DateTimeOffset.UtcNow) || response.StatusCode != HttpStatusCode.OK
            || headers.ContentType?.MediaType != "video/mp4" || headers.ContentLength is not long size
            || size is < 12 or > Limit)
            throw new InvalidDataException("Expected an available, bounded MP4 response.");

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

            var details = new Details(listing.Title, listing.Seconds, listing.Expires, size);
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
