"""Save one series through Jellyfin Web, remove the origin media and test offline playback."""
from shutil import which

from playwright.sync_api import sync_playwright

from smoke import Client, docker, healthy, require_denied, source, tree, wait_until
from web import open_card, sign_in


CONFIG = "/Plugins/c10c8181-0f53-41c4-b3c6-1e6dc1edb760/Configuration"
ROOT = "/config/data/peabeeess-kids/offline"


def configure(browser, base, passwords, enabled):
    page = sign_in(browser, base, "setup", passwords)
    form = page.locator("#kidsOffline")
    try:
        page.goto(base + "/web/#/dashboard/plugins")
        page.locator('a[href*="/dashboard/plugins/"][href*="Peabeeess"]').first.click(timeout=25000)
        page.locator('a:visible[href*="configurationpage?name="]').filter(has_text="Settings").first.click(timeout=15000)
        form.wait_for(timeout=15000)
        form.locator("button:enabled").first.wait_for(timeout=8000)
        assert not form.locator("input[value=reef]").is_checked()
        assert form.locator("input[value=orbit]").is_checked() != enabled
        form.get_by_text("Orbit Workshop", exact=True).click(timeout=5000)
        assert form.locator("input[value=orbit]").is_checked() == enabled
        form.get_by_role("button", name="Save and sync").click(timeout=5000)
        form.get_by_role("status").filter(has_text="Saved. Check").wait_for(timeout=15000)
    except Exception:
        print(page.url.split('?')[0], page.locator('body').inner_text()[-580:])
        raise
    finally:
        page.close()
    print("Settings saved with Orbit Workshop", enabled)


def check_offline(base, server, directory, passwords, channel):
    admin = Client(base).login("setup", passwords["setup"])
    viewer = Client(base).login("viewer", passwords["viewer"])
    require_denied(viewer, CONFIG, {"EnableChannel": True, "OfflineSeries": ["orbit"]})
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        configure(browser, base, passwords, True)
        assert admin.api(CONFIG)["OfflineSeries"] == ["orbit"]

        def synced():
            task, = [task for task in admin.api("/ScheduledTasks") if task["Key"] == "PeabeeessKidsOffline"]
            return (task.get("LastExecutionResult") or {}).get("Status") == "Completed"

        wait_until(synced, 30)
        saved = {f"peabeeess-orbit-{name}{suffix}" for name in ("moons", "rings")
                 for suffix in (".mp4", ".json", "-poster.png", "-thumb.png")}
        wait_until(lambda: set(docker("exec", server, "ls", ROOT).splitlines()) == saved, 30)
        image = (directory / "fixtures/orbit.png").read_bytes()
        catalog = tree(viewer, channel)
        # Only remove generated data in this disposable test. Control TV is independent.
        for media in (directory / "fixtures").iterdir():
            if media.suffix in {".m3u8", ".mp4", ".ts"}:
                media.unlink()
        (directory / "fixtures/orbit.png").unlink()
        print("Removed the synthetic origin media and selected show's artwork. Restarting...")
        docker("restart", server)
        healthy(base)
        viewer = Client(base).login("viewer", passwords["viewer"])
        assert tree(viewer, channel) == catalog
        for label in ("Orbit Workshop", "Orbit Workshop S1", "Many Moons", "Counting Rings"):
            assert viewer.api(f'/Items/{catalog[label]}/Images/Primary') == image, label
        assert viewer.api('/Items/' + catalog["Orbit Workshop"])["Overview"] == "Explore Orbit Workshop."
        assert viewer.api('/Items/' + catalog["Many Moons"])["Overview"] == "Six-minute synthetic playback test."
        print("Saved series, season and episode images and descriptions available after restart.")
        assert not source(viewer, catalog["High Tide"])
        for name in ("Many Moons", "Counting Rings"):
            item = catalog[name]
            media, = source(viewer, item)
            assert media["Protocol"] == "File" and media["Path"].startswith(ROOT + "/")
            assert viewer.api(f"/Videos/{item}/stream", static="true", mediaSourceId=item)[4:8] == b"ftyp"
        print("Both saved MP4s available after restart. Unselected episode unavailable.")
        restricted = Client(base).login("restricted", passwords["restricted"])
        require_denied(restricted, f"/Channels/{channel}/Items")
        require_denied(restricted, f'/Items/{catalog["Many Moons"]}/PlaybackInfo', {})
        require_denied(restricted, f'/Videos/{catalog["Many Moons"]}/stream', static="true", mediaSourceId=catalog["Many Moons"])
        page = sign_in(browser, base, "viewer", passwords)
        open_card(page, "PBS KIDS")
        open_card(page, "Orbit Workshop")
        open_card(page, "Season 1")
        page.get_by_text("Counting Rings", exact=False).first.wait_for()
        page.locator('button:visible[title="Play"]').first.click()
        page.wait_for_function("""() => [...document.querySelectorAll('video')].some(v =>
            !v.paused && !v.error && v.currentTime > 1 && v.videoWidth === 480)""")
        print("Web played offline with no origin media.")
        page.close()
        configure(browser, base, passwords, False)
        wait_until(lambda: not docker("exec", server, "ls", ROOT), 15)
        print("Unchecking the show removed its offline files.")
        browser.close()
