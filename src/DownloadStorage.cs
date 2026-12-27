using System.Text.RegularExpressions;
using MediaBrowser.Model.Tasks;

namespace PeabeeessKids;

internal sealed class StorageLimitException(string message) : IOException(message)
{
    internal const string Quota = "Cache limit reached. Raise the maximum or remove download requests, then retry sync.";
    internal const string Reserve = "Free-space reserve reached. Free disk space or lower the reserve, then retry sync.";
    internal const string Unknown = "Could not measure download storage. Check the mount and folder permissions.";
}

// The scheduled task is the only writer. Count actual files, including partial transfers,
// so the same limits apply after a restart and on a newly mounted destination.
internal readonly record struct StorageLimits(long MaximumBytes, long ReserveBytes)
{
    internal const long MiB = 1024L * 1024;
    private static readonly Regex Managed = new(
        @"^peabeeess-[a-zA-Z0-9_-]+(?:\.(?:mp4|json)(?:\.partial)?|-(?:thumb|poster)\.(?:png|jpg|partial))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static IEnumerable<FileInfo> Files(string root)
    {
        if (!Directory.Exists(root))
            yield break;
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("peabeeess-*"))
            if (Managed.IsMatch(file.Name) && file.Exists && file.LinkTarget is null)
                yield return file;
    }

    internal static long Available(string root)
    {
        // The default folder need not exist before the first download. On Unix
        // DriveInfo queries statvfs at this path, including Docker bind mounts.
        var directory = new DirectoryInfo(root);
        while (!directory.Exists && directory.Parent is { } parent)
            directory = parent;
        return new DriveInfo(directory.FullName).AvailableFreeSpace;
    }

    internal void Check(string root, long incoming, long replaced = 0)
    {
        if (MaximumBytes > 0)
        {
            long used;
            try
            {
                used = Files(root).Sum(f => f.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new StorageLimitException(StorageLimitException.Unknown);
            }
            if (incoming - replaced > MaximumBytes - used)
                throw new StorageLimitException(StorageLimitException.Quota);
        }
        CheckFree(root, incoming);
    }

    internal void CheckFree(string root, long incoming)
    {
        long available;
        try
        {
            available = Available(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new StorageLimitException(StorageLimitException.Unknown);
        }
        if (available - ReserveBytes < incoming)
            throw new StorageLimitException(StorageLimitException.Reserve);
    }

    // Other applications can consume disk space during a long transfer. Recheck
    // the remaining bytes periodically and once more before committing the file.
    internal async Task CopyAsync(string root, Stream input, Stream output, byte[] buffer,
        long expectedSize, long extraBytes, CancellationToken token)
    {
        long nextCheck = 4 * MiB;
        while (await input.ReadAsync(buffer, token) is var read && read > 0)
        {
            if (read > expectedSize - output.Position)
                throw new InvalidDataException("Offline file exceeded its declared size.");
            if (output.Position + read >= nextCheck)
            {
                CheckFree(root, expectedSize - output.Position + extraBytes);
                nextCheck = output.Position + 4 * MiB;
            }
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        await output.FlushAsync(token);
        if (output.Position != expectedSize)
            throw new InvalidDataException("Incomplete offline file.");
        CheckFree(root, extraBytes);
    }
}

public sealed record DownloadedEpisode(string Series, int Season, int Number, string Title, long Bytes);

public sealed record DownloadStatus(long? UsedBytes, long? FreeBytes, DownloadedEpisode[] Episodes,
    string? StorageWarning, string? SyncState, string? LastResult, DateTime? LastSyncUtc, string? LastError)
{
    internal static DownloadStatus Read(EpisodeStore store, IScheduledTaskWorker? task)
    {
        var last = task?.LastExecutionResult;
        string? error = null;
        if (!string.IsNullOrEmpty(last?.ErrorMessage))
            error = DescribeError(last.ErrorMessage);

        DownloadStatus Result(long? used, long? free, DownloadedEpisode[] episodes, string? warning) =>
            new(used, free, episodes, warning, task?.State.ToString(), last?.Status.ToString(), last?.EndTimeUtc, error);

        try
        {
            if (!store.Accessible)
                return Result(null, null, [], "Download folder unavailable. Reconnect the storage volume.");
            var inventory = store.Inventory();
            var free = StorageLimits.Available(store.Root);
            var limits = store.Limits;
            var warning = limits.MaximumBytes > 0 && inventory.Bytes >= limits.MaximumBytes ? StorageLimitException.Quota
                : free <= limits.ReserveBytes ? StorageLimitException.Reserve : null;
            return Result(inventory.Bytes, free, inventory.Episodes, warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Result(null, null, [], StorageLimitException.Unknown);
        }
    }

    // Never pass through provider responses, URLs, user paths or stack traces.
    internal static string DescribeError(string error)
    {
        foreach (var message in new[] { StorageLimitException.Quota, StorageLimitException.Reserve, StorageLimitException.Unknown })
            if (error.Contains(message, StringComparison.Ordinal))
                return message;
        if (error.Contains("catalog refresh failed") || error.Contains("unavailable PBS programs"))
            return "Some PBS listings could not be updated. Cached listings are still available.";
        if (error.Contains("folder indexing failed"))
            return "Jellyfin could not index all channel folders. Retry sync.";
        if (error.Contains("Offline sync failed"))
            return "Some episodes could not be saved. Check the network and folder permissions, then retry sync.";
        if (error.Contains("volume") || error.Contains("download folder"))
            return "Check that both download locations are mounted and writable, then retry sync.";
        return "Sync failed. Check Scheduled Tasks → Sync offline series for details.";
    }
}
