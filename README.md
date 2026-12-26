# Peabeeess Kids for Jellyfin

Private native channel for Jellyfin 12.4.0. Browse currently available PBS KIDS full episodes by series and season. The plugin discovers programs from PBS KIDS, confirms episode types and numbers with public GraphQL, and refreshes the catalog automatically. It needs no Media Manager credentials. Use it only where authorized.

The catalog includes full-length episodes and distinct ASL editions. Missing season numbers appear under **Specials**. Movies, clips, podcasts, live feeds, DRM-protected videos and unavailable listings are excluded. PBS rotates the selection. [Catalog details](docs/catalog.md) explain the checks and limitations.

All catalog metadata and artwork come from PBS KIDS. The channel uses PBS series posters for shows and seasons and displays the PBS thumbnail for each episode. No separate metadata provider or API key is required. A missing image leaves Jellyfin’s default icon.

## Jellyfin repository

The repository is private. The following address will work **after the project goes public and the first release is published**.

```text
https://github.com/darvilp/jellyfin-plugin-peabeeess-kids/releases/latest/download/manifest.json
```

1. In Jellyfin Web, open **Dashboard → Plugins → Manage Repositories → New Repository**. Enter **Peabeeess Kids** and the URL above. Choose **Add**.
2. Under **Plugins → Available**, open **Peabeeess Kids**, select **Install**, confirm and restart Jellyfin. The plugin should show **Active**.
3. To check for a newer version, run **Dashboard → Scheduled Tasks → Update Plugins**. Restart Jellyfin to activate a pending upgrade. Keep the same repository URL across releases.

