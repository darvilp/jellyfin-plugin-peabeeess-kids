# Jellyfin 12.4.0 verification

The tests used the .NET 10 SDK and disposable Jellyfin servers bound to loopback. No live server was modified.

The prototype used `jellyfin/jellyfin:12.4` (digest `sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771`), bundled Web 12.4.0, Jellyfin FFmpeg 8.1.3 and host FFmpeg 7.1.5. Chromium 156 ran headless via Python Playwright. A failed TLS check for Jellyfin's optional remote plugin manifest did not prevent loading the local plugin. TLS verification stayed enabled.

## Download eligibility and long specials

On December 27, 2026, I compared the 1,084 full episodes in the 43-series index with their current PBS program feeds. Every indexed ID had a matching MP4 redirect in the listing. An explicit null expiration date affected 472 episodes in 31 series, including every episode of 13 series. This was a metadata check. It did not transfer or verify all 1,084 videos.

The longest listing was *Molly and the Great One (ASL)* under **Molly of Denali → Specials**. Its 815,458,662-byte MP4 exceeded the old 768 MiB cutoff. With a cache limit of 896 MiB and a 64 MiB reserve, a non-admin viewer used the episode heart in Jellyfin Web. The task saved one complete MP4. Jellyfin used the local file, FFprobe measured 51:40.93 and Chromium played just over two seconds at 1280 × 720. Syncing again left the inode and modification time unchanged. Removing the heart cleared the temporary copy.

The updated build passed 73 .NET tests and four packaging tests. The storage checks cover rejection under a smaller administrator limit, length overflow, and playback source and inventory lookup for a large existing copy.

## Mister Rogers downloads and Favorites

