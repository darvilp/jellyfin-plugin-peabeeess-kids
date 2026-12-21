# Catalog feasibility

**The Android app’s public services worked for two short playback tests in Jellyfin Web.** The normal channel remains synthetic. The experiment neither needs Media Manager credentials nor establishes permission for ongoing third-party catalog ingestion or archiving.

## Two-episode trial

The home listing on `content.services.pbskids.org` responded anonymously. The [opt-in adapter](../src/PublicTrial.cs) skips discovery and requests only two fixed shows from `/v2/kidspbsorg/programs/{slug}/`. It matches a specific ID in each episode collection, checks the program, duration, expiry and DRM fields, then calls `getVideoByTpMediaId` on `https://graph.services.pbskids.org/graphql` to confirm the full episode type and numbering. The response field named `mediaManagerAsset` comes from that public query. The separate authenticated Media Manager API is never called.

Playback rechecks the program listing. The experiment accepts a PBS KIDS redirect from `urs.pbs.org` to a plain HTTPS master playlist on `kids.pbs-video.pbs.org`. It rejects master playlists declaring key tags. Jellyfin’s FFmpeg reads the PBS playlist and media, and Jellyfin serves its normal playback session to the local client. The plugin accepts no user-supplied stream URLs. A missing, expired, mismatched or DRM-marked sample is ineligible. Provider outages or schema changes can fail the trial. Normal Jellyfin caching still applies. See [test details](verification.md).

## Access boundary

The [PBS KIDS Terms of Use](https://pbskids.org/privacy/termsofuse) describe personal use and protected materials. I found no published grant for a third-party catalog and player using the app's anonymous content and GraphQL services. PBS documents a separate [Media Manager API](https://docs.pbs.org/display/CDA/All%2BResources) for stations and producers requiring a key and secret. Its [availability rules](https://docs.pbs.org/space/CDA/3057298/Audience%2Band%2BAvailability%2BRules) distinguish audience and asset access. [PBS Help](https://help.pbs.org/support/solutions/articles/12000106176-where-can-i-watch-pbs-kids-) lists its viewing options.

The [PBS KIDS download FAQ](https://help.pbs.org/support/solutions/articles/12000077170-downloadable-content-on-the-pbs-kids-video-app-faq) describes selected content in the official app. Full episodes become unavailable when they expire even if downloaded. I found no corresponding permission for a Jellyfin archive that outlasts catalog removal. The experiment keeps PBS playback separate from the offline task. For ongoing use, confirm metadata, playback and any offline retention rights separately, including expiry and removal rules.

## Storage and client controls

The [sync task](../src/Offline.cs) only accepts fixed synthetic IDs, reads checksums from the test mount and downloads the corresponding MP4 from the loopback fixture service. It limits each response to 16 MiB, disables redirects, checks the file and SHA-256, and atomically moves the completed copy into place. A selected file is reusable without the origin. The fixture catalog is built into the plugin, so it needs no external metadata after a restart. Retaining a changing catalog would also need a durable record of authorized titles, stable IDs, eligibility and any retention deadline. This trial adds no database.

The server supplies a standard administrator settings page. A Web menu extension such as [Transcode Downloader](https://github.com/mitchfixapp/jellyfin-plugin-transcode-downloader) injects code into Jellyfin Web. That mechanism would not add an action to the native Android TV player. This prototype leaves clients unchanged and uses server-wide settings.
