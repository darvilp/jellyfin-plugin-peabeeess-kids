"""Install and update production ZIPs through a private, disposable Jellyfin Web dashboard."""
import argparse
from contextlib import ExitStack
from hashlib import md5, sha256
import json
from pathlib import Path
import secrets
import shutil
import tempfile
from zipfile import ZipFile

from playwright.sync_api import TimeoutError as PlaywrightTimeoutError, sync_playwright

from offline import CONFIG
from smoke import Client, docker, healthy, wait_until
from web import sign_in

RELEASES = "https://github.com/darvilp/jellyfin-plugin-peabeeess-kids/releases"
ORIGIN = "http://127.0.0.1:8088"
REPOSITORY = ORIGIN + "/latest/download/manifest.json"
FOLDER = "/config/data/Kids Downloads"
PLUGIN = "Peabeeess Kids"
ASSEMBLY = "PeabeeessKids.dll"
CARD = 'a[href*="/dashboard/plugins/"][href*="Peabeeess"]'

# Model the stable GitHub 'latest' redirect without publishing or using a GitHub credential.
HOST = """
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
class Handler(SimpleHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/latest/download/manifest.json":
            self.send_response(302)
            self.send_header("Location", "/download/" + Path("current").read_text() + "/manifest.json")
            self.end_headers()
        else:
            super().do_GET()
ThreadingHTTPServer(("127.0.0.1", 8088), Handler).serve_forever()
"""


def stage(directory, repo):
    entry, = json.loads((directory / "manifest.json").read_text())
    assert entry["guid"] == CONFIG.split("/")[2] and entry["name"] == PLUGIN
    release, = entry["versions"]
    version = release["version"]
    assert release["targetAbi"] == "12.4.0"
    asset = directory / f"PeabeeessKids_{version}.zip"
    assert release["sourceUrl"] == f"{RELEASES}/download/v{version}/{asset.name}"
    assert md5(asset.read_bytes(), usedforsecurity=False).hexdigest() == release["checksum"]
    with ZipFile(asset) as package:
        assert package.namelist() == [ASSEMBLY]
        digest = sha256(package.read(ASSEMBLY)).hexdigest()

    # Only change the host prefix of the test copy. Serve the original ZIP byte for byte.
    dest = repo / "download" / f"v{version}"
    dest.mkdir(parents=True)
    shutil.copyfile(asset, dest / asset.name)
    release["sourceUrl"] = release["sourceUrl"].replace(RELEASES, ORIGIN)
    (dest / "manifest.json").write_text(json.dumps([entry]))
    return version, digest


def plugins(admin):
    return [(p["Version"], p["Status"]) for p in admin.api("/Plugins")
            if p["Id"] == CONFIG.split("/")[2].replace("-", "")]


def install(page, admin, version):
    assert not plugins(admin)
    page.get_by_text("Manage Repositories", exact=True).click()
    page.get_by_text("New Repository", exact=True).click()
    page.get_by_label("Repository Name").fill("Kids test")
    page.get_by_label("Repository URL").fill(REPOSITORY)
    page.get_by_text("Add", exact=True).last.click()
    wait_until(lambda: any(r["Url"] == REPOSITORY and r["Enabled"] for r in admin.api("/Repositories")))
    packages = [p for p in admin.api("/Packages") if p["name"] == PLUGIN]
    assert len(packages) == 1, "Jellyfin did not list the plugin from the local repository"
    assert [v["version"] for v in packages[0]["versions"]] == [version]
    print(f"Jellyfin accepted the repository and listed {PLUGIN} {version}.")
    # Start a fresh dashboard load after saving. A hash-only navigation can race
    # the repository dialog closing or reuse the earlier empty package list.
    page.goto("about:blank")
    page.goto(admin.base + "/web/#/dashboard/plugins")
    page.get_by_text("Manage Repositories", exact=True).wait_for()
    available = page.get_by_text("Available", exact=True)
    available.click()
    try:
        page.locator(CARD).first.click()
    except PlaywrightTimeoutError:
        print("Available tab selected:", available.get_attribute("aria-selected"))
        print("Plugin name visible:", page.get_by_text(PLUGIN, exact=True).first.is_visible())
        raise
    page.get_by_role("button", name="Install", exact=True).first.click()
    page.get_by_text("Confirm Plugin Installation", exact=True).wait_for()
    page.get_by_role("button", name="Install", exact=True).last.click()


def settings(page):
    page.locator(CARD).first.click()
    page.locator('a:visible[href*="configurationpage?name="]').filter(has_text="Settings").first.click()
    form = page.locator("#kidsOffline")
    form.locator("button[type=submit]:enabled").wait_for()
    return form


def configure(page, admin):
    form = settings(page)
    assert not form.locator("#enableKids").is_checked()
    assert not form.locator("#kidsKeepAfterExpiry").is_checked()
    form.get_by_text("Enable the PBS KIDS channel", exact=True).click()
    form.locator("#kidsFolder").fill(FOLDER)
    if form.locator("#kidsMaximum").count():
        # Exercise both the original MiB form and its GB replacement on upgrade.
        gb = form.get_by_label("Maximum cache size (GB)", exact=True).count()
        form.locator("#kidsMaximum").fill("8.5" if gb else "8704")
        form.locator("#kidsReserve").fill("0.5" if gb else "512")
    form.get_by_text("Keep downloads after they expire or leave the catalog", exact=True).click()
    form.locator("#kidsFavoriteUsers").get_by_text("setup", exact=True).click()
    form.get_by_role("button", name="Save and sync").click()
    form.get_by_role("status").filter(has_text="Saved. Check").wait_for()
    wait_until(lambda: admin.api(CONFIG)["ActiveOfflineFolder"] == FOLDER)
    saved = admin.api(CONFIG)
    if "MaximumCacheMiB" in saved:
        assert (saved["MaximumCacheMiB"], saved["MinimumFreeMiB"]) == (8704, 512)
    assert saved["EnableChannel"] and saved["KeepAfterExpiry"]
    assert saved["FavoriteUserIds"] == [admin.user["Id"]] and saved["OfflineSeries"] == []
    return saved


