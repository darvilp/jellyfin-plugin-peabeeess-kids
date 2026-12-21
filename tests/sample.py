"""Opt-in network check for two fixed, public PBS episodes. Never run against an existing server."""
from pathlib import Path
from secrets import token_urlsafe
from shutil import which
from urllib.parse import urlsplit

from playwright.sync_api import TimeoutError as PlaywrightTimeout, sync_playwright

from smoke import Client, docker, healthy
from web import open_card
from offline import CONFIG


def watch(browser, base, passwords, show, season, title):
    page = browser.new_page()
    page.set_default_timeout(45000)
    try:
        page.goto(base + "/web/")
        page.locator("#txtManualName").fill("viewer")
        page.locator("#txtManualPassword").fill(passwords["viewer"])
        page.get_by_role("button", name="Sign In", exact=True).click()
        images = []

        def loaded(response):
            if response.ok and "/images/primary" in urlsplit(response.url).path.lower():
                images.append(response.status)

        page.on("response", loaded)
        open_card(page, "PBS KIDS")
        page.locator(".card:visible").filter(has_text=show).first.wait_for()
        page.wait_for_load_state("networkidle")
        page.wait_for_timeout(1500)
        print(show, "Web poster responses", len(images))
        assert len(images) >= 2
        open_card(page, show)
        open_card(page, f"Season {season}")
        try:
            page.wait_for_function("title => document.body.innerText.includes(title)", arg=title, timeout=8000)
        except PlaywrightTimeout:
            # The first season request can precede the asynchronous episode metadata update.
            page.reload()
            page.wait_for_function("title => document.body.innerText.includes(title)", arg=title, timeout=12000)
        print(show, "listed", title)
        segments = []

        def observe(response):
            url = urlsplit(response.url)
            if response.ok and url.hostname == "127.0.0.1" and "/hls" in url.path.lower():
                segments.append(url.path)

        page.on("response", observe)
        page.locator('button:visible[title="Play"]').first.click()
        page.wait_for_function("""() => [...document.querySelectorAll('video')].some(v =>
            !v.paused && !v.error && v.currentTime >= 2 && v.videoWidth && v.getVideoPlaybackQuality().totalVideoFrames > 1)""",
                               timeout=45000)
        stats = page.locator("video:visible").first.evaluate("""v => {
            v.pause()
            return [v.videoWidth, v.videoHeight, v.currentTime, v.getVideoPlaybackQuality().totalVideoFrames,
                    v.webkitAudioDecodedByteCount]
        }""")
        print(show, "Web [width, height, seconds, frames, audio bytes]", stats, "Jellyfin segment requests", len(segments))
        assert segments and (stats[4] is None or stats[4] > 0)
    except PlaywrightTimeout:
        print("Visible text", page.locator("body").inner_text()[:330])
        print("Video", page.locator("video").evaluate_all("vs=>vs.map(v=>[v.currentTime,v.videoWidth,v.error?.code])"))
        raise
    finally:
        page.close()


def main():
    dll = Path(__file__).resolve().parents[1] / "src/bin/Release/net10.0/PeabeeessKids.dll"
    assert dll.is_file()
    server = docker("run", "--rm", "-d", "-p", "127.0.0.1::8096", "--tmpfs", "/cache:rw,size=3g",
                    "-v", "/etc/ssl/certs/ca-certificates.crt:/etc/ssl/certs/ca-certificates.crt:ro",
                    "-v", f"{dll}:/config/plugins/Kids/{dll.name}:ro", "jellyfin/jellyfin:12.4")
    try:
        base = "http://" + docker("port", server, "8096/tcp")
        assert base.startswith("http://127.0.0.1:")
        print("Waiting for disposable Jellyfin", server[:12])
        healthy(base)
        admin = Client(base)
        assert admin.api("/System/Info/Public")["Version"] == "12.4.0"
        passwords = {name: token_urlsafe(18) for name in ("setup", "viewer")}
        admin.api("/Startup/User")
        admin.api("/Startup/User", {"Name": "setup", "Password": passwords["setup"]})
        admin.api("/Startup/Complete", {})
        admin.login("setup", passwords["setup"])
        viewer = admin.api("/Users/New", {"Name": "viewer", "Password": passwords["viewer"]})
        assert not viewer["Policy"]["IsAdministrator"]
        assert not admin.api(CONFIG)["EnableChannel"]
        assert not admin.api(CONFIG)["OfflineSeries"]
        assert any(p["Name"] == "Peabeeess Kids" for p in admin.api("/web/ConfigurationPages"))
        with sync_playwright() as pw:
            browser = pw.chromium.launch(executable_path=which("chromium"))
            page = browser.new_page()
            page.on("console", lambda msg: print(msg.text) if msg.text.startswith("Series configuration") else None)
            page.goto(base + "/web/")
            page.locator("#txtManualName").fill("setup")
            page.locator("#txtManualPassword").fill(passwords["setup"])
            page.get_by_role("button", name="Sign In", exact=True).click()
            page.wait_for_url("**/home*")
            page.goto(base + "/web/#/dashboard/plugins")
            page.locator('a[href*="/dashboard/plugins/"][href*="Peabeeess"]').first.click()
            page.locator('a:visible[href*="configurationpage?name="]').filter(has_text="Settings").first.click()
            form = page.locator("#kidsOffline")
            form.locator("button:enabled").first.wait_for()
            assert set(form.locator("#kidsShows span").all_text_contents()) >= {"Wild Kratts", "Sesame Street"}
            form.get_by_text("Enable the PBS KIDS channel", exact=True).click()
            assert not form.locator("#kidsShows input:checked").count()
            form.get_by_role("button", name="Save and sync").click()
            form.get_by_role("status").filter(has_text="Saved. Check").wait_for()
            page.close()
            assert admin.api(CONFIG)["EnableChannel"] and not admin.api(CONFIG)["OfflineSeries"]
            channel, = admin.items("/Channels")
            assert channel["Name"] == "PBS KIDS"
            print("Real series settings saved. Downloads off.")
            failures = []
            for show, season, title in [("Wild Kratts", 1, "Caracal-Minton"),
                                        ("Sesame Street", 54, "Lunar New Year Celebration")]:
                try:
                    watch(browser, base, passwords, show, season, title)
                except Exception as exc:
                    print(show, type(exc).__name__, str(exc).splitlines()[0][:150])
                    failures.append(show)
            browser.close()
            assert not failures, failures
    finally:
        docker("stop", server)


if __name__ == "__main__":
    main()
