using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace PeabeeessKids;

internal sealed class SeriesFavorites(ILibraryManager library, IUserManager users, IUserDataManager data,
    IDbContextFactory<JellyfinDbContext> database)
{
    private Guid ChannelId => library.GetNewItemId("Channel " + KidsChannel.ChannelName, typeof(Channel));

    internal bool AffectsSelection(Settings settings, UserDataSaveEventArgs change) =>
        change.SaveReason is UserDataSaveReason.UpdateUserRating or UserDataSaveReason.UpdateUserData &&
        change.Item is Series series && settings.EnableChannel &&
        settings.FavoriteUserIds?.Contains(change.UserId) == true && series.ChannelId == ChannelId &&
        Catalog.Shows.Any(show => show.SeriesId == series.ExternalId);

    internal static bool Eligible(User user) =>
        !user.HasPermission(PermissionKind.IsDisabled) && user.HasPermission(PermissionKind.EnableMediaPlayback)
        && user.HasPermission(PermissionKind.EnableContentDownloading);

    // Rebuild the union from Jellyfin itself. An unfavorite event only triggers a recheck,
    // never a deletion. Series in ordinary TV libraries can share the same title.
    internal HashSet<string> Read(Guid[] enabledUsers)
    {
        var channelId = ChannelId;
        var series = library.GetItemList(new InternalItemsQuery
        {
            ChannelIds = [channelId], IncludeItemTypes = [BaseItemKind.Series],
            GroupByPresentationUniqueKey = false, Recursive = true
        }).OfType<Series>().Where(s => s.ChannelId == channelId && !string.IsNullOrEmpty(s.ExternalId)).ToArray();
        var favorites = new HashSet<string>(StringComparer.Ordinal);
        var eligible = users.GetUsers().Where(u => enabledUsers.Contains(u.Id) && Eligible(u)).ToArray();
        foreach (var user in eligible)
        {
            var visible = series.Where(s => s.IsVisibleStandalone(user)).ToArray();
            var saved = data.GetUserDataBatch(visible, user);
            foreach (var item in visible)
            {
                if (saved.TryGetValue(item.Id, out var state) && state.IsFavorite)
                    favorites.Add(item.ExternalId!);
            }
        }

        // When the ASL filter hides a whole show, Jellyfin 12.4 detaches its user
        // data until the series returns. Its channel key is still our external ID.
        // A missing folder isn't an unfavorite. Only read detached rows for our
        // absent series and opted-in users who still have access to this channel.
        var absent = Catalog.Shows.Select(s => s.SeriesId).Except(series.Select(s => s.ExternalId!)).ToArray();
        if (absent.Length > 0 && library.GetItemById<Channel>(channelId) is { } channel)
        {
            var allowed = eligible.Where(u => channel.IsVisible(u)).Select(u => u.Id).ToArray();
            if (allowed.Length > 0)
            {
                using var context = database.CreateDbContext();
                favorites.UnionWith(context.UserData.AsNoTracking()
                    .Where(d => d.RetentionDate != null && d.IsFavorite && allowed.Contains(d.UserId)
                        && absent.Contains(d.CustomDataKey))
                    .Select(d => d.CustomDataKey));
            }
        }
        return favorites;
    }
}
