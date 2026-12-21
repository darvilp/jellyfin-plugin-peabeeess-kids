using System.Xml.Serialization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace PeabeeessKids;

public sealed class Settings : BasePluginConfiguration
{
    public bool EnableChannel { get; set; } = Catalog.EnabledByDefault;
    public string[] OfflineSeries { get; set; } = [];

    [XmlIgnore]
    public Dictionary<string, string> AvailableSeries => Catalog.Shows.ToDictionary(s => s.Slug, s => s.Title);

    internal bool Selected(Show show) => EnableChannel && OfflineSeries?.Contains(show.Slug) == true;
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    private readonly ITaskManager _tasks;
    internal static Plugin? Instance { get; private set; }
    internal static bool Enabled => Instance?.Configuration.EnableChannel ?? Catalog.EnabledByDefault;
    internal EpisodeStore Store { get; }

    public Plugin(IApplicationPaths paths, IXmlSerializer xml, ITaskManager tasks) : base(paths, xml)
    {
        _tasks = tasks;
        Store = new EpisodeStore(Path.Combine(paths.DataPath, "peabeeess-kids", "offline"));
        Instance = this;
    }

    public override Guid Id => new("c10c8181-0f53-41c4-b3c6-1e6dc1edb760");
    public override string Name => "Peabeeess Kids";
    public override string Description => "Browse PBS KIDS episodes and manage time-limited server copies.";

    internal SavedEpisode? Saved(Show show, Episode episode) =>
        Configuration.Selected(show) ? Store.Get(episode, DateTimeOffset.UtcNow) : null;

    internal SeriesMetadata? SavedSeries(Show show) =>
        show.Episodes.Select(episode => Saved(show, episode)?.Listing.Series).FirstOrDefault(s => s is not null);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo { Name = Name, EmbeddedResourcePath = "PeabeeessKids.settings.html" };
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        base.UpdateConfiguration(configuration);
        _tasks.QueueScheduledTask<OfflineTask>();
    }
}

public sealed class OfflineTask : IScheduledTask
{
    public string Key => "PeabeeessKidsOffline";
    public string Name => "Sync offline series";
    public string Category => "Peabeeess Kids";
    public string Description => "Save selected MP4s until expiry. Remove expired, unavailable and deselected episodes.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks },
         new() { Type = TaskTriggerInfoType.StartupTrigger }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } plugin)
            return;

        var failures = new List<Exception>();
        var episodes = Catalog.Shows.SelectMany(s => s.Episodes.Select(e => (Show: s, Episode: e))).ToArray();
        foreach (var (index, (show, episode)) in episodes.Index())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (plugin.Saved(show, episode) is null)
                    plugin.Store.Remove(episode);
                if (plugin.Configuration.Selected(show))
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
        if (listing?.Download is null || !plugin.Configuration.Selected(show))
        {
            plugin.Store.Remove(episode);
            return;
        }
        if (plugin.Saved(show, episode) is { } saved && saved.Listing.Expires <= listing.Expires)
        {
            await plugin.Store.RefreshDescriptions(episode, saved, listing, token);
        }
        else
        {
            plugin.Store.Remove(episode);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using var response = await Catalog.OpenDownload(listing, timeout.Token);
            await plugin.Store.Save(episode, listing, response, timeout.Token);
        }
        await plugin.Store.CacheArtwork(episode, listing, token);
        if (!plugin.Configuration.Selected(show))
            plugin.Store.Remove(episode);
    }
}
