using System.Text.Json.Serialization;
using System.Xml.Serialization;
using Jellyfin.Database.Implementations;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace PeabeeessKids;

[JsonConverter(typeof(JsonStringEnumConverter<AslMode>))]
public enum AslMode { All, None, Only }

internal static class AslFilter
{
    internal static bool Includes(this AslMode mode, string title)
    {
        if (mode == AslMode.All)
            return true;
        var signed = title.TrimEnd().EndsWith("(ASL)", StringComparison.OrdinalIgnoreCase);
        return mode == AslMode.Only ? signed : !signed;
    }
}

public sealed class Settings : BasePluginConfiguration
{
    public bool EnableChannel { get; set; } = Catalog.EnabledByDefault;
    public AslMode AslEpisodes { get; set; } = AslMode.All;

    // Jellyfin keeps old folder caches even after replacing the indexed items.
    // Returning to an earlier mode must rebuild those folders too.
    [JsonIgnore]
    public long ViewRevision { get; set; }

    public bool KeepAfterExpiry { get; set; }
    public int MaximumCacheMiB { get; set; } = 20480;
    public int MinimumFreeMiB { get; set; } = 2048;
    internal StorageLimits Limits => new(MaximumCacheMiB * StorageLimits.MiB, MinimumFreeMiB * StorageLimits.MiB);

    [XmlIgnore]
    public DownloadStatus? Downloads => Plugin.Instance?.ReadStatus();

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
    public Dictionary<string, string> AvailableSeries
    {
        get
        {
            var series = Catalog.Shows.Where(s => s.Episodes.Any(e => Catalog.Listed(e) || Plugin.Instance?.Store.HasCopy(e) == true))
                .DistinctBy(s => s.Slug).ToDictionary(s => s.Slug, s => s.Title);
            foreach (var slug in OfflineSeries ?? [])
                series.TryAdd(slug, slug);
            return series;
        }
    }

    internal bool Selected(Show show, Episode episode, IReadOnlySet<FavoriteKey>? favorites = null) => EnableChannel &&
        (OfflineSeries?.Contains(show.Slug) == true ||
         (FavoriteUserIds is { Length: > 0 } && favorites is not null &&
          (favorites.Contains(FavoriteKey.Series(show)) || favorites.Contains(FavoriteKey.Season(show)) ||
           favorites.Contains(FavoriteKey.Episode(episode)))));
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages, IDisposable
{
    private readonly ITaskManager _tasks;
    private readonly IUserDataManager _userData;
    private readonly ChannelFavorites _favorites;
    private HashSet<FavoriteKey>? _favoriteItems;
    internal static Plugin? Instance { get; private set; }
    internal static bool Enabled => Instance?.Configuration.EnableChannel ?? Catalog.EnabledByDefault;
    internal static AslMode AslEpisodes => Instance?.Configuration.AslEpisodes ?? AslMode.All;
    private readonly IMemoryCache _cache;
    private readonly Lock _settingsLock = new();
    private bool _moving;
    internal string DefaultFolder { get; }
    internal EpisodeStore Store
    {
        get
        {
            var settings = Configuration;
            var root = settings.ActiveOfflineFolder;
            return new EpisodeStore(root, !OfflineStorage.Same(root, DefaultFolder), settings.Limits);
        }
    }

    public Plugin(IApplicationPaths paths, IXmlSerializer xml, ITaskManager tasks, IMemoryCache cache,
        ILibraryManager library, IUserManager users, IUserDataManager userData,
        IDbContextFactory<JellyfinDbContext> database) : base(paths, xml)
    {
        _tasks = tasks;
        _cache = cache;
        _userData = userData;
        _favorites = new ChannelFavorites(library, users, userData, database);
        DefaultFolder = Path.Combine(paths.DataPath, "peabeeess-kids", "offline");
        Instance = this;
        Catalog.Initialize(Path.GetDirectoryName(DefaultFolder)!, Store);
        _userData.UserDataSaved += OnUserDataSaved;
    }

    public void Dispose() => _userData.UserDataSaved -= OnUserDataSaved;

    internal DownloadStatus ReadStatus() => DownloadStatus.Read(Store,
        _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is OfflineTask));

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
            _favoriteItems = null;
    }

    internal bool Selected(Show show, Episode episode)
    {
        lock (_settingsLock)
        {
            var settings = Configuration;
            if (settings.EnableChannel && settings.FavoriteUserIds is { Length: > 0 } && !settings.Selected(show, episode))
                _favoriteItems ??= _favorites.Read(settings.FavoriteUserIds);
            return settings.Selected(show, episode, _favoriteItems);
        }
    }

    public override Guid Id => new("c10c8181-0f53-41c4-b3c6-1e6dc1edb760");
    public override string Name => "Peabeeess Kids";
    public override string Description => "Browse PBS KIDS episodes and manage offline copies on this server.";

    internal SavedEpisode? Saved(Show show, Episode episode) =>
        Selected(show, episode) ? Store.Get(episode, DateTimeOffset.UtcNow, Configuration.KeepAfterExpiry) : null;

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
        if (next.MaximumCacheMiB < 0 || next.MinimumFreeMiB < 0)
            throw new ArgumentException("Storage limits must be nonnegative whole numbers in MiB.");
        if (!Enum.IsDefined(next.AslEpisodes))
            throw new ArgumentException("Select All, None or Only for ASL episodes.");
        next.FavoriteUserIds = (next.FavoriteUserIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        lock (_settingsLock)
        {
            var current = Configuration;
            next.ViewRevision = current.ViewRevision + (next.AslEpisodes != current.AslEpisodes ? 1 : 0);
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
                _favoriteItems = null;
                base.UpdateConfiguration(next);
            }
            catch
            {
                Configuration = current;
                throw;
            }
            if (next.KeepAfterExpiry != current.KeepAfterExpiry || next.AslEpisodes != current.AslEpisodes)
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
                        AslEpisodes = Configuration.AslEpisodes,
                        ViewRevision = Configuration.ViewRevision,
                        KeepAfterExpiry = Configuration.KeepAfterExpiry,
                        MaximumCacheMiB = Configuration.MaximumCacheMiB,
                        MinimumFreeMiB = Configuration.MinimumFreeMiB,
                        OfflineSeries = Configuration.OfflineSeries,
                        FavoriteUserIds = Configuration.FavoriteUserIds
                    };
                    SaveConfiguration(updated);
                    Configuration = updated;
                    // ChannelManager 12.4 caches file paths by external episode ID for five minutes.
                    foreach (var episode in episodes)
                        InvalidateSource(episode);
                }
            }, token, settings.Limits);
        }
        finally
        {
            lock (_settingsLock)
                _moving = false;
        }
    }
}

