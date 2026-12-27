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
using ChannelEpisode = MediaBrowser.Controller.Entities.TV.Episode;

namespace PeabeeessKids;

internal readonly record struct FavoriteKey(BaseItemKind Kind, string Id)
{
    internal static FavoriteKey Series(Show show) => new(BaseItemKind.Series, show.SeriesId);
    internal static FavoriteKey Season(Show show) => new(BaseItemKind.Season, show.SeasonId);
    internal static FavoriteKey Episode(Episode episode) => new(BaseItemKind.Episode, episode.Id);
    internal static FavoriteKey From(BaseItem item) => new(item.GetBaseItemKind(), item.ExternalId!);
}

internal sealed class ChannelFavorites(ILibraryManager library, IUserManager users, IUserDataManager data,
    IDbContextFactory<JellyfinDbContext> database)
{
    private Guid ChannelId => library.GetNewItemId("Channel " + KidsChannel.ChannelName, typeof(Channel));

    internal bool AffectsSelection(Settings settings, UserDataSaveEventArgs change) =>
        change.SaveReason is UserDataSaveReason.UpdateUserRating or UserDataSaveReason.UpdateUserData &&
        change.Item is Series or Season or ChannelEpisode && settings.EnableChannel &&
        settings.FavoriteUserIds?.Contains(change.UserId) == true && change.Item.ChannelId == ChannelId;

    internal static bool Eligible(User user) =>
        !user.HasPermission(PermissionKind.IsDisabled) && user.HasPermission(PermissionKind.EnableMediaPlayback)
        && user.HasPermission(PermissionKind.EnableContentDownloading);

    private static IEnumerable<FavoriteKey> CatalogKeys()
    {
        foreach (var show in Catalog.Shows)
        {
            yield return FavoriteKey.Series(show);
            yield return FavoriteKey.Season(show);
            foreach (var episode in show.Episodes)
                yield return FavoriteKey.Episode(episode);
        }
    }

    // Removing a heart only triggers a recheck. Any other request can still cover the episode.
    internal HashSet<FavoriteKey> Read(Guid[] enabledUsers)
    {
        var favorites = new HashSet<FavoriteKey>();
        var eligible = users.GetUsers().Where(u => enabledUsers.Contains(u.Id) && Eligible(u)).ToArray();
        if (eligible.Length == 0)
            return favorites;

        var channelId = ChannelId;
        var items = library.GetItemList(new InternalItemsQuery
        {
            ChannelIds = [channelId], IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode],
            GroupByPresentationUniqueKey = false, Recursive = true
        }).Where(i => i.ChannelId == channelId && !string.IsNullOrEmpty(i.ExternalId)).ToArray();
        foreach (var user in eligible)
        {
            var visible = items.Where(i => i.IsVisibleStandalone(user)).ToArray();
            var saved = data.GetUserDataBatch(visible, user);
            foreach (var item in visible)
            {
                if (saved.TryGetValue(item.Id, out var state) && state.IsFavorite)
                    favorites.Add(FavoriteKey.From(item));
            }
        }

        // Filtering can detach any level of the hierarchy. Only recover exact channel
        // keys for missing items, never the shared season/episode number aliases.
        var missing = CatalogKeys().Except(items.Select(FavoriteKey.From)).ToArray();
        if (missing.Length > 0 && library.GetItemById<Channel>(channelId) is { } channel)
        {
            var allowed = eligible.Where(u => channel.IsVisible(u)).Select(u => u.Id).ToArray();
            if (allowed.Length > 0)
            {
                var ids = missing.Select(key => key.Id).ToArray();
                using var context = database.CreateDbContext();
                var retained = context.UserData.AsNoTracking()
                    .Where(d => d.RetentionDate != null && d.IsFavorite && allowed.Contains(d.UserId)
                        && ids.Contains(d.CustomDataKey))
                    .Select(d => d.CustomDataKey).ToHashSet(StringComparer.Ordinal);
                favorites.UnionWith(missing.Where(key => retained.Contains(key.Id)));
            }
        }
        return favorites;
    }
}
