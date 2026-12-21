using MediaBrowser.Controller.Channels;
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

public sealed class KidsChannel(IMediaEncoder? encoder = null) : IChannel, IRequiresMediaInfoCallback
{
    public string Name => ChannelName;
    internal static string ChannelName => Catalog.ChannelName;
    public string Description => "Browse available episodes by series and season.";
    public string DataVersion => "2";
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
            foreach (var show in Catalog.Shows)
            {
                if (string.IsNullOrEmpty(query.FolderId))
                {
                    var info = new ChannelItemInfo
                    {
                        Id = show.SeriesId, Name = show.Title, Type = ChannelItemType.Folder,
                        FolderType = ChannelFolderType.Series, ImageUrl = await Catalog.Poster(show, cancellationToken)
                    };
                    if (show.Tvdb > 0)
                        info.ProviderIds["Tvdb"] = show.Tvdb.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (show.TvMaze > 0)
                    {
                        info.ProviderIds["TvMaze"] = show.TvMaze.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        info.Overview = $"Series artwork via TVmaze · https://www.tvmaze.com/shows/{show.TvMaze}/{show.Slug}";
                    }
                    items.Add(info);
                }
                else if (query.FolderId == show.SeriesId)
                {
                    items.Add(new ChannelItemInfo
                    {
                        Id = show.SeasonId, SeriesName = show.Title, Name = $"Season {show.Season}",
                        Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Season,
                        IndexNumber = show.Season, ImageUrl = await Catalog.Poster(show, cancellationToken)
                    });
                }
                else if (query.FolderId == show.SeasonId)
                {
                    foreach (var episode in show.Episodes)
                    {
                        var saved = Plugin.Instance?.Saved(show, episode);
                        var listing = saved?.Listing ?? await Catalog.ConfirmEpisode(show, episode, cancellationToken);
                        if (listing is null)
                            continue;

                        items.Add(new ChannelItemInfo
                        {
                            Id = episode.Id, Name = listing.Title, SeriesName = show.Title,
                            Type = ChannelItemType.Media, MediaType = ChannelMediaType.Video,
                            ContentType = ChannelMediaContentType.Episode, ParentIndexNumber = show.Season,
                            IndexNumber = episode.Number, RunTimeTicks = listing.Duration,
                            ImageUrl = listing.Image, Overview = listing.Overview,
                            MediaSources = [new MediaSourceInfo { Type = MediaSourceType.Placeholder }]
                        });
                    }
                }
            }
        }

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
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

            if (Plugin.Instance?.Saved(show, episode) is { } saved && encoder is not null)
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

internal sealed record Show(string Slug, string Title, int Season, Episode[] Episodes, int TvMaze = 0, int Tvdb = 0)
{
    public string SeriesId => "peabeeess-" + Slug;
    public string SeasonId => $"{SeriesId}-s{Season}";
}

internal sealed record Episode(string MediaId, int Number)
{
    public string Id => "peabeeess-" + MediaId;
}

internal sealed record Listing(string Title, int Seconds, DateTimeOffset Expires,
    string? Image = null, string? Overview = null, string? Redirect = null, string? Download = null)
{
    public long Duration => TimeSpan.FromSeconds(Seconds).Ticks;

    // Jellyfin caches a resolved source for up to five minutes.
    public bool Available(DateTimeOffset now) => Seconds is > 0 and <= 7200 && Expires > now.AddMinutes(5).AddSeconds(Seconds);
}
