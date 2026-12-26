"""Opt-in network check for the public PBS catalog and sample playback. Never run against an existing server."""
import json
from pathlib import Path
from time import monotonic
from secrets import token_urlsafe
from shutil import which
from urllib.parse import urlsplit

from playwright.sync_api import TimeoutError as PlaywrightTimeout, sync_playwright

from smoke import Client, docker, healthy, wait_until
from web import open_card
from offline import CONFIG, sync_result


def verify_tree(viewer, channel, index):
    expected = {(s["Title"], s["Season"]): s["Episodes"] for s in index["Seasons"]}
    episodes = set()
    series = viewer.items(parentId=channel)
    for show in series:
        for season in viewer.items(parentId=show["Id"]):
            key = (show["Name"], season["IndexNumber"])
            wanted = expected.pop(key)
            actual = viewer.items(parentId=season["Id"])
            assert sorted((r["Name"], r.get("IndexNumber") or 0) for r in actual) == sorted(
                (e["Info"]["Title"], e["Number"]) for e in wanted), key
            for item in actual:
                assert item["Type"] == "Episode" and item["ParentIndexNumber"] == key[1]
                assert item["Id"] not in episodes
                episodes.add(item["Id"])
    assert not expected, list(expected)
    print(len(series), "series,", len(index["Seasons"]), "season folders,", len(episodes), "episodes verified.")
    return {s["Name"]: s["Id"] for s in series}, episodes


def watch(browser, base, passwords, viewer, channel, show):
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
                images.append(urlsplit(response.url).path.lower())

        page.on("response", loaded)
        open_card(page, "PBS KIDS")
        page.locator(".card:visible").filter(has_text=show).first.wait_for()

        def poster_loaded(item_id):
            deadline = monotonic() + 25
            while not any(item_id.lower() in url for url in images):
                if monotonic() > deadline:
                    raise AssertionError(f"No Web poster response for {item_id}")
                page.wait_for_timeout(200)

        series = viewer.items(parentId=channel)
        assert len(series) > 2 and len({entry["Id"] for entry in series}) == len(series)
        page.locator(".card:visible").filter(has_text=show).first.scroll_into_view_if_needed()
        sid = next(entry["Id"] for entry in series if entry["Name"] == show)
        poster_loaded(sid)
        info = viewer.api("/Items/" + sid)
        overview = info["Overview"]
        assert overview and "artwork via" not in overview
        assert not {"tvmaze", "tvdb"}.intersection(key.lower() for key in info.get("ProviderIds", {}))
        open_card(page, show)
        page.get_by_text(overview[:50], exact=False).first.wait_for()
        wait_until(lambda: len(viewer.items(parentId=sid)) > 1, 30)
        seasons = viewer.items(parentId=sid)
        assert len(seasons) > 1 and len({s["IndexNumber"] for s in seasons}) == len(seasons)
        child = min((s for s in seasons if s["IndexNumber"] > 0), key=lambda s: s["IndexNumber"])
        season = child["IndexNumber"]
        card = page.locator(".card:visible").filter(has=page.get_by_text(f"Season {season}", exact=True)).first
        card.scroll_into_view_if_needed()
        poster_loaded(child["Id"])
        poster = viewer.api(f"/Items/{sid}/Images/Primary")
        assert poster.startswith((b"\xff\xd8", b"\x89PNG"))
        assert poster == viewer.api(f'/Items/{child["Id"]}/Images/Primary')
        print(show, "Web PBS overview and matching season poster", len(poster), "bytes")
        card.click(position={"x": 22, "y": 30})
        wait_until(lambda: bool(viewer.items(parentId=child["Id"])), 30)
        episodes = viewer.items(parentId=child["Id"])
        episode = episodes[0]
        title = episode["Name"]
        print(show, len(seasons), "seasons. First numbered season has", len(episodes), "episodes.")
        try:
            page.wait_for_function("title => document.body.innerText.includes(title)", arg=title, timeout=8000)
        except PlaywrightTimeout:
            # The first season request can precede the asynchronous episode metadata update.
            page.reload()
            page.wait_for_function("title => document.body.innerText.includes(title)", arg=title, timeout=12000)
        assert viewer.api('/Items/' + episode["Id"])["Overview"]
        assert viewer.api(f'/Items/{episode["Id"]}/Images/Primary').startswith((b"\xff\xd8", b"\x89PNG"))
        print(show, "listed with description and thumbnail", title)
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
            form.locator("button[type=submit]:enabled").wait_for()
            assert not form.locator("#kidsShows span").count()
            form.get_by_text("Enable the PBS KIDS channel", exact=True).click()
            assert not form.locator("#kidsShows input:checked").count()
            form.get_by_role("button", name="Save and sync").click()
            form.get_by_role("status").filter(has_text="Saved. Check").wait_for()
            print("Waiting for catalog discovery through the settings page.")
            form.locator("#kidsShows").get_by_text("Wild Kratts", exact=True).wait_for(timeout=360000)
            names = form.locator("#kidsShows span").all_text_contents()
            assert len(names) > 2 and len(set(names)) == len(names)
            assert {"Wild Kratts", "Sesame Street", "Odd Squad"}.issubset(names)
            form.locator("#kidsFilter").fill("wild kra")
            assert form.locator("#kidsShows label:visible span").all_text_contents() == ["Wild Kratts"]
            form.locator("#kidsShows").get_by_text("Wild Kratts", exact=True).click()
            form.locator("#kidsFilter").fill("Sesame")
            assert form.locator('#kidsShows input:checked').count() == 1
            form.locator("#kidsFilter").fill("")
            form.locator("#kidsShows").get_by_text("Wild Kratts", exact=True).click()
            print(len(names), "series in Web. Search keeps checked choices.")
            page.close()
            assert admin.api(CONFIG)["EnableChannel"] and not admin.api(CONFIG)["OfflineSeries"]
            channel, = admin.items("/Channels")
            assert channel["Name"] == "PBS KIDS"
            print("Real series settings saved. Downloads off.")
            viewer = Client(base).login("viewer", passwords["viewer"])
            wait_until(lambda: next(t for t in admin.api("/ScheduledTasks")
                                    if t["Key"] == "PeabeeessKidsOffline")["State"] == "Idle", 180)
            assert sync_result(admin)["Status"] == "Completed", sync_result(admin).get("ErrorMessage")
            index = json.loads(docker("exec", server, "cat", "/config/data/peabeeess-kids/catalog.json"))
            ids, entries = verify_tree(viewer, channel["Id"], index)
            assert set(ids) == set(names)
            failures = []
            for show in ("Wild Kratts", "Sesame Street", "Odd Squad"):
                try:
                    watch(browser, base, passwords, viewer, channel["Id"], show)
                except Exception as exc:
                    print(show, type(exc).__name__, str(exc).partition("\n")[0][:150])
                    failures.append(show)
            browser.close()
            assert not failures, failures
            docker("restart", server)
            base = "http://" + docker("port", server, "8096/tcp")
            assert base.startswith("http://127.0.0.1:")
            healthy(base)
            viewer = Client(base).login("viewer", passwords["viewer"])
            assert verify_tree(viewer, channel["Id"], index) == (ids, entries)
            print("Series and episode IDs survived restart.")
    finally:
        docker("stop", server)


if __name__ == "__main__":
    main()
