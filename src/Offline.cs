using System.Text.Json.Serialization;
using System.Xml.Serialization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Caching.Memory;

namespace PeabeeessKids;

public sealed class Settings : BasePluginConfiguration
{
    public bool EnableChannel { get; set; } = Catalog.EnabledByDefault;
    public bool KeepAfterExpiry { get; set; }
    public string[] OfflineSeries { get; set; } = [];
    public Guid[] FavoriteUserIds { get; set; } = [];
    public string OfflineFolder { get; set; } = string.Empty;

    // Only the server can supply the source of a pending move. Keep it in Jellyfin's XML
    // so a restart before the scheduled task runs does not strand existing downloads.
    [JsonIgnore]
    public string? MoveFrom { get; set; }

    [XmlIgnore]
    public string DefaultOfflineFolder => Plugin.Instance?.DefaultFolder ?? string.Empty;

    [XmlIgnore]
    public string ActiveOfflineFolder => MoveFrom ?? Destination;

    internal string Destination => string.IsNullOrEmpty(OfflineFolder) ? DefaultOfflineFolder : OfflineFolder;

    [XmlIgnore]
    public Dictionary<string, string> AvailableSeries => Catalog.Shows.ToDictionary(s => s.Slug, s => s.Title);

    internal bool Selected(Show show, IReadOnlySet<string>? favorites = null) => EnableChannel &&
        (OfflineSeries?.Contains(show.Slug) == true ||
         (FavoriteUserIds is { Length: > 0 } && favorites?.Contains(show.SeriesId) == true));
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages, IDisposable
{
    private readonly ITaskManager _tasks;
    private readonly IUserDataManager _userData;
    private readonly SeriesFavorites _favorites;
    private HashSet<string>? _favoriteSeries;
    internal static Plugin? Instance { get; private set; }
    internal static bool Enabled => Instance?.Configuration.EnableChannel ?? Catalog.EnabledByDefault;
    private readonly IMemoryCache _cache;
    private readonly Lock _settingsLock = new();
    private bool _moving;
    internal string DefaultFolder { get; }
    internal EpisodeStore Store
    {
        get
        {
            var root = Configuration.ActiveOfflineFolder;
            return new EpisodeStore(root, !OfflineStorage.Same(root, DefaultFolder));
        }
    }

    public Plugin(IApplicationPaths paths, IXmlSerializer xml, ITaskManager tasks, IMemoryCache cache,
        ILibraryManager library, IUserManager users, IUserDataManager userData) : base(paths, xml)
    {
        _tasks = tasks;
        _cache = cache;
        _userData = userData;
        _favorites = new SeriesFavorites(library, users, userData);
        DefaultFolder = Path.Combine(paths.DataPath, "peabeeess-kids", "offline");
        Instance = this;
        _userData.UserDataSaved += OnUserDataSaved;
    }

    public void Dispose() => _userData.UserDataSaved -= OnUserDataSaved;

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs change)
    {
        if (!_favorites.AffectsSelection(Configuration, change))
            return;

        InvalidateFavorites();
        _tasks.QueueScheduledTask<OfflineTask>();
    }

    internal void InvalidateFavorites()
    {
        lock (_settingsLock)
            _favoriteSeries = null;
    }

    internal bool Selected(Show show)
    {
        lock (_settingsLock)
        {
            var settings = Configuration;
            if (settings.EnableChannel && settings.FavoriteUserIds is { Length: > 0 } && !settings.Selected(show))
                _favoriteSeries ??= _favorites.Read(settings.FavoriteUserIds);
            return settings.Selected(show, _favoriteSeries);
        }
    }

    public override Guid Id => new("c10c8181-0f53-41c4-b3c6-1e6dc1edb760");
    public override string Name => "Peabeeess Kids";
    public override string Description => "Browse PBS KIDS episodes and manage offline copies on this server.";

    internal SavedEpisode? Saved(Show show, Episode episode) =>
        Selected(show) ? Store.Get(episode, DateTimeOffset.UtcNow, Configuration.KeepAfterExpiry) : null;

    internal void Remove(Episode episode)
    {
        if (Store.Remove(episode))
            InvalidateSource(episode);
    }

    internal void InvalidateSource(Episode episode) => _cache.Remove(episode.Id);

    internal SeriesMetadata? SavedSeries(Show show) =>
        show.Episodes.Select(episode => Saved(show, episode)?.Listing.Series).FirstOrDefault(s => s is not null);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo { Name = Name, EmbeddedResourcePath = "PeabeeessKids.settings.html" };
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        var next = (Settings)configuration;
        next.FavoriteUserIds = (next.FavoriteUserIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        lock (_settingsLock)
        {
            var current = Configuration;
            var destination = OfflineStorage.Normalize(next.OfflineFolder, DefaultFolder);
            if (!OfflineStorage.Same(destination, current.Destination))
            {
                if (_moving)
                    throw new ArgumentException("Wait for the current folder move to finish.");
                if (!OfflineStorage.Same(destination, current.ActiveOfflineFolder))
                    OfflineStorage.Prepare(destination, OfflineStorage.Same(destination, DefaultFolder));
            }
            next.OfflineFolder = OfflineStorage.Same(destination, DefaultFolder) ? string.Empty : destination;
            next.MoveFrom = OfflineStorage.Same(destination, current.ActiveOfflineFolder)
                ? null : current.ActiveOfflineFolder;
            try
            {
                _favoriteSeries = null;
                base.UpdateConfiguration(next);
            }
            catch
            {
                Configuration = current;
                throw;
            }
            if (next.KeepAfterExpiry != current.KeepAfterExpiry)
            {
                foreach (var episode in Catalog.Shows.SelectMany(show => show.Episodes))
                    InvalidateSource(episode);
            }
        }
        _tasks.QueueScheduledTask<OfflineTask>();
    }

