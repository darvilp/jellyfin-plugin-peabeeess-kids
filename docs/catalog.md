# Catalog feasibility

**The Android app’s public services worked for two short playback tests in Jellyfin Web.** The main plugin starts disabled. Synthetic listings and the local origin are compiled only by the non-publishable test project. The experiment neither needs Media Manager credentials nor establishes permission for ongoing third-party catalog ingestion or archiving.

## Two-episode trial

The home listing on `content.services.pbskids.org` responded anonymously. The [opt-in adapter](../src/Catalog.cs) skips discovery and requests only two fixed shows from `/v2/kidspbsorg/programs/{slug}/`. It matches a specific ID in each episode collection, checks the program, duration, expiry and DRM fields, then calls `getVideoByTpMediaId` on `https://graph.services.pbskids.org/graphql` to confirm the full episode type and numbering. The response field named `mediaManagerAsset` comes from that public query. The separate authenticated Media Manager API is never called.

Playback rechecks the program listing. The experiment accepts a PBS KIDS redirect from `urs.pbs.org` to a plain HTTPS master playlist on `kids.pbs-video.pbs.org`. It rejects master playlists declaring key tags. Jellyfin’s FFmpeg reads the PBS playlist and media, and Jellyfin serves its normal playback session to the local client. The plugin accepts no user-supplied stream URLs. A missing, expired, mismatched or DRM-marked sample is ineligible. Provider outages or schema changes can fail the trial. Normal Jellyfin caching still applies. See [test details](verification.md).

## Artwork and episode matching

[Jellyfin's metadata documentation](https://jellyfin.org/docs/general/server/metadata/) lists TMDb and optional providers including TheTVDB. A channel can set provider IDs and supply a primary image directly through `ChannelItemInfo`. The 12.4 [channel manager](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Channels/ChannelManager.cs) copies provider IDs on creation and applies an image if the item lacks one. The channel uses [TVmaze](https://www.tvmaze.com/api) for series artwork without requiring a separate account. TVmaze API data is provided under [CC BY-SA](https://www.tvmaze.com/api#licensing). The plugin links to the source in Settings and each series overview. Images stay at the provider, subject to Jellyfin's ordinary image cache.

| Series | TVmaze | TheTVDB |
| --- | --- | --- |
| Wild Kratts | [9188](https://www.tvmaze.com/shows/9188/wild-kratts) | 216851 |
| Sesame Street | [6544](https://www.tvmaze.com/shows/6544/sesame-street) | 78419 |

The IDs and title must match before accepting an HTTPS TVmaze poster for a series or season. Provider failure leaves a default icon. Do not key episode art solely on season and number. When checked, [TVmaze S1E26](https://api.tvmaze.com/shows/9188/episodebynumber?season=1&number=26) was Little Howler while [PBS](https://content.services.pbskids.org/v2/kidspbsorg/programs/wild-kratts/) listed Caracal-Minton. The channel uses the matched PBS entry for title, short description and episode thumbnail. It does not call TheTVDB API directly.

## Access boundary

The [PBS KIDS Terms of Use](https://pbskids.org/privacy/termsofuse) describe personal use and protected materials. I found no published grant for a third-party catalog and player using the app's anonymous content and GraphQL services. PBS documents a separate [Media Manager API](https://docs.pbs.org/display/CDA/All%2BResources) for stations and producers requiring a key and secret. Its [availability rules](https://docs.pbs.org/space/CDA/3057298/Audience%2Band%2BAvailability%2BRules) distinguish audience and asset access. [PBS Help](https://help.pbs.org/support/solutions/articles/12000106176-where-can-i-watch-pbs-kids-) lists its viewing options.

The [PBS KIDS download FAQ](https://help.pbs.org/support/solutions/articles/12000077170-downloadable-content-on-the-pbs-kids-video-app-faq) describes selected content in the official app. Full episodes become unavailable when they expire even if downloaded. I found no corresponding permission for a Jellyfin archive that outlasts catalog removal. Public MP4 availability alone does not establish permission for offline storage. Use the optional local storage controls only where authorized. The plugin starts with all downloads disabled.

## Storage and client controls

The [sync task](../src/Offline.cs) is shared by the local and main projects. The main provider validates the selected episode against the listing and GraphQL before requesting the MP4. It accepts a single PBS redirect to an HTTPS MP4 on the expected CDN. It has no arbitrary URL input or HLS capture path. The [store](../src/EpisodeStore.cs) checks content type, length, size and MP4 signature, writes temporary files, and publishes the metadata last. Each file is paired with its title, size, duration and expiry. A cached episode can be browsed and played across restarts without the origin. Playback uses Jellyfin's normal file probe. No stream URL is persisted in the sidecar.

A new resolution checks the remaining lifetime against the entire episode duration plus Jellyfin's five-minute source cache. Confirmed removal, missing eligibility, deselection and expiry trigger cleanup on sync. A transient network error keeps a still-valid copy. This is a limited server cache, with no device download or guarantee that a long-running playback session stops at a specific second. Jellyfin can retain browse metadata and a previously resolved source for its own cache periods. The provider does not promise permanent availability across catalog changes.

The server supplies a standard administrator settings page. A Web menu extension such as [Transcode Downloader](https://github.com/mitchfixapp/jellyfin-plugin-transcode-downloader) injects code into Jellyfin Web. That mechanism would not add an action to the native Android TV player. This prototype leaves clients unchanged and uses server-wide settings.
