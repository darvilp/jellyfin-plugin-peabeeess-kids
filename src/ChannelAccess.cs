using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace PeabeeessKids;

// In 12.4 the channel listing and a direct file response can skip the check made
// by PlaybackInfo. Check the requesting profile before serving our channel items.
// Source callbacks cannot enforce this because Jellyfin shares their cached result.
internal sealed class ChannelAccess(ILibraryManager library, IUserManager users) : IActionFilter
{
    public void OnActionExecuting(ActionExecutingContext context)
    {
        var route = context.RouteData.Values;
        if (!route.TryGetValue("itemId", out var key) && !route.TryGetValue("channelId", out key))
            return;
        if (!Guid.TryParse(key?.ToString(), out var id) || id == Guid.Empty)
            return;

        var item = library.GetItemById<BaseItem>(id);
        // This is the key used by ChannelManager.GetInternalChannelId in Jellyfin 12.4.
        if (item is null || item.ChannelId == Guid.Empty
            || item.ChannelId != library.GetNewItemId("Channel " + KidsChannel.ChannelName, typeof(Channel)))
            return;

        // A client may still hold an episode ID while Jellyfin rebuilds the folders.
        if (item is MediaBrowser.Controller.Entities.TV.Episode && !Plugin.AslEpisodes.Includes(item.Name))
        {
            context.Result = new NotFoundResult();
            return;
        }

        var claim = context.HttpContext.User.FindFirst("Jellyfin-UserId");
        // Web loads public thumbnails with an ordinary img request. Keep the two
        // built-in image reads working without exempting lists or media requests.
        if (Plugin.Enabled && claim is null && route["controller"]?.ToString() == "Image"
            && route["action"]?.ToString() is "GetItemImage" or "GetItemImageByIndex"
            && context.HttpContext.Request.Method is "GET" or "HEAD"
            && context.ActionArguments.TryGetValue("imageType", out var imageType)
            && imageType is MediaBrowser.Model.Entities.ImageType.Primary)
            return;

        if (!Plugin.Enabled || !Guid.TryParse(claim?.Value, out var userId) || userId == Guid.Empty
            || users.GetUserById(userId) is not { } user || !item.IsVisibleStandalone(user))
            context.Result = new NotFoundResult();
    }

    public void OnActionExecuted(ActionExecutedContext context)
    {
    }
}