    internal async Task ApplyFolderAsync(Episode[] episodes, CancellationToken token)
    {
        Settings settings;
        lock (_settingsLock)
        {
            settings = Configuration;
            if (!Store.Accessible)
                throw new IOException("Reconnect the original offline storage volume and retry sync.");
            if (settings.MoveFrom is null)
                return;
            if (!string.IsNullOrEmpty(settings.OfflineFolder) && !OfflineStorage.IsMounted(settings.Destination))
                throw new IOException("Reconnect the destination volume and retry sync.");
            _moving = true;
        }

        try
        {
            await OfflineStorage.MoveAsync(settings.MoveFrom, settings.Destination, episodes, () =>
            {
                lock (_settingsLock)
                {
                    var updated = new Settings
                    {
                        OfflineFolder = Configuration.OfflineFolder,
                        EnableChannel = Configuration.EnableChannel,
                        KeepAfterExpiry = Configuration.KeepAfterExpiry,
                        OfflineSeries = Configuration.OfflineSeries,
                        FavoriteUserIds = Configuration.FavoriteUserIds
                    };
                    SaveConfiguration(updated);
                    Configuration = updated;
                    // ChannelManager 12.4 caches file paths by external episode ID for five minutes.
                    foreach (var episode in episodes)
                        InvalidateSource(episode);
                }
            }, token);
        }
        finally
        {
            lock (_settingsLock)
                _moving = false;
        }
    }
}

public sealed class OfflineTask : IScheduledTask
{
    public string Key => "PeabeeessKidsOffline";
    public string Name => "Sync offline series";
    public string Category => "Peabeeess Kids";
    public string Description => "Sync selected series and users’ favorites using the configured download retention policy.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks },
         new() { Type = TaskTriggerInfoType.StartupTrigger }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } plugin)
            return;

        // Re-read Jellyfin's saved favorites even when the server missed a change event.
        plugin.InvalidateFavorites();
        var failures = new List<Exception>();
        var episodes = Catalog.Shows.SelectMany(s => s.Episodes.Select(e => (Show: s, Episode: e))).ToArray();
        // Apply the same retention rules before a folder move, even if the copy fails.
        if (plugin.Configuration.MoveFrom is not null)
        {
            foreach (var (show, episode) in episodes)
            {
                if (plugin.Saved(show, episode) is null)
                    plugin.Remove(episode);
            }
        }
        await plugin.ApplyFolderAsync(episodes.Select(e => e.Episode).ToArray(), cancellationToken);
        foreach (var (index, (show, episode)) in episodes.Index())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var saved = plugin.Saved(show, episode);
                if (saved is null)
                    plugin.Remove(episode);
                // No listing or media request is needed for a retained local copy.
                if ((saved is null || !plugin.Configuration.KeepAfterExpiry) && plugin.Selected(show))
                    await Sync(plugin, show, episode, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is IOException or HttpRequestException or InvalidDataException or OperationCanceledException
                    or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                // Do not record media links in the task log. Keep an unexpired copy on a transient outage.
                failures.Add(new IOException($"Offline sync failed for {show.Title} ({ex.GetType().Name})."));
            }
            progress.Report(100.0 * (index + 1) / episodes.Length);
        }
        if (failures.Count != 0)
            throw new AggregateException(failures);
    }

    private static async Task Sync(Plugin plugin, Show show, Episode episode, CancellationToken token)
    {
        var listing = await Catalog.ConfirmEpisode(show, episode, token);
        // An administrator can enable retention while the listing request is in flight.
        var saved = plugin.Saved(show, episode);
        if (saved is not null && plugin.Configuration.KeepAfterExpiry)
            return;
        if (listing?.Download is null || !plugin.Selected(show))
        {
            plugin.Remove(episode);
            return;
        }
        if (saved is not null && saved.Listing.Expires <= listing.Expires)
        {
            await plugin.Store.RefreshDescriptions(episode, saved, listing, token);
        }
        else
        {
            plugin.Remove(episode);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using var response = await Catalog.OpenDownload(listing, timeout.Token);
            await plugin.Store.Save(episode, listing, response, timeout.Token);
            plugin.InvalidateSource(episode);
        }
        await plugin.Store.CacheArtwork(episode, listing, token);
        if (!plugin.Selected(show))
            plugin.Remove(episode);
    }
}