public sealed class OfflineTask(IChannelManager channels) : IScheduledTask
{
    private (long Catalog, long View) _indexed;

    public string Key => "PeabeeessKidsOffline";
    public string Name => "Sync offline series";
    public string Category => "Peabeeess Kids";
    public string Description => "Refresh the PBS KIDS catalog and sync selected series and favorite series, seasons and episodes.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks },
         new() { Type = TaskTriggerInfoType.StartupTrigger }];

    // Jellyfin creates search entries and links seasons to episodes as folders are
    // first visited. Populate just our channel once per snapshot, without resolving media.
    private async Task IndexFolders(Plugin plugin, IProgress<double> progress, CancellationToken token)
    {
        var revision = (Catalog: Catalog.Revision, View: plugin.Configuration.ViewRevision);
        if (revision.Catalog == 0 || revision == _indexed || !Plugin.Enabled)
            return;

        var all = await channels.GetChannelsInternalAsync(new ChannelQuery());
        var channel = all.Items.SingleOrDefault(c => c.Name == Catalog.ChannelName);
        if (channel is null)
            return;

        var ignored = new Progress<double>();
        async Task<IReadOnlyList<BaseItem>> Children(BaseItem parent)
        {
            token.ThrowIfCancellationRequested();
            if (!Plugin.Enabled)
                return [];
            var result = await channels.GetChannelItemsInternal(new InternalItemsQuery
            {
                ChannelIds = [channel.Id], ParentId = parent.Id, EnableTotalRecordCount = false
            }, ignored, token);
            return result.Items;
        }

        var shows = (await Children(channel)).OfType<Series>().ToArray();
        foreach (var (index, show) in shows.Index())
        {
            foreach (var season in (await Children(show)).OfType<Season>())
                await Children(season);
            progress.Report(70 + 10.0 * (index + 1) / shows.Length);
        }
        if (Plugin.Enabled && shows.Length > 0)
            _indexed = revision;
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } plugin)
            return;

        // Re-read Jellyfin's saved favorites even when the server missed a change event.
        plugin.InvalidateFavorites();
        var failures = new List<Exception>();
        var deferDownloads = false;
        var episodes = Catalog.Shows.SelectMany(s => s.Episodes.Select(e => (Show: s, Episode: e))).ToArray();
        // Apply the same retention rules before a folder move, even if the copy fails.
        if (plugin.Configuration.MoveFrom is not null)
        {
            foreach (var (show, episode) in episodes)
            {
                if (plugin.Store.HasCopy(episode) && plugin.Saved(show, episode) is null)
                    plugin.Remove(episode);
            }
        }
        await plugin.ApplyFolderAsync(episodes.Select(e => e.Episode).ToArray(), cancellationToken);
        try
        {
            await Catalog.Refresh(plugin, progress, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && Catalog.ProviderError(ex))
        {
            deferDownloads = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
            failures.Add(new IOException(ex is InvalidDataException ? ex.Message :
                $"PBS KIDS catalog refresh failed ({ex.GetType().Name}). Using cached listings."));
        }
        try
        {
            await IndexFolders(plugin, progress, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            failures.Add(new IOException($"Jellyfin folder indexing failed ({ex.GetType().Name})."));
        }
        episodes = Catalog.Shows.SelectMany(s => s.Episodes.Select(e => (Show: s, Episode: e))).ToArray();
        var listings = new Dictionary<string, Task<Dictionary<string, Listing>>>();
        var storagePaused = false;
        // Reclaim expired and unselected copies before checking space for new requests.
        foreach (var (show, episode) in episodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (plugin.Store.HasCopy(episode) && plugin.Saved(show, episode) is null)
                plugin.Remove(episode);
        }
        foreach (var (index, (show, episode)) in episodes.Index())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var saved = plugin.Saved(show, episode);
                // No listing or media request is needed for a retained local copy.
                if (!deferDownloads && (!storagePaused || saved is not null) && Catalog.Confirmed(show) &&
                    (saved is not null || episode.Info is null || Plugin.AslEpisodes.Includes(episode.Info.Title)) &&
                    (saved is null || !plugin.Configuration.KeepAfterExpiry) && plugin.Selected(show, episode))
                {
                    Listing? listing = null;
                    // Revalidate the current listing even if the cached browse window
                    // elapsed. Only a confirmed removal has no indexed metadata.
                    if (episode.Info is not null)
                    {
                        if (!listings.TryGetValue(show.Slug, out var request))
                            listings[show.Slug] = request = Catalog.CurrentListings(show, cancellationToken);
                        listing = (await request).GetValueOrDefault(episode.MediaId);
                    }
                    await Sync(plugin, show, episode, listing, storagePaused, cancellationToken);
                }
            }
            catch (StorageLimitException ex)
            {
                storagePaused = true;
                failures.Insert(0, ex);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                (Catalog.ProviderError(ex) || ex is HttpRequestException or OperationCanceledException or UnauthorizedAccessException))
            {
                // Do not record media links in the task log. Keep an unexpired copy on a transient outage.
                deferDownloads |= ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
                failures.Add(new IOException($"Offline sync failed for {show.Title} ({ex.GetType().Name})."));
            }
            progress.Report(80 + 20.0 * (index + 1) / episodes.Length);
        }
        if (failures.Count != 0)
            throw new AggregateException(failures);
    }

    private static async Task Sync(Plugin plugin, Show show, Episode episode, Listing? listing, bool storagePaused, CancellationToken token)
    {
        // An administrator can enable retention while the listing request is in flight.
        var saved = plugin.Saved(show, episode);
        if (saved is not null && plugin.Configuration.KeepAfterExpiry)
            return;
        if (listing?.Download is null || !plugin.Selected(show, episode))
        {
            plugin.Remove(episode);
            return;
        }
        if (storagePaused || !Plugin.AslEpisodes.Includes(listing.Title))
            return;
        if (saved is not null && saved.Listing.Expires <= listing.Expires)
        {
            await plugin.Store.RefreshDescriptions(episode, saved, listing, token, show);
        }
        else
        {
            plugin.Store.Limits.Check(plugin.Configuration.ActiveOfflineFolder, 1);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using var response = await Catalog.OpenDownload(listing, timeout.Token);
            await plugin.Store.Save(episode, listing, response, timeout.Token, show);
            plugin.InvalidateSource(episode);
        }
        await plugin.Store.CacheArtwork(episode, listing, token);
        if (!plugin.Selected(show, episode))
            plugin.Remove(episode);
    }
}
