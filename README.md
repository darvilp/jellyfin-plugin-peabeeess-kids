# Peabeeess Kids for Jellyfin

Private native channel prototype for Jellyfin 12.4.0. The main plugin supports two fixed listings, **Wild Kratts** S1E26 and **Sesame Street** S54E14. These can leave the PBS KIDS catalog. This branch does not import an entire series. It uses public PBS KIDS listings and GraphQL, with no authenticated Media Manager API request. Use it only where authorized.

All catalog metadata and artwork come from PBS KIDS. The channel uses PBS series posters for shows and seasons and displays the PBS thumbnail for each episode. No separate metadata provider or API key is required. A missing image leaves Jellyfin’s default icon.

## Administrator controls

In Jellyfin Web open **Dashboard → Plugins → Peabeeess Kids → Settings**. Enable the channel and press **Save and sync** to make it available. A new installation starts disabled. With both series unchecked, playback uses the PBS-supplied HLS stream. Look under **My Media → PBS KIDS** and open a series, season and episode. Set channel visibility in the user's Jellyfin policy.

For offline use, select an eligible series only when authorized to store its episodes. **Save and sync** queues **Scheduled Tasks → Sync offline series**. The server saves the selected MP4s and their descriptions, and tries to save each poster and episode thumbnail for offline browsing. Clients still need access to that server. There is no player menu extension. The task also runs at startup and every six hours. Each of the two current entries has a 768 MiB limit. Files live in `peabeeess-kids/offline` under the Jellyfin data directory. Keep this directory on persistent storage outside any scanned library.

A selected local copy takes precedence on source resolution. A copy is ineligible when less than its runtime plus five minutes remains. Sync removes expired or unavailable copies, along with files for deselected shows or a disabled channel. Existing Jellyfin source links may persist for five minutes. Physical cleanup requires a running server and a successful task. An outage can delay learning about a removal. No indefinite archive is provided. See [catalog and usage notes](docs/catalog.md).

## Build and verify

On Linux use the .NET 10 SDK, Docker, Python 3.10+, FFmpeg with libx264, AAC, drawtext and DejaVu Sans. Browser tests also need Python Playwright and Chromium.

```sh
dotnet test tests -c Release
python tests/check_release.py
python -u tests/smoke.py --web
python -u tests/smoke.py --offline
```

Only `dotnet publish src -c Release` produces the plugin for distribution. The release check inspects a fresh publish for local markers. There is no runtime switch to inject test shows into that assembly. The local project under `tests/Local` is non-publishable. It substitutes its own catalog and loopback origin for network services while compiling the same channel, authorization, sync, storage and settings code. Never install the local assembly on a live server.

The local smoke scripts use `tests/Local/bin/Release/net10.0/PeabeeessKids.Local.dll` built by the test command. They create disposable accounts, a synthetic origin and a control TV library, publish Jellyfin only on 127.0.0.1, and tear down the containers on exit. Use `--manual` in a private terminal for the generated URL and passwords. Press Enter to stop.

For an opt-in network check, run `python -u tests/sample.py` after building the main project. It uses a fresh Jellyfin container and Linux CA bundle. It enables streaming via the dashboard, leaves downloads unchecked, and checks the Web posters, descriptions, episode thumbnails and playback for both fixed listings. Availability, images and network responses can change.

See [verification results and TV checklist](docs/verification.md) for the limits on artwork, search, Next Up, profile checks and client coverage.
