# Catalog feasibility

**Keep the initial channel synthetic.** The separate app demonstrates a plausible source layout. I could not establish permission for third-party Jellyfin catalog ingestion or server-side playback from those sources. I reviewed the Android project read-only and made no live PBS catalog, GraphQL, media or credential requests for this plugin.

## Access boundary

The [PBS KIDS Terms of Use](https://pbskids.org/privacy/termsofuse) describe personal use and protected materials. I found no published grant for a third-party catalog and player using the app's anonymous content and GraphQL services. PBS documents a separate [Media Manager API](https://docs.pbs.org/display/CDA/All%2BResources) for stations and producers requiring a key and secret. Its [availability rules](https://docs.pbs.org/space/CDA/3057298/Audience%2Band%2BAvailability%2BRules) distinguish audience and asset access. [PBS Help](https://help.pbs.org/support/solutions/articles/12000106176-where-can-i-watch-pbs-kids-) lists its viewing options.

Before a real-data trial, establish a permitted source for metadata and artwork and a separately permitted way to play it in Jellyfin. A public response or a successful decode alone settles neither question. No bypasses, upstream proxy, stream archive or real catalog import are part of this prototype.