def update(page, admin, repo, version):
    def last_run():
        task, = [t for t in admin.api("/ScheduledTasks") if t["Key"] == "PluginUpdates"]
        return task.get("LastExecutionResult") or {}

    # Allow Jellyfin's startup check to finish before advertising the candidate.
    wait_until(lambda: last_run().get("Status") == "Completed")
    previous = last_run()["EndTimeUtc"]
    page.get_by_text("Scheduled Tasks", exact=True).click()
    row = page.locator("li").filter(has=page.get_by_text("Update Plugins", exact=True))
    row.get_by_role("button").wait_for()
    (repo / "current").write_text("v" + version)
    row.get_by_role("button").click()
    wait_until(lambda: last_run().get("EndTimeUtc") != previous)
    assert last_run()["Status"] == "Completed"


def exercise(browser, base, server, repo, baseline, candidate):
    healthy(base)
    password = secrets.token_urlsafe(18)
    admin = Client(base)
    assert admin.api("/System/Info/Public")["Version"] == "12.4.0"
    admin.api("/Startup/User")
    admin.api("/Startup/User", {"Name": "setup", "Password": password})
    admin.api("/Startup/Complete", {})
    admin.login("setup", password)
    admin.api("/Repositories", [])

    def dashboard():
        page = sign_in(browser, base, "setup", {"setup": password}, wait_for_control=False)
        page.goto(base + "/web/#/dashboard/plugins")
        page.get_by_text("Manage Repositories", exact=True).wait_for()
        return page

    def activate(page, package):
        version, digest = package
        wait_until(lambda: (version, "Restart") in plugins(admin))
        page.close()
        docker("restart", server)
        healthy(base)
        user = Client(base).login("setup", password)
        assert plugins(user) == [(version, "Active")], plugins(user)
        path = f"/config/plugins/{PLUGIN}_{version}/{ASSEMBLY}"
        assert docker("exec", server, "sha256sum", path).split()[0] == digest
        print(f"Restarted Jellyfin 12.4.0 with {version} active. DLL matches the ZIP.")
        return user

    page = dashboard()
    install(page, admin, baseline[0])
    admin = activate(page, baseline)
    page = dashboard()
    saved = configure(page, admin)
    update(page, admin, repo, candidate[0])
    admin = activate(page, candidate)
    # AvailableSeries is a computed catalog view. Only persisted choices should stay identical.
    current = admin.api(CONFIG)
    assert current["AslEpisodes"] == saved.get("AslEpisodes", "All")
    assert current["MaximumCacheMiB"] == saved.get("MaximumCacheMiB", 20480)
    assert current["MinimumFreeMiB"] == saved.get("MinimumFreeMiB", 2048)
    for field in ("EnableChannel", "KeepAfterExpiry", "OfflineSeries", "FavoriteUserIds",
                  "OfflineFolder", "ActiveOfflineFolder", "DefaultOfflineFolder"):
        assert current[field] == saved[field], field
    page = dashboard()
    form = settings(page)
    assert form.locator("#enableKids").is_checked() and form.locator("#kidsKeepAfterExpiry").is_checked()
    assert form.get_by_role("radio", name="All", exact=True).is_checked()
    assert form.locator("#kidsFolder").input_value() == FOLDER
    assert float(form.get_by_label("Maximum cache size (GB)").input_value()) == current["MaximumCacheMiB"] / 1024
    assert float(form.get_by_label("Minimum free space (GB)").input_value()) == current["MinimumFreeMiB"] / 1024
    assert form.locator("#kidsFavoriteUsers label:has(input:checked) span").all_text_contents() == ["setup"]
    print("Web install and Update Plugins passed. Channel, download folder, retention and favorite user preserved.")


def run(first, second):
    with ExitStack() as stack:
        repo = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        baseline = stage(first, repo)
        candidate = stage(second, repo)
        assert tuple(map(int, baseline[0].split("."))) < tuple(map(int, candidate[0].split(".")))
        (repo / "current").write_text("v" + baseline[0])
        # Only Jellyfin Web is exposed to the host, on a random loopback port.
        # Keep the release check independent of the live PBS feeds after channel enablement.
        origin = docker("run", "-d", "--rm", "--dns", "127.0.0.1", "-p", "127.0.0.1::8096", "-v", f"{repo}:/repo:ro",
                        "-w", "/repo", "python:3.13-alpine", "python", "-c", HOST)
        stack.callback(docker, "stop", origin)
        base = "http://" + docker("port", origin, "8096/tcp")
        assert base.startswith("http://127.0.0.1:")
        server = docker("run", "-d", "--rm", "--network", "container:" + origin,
                        "jellyfin/jellyfin:12.4@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771")
        stack.callback(docker, "stop", server)
        play = stack.enter_context(sync_playwright())
        browser = play.chromium.launch(executable_path=shutil.which("google-chrome") or shutil.which("chromium"))
        stack.callback(browser.close)
        exercise(browser, base, server, repo, baseline, candidate)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("candidate", type=Path)
    args = parser.parse_args()
    run(args.baseline, args.candidate)
