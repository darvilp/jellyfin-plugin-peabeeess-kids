using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace PeabeeessKids;

public sealed class Settings : BasePluginConfiguration
{
    public bool KeepOrbit { get; set; }
    public bool KeepReef { get; set; }

    internal bool Selected(string key) => key switch
    {
        "orbit" => KeepOrbit,
        "reef" => KeepReef,
        _ => false
    };
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    private readonly ITaskManager _tasks;
    internal static Plugin? Instance { get; private set; }

    public Plugin(IApplicationPaths paths, IXmlSerializer xml, ITaskManager tasks) : base(paths, xml)
    {
        _tasks = tasks;
        Instance = this;
    }

    public override Guid Id => new("c10c8181-0f53-41c4-b3c6-1e6dc1edb760");
    public override string Name => "Peabeeess Kids";
    public override string Description => "Private channel experiment with synthetic offline series.";

    internal string OfflineRoot => Path.Combine(ApplicationPaths.DataPath, "peabeeess-kids", "offline");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        if (!PublicTrial.Enabled)
            yield return new PluginPageInfo { Name = Name, EmbeddedResourcePath = "PeabeeessKids.settings.html" };
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        base.UpdateConfiguration(configuration);
        if (!PublicTrial.Enabled)
            _tasks.QueueScheduledTask<OfflineTask>();
    }
}

public sealed class OfflineTask : IScheduledTask
{
    public string Key => "PeabeeessKidsOffline";
    public string Name => "Sync offline fixture series";
    public string Category => "Peabeeess Kids";
    public string Description => "Save selected synthetic episodes to this server. Remove deselected fixture copies.";

    private static readonly HttpClient Origin = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    })
    {
        BaseAddress = new Uri("http://127.0.0.1:8088/"), MaxResponseContentBufferSize = 16 * 1024 * 1024,
        Timeout = TimeSpan.FromSeconds(30)
    };

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(24).Ticks }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (PublicTrial.Enabled || Plugin.Instance is not { } plugin)
            return;

        var fixtures = KidsChannel.FixtureIds.ToArray();
        var selection = plugin.Configuration;
        foreach (var (index, (series, id)) in fixtures.Index())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(plugin.OfflineRoot, id + ".mp4");
            if (selection.Selected(series))
            {
                // Only the test harness supplies checksums for the locally generated MP4s.
                // Keep existing downloads usable when that origin is gone.
                if (!File.Exists(path))
                {
                    var expected = await File.ReadAllTextAsync($"/fixtures/{id}.sha256", cancellationToken);
                    var bytes = await Origin.GetByteArrayAsync(id + ".mp4", cancellationToken);
                    await SaveVerified(path, bytes, expected, cancellationToken);
                }
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }

            progress.Report(100.0 * (index + 1) / fixtures.Length);
        }
    }

    internal static async Task SaveVerified(string path, byte[] bytes, string expected, CancellationToken token)
    {
        if (bytes.Length < 12 || !bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8)
            || !string.Equals(expected.Trim(), Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The fixture did not match its MP4 checksum.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".partial";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
