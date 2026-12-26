using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace PeabeeessKids;

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<IChannel, KidsChannel>();
        services.Configure<MvcOptions>(options => options.Filters.Add<ChannelAccess>());
    }
}

public sealed class KidsChannel(IMediaEncoder? encoder = null, ILibraryManager? library = null) : IChannel, IRequiresMediaInfoCallback
{
    public string Name => ChannelName;
    internal static string ChannelName => Catalog.ChannelName;
    public string Description => "Browse available episodes by series and season.";
    public string DataVersion
    {
        get
        {
            var settings = Plugin.Instance?.Configuration;
            return $"5-{Catalog.Revision}-{settings?.ViewRevision}-{settings?.KeepAfterExpiry}-{Plugin.Instance?.Store.Revision}";
        }
    }
    public string HomePageUrl => string.Empty;
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
    public bool IsEnabledFor(string userId) => Plugin.Enabled;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Episode]
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => Catalog.ChannelImages;

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Catalog.ChannelImage(type));
    }

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = new List<ChannelItemInfo>();
        if (Plugin.Enabled)
        {
            var mode = Plugin.AslEpisodes;
            Listing? Visible(Show show, Episode episode)
            {
                var listing = Plugin.Instance?.Saved(show, episode)?.Listing ?? Catalog.GetEpisode(show, episode);
                return listing is not null && mode.Includes(listing.Title) ? listing : null;
            }

            var seen = new HashSet<string>();
            foreach (var show in Catalog.Shows)
            {
                if (string.IsNullOrEmpty(query.FolderId) || query.FolderId == show.SeriesId)
                {
                    if (seen.Contains(show.SeriesId) || !show.Episodes.Any(e => Visible(show, e) is not null))
                        continue;
                    if (string.IsNullOrEmpty(query.FolderId))
                        seen.Add(show.SeriesId);
                    var metadata = Plugin.Instance?.SavedSeries(show) ?? await Catalog.GetSeries(show, cancellationToken);
                    items.Add(query.FolderId == show.SeriesId
                        ? new ChannelItemInfo
                        {
                            Id = show.SeasonId, SeriesName = show.Title, Name = show.Season == 0 ? "Specials" : $"Season {show.Season}",
                            Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Season,
                            IndexNumber = show.Season, ImageUrl = metadata?.Poster
                        }
                        : new ChannelItemInfo
                        {
                            Id = show.SeriesId, Name = show.Title, Type = ChannelItemType.Folder,
                            FolderType = ChannelFolderType.Series, ImageUrl = metadata?.Poster, Overview = metadata?.Overview
                        });
                }
                else if (query.FolderId == show.SeasonId)
                {
                    foreach (var episode in show.Episodes)
                    {
                        if (Visible(show, episode) is not { } listing)
                            continue;

                        items.Add(new ChannelItemInfo
                        {
                            Id = episode.Id, Name = listing.Title, SeriesName = show.Title,
                            Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
                            ContentType = ChannelMediaContentType.Episode, ParentIndexNumber = show.Season,
                            IndexNumber = episode.Number > 0 ? episode.Number : null, RunTimeTicks = listing.Duration,
                            ImageUrl = listing.Image, Overview = listing.Overview,
                            MediaSources = [new MediaSourceInfo { Type = MediaSourceType.Placeholder }]
                        });
                    }
                }
            }
        }

        if (library is not null && items.Count > 0)
            await RefreshStoredMetadata(library, items, cancellationToken);

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    // Jellyfin 12.4 only copies an overview on creation and fills an empty primary image.
    // Keep existing IDs (and user data) when upgrading or switching to a saved copy.
    private static async Task RefreshStoredMetadata(
        ILibraryManager library, List<ChannelItemInfo> items, CancellationToken token)
    {
        var channelId = library.GetNewItemId("Channel " + ChannelName, typeof(Channel));
        var existing = library.GetItemList(new InternalItemsQuery
        {
            ChannelIds = [channelId], GroupByPresentationUniqueKey = false, Recursive = true
        });
        foreach (var info in items)
        {
            var item = existing.FirstOrDefault(i => i.ChannelId == channelId && i.ExternalId == info.Id);
            if (item is null || item.IsLocked)
                continue;

            var legacy = item is Series && item.ProviderIds.ContainsKey("TvMaze")
                && item.Overview?.StartsWith("Series artwork via ", StringComparison.Ordinal) == true;
            var changed = false;
            if (legacy && info.ImageUrl is not null)
            {
                var season = existing.OfType<Season>().FirstOrDefault(i =>
                    i.ChannelId == channelId && i.ParentId == item.Id && !i.IsLocked);
                if (season is not null)
                {
                    season.SetImagePath(ImageType.Primary, info.ImageUrl);
                    await season.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, token);
                }
                item.ProviderIds.Remove("TvMaze");
                item.ProviderIds.Remove("Tvdb");
                changed = true;
            }

            if ((changed || string.IsNullOrEmpty(item.Overview)) && !item.LockedFields.Contains(MetadataField.Overview)
                && (changed || !string.IsNullOrEmpty(info.Overview)))
            {
                item.Overview = info.Overview;
                changed = true;
            }

            var current = item.PrimaryImagePath;
            if (info.ImageUrl is not null && info.ImageUrl != current &&
                (legacy || Plugin.Instance?.Store.OwnsImage(current) == true ||
                    (Plugin.Instance?.Store.OwnsImage(info.ImageUrl) == true && !File.Exists(current))))
            {
                item.SetImagePath(ImageType.Primary, info.ImageUrl);
                changed = true;
            }

            if (changed)
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport | ItemUpdateType.ImageUpdate, token);
        }
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Plugin.Enabled)
            return [];

        foreach (var show in Catalog.Shows)
        {
            var episode = show.Episodes.SingleOrDefault(item => item.Id == id);
            if (episode is null)
                continue;

            var saved = Plugin.Instance?.Saved(show, episode);
            if ((saved?.Listing ?? episode.Info) is not { } listing || !Plugin.AslEpisodes.Includes(listing.Title))
                return [];

            if (saved is not null && encoder is not null)
            {
                var source = new MediaSourceInfo
                {
                    Protocol = MediaProtocol.File, Path = saved.Path, Container = "mp4", Name = "Offline copy",
                    Size = saved.Size, RunTimeTicks = saved.Listing.Duration
                };
                var media = await encoder.GetMediaInfo(new MediaInfoRequest
                {
                    MediaType = MediaBrowser.Model.Dlna.DlnaProfileType.Video, MediaSource = source
                }, cancellationToken);
                source.MediaStreams = media.MediaStreams.OrderBy(s => s.Index).ToArray();
                return [source];
            }

            return await Catalog.Resolve(show, episode, encoder, cancellationToken);
        }

        return [];
    }
}

internal sealed record Show(string Slug, string Title, int Season, Episode[] Episodes, SeriesMetadata? Metadata = null)
{
    public string SeriesId => "peabeeess-" + Slug;
    public string SeasonId => $"{SeriesId}-s{Season}";
}

internal sealed record Episode(string MediaId, int Number, Listing? Info = null)
{
    public string Id => "peabeeess-" + MediaId;
}

internal sealed record SeriesMetadata(string? Poster, string? Overview);

internal sealed record Listing(string Title, int Seconds, DateTimeOffset Expires,
    string? Image = null, string? Overview = null, string? Redirect = null, string? Download = null,
    SeriesMetadata? Series = null)
{
    public long Duration => TimeSpan.FromSeconds(Seconds).Ticks;

    // Jellyfin caches a resolved source for up to five minutes.
    public bool Available(DateTimeOffset now) => Seconds is > 0 and <= 7200 && Expires > now.AddMinutes(5).AddSeconds(Seconds);
}
