# Jellyfin 12.4.0 verification

The dedicated checkout matched private `main` at `86086a4`. The full .NET SDK was 10.0.405 with .NET and ASP.NET Core 10.0.16. A freshly built sample plugin loaded in a disposable instance and `/health` returned `Healthy`. The Docker host published only 127.0.0.1 for this test. No existing Jellyfin instance or saved environment configuration was changed.

The prototype used `jellyfin/jellyfin:12.4` (digest `sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771`), bundled Web 12.4.0, Jellyfin FFmpeg 8.1.3 and host FFmpeg 7.1.5. Chromium 156 ran headless via Python Playwright. A failed TLS check for Jellyfin's optional remote plugin manifest did not prevent loading the local plugin. TLS verification stayed enabled.

## Observations

The two non-admin accounts both had access to **Control TV**, an ordinary TV library containing the six-minute H.264/AAC MP4s used to generate the channel's HLS. The viewer had only the fixture channel enabled. The restricted account had no channels enabled. An administrator handled setup only.

| Check | Server and API | Jellyfin Web |
| --- | --- | --- |
| Tile and browse | Viewer received the channel in Channels and UserViews. Two series, one season each, four episodes. PNG artwork returned at every level. | My Media showed the channel separately from Control TV. Opened Orbit Workshop, Season 1 and both episode listings on a new server. |
| Playback | PlaybackInfo selected the synthetic HLS. FFmpeg decoded audio and video from the segment returned through Jellyfin's master and media playlists. | Season Play started Many Moons. Seeking near the end worked. Jellyfin transcoded video and copied AAC audio. |
| Global search | No Orbit Workshop match before browsing. After browsing, both recursive Items and Search Hints found Many Moons for the viewer. The control was searchable after its library scan. | Searching for Workshop found both shows for the viewer and only Control Workshop for the restricted account. |
| Favorites and resume | Both sources appeared in favorites. Playback reports at 120 seconds put both in Resume. Marking them played removed both. The channel favorite survived restart. | Only API state was verified for these features. |
| Next Up | The series-specific query returned Kelp Forest after High Tide. The global query returned the control's second episode and omitted the channel's next episode. | The series page offered Next Up. The global home row showed the control after completion. |
| Autoplay | Queue construction and episode limits are client decisions. | With default autoplay on, seeking the first episode to six seconds before the end triggered a second PlaybackInfo request and playback of Counting Rings. No cap or end-of-series policy was tested. |
| Restricted profile | The channel was absent from Channels, UserViews and global search. Standard parent browse returned 401, item lookup and PlaybackInfo returned 404. The channel-specific listing still returned two show names. Both users could fetch the control MP4. | No channel tile or channel search result. Control TV remained visible. |

**Visibility limitation.** Hiding the tile does not prove metadata isolation. Treat the channel-specific listing result as an unresolved constraint for a family deployment. This prototype adds no parental controls.

## Identity and availability

The channel name and external keys are fixed. Stream addresses live outside the catalog. Jellyfin 12.4 caches folder responses on disk for three hours and callback results in memory for five minutes, as defined in [ChannelManager](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Channels/ChannelManager.cs). These intervals affect how quickly removals appear. Metadata links can settle asynchronously. A first episode query returned a partial list during testing. The smoke test waits for the expected children.

The harness rotated the playlist for Many Moons and removed the playlist for High Tide. Immediately afterward, PlaybackInfo still advertised both previous URLs. Restarting the same container preserved the tile and all eight child IDs and the favorite. The new Many Moons URL decoded successfully. High Tide remained in the listing and returned zero playback sources. This demonstrates stale positive results. The five-minute interval comes from source inspection. No timed expiry or real PBS URL was tested.

## Short Android TV checklist

No Android TV emulator or physical TV was available. Use a disposable instance and an authorized private connection from the TV. The harness's loopback address is local to its host. Record the TV model and Jellyfin client version.

1. As viewer, find the tile and use the D-pad to open Orbit Workshop → Season 1 → Many Moons. Check playback, seek and Back.
2. Favorite the episode, stop at two minutes and reopen it. Check resume, search and Favorites. Repeat with Control TV.
3. Finish episode one with autoplay on, then off. Check episode two and global versus series Next Up. Check that the last episode stops. Do not assume the standalone app's cap.
4. Switch to restricted. Confirm the tile, search result and prior playback are inaccessible and the control still plays.
