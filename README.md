# Peabeeess Kids for Jellyfin

Browse available PBS KIDS full episodes from a **PBS KIDS** tile in Jellyfin. Open a series, choose a season and play an episode. Series posters, thumbnails and descriptions come from PBS KIDS. No separate metadata account or Media Manager key is needed.

**[v1.0.4.0 release notes](docs/releases/v1.0.4.0.md) · Jellyfin Server 12.4.0**
Tested with Jellyfin Web. Android TV behavior is still unverified. This independent project is unaffiliated with PBS and Jellyfin.

![PBS KIDS in My Media on Jellyfin Web](docs/images/my-media.png)

## Install and enable

### Jellyfin repository

The URL below works **only after the first public release**. For a private build, use the [manual installation](#manual-installation) below.

In **Dashboard → Plugins → Manage Repositories → New Repository**, add **Peabeeess Kids** with this URL.

```text
https://github.com/darvilp/jellyfin-plugin-peabeeess-kids/releases/latest/download/manifest.json
```

Under **Plugins → Available**, select **Peabeeess Kids**, install it and restart the server. For later versions, run **Scheduled Tasks → Update Plugins** and restart after the update.

### Manual installation

1. Download `PeabeeessKids_1.0.4.0.zip`. For a private build, open the successful [GitHub Actions run](https://github.com/darvilp/jellyfin-plugin-peabeeess-kids/actions/workflows/release.yml) and extract the **jellyfin-plugin** artifact to find this ZIP. You can also [build it locally](docs/development.md).
2. Stop Jellyfin. Extract `PeabeeessKids.dll` from the plugin ZIP into its own folder under the server's plugins directory, for example `plugins/Peabeeess Kids_1.0.4.0/`. For a manual upgrade, move the previous plugin folder outside the plugins directory first. Keep your configuration and downloads in place.
3. Start Jellyfin and confirm **Peabeeess Kids** is active under **Dashboard → Plugins**.

### Enable the channel

1. Open **Dashboard → Plugins → Peabeeess Kids → Settings**.
2. Enable the channel. Leave both the series and favorites selections empty for streaming only.
3. Choose **Save and sync**. The first scan can take a few minutes. Check **Dashboard → Scheduled Tasks → Sync offline series** for progress.
4. Allow channel access for the intended Jellyfin users. Open **My Media → PBS KIDS** as a viewer.

## Choose which episodes appear

**American Sign Language (ASL) episodes** applies to every viewer and to new downloads.

| Setting | What appears |
| --- | --- |
| All (default) | Standard and ASL editions |
| None | Standard episodes only |
| Only | ASL episodes only |

The plugin recognizes titles ending in `(ASL)`. It hides empty shows and seasons. The admin selection list keeps all series so you can change selections even when a show is hidden. Filtering alone does not delete downloads.

PBS rotates the selection. Episodes without season numbers appear under **Specials**. Clips, movies, podcasts, live feeds and protected videos are excluded. See [catalog behavior and access limits](docs/catalog.md).

## Manage server downloads

![Jellyfin plugin settings with cache usage, free disk space and storage controls](docs/images/settings.png)

Use downloads only where authorized. PBS's [terms](https://pbskids.org/privacy/termsofuse) and [download FAQ](https://help.pbs.org/support/solutions/articles/12000077170-downloadable-content-on-the-pbs-kids-video-app-faq) describe its services. This plugin grants no rights to content. Offline playback still requires a connection to your Jellyfin server.

- **Offline series** downloads eligible episodes across all seasons, including new listings. A series can use several GiB. An episode needs an explicit expiration date and a suitable MP4.
- **Download favorite series** lets selected users request a download with the heart on a series. They need channel access and permission to play and download. Existing series favorites count too. Season and episode hearts have no effect.
- **Download retention** normally follows PBS expiration and catalog removal. Enable **Keep downloads after they expire or leave the catalog** only for copies you have permission to keep. Turning it off restores the original expiry checks.

The server keeps one shared copy while a series is selected by the administrator or favorited by an eligible opted-in user. **Removing the last request deletes that series on sync, even with no expiry enabled.** Disabling the channel in Settings clears the selections and queues removal of all downloads.

### Storage safeguards

| Setting | Default | Behavior |
| --- | ---: | --- |
| Maximum cache size | 20,480 MiB (20 GiB) | Counts managed videos, metadata, artwork and partial transfers |
| Minimum free space | 2,048 MiB (2 GiB) | Leaves space on the download volume for other uses |

Enter whole MiB. Set either field to **0** to disable that limit. Each MP4 also has a fixed 768 MiB maximum. If the next write would exceed a limit, sync pauses new downloads and reports why. Lowering a limit never evicts existing episodes. Normal retention and deselection cleanup still apply.

Choose **Refresh status** to see usage, disk space and the last sync result. Expand **downloaded episodes** to see titles and video sizes, including hidden copies. Total usage also includes supporting files. After making space or adjusting limits, choose **Save and sync** to retry. Sync also runs at startup, every six hours and when an eligible series favorite changes.

### Change the download folder

Choose **Browse** or enter an absolute path on the server. Use a dedicated writable folder outside scanned libraries. In Docker, mount persistent storage and enter the container path, such as `/downloads/PBS KIDS`. Clear the field to return to `peabeeess-kids/offline` under the Jellyfin data directory.

Keep both folders mounted until sync finishes. A move temporarily needs room for a second copy. The destination must fit the limits and contain no conflicting plugin files. The original folder stays active until the copy succeeds. Leave the hidden `.peabeeess-kids-storage` marker in place so the plugin can detect a missing mount.

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Missing channel or empty catalog | Check that the plugin is active, the channel is enabled and the profile has access. Wait for the first sync and reopen the channel. |
| Sync paused or failed | Use **Refresh status**. Check limits, folder permissions, server connectivity and the scheduled task result. Retry after correcting the issue. |
| Volume unavailable | Reconnect the original volume. For a pending move, also check the destination. Confirm the active path before removing any old files. |
| An episode cannot play | Check its availability and ASL setting. Jellyfin can cache a playback source for up to five minutes. |
| Favorites did not download | Check the selected profile, series heart, permissions and available space. Streaming-only listings cannot be saved. |

## Development and license

See [building and packaging](docs/development.md) and [verification results and the TV checklist](docs/verification.md). The plugin code is licensed under [GNU GPL version 3](LICENSE). The license does not cover PBS programming, artwork or trademarks.
