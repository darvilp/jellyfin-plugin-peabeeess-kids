# Peabeeess Kids for Jellyfin

A private native Channel prototype for **Jellyfin Server 12.4.0**. Open **PBS KIDS (fixtures)** under My Media, then **Orbit Workshop → Season 1 → Play**. Each of the two fictional shows has two episodes. The generated video shows a frame counter with a quiet tone. No PBS video, catalog download, live feed, generated STRM library or extra database is involved.

The [plugin](src/KidsChannel.cs) registers an `IChannel` and supplies Jellyfin series, season and episode items. It resolves a known fixture's HLS playlist through `IRequiresMediaInfoCallback`. Only the local synthetic origin is supported. The DLL alone lacks the fixture files and origin. Use the harness on a disposable machine.

## Run

Use Linux, .NET 10 SDK, Docker, Python 3.10+, FFmpeg with libx264, AAC and drawtext, and DejaVu Sans. From the checkout run

```sh
dotnet build src -c Release
dotnet test tests -c Release
python -u tests/smoke.py
```

The smoke test starts fresh containers from `jellyfin/jellyfin:12.4` and `python:3.13-alpine`, checks the server reports 12.4.0 and creates temporary users. It mounts generated fixtures and an equivalent two-episode TV library read-only. The HLS server binds only to loopback inside the shared network namespace. Only Jellyfin is published to a random host port on 127.0.0.1. The script removes its containers and generated media on exit. It takes no existing server URL or login.

- For a browser run, use `python -u tests/smoke.py --web`. This adds headless Chromium checks through the bundled Jellyfin Web client before the API checks. Install Python Playwright and Chromium first.
- For hands-on testing, use `python -u tests/smoke.py --manual` in a private terminal. It prints the local URL and disposable non-admin logins. Press Enter to tear down the server. Keep it isolated from live libraries.

Read [test results and the TV checklist](docs/verification.md) for the limits on search, Next Up, availability and restricted-user visibility. The [Android TV API review](docs/catalog.md) explains which catalog rules can carry over and why this build uses fixtures.
