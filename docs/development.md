# Build and verify

Use a full checkout for development. Git source archives omit the test project and CI configuration. To build just the server assembly from a source archive, run `dotnet publish src -c Release` and use only `PeabeeessKids.dll`.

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

## Release automation

The [Package Jellyfin plugin workflow](../.github/workflows/release.yml) runs the unit tests, builds a temporary `0.0.0.1` baseline and upgrades it to the candidate through Jellyfin Web. Both builds use the tagged or selected source. Only the tested candidate ZIP and manifest are uploaded as a workflow artifact.

- **Test a build.** Use **Actions → Package Jellyfin plugin → Run workflow** and enter a four-part version greater than `0.0.0.1`, such as `1.0.4.0`. Manual runs and private tag builds never publish releases. The **jellyfin-plugin** artifact is available for 14 days.
- **Prepare notes.** Commit the release text under `docs/releases/<tag>.md`, for example [v1.0.4.0](releases/v1.0.4.0.md). The publish job reads the file at the tagged commit. If the file is absent or empty, GitHub generates the notes.
- **Publish after going public.** Push a new four-part tag such as `v1.0.4.0` on the reviewed commit. Only tag pushes to the public `darvilp/jellyfin-plugin-peabeeess-kids` repository can publish. The workflow rejects duplicate or older release numbers and attaches the two tested files to the new latest GitHub release. A branch push alone does nothing.
- **Verify the first public release.** Fetch the repository URL in the [README](../README.md) without signing in. Confirm that the ZIP link and checksum match the release, then repeat the installation on a disposable Jellyfin server using that URL.

## Other checks

The local smoke scripts use `tests/Local/bin/Release/net10.0/PeabeeessKids.Local.dll` built by the test command. They create disposable accounts, a synthetic origin and a control TV library, publish Jellyfin only on 127.0.0.1, and tear down the containers on exit. Use `--manual` in a private terminal for the generated URL and passwords. Press Enter to stop.

For an opt-in network check, run `python -u tests/sample.py` after building the main project. It uses a fresh Jellyfin container and Linux CA bundle. It enables the catalog via the dashboard, leaves downloads unchecked, checks series filtering and samples Web artwork and playback for three series. It also checks series IDs after a restart. Availability, images and network responses can change.

See [verification results and TV checklist](verification.md) for the limits on artwork, search, Next Up, profile checks and client coverage.
