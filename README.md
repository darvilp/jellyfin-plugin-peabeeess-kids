# Peabeeess Kids for Jellyfin

A private native Channel prototype for **Jellyfin Server 12.4.0**. Open **PBS KIDS (fixtures)** under My Media, then **Orbit Workshop → Season 1 → Play**. Each of the two fictional shows has two episodes. The generated video shows a frame counter with a quiet tone. The default build uses generated media. An opt-in streaming trial checks two real episodes separately.

The [plugin](src/KidsChannel.cs) registers an `IChannel` and supplies Jellyfin series, season and episode items. It resolves a known fixture's HLS playlist through `IRequiresMediaInfoCallback`. The DLL alone lacks the fixture files and origin. Use the harness on a disposable machine.

## Run

Use Linux, .NET 10 SDK, Docker, Python 3.10+, FFmpeg with libx264, AAC and drawtext, and DejaVu Sans. From the checkout run

```sh
dotnet build src -c Release
dotnet test tests -c Release
python -u tests/smoke.py
```

The smoke test starts fresh containers from `jellyfin/jellyfin:12.4` and `python:3.13-alpine`, checks the server reports 12.4.0 and creates temporary users. It mounts generated fixtures and an equivalent two-episode TV library read-only. The HLS server binds only to loopback inside the shared network namespace. Only Jellyfin is published to a random host port on 127.0.0.1. The script removes its containers and generated media on exit. It takes no existing server URL or login.

- For a browser run, use `python -u tests/smoke.py --web`. This adds headless Chromium checks through the bundled Jellyfin Web client before the API checks. Install Python Playwright and Chromium first.
- For hands-on testing, use `python -u tests/smoke.py --manual` in a private terminal. It prints the local URL and disposable setup (administrator), viewer and restricted logins. Press Enter to tear down the server. Keep it isolated from live libraries.

## Offline series test

Run `python -u tests/smoke.py --offline` with Python Playwright and Chromium for the automated check. For a hands-on run use `--manual`, sign in as **setup**, then open **Dashboard → Plugins → Peabeeess Kids → Settings**. Select a series and press **Save and sync**. Check **Scheduled Tasks → Sync offline fixture series** for completion. Sign back in as **viewer** to play it through the same channel.

Only the two generated shows are eligible. Saving queues a sync, with a daily check for missing files. Unchecking a show removes its copies on the next sync. The MP4s live under the server's data directory in `peabeeess-kids/offline` and survive a server restart. The test deletes the entire disposable instance on exit. This is server storage, so clients still need a connection to Jellyfin. Jellyfin may retain old playback sources for five minutes.

## Optional public streaming trial

`python -u tests/sample.py` starts a separate, loopback-only Jellyfin server with `PEABEEESS_PUBLIC_TRIAL=1`. Run only where authorized. It uses Python Playwright, Chromium and the Linux host's trusted CA bundle. It briefly plays one fixed episode each of Wild Kratts and Sesame Street via PBS KIDS program listings, GraphQL and HLS. It requires network access and no Media Manager credentials. The sample IDs can expire or rotate out. There is no automatic substitution, full import or offline sync for PBS. Transcode segments use temporary memory storage.

Read the [verification results and TV checklist](docs/verification.md) for coverage and limitations. The [Android TV API review](docs/catalog.md) explains the public endpoints, availability checks and limits on retention.