For private testing, use the [local installation test](#build-and-verify). It creates a temporary repository and needs no GitHub credentials.

## Administrator controls

In Jellyfin Web open **Dashboard → Plugins → Peabeeess Kids → Settings**. Enable the channel and choose **Save and sync**. A new installation starts disabled. The first catalog scan may take a few minutes. The settings page fills in the series list when it's ready. Check **Dashboard → Scheduled Tasks → Sync offline series** for progress. Return to **My Media → PBS KIDS** and open a series, season and episode. Set channel visibility in the user's Jellyfin policy.

**Upgrading from the two-show trial?** Existing series selections and opted-in favorites now cover every eligible episode across all seasons. Review those choices and free disk space before upgrading. A series can take several GB. Searching the admin list keeps hidden selections intact.

Playback uses the PBS-supplied HLS stream unless a valid server copy is available. Enable offline use only when authorized. **Save and sync** queues the same task that runs at startup and every six hours. Each MP4 has a 768 MiB limit. Episodes without an explicit expiry or a suitable MP4 are streaming only. The server also stores descriptions and tries to save each poster and episode thumbnail. Clients still need access to that server.

### American Sign Language (ASL) episodes

Choose one setting for the whole server and select **Save and sync**.

| Setting | Episodes shown and eligible for new downloads |
| --- | --- |
| **All** (default) | Both standard and ASL editions |
| **None** | Standard editions only |
| **Only** | ASL editions only |

The plugin recognizes the `(ASL)` suffix in PBS titles. It hides empty shows and seasons. After sync finishes, reopen the channel to refresh any cached view. The admin list still shows all series so you can manage existing selections. Switching modes leaves hidden downloads subject to the same expiration, retention and shared selection rules. Restoring a mode makes eligible copies available again.

### Download favorite series

1. In **Download favorite series**, check the Jellyfin users whose favorites should trigger downloads. Everyone starts unchecked, including on upgrade. Choose **Save and sync** to include their existing favorites.
2. As one of those users, open a PBS KIDS **series** and toggle its heart. Jellyfin queues a sync. Season, episode and ordinary library favorites have no effect. Users must be active, have access to the series and have Jellyfin playback and download permissions.
3. To keep a series independently of Favorites, check it under **Offline series**. There is one shared copy per episode. If two opted-in users favorite a series, either can remove their heart without affecting the other. Sync removes the series only after the last eligible favorite and the manual selection are both gone. Unchecking a user leaves their Jellyfin favorites intact.

These settings only control server storage. They never grant channel access or add a player button. Disabling the channel in Settings clears the selections and queues cleanup.

### Download retention

By default the plugin follows the catalog. Local playback requires enough time for the episode plus Jellyfin's five-minute source cache. Sync removes expired copies and episodes confirmed unavailable.

If you have permission to retain copies beyond the listing window, check **Keep downloads after they expire or leave the catalog** and choose **Save and sync**. This server-wide option starts off on new installs and upgrades. It keeps completed downloads playable from disk for as long as the series is selected or has an eligible favorite. Check **Offline series** to keep a show independently of favorites. New downloads still require a current, eligible listing. This option cannot restore deleted files.

Removing the last favorite and manual selection still deletes that series on sync. Turning retention off restores the original expiry dates and queues cleanup, including for selected shows. Physical cleanup requires a running server, accessible storage and a successful sync. See [catalog and usage notes](docs/catalog.md#access-boundary).

### Download folder

In **Settings → Offline downloads**, choose **Browse** or enter an absolute path on the server. Use a dedicated, writable location outside any scanned Jellyfin library. A blank field uses `peabeeess-kids/offline` under the Jellyfin data directory, preserving the original location on upgrade. The page shows the active folder.

For Docker, mount persistent storage read-write into Jellyfin. For example, if the host directory `/srv/jellyfin-downloads` is mounted at `/downloads`, enter `/downloads/PBS KIDS`. The plugin can create the final directory if its parent exists. New targets must have no conflicting `peabeeess-*` entries. Relative paths, filesystem roots, URLs and symbolic links as the destination are rejected.

The plugin creates a hidden, empty `.peabeeess-kids-storage` file in each custom folder. Leave it in place. If a mount disappears and leaves an empty directory, sync stops when it cannot find that file. Reconnect the volume and run **Sync offline series** again.

**Save and sync** schedules the move. Keep both locations mounted with enough free space for a second copy until it finishes. The task copies recognized MP4s, metadata, posters and thumbnails, switches to the new folder, then removes the originals. It preserves episode IDs and expiration dates. Change folders between playbacks, since a player may still hold the old path. Reload Settings after **Scheduled Tasks → Sync offline series** finishes to confirm the active folder. Clearing the field and saving moves the files back to the default.

If copying fails, the original folder stays active. Fix the destination and retry the task, or choose the active folder again to cancel a pending move. Check both folders after an abrupt shutdown or a failure deleting originals. The task does not overwrite conflicting files or remove unrelated files.

## Build and verify

On Linux use the .NET 10 SDK, Docker, Python 3.10+, FFmpeg with libx264, AAC, drawtext and DejaVu Sans. Browser tests also need Python Playwright and Chromium.

```sh
dotnet test tests -c Release
python -m unittest discover -s tests -p 'test_packaging.py'
python tests/check_release.py
python -u tests/smoke.py --web
python -u tests/smoke.py --offline
```

The release check runs the production packager in a temporary folder. It publishes only `src`, checks for local markers, and allows only `PeabeeessKids.dll` at the ZIP root. There is no runtime switch to inject test shows into that assembly. The local project under `tests/Local` is non-publishable. It substitutes its own catalog and loopback origin for network services while compiling the same channel, authorization, sync, storage and settings code. Never install the local assembly on a live server.

After `dotnet test`, build two production packages and exercise Web installation, settings persistence and updates with Docker and Python Playwright. Each build needs an empty output directory.

```sh
work=$(mktemp -d)
python tools/package_plugin.py 1.0.0.0 --output "$work/first"
python tools/package_plugin.py 1.0.1.0 --output "$work/next"
python -u tests/install.py "$work/first" "$work/next"
```

The packager writes a versioned ZIP and `manifest.json` to `dist/` by default. The manifest has a stable plugin ID, the pinned Jellyfin ABI, a timestamp, Jellyfin's required MD5 checksum of the ZIP and a URL tied to the exact release tag. It advertises one version. Older ZIPs stay attached to their original releases.

### Release automation

The [Package Jellyfin plugin workflow](.github/workflows/release.yml) runs the unit tests, builds a temporary `0.0.0.1` baseline and upgrades it to the candidate through Jellyfin Web. Both builds use the tagged or selected source. Only the tested candidate ZIP and manifest are uploaded as a workflow artifact.

- **Test a build.** Once the workflow is on the default branch, use **Actions → Package Jellyfin plugin → Run workflow** and enter a four-part version greater than `0.0.0.1`, such as `1.0.0.0`. Manual runs and private tag builds never publish releases.
- **Publish after going public.** Push a new four-part tag such as `v1.0.0.0` on the reviewed commit. Only tag pushes to the public `darvilp/jellyfin-plugin-peabeeess-kids` repository can publish. The workflow rejects duplicate or older release numbers and attaches the two tested files to the new latest GitHub release. A branch push alone does nothing.
- **Verify the first public release.** Fetch the repository URL above without signing in. Confirm that the ZIP link and checksum match the release, then repeat the installation on a disposable Jellyfin server using that URL.

### Other checks

The local smoke scripts use `tests/Local/bin/Release/net10.0/PeabeeessKids.Local.dll` built by the test command. They create disposable accounts, a synthetic origin and a control TV library, publish Jellyfin only on 127.0.0.1, and tear down the containers on exit. Use `--manual` in a private terminal for the generated URL and passwords. Press Enter to stop.

For an opt-in network check, run `python -u tests/sample.py` after building the main project. It uses a fresh Jellyfin container and Linux CA bundle. It enables the catalog via the dashboard, leaves downloads unchecked, checks series filtering and samples Web artwork and playback for three series. It also checks series IDs after a restart. Availability, images and network responses can change.

See [verification results and TV checklist](docs/verification.md) for the limits on artwork, search, Next Up, profile checks and client coverage.
