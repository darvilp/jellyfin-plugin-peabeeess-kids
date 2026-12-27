using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PeabeeessKids;

internal static partial class Catalog
{
    private const string Home = "https://content.services.pbskids.org/v2/kidspbsorg/home/?imgsizes=showLogo:88x88,showLogoSquare:100x100";
    private const string Graph = "https://graph.services.pbskids.org/graphql";
    private sealed record Snapshot(DateTimeOffset Updated, Show[] Seasons, string[]? Unavailable = null);

    private static volatile Snapshot _index = new(DateTimeOffset.MinValue, []);
    internal static Show[] Shows => _index.Seasons;
    internal static long Revision => _index.Updated.UtcTicks;
    internal static bool Confirmed(Show show) =>
        Revision != 0 && _index.Unavailable?.Contains(show.Slug) != true;
    private static string _file = string.Empty;

    private static bool ValidId(string? id) => id is not null && Regex.IsMatch(id, @"\A[0-9]{1,20}\z");
    internal static bool ValidSlug(string? slug) => slug is not null && Regex.IsMatch(slug, @"\A[a-zA-Z0-9_-]{1,128}\z");

    internal static void Initialize(string folder, EpisodeStore store)
    {
        _file = Path.Combine(folder, "catalog.json");
        var snapshot = new Snapshot(DateTimeOffset.MinValue, []);
        if (File.Exists(_file))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_file));
                if (saved?.Seasons is not null && saved.Seasons.All(ValidSeason))
                    snapshot = saved;
            }
            catch (Exception e) when (e is JsonException or IOException)
            {
                // Rebuild a damaged index from PBS and completed offline sidecars.
            }
        }
        try
        {
            snapshot = snapshot with { Seasons = Merge(snapshot.Seasons, store.SavedSeasons(), _ => true) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temporarily inaccessible download volume must not disable streaming.
        }
        _index = snapshot;
    }

    private static bool ValidSeason(Show? show) =>
        show is not null && ValidSlug(show.Slug) && show.Title is { Length: > 0 and <= 256 }
        && show.Season is >= 0 and <= 9999
        && (show.Metadata?.Poster is null || AllowedImage(show.Metadata.Poster, "contentchannels"))
        && show.Episodes is not null && show.Episodes.All(e => e is not null && ValidId(e.MediaId)
            && (e.Info?.Image is null || AllowedImage(e.Info.Image, "video-assets")));

    internal static Show[] ReadPrograms(JsonElement home)
    {
        var programs = new Dictionary<string, Show>();
        var hasTier = false;
        foreach (var group in home.GetProperty("collections").EnumerateObject())
        {
            if (group.Name != "kids-show-spotlight" && !group.Name.StartsWith("kids-programs-tier-", StringComparison.Ordinal))
                continue;
            foreach (var row in group.Value.GetProperty("content").EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || Text(row, "content_type") != "program"
                    || Text(row, "slug") is not { } slug || !ValidSlug(slug)
                    || Text(row, "title")?.Trim() is not { Length: > 0 and <= 256 } title)
                    continue;
                hasTier |= group.Name.StartsWith("kids-programs-tier-", StringComparison.Ordinal);
                programs.TryAdd(slug, new(slug, title, 0, [], new(SeriesImage(row), null)));
            }
        }
        return hasTier ? programs.Values.ToArray() : throw new InvalidDataException("No PBS KIDS program index.");
    }

    internal static (int Season, int Number)? ReadNumber(JsonElement result, string field, string id)
    {
        if (result.TryGetProperty("errors", out _) ||
            !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(field, out var video))
            throw new InvalidDataException("PBS episode lookup failed.");
        if (video.ValueKind != JsonValueKind.Object || Text(video, "videoType") != "fullEpisode"
            || !HasType(video, "mediaManagerAsset", JsonValueKind.Object))
            return null;
        var asset = video.GetProperty("mediaManagerAsset");
        if (Text(asset, "legacy_tp_media_id") != id)
            return null;
        static int Number(JsonElement asset, string name) =>
            HasType(asset, name, JsonValueKind.Number) && asset.GetProperty(name).TryGetInt32(out var n)
                && n is > 0 and <= 9999 ? n : 0;
        return (Number(asset, "season_number"), Number(asset, "episode_number"));
    }

    private static async Task<JsonElement> Lookup(string[] ids, CancellationToken token)
    {
        var fields = ids.Select((id, i) => $$"""
            v{{i}}: getVideoByTpMediaId(tpMediaId: "{{id}}") {
                videoType mediaManagerAsset { legacy_tp_media_id season_number episode_number }
            }
            """);
        var query = "query VideoTypes {\n" + string.Join("\n", fields) + "\n}";
        using var response = await Client.PostAsJsonAsync(Graph, new { query }, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    internal static async Task<Show[]> ReadSeasons(Show program, JsonElement feed, DateTimeOffset now,
        Func<string[], CancellationToken, Task<JsonElement>> lookup, CancellationToken token)
    {
        var metadata = ReadSeries(feed, program) ?? throw new InvalidDataException("PBS program identity changed.");
        metadata = metadata with { Poster = metadata.Poster ?? program.Metadata?.Poster };
        var candidates = ReadListings(feed, program, now);
        var episodes = new List<(int Season, Episode Item)>();
        foreach (var batch in candidates.Keys.Chunk(10))
        {
            token.ThrowIfCancellationRequested();
            var result = await lookup(batch, token);
            foreach (var (i, id) in batch.Index())
            {
                if (ReadNumber(result, $"v{i}", id) is not { } numbers)
                    continue;
                // The browse cache lifetime is not a media expiry. Never write the
                // temporary 12-hour cutoff to a downloaded episode's metadata.
                var listing = candidates[id];
                var info = listing with
                {
                    Expires = listing.Expires == DateTimeOffset.MaxValue ? now.AddHours(12) : listing.Expires,
                    Series = null, Redirect = null, Download = null
                };
                episodes.Add((numbers.Season, new Episode(id, numbers.Number, info)));
            }
        }
        return episodes.GroupBy(e => e.Season).Select(group => program with
        {
            Season = group.Key, Metadata = metadata, Episodes = group.Select(e => e.Item).ToArray()
        }).ToArray();
    }

    // Keep the original owner and numbering of a removed download. A null Info
    // permits only a validated local file, never a stream or a new download.
    internal static Show[] Merge(IEnumerable<Show> current, IEnumerable<Show> previous, Func<Episode, bool> keep)
    {
        var ids = new HashSet<string>();
        var rows = current.SelectMany(s => s.Episodes.Select(e => (Show: s, Episode: e)))
            .Concat(previous.SelectMany(s => s.Episodes.Where(keep).Select(e => (Show: s, Episode: e with { Info = null }))))
            .Where(row => ids.Add(row.Episode.MediaId));
        return rows.GroupBy(r => (r.Show.Slug, r.Show.Season))
            .Select(g => g.First().Show with
            {
                Episodes = g.Select(r => r.Episode).OrderBy(e => e.Number).ThenBy(e => e.MediaId, StringComparer.Ordinal).ToArray()
            }).OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Season).ToArray();
    }

    // The Jellyfin task serializes scans. Favorites also queue it, so reuse a recent
    // index and revalidate only selected programs during download sync.
    internal static async Task Refresh(Plugin plugin, IProgress<double> progress, CancellationToken token)
    {
        if (!Plugin.Enabled || DateTimeOffset.UtcNow - _index.Updated < TimeSpan.FromMinutes(30))
            return;

        using var home = JsonDocument.Parse(await Client.GetByteArrayAsync(Home, token));
        var programs = ReadPrograms(home.RootElement);
        var previous = Shows;
        var current = new Show[programs.Length][];
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var done = 0;
        await Parallel.ForEachAsync(programs.Index(), new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
            async (entry, ct) =>
            {
                var (index, program) = entry;
                if (!Plugin.Enabled)
                {
                    current[index] = previous.Where(s => s.Slug == program.Slug).ToArray();
                    return;
                }
                try
                {
                    using var feed = await ProgramFeed(program, ct);
                    current[index] = await ReadSeasons(program, feed.RootElement, DateTimeOffset.UtcNow, Lookup, ct);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    throw; // Stop a rate-limited scan. Do not retry other programs.
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ProviderError(ex))
                {
                    failures.Enqueue(program.Slug);
                    current[index] = previous.Where(s => s.Slug == program.Slug).ToArray();
                }
                progress.Report(70.0 * Interlocked.Increment(ref done) / programs.Length);
            });
        token.ThrowIfCancellationRequested();
        if (!Plugin.Enabled)
            return;
        var store = plugin.Store;
        var seasons = Merge(current.SelectMany(s => s), previous, e => !store.Accessible || store.HasCopy(e));
        if (!seasons.Any(s => s.Episodes.Any(e => e.Info is not null)))
            throw new InvalidDataException("PBS KIDS returned no confirmed full episodes. Keeping the previous index.");

        var next = new Snapshot(DateTimeOffset.UtcNow, seasons, failures.ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temporary = _file + ".partial";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(next), token);
        File.Move(temporary, _file, true);
        _index = next;
        if (!failures.IsEmpty)
            throw new InvalidDataException($"Kept previous listings for {failures.Count} unavailable PBS programs: {string.Join(", ", failures)}.");
    }

    internal static bool ProviderError(Exception ex) =>
        ex is IOException or HttpRequestException or InvalidDataException or OperationCanceledException
            or JsonException or KeyNotFoundException or InvalidOperationException;
}
