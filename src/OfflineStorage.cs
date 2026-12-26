namespace PeabeeessKids;

// Paths are local to the Jellyfin server. Never accept URLs or derive file names from input.
internal static class OfflineStorage
{
    // Mount points can still exist as empty directories when the underlying volume is gone.
    // Only the administrator's explicit folder selection can initialize a custom volume.
    private static string Marker(string root) => Path.Combine(root, ".peabeeess-kids-storage");

    internal static bool IsMounted(string root) =>
        File.Exists(Marker(root)) && new DirectoryInfo(root).LinkTarget is null;

    internal static bool Same(string first, string second) =>
        string.Equals(first, second, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string Normalize(string? value, string defaultFolder)
    {
        var path = value?.Trim();
        if (string.IsNullOrEmpty(path))
            return defaultFolder;
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal) || path.Any(char.IsControl)
            || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
            throw new ArgumentException("Choose an absolute folder on the Jellyfin server.");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(root) is null)
            throw new ArgumentException("Choose a dedicated folder below the filesystem root.");
        return root;
    }

    internal static void Prepare(string root, bool isDefault = false)
    {
        try
        {
            // A missing parent might mean the storage volume is not mounted.
            if (!isDefault && !Directory.Exists(Path.GetDirectoryName(root)))
                throw new ArgumentException("The parent folder does not exist.");
            Directory.CreateDirectory(root);
            if (new DirectoryInfo(root).LinkTarget is not null ||
                Directory.EnumerateFileSystemEntries(root, "peabeeess-*").Any())
                throw new ArgumentException("Choose a dedicated folder without existing Peabeeess files.");

            using var probe = new FileStream(Path.Combine(root, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            if (!isDefault && !File.Exists(Marker(root)))
                File.Open(Marker(root), FileMode.CreateNew, FileAccess.Write).Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException("Jellyfin cannot write to the download folder.", e);
        }
    }

    // The old directory remains authoritative until every file has been copied and the
    // configuration is committed. This also works when the folders are on different volumes.
    internal static async Task MoveAsync(string source, string target, IEnumerable<Episode> episodes,
        Action commit, CancellationToken token, StorageLimits limits = default)
    {
        if (Same(source, target))
            return;
        if (!Directory.Exists(target) || new DirectoryInfo(target).LinkTarget is not null)
            throw new IOException("The download folder is unavailable.");

        var created = new List<string>();
        var originals = new List<string>();
        var buffer = new byte[81920];
        var names = episodes.SelectMany(EpisodeStore.FileNames).Distinct()
            .Where(name => File.Exists(Path.Combine(source, name))).ToArray();
        var total = names.Sum(name => new FileInfo(Path.Combine(source, name)).Length);
        if (total > 0)
            limits.Check(target, total);
        try
        {
            foreach (var name in names)
            {
                token.ThrowIfCancellationRequested();
                var original = Path.Combine(source, name);
                if (new FileInfo(original).LinkTarget is not null)
                    throw new IOException("A saved episode file is a symbolic link.");

                var destination = Path.Combine(target, name);
                await using var input = File.OpenRead(original);
                limits.CheckFree(target, input.Length);
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, true);
                created.Add(destination);
                await limits.CopyAsync(target, input, output, buffer, input.Length, 0, token);
                originals.Add(original);
            }

            token.ThrowIfCancellationRequested();
            commit();
        }
        catch
        {
            foreach (var file in created)
                File.Delete(file);
            throw;
        }

        foreach (var file in originals)
            File.Delete(file);
    }
}