On December 27, 2026, the production build indexed 43 series including 16 episodes of *Mister Rogers’ Neighborhood*. The episode listings explicitly returned `null` for `expire_date`. Version 1.0.4.0 discarded the MP4 link for those listings. The new build checked the current program feed and followed the normal PBS redirect for each test. The [program feed](https://content.services.pbskids.org/v2/kidspbsorg/programs/mister-rogers/) also reported `downloadable_content: false` for the program. See [the access limitations](catalog.md) before enabling downloads.

| Jellyfin Web action | Result on an isolated 12.4.0 server |
| --- | --- |
| An opted-in viewer favorited *Mistakes: Daniel and Lady Aberlin* with no series selected. | One MP4, 469,869,025 bytes, duration 28:26. PlaybackInfo chose the local file. A second sync preserved its inode and modification time. Removing the heart cleared it. |
| An administrator selected only *Mister Rogers’ Neighborhood* and clicked **Save and sync**. | *Talk About Divorce: A Boy in a Wheelchair Visits* downloaded at 391,476,400 bytes. The deliberately low 640 MiB cap stopped the next file with a cache limit warning. Chromium played more than two seconds from the first local file at 1280 × 720. Deselecting the series cleared it. |

Both tests used temporary storage. No media was retained. The full series and TV clients were not tested.

Before the long special fix, Jellyfin Web installed the published 1.0.4.0 ZIP from a loopback repository and upgraded it to a 1.0.5.0 candidate through **Update Plugins**. After each restart, the active DLL matched the corresponding ZIP. The channel, ASL mode, folder, retention and profile settings survived. The original 8,704 MiB maximum and 512 MiB reserve appeared as 8.5 GB and 0.5 GB.

## Storage safeguards

The storage build passed 67 .NET tests and four packaging tests. The Jellyfin Web upgrade check used the previous ASL package (`1.0.2.0`) and a private test build (`1.0.3.0`). The new limits defaulted to 20 GiB for the cache and 2 GiB for the reserve. The existing folder, channel, retention and profile settings survived the upgrade.

On a disposable server with 43 series from a cached PBS index, the admin page showed the active volume's free space. After switching to a separate 128 MiB mount, the reported capacity matched that mount. Restarting with the marker gone produced a storage warning. The custom limits, ASL filter and no-expiry choice survived. An invalid negative limit returned HTTP 400.

In the local Web check, a 1 MiB maximum and then a reserve larger than the disk each blocked downloads and reported a specific error. Correcting the settings saved two episodes. The inventory listed both and counted supporting files. Reducing the maximum to 1 MiB kept the existing files. Removing the last selection cleared them. The test also verifies that a non-admin cannot read the inventory. Separate tests rejected a folder move under either limit and preserved the playable originals.

## Artifact separation

The main project compiles the PBS KIDS catalog, while the non-publishable local project links the same settings, sync, store, profile and channel code to a local catalog. The production publish passed the UTF-8 and UTF-16 marker scan. It found no fixture names, loopback origin or third-party artwork endpoints. The ZIP contained only `PeabeeessKids.dll`, including the embedded settings page. Neither test media nor downloaded artwork is part of the package. Nothing was released or installed on a live server.

## Repository installation and updates

On a disposable Jellyfin 12.4.0 instance, the administrator added the local repository through Web, opened **Available**, confirmed installation of `1.0.0.0` and restarted. Web reported **Active**. The administrator enabled the channel, selected one profile for favorites, set the server download folder to `/config/data/Kids Downloads` and enabled retention. No series was selected or favorited.

After the same repository URL advertised `1.0.1.0`, running **Scheduled Tasks → Update Plugins** changed the old version to **Superseded** and the new one to **Restart**. After restarting, only `1.0.1.0` was active. The folder, channel, retention and profile selection survived. SHA-256 checks matched both installed DLLs to their respective ZIP entries.

[`tests/install.py`](../tests/install.py) repeated this with `0.0.0.1` and `1.0.1.0` using a loopback redirect from the stable manifest path to each version. It verifies both original manifest URLs and ZIP checksums, substitutes only the release host prefix in temporary manifest copies and makes Jellyfin fetch the unchanged ZIPs. It checks the server configuration and the reloaded Web form. Both builds use the same source at different assembly versions, so this covers the updater and settings persistence without testing a schema migration. The test does not contact a live GitHub release or verify a TV client.

## Local fixture checks

The two non-admin accounts both had access to **Control TV**, an ordinary TV library containing the six-minute H.264/AAC MP4s used to generate the channel's HLS. The viewer had only the fixture channel enabled. The restricted account had no channels enabled. An administrator handled setup and the separate offline series selection.

| Check | Server and API | Jellyfin Web |
| --- | --- | --- |
| Tile and browse | Viewer received the channel in Channels and UserViews. Two series, three seasons, six episodes. PNG artwork returned at every level. | My Media showed the channel separately from Control TV. Opened Orbit Workshop, Season 1 and both episode listings on a new server. |
| Playback | PlaybackInfo selected the synthetic HLS. FFmpeg decoded audio and video from the segment returned through Jellyfin's master and media playlists. | Season Play started Many Moons. Seeking near the end worked. Jellyfin transcoded video and copied AAC audio. |
| Global search | Startup indexing found Orbit Workshop before browsing. Both recursive Items and Search Hints found Many Moons for the viewer. The control was searchable after its library scan. | Searching for Workshop found both shows for the viewer and only Control Workshop for the restricted account. |
| Favorites and resume | Both sources appeared in favorites. Playback reports at 120 seconds put both in Resume. Marking them played removed both. The channel favorite survived restart. | Clicking the series heart added and removed a favorite in the offline check. Resume was checked via API. |
| Next Up | The series-specific query returned Kelp Forest (ASL) after High Tide. The global query returned the control's second episode and omitted the channel's next episode. | The series page offered Next Up. The global home row showed the control after completion. |
| Autoplay | Queue construction and episode limits are client decisions. | With default autoplay on, seeking the first episode to six seconds before the end triggered a second PlaybackInfo request and playback of Counting Rings. No cap or end-of-series policy was tested. |
| Restricted profile | The channel was absent from Channels, UserViews and global search. Standard parent browse returned 401, item lookup and PlaybackInfo returned 404. The channel-specific listing returned 404 with the plugin’s profile check. Both users could fetch the control MP4. | No channel tile or channel search result. Control TV remained visible. |

**Profile checks.** During development a restricted test user could receive a channel listing and a saved fixture file even though the tile was hidden and PlaybackInfo was denied. The [channel filter](../src/ChannelAccess.cs) applies Jellyfin’s own visibility check to this plugin’s channel and item routes before the action runs. It requires a profile for listings and media. Jellyfin Web makes ordinary unsigned image requests. The filter allows the server’s two built-in GET/HEAD primary image actions for those requests, so anyone with an image URL may see public artwork. This narrow exception does not cover video, metadata or settings. The shared media source callback has no reliable per-request identity. The filter depends on 12.4’s internal channel key and user claim. Recheck after a server upgrade. The tests cover two profiles and specific client and API requests, with no claim of exhaustive access control coverage.

## Identity and availability

The new primary channel is named PBS KIDS. This replaces the former streaming-test name and changes its Jellyfin IDs. The local test channel remains separate. IDs are stable within each build. Stream addresses live outside the catalog. Jellyfin 12.4 caches folder responses on disk for three hours and callback results in memory for five minutes, as defined in [ChannelManager](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Channels/ChannelManager.cs). These intervals affect how quickly removals appear. Metadata links can settle asynchronously. A first episode query returned a partial list during testing. The smoke test waits for the expected children.

The harness rotated the playlist for Many Moons and removed the playlist for High Tide. Immediately afterward, PlaybackInfo still advertised both previous URLs. Restarting the same container preserved the tile and all eight child IDs and the favorite. The new Many Moons URL decoded successfully. High Tide remained in the listing and returned zero playback sources. This demonstrates stale positive results. The five-minute interval comes from source inspection. This test changed synthetic URLs only. No timed cache expiry or rotation of a live URL was tested.

## Full-episode catalog

The December 26, 2026 scan of PBS KIDS took 99 seconds. All 70 program and collection entries were checked. The resulting metadata index contained **43 series, 126 season folders and 1,084 unique full-episode media IDs**. These included 154 titles marked ASL. The snapshot contained no HLS or download redirects. These numbers describe one scan of a rotating catalog. They do not establish that every video will play. The Curious George feed, for example, marked all 25 listings as protected and none were indexed.

An initial API traversal found only 867 episodes while Jellyfin was linking newly created items. A second pass found all 1,084. The sync task now visits the channel folders through Jellyfin's own manager in advance. In a separate fresh server with the saved index, that step took 17 seconds. A non-admin viewer found Caracal-Minton in recursive Items search before browsing. A profile without channel access received neither the search hit nor the channel. The first API traversal then matched every season, title and episode number. All 1,084 episode IDs survived restart.

In a fresh Jellyfin Web session, enabling the channel with no downloads selected populated the administrator's list with 43 series. Filtering for Wild Kratts, checking it and filtering for Sesame Street kept the hidden checkbox selected. The selection was cleared before leaving. A non-admin viewer opened My Media → PBS KIDS → series → season and used Play. Each test received four Jellyfin HLS segment responses, displayed a series overview and matching season poster, and returned an episode thumbnail and description.

| Series | Seasons | Sample | Chromium playback |
| --- | ---: | --- | --- |
| Wild Kratts | 6 | Polar Bears Don't Dance | 1280 × 720, 63 frames, decoded audio |
| Sesame Street | 4 | Sesame Street Song Day | 1280 × 720, 63 frames, decoded audio |
| Odd Squad | 4 | Reindeer Games | 1280 × 720, 63 frames, decoded audio |

Each sample ran for about two seconds. A separate API check showed both the standard and ASL editions of Wild Kratts S5E1 under separate IDs. The 43 series retained their IDs after a restart. Real series downloads were left off during the catalog tests. The independent offline suite tested shared copies, cleanup, moves and playback with local media.

All 55 .NET tests and four packaging tests passed. The installation harness also installed the prior two-show production ZIP, set a custom download folder, retention and one favorite profile, and used **Update Plugins** to install the expanded catalog build. Those choices survived restart. The installation harness uses a local repository and disables external DNS.

## ASL setting

On an isolated 12.4.0 server with external DNS disabled, I replayed the saved PBS index above. I refreshed only the snapshot timestamp to avoid a new catalog scan. I changed the setting in Jellyfin Web, waited for sync and compared every folder, episode title and episode number against the snapshot as a non-admin viewer.

| ASL episodes | Series | Season folders | Episodes |
| --- | ---: | ---: | ---: |
| All | 43 | 126 | 1,084 |
| None | 41 | 116 | 930 |
| Only | 19 | 39 | 154 |

The two filtered sets had no overlapping episode IDs. A request for the excluded Wild Kratts S5E1 edition returned 404 for both details and PlaybackInfo. The viewer checked Season 5 in Web. The server restarted in **Only** mode, and switching back to **All** restored the original IDs and a favorite on a previously hidden show. This check used real catalog metadata without fetching video.

The local offline test exercises the radios, folder and search results, playback access, new downloads and retention. A second sync initially deleted a favorite-only show's copies when the filter hid its whole folder. The test now verifies those copies survive a second sync and normal cleanup still runs after deselection. Local media exercises the ASL label only.

All 60 .NET tests and four packaging tests passed. An upgrade through the local repository from the previous full-catalog build (`1.0.1.0`) to the ASL test build (`1.0.2.0`) defaulted to **All** and preserved the channel, folder, retention and favorite profile. Neither build was released. Android TV and physical TV behavior remain unverified.

## Earlier two-episode streaming check

On December 21, 2026, a fresh Jellyfin 12.4.0 instance exposed two episodes through the native channel. A non-admin viewer used My Media → PBS KIDS → show → season → Play in Web. The browser requested HLS from the local Jellyfin server. Both episodes started without a PBS login or authenticated Media Manager request.

| Episode | Public listing | Jellyfin Web playback |
| --- | --- | --- |
| Wild Kratts, Caracal-Minton | S1E26, ID `2065627471` | 1280 × 720, 85 frames over 2.77 seconds, 65,033 decoded audio bytes |
| Sesame Street, Sesame Street’s Lunar New Year Celebration | S54E14, ID `3097350011` | 1280 × 720, 68 frames over 2.53 seconds, 55,816 decoded audio bytes |

The feed indicated January 4, 2027 at 00:00 Eastern expiry for these particular listings. Either can leave earlier. The trial retries one page load if the first season view has yet to populate. The first implementation filtered extra tracks and produced incorrect stream maps in Jellyfin 12.4. Preserving the probed order of audio, subtitle and video tracks fixed playback. The repeat run also measured Chromium’s decoded audio byte counter. The online streaming test did not assess audio quality, full episodes, seeks, captions, alternate audio or playback on a TV. Jellyfin’s temporary transcode cache was memory-backed and the container was discarded.

The release build's admin page initially showed the channel disabled and both series unchecked. In the disposable server, enabling the channel through the dashboard left downloads off. See [PBS artwork and episode matching](catalog.md#artwork-and-episode-matching) for the metadata source.

## PBS artwork and upgrades

In the PBS-only build, [the network check](../tests/sample.py) saw successful Web image responses for both series and their seasons. Both PBS posters measured 400 × 600. The viewer received identical JPEG bytes for the series and its season, 35,852 for Wild Kratts and 35,224 for Sesame Street. Web displayed the PBS series descriptions. The viewer API returned a description and thumbnail for both episodes. Both streams played with audio as recorded above.

A separate disposable upgrade check started from the earlier two-show build with the prior poster lookup replaced by a local PNG to avoid contacting the old provider. The old code populated its generated overviews and provider IDs. The test favorited both shows, replaced only the plugin assembly and restarted Jellyfin. The channel, series and season IDs stayed the same and both favorites survived. Each series had the PBS description, no external provider IDs and the expected PBS JPEG on both the series and season. This check used unlocked items.

## Offline series check

### Download retention

All 49 focused tests passed. The new cases check local reads past expiry, original expiry preservation, rejection of invalid metadata, and rejection of an expired new download. In a disposable Jellyfin 12.4 server the PBS-only settings page defaulted retention off. Enabling it survived a folder move and Web reload. Both series and all profiles stayed unchecked. This test downloaded no PBS media.

The [local test](../tests/offline.py) set one saved episode’s expiry in the past, left the other in the future, withdrew both listings and removed the source media. An admin enabled retention through Web while moving the files. Both checksums and the original expired timestamp survived. After restart the API served both MP4s and Web played the series from disk. Turning retention off removed both copies and cleared their playback sources despite the manual selection. Separately, with retention on, removing the last series favorite deleted only the unselected series.

### Shared downloads from Favorites

In the earlier Favorites check, the PBS-only admin page listed the demo accounts with neither opted in. Selecting just one persisted across **Save and sync**, a folder change and a page reload. No PBS media was downloaded for this check.

The [offline test](../tests/offline.py) uses two non-admin profiles in **Download favorites** with no manual series checked. A viewer used Web hearts to request one episode, then its season. The second profile favorited the whole series, adding the second season. Removing those broader requests left the original episode with the same inode and modification time. Removing the last heart cleared it. A series heart in Web also queued a download. Another eligible account's favorite kept the shared files when the first account removed its heart. An unenrolled account’s favorite did not count.

Switching ASL modes can temporarily hide items. In one run, Jellyfin's season detail API returned an empty heart immediately after the season reappeared. The stored favorite and files were intact. The Favorites list returned both the season and the episode in a follow-up check, and both survived restart and another sync.

Opting out the remaining profile released its files and preserved its favorite. Opting it back in picked up the existing heart. Revoking channel access excluded that profile on sync and restoring access made it eligible again. A favorite alone kept the downloads through a folder move, restart and Web playback without the origin. Manually selecting the series then kept it after the last opted-in profile removed its heart. Unchecking the manual selection removed the files.

### Configurable download folder

The [storage tests](../tests/StorageTests.cs) cover upgrading existing settings, validating paths, detecting a disconnected volume, preserving expiry and leaving the originals intact on cancellation, file collision or failed settings save.

On a disposable Jellyfin 12.4 server, the PBS-only plugin rejected a relative path and saved `/downloads/PBS KIDS` through the Web folder picker. Downloads stayed off. The [local playback check](../tests/offline.py) used the same settings page to move two synthetic episodes to a mounted folder after removing their origin media. Both MP4s matched their original SHA-256 checksums. PlaybackInfo immediately used the new folder. The folder selection survived a server restart, and Web played the saved media. Clearing the field and saving moved the videos, metadata and artwork back to the default. The full Wild Kratts check below used the original location.

### Full Wild Kratts transfer and cold start

On December 21, 2026, the earlier two-show build passed a temporary download and offline playback test on Jellyfin Server and Web 12.4.0. Only Wild Kratts was selected. The earlier Sesame Street check covered the MP4 header and short online playback only.

1. In a fresh instance, an administrator opened **Dashboard → Plugins → Peabeeess Kids → Settings**, enabled the channel, selected **Wild Kratts** and clicked **Save and sync**. The plugin’s own task completed in 21 seconds. It saved **Caracal-Minton** (S1E26, media ID `2065627471`) as a 307,842,129-byte MP4, matching the provider’s reported length. The download had a duration of 26:26.285 and a listed expiry of January 4, 2027 at 00:00 Eastern.
2. The online server stopped. The same Jellyfin version started in a fresh container with the original data directory, plugin, users and server ID, and an empty transcode cache. Docker networking was set to `none`. Only loopback was present and the IPv4 routing table was empty. A local Unix socket connected the test client to Jellyfin. The episode had not been streamed in this instance before restart.
3. A fresh, non-admin Chromium session restricted to local Jellyfin requests opened **PBS KIDS → Wild Kratts → Season 1 → Play**. PlaybackInfo reported a file under `/config/data/peabeeess-kids/offline/` with H.264 video and AAC audio. Web received HTTP 206 MP4 responses from Jellyfin and decoded 1280 × 720 video and audio at 00:03, 13:15 and 26:13. The latter two samples followed seeks.
4. The complete MP4 response served by offline Jellyfin to the viewer matched the pre-restart file by byte count and SHA-256. Inside the offline container, Jellyfin’s bundled FFmpeg decoded all 47,541 video frames and the AAC track through 26:26 with error-stop enabled (`-xerror`). It reached the end without errors.
5. Clearing the Wild Kratts selection through the plugin settings API deleted both the MP4 and its metadata. The temporary server and its data were then removed.

The scheduled startup sync reported a network failure because PBS was unreachable. The unexpired file stayed available. This earlier full download test predates the PBS artwork change. The new offline artwork check used local media. Neither check covered Android TV or device-local downloads. The browser samples and full decode do not measure uninterrupted viewing in real time.

### Synthetic regression check

In the independent fixture environment the viewer favorited **Orbit Workshop** and could not write plugin settings. The task completed and saved exactly two matching MP4s. After removing all origin MP4s, HLS playlists, segments and the selected show’s source artwork, a server restart preserved the same item IDs. The viewer received the original PNG bytes for the series, season and both episodes and retained the series and episode descriptions. Both saved episodes returned local video. **High Tide** in the unselected series had no playable source. Web played the saved episode as the viewer. The restricted profile was denied access to the channel listing, PlaybackInfo and saved video stream. Deselecting the show removed the two videos, two metadata files and four cached images. This tests loss of the origin with the server still available to clients. No PBS episodes were archived.

## Short Android TV checklist

No Android TV emulator or physical TV was available. Use a disposable instance and an authorized private connection from the TV. The harness's loopback address is local to its host. Record the TV model and Jellyfin client version.

1. Wait for **Sync offline series** to finish. As viewer, use the D-pad to open **PBS KIDS → a series with multiple seasons → a season → an episode**. Check playback, seek and Back. On a separate local test build use Orbit Workshop → Season 1 → Many Moons.
2. Favorite the episode, stop at two minutes and reopen it. Check resume, search and Favorites. Repeat with Control TV.
3. Finish episode one with autoplay on, then off. Check episode two and global versus series Next Up. Check that the last episode stops. Do not assume the standalone app's cap.
4. Switch to restricted. Confirm the tile, search result and prior playback are inaccessible and the control still plays.
5. With the viewer opted in and no manual selection, favorite one episode, its season and then the series. After each sync check the server inventory for the expected episodes and no duplicates. Remove the hearts in reverse order. Verify another profile's request keeps its copy.
