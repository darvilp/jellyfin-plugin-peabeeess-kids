"""Optional end-to-end check using the Jellyfin Web bundled with the test server."""
from shutil import which
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright


def sign_in(browser, base, name, passwords, *, wait_for_control=True):
    page = browser.new_page(viewport={"width": 1360, "height": 880})
    page.set_default_timeout(60000)
    page.goto(base + "/web/")
    page.locator("#txtManualName").fill(name)
    page.locator("#txtManualPassword").fill(passwords[name])
    page.get_by_role("button", name="Sign In", exact=True).click()
    page.wait_for_url("**/home*")
    if wait_for_control:
        page.locator(".card:visible").filter(has_text="Control TV").first.wait_for()
    return page


def open_card(page, title):
    # Click artwork away from the Play button in the middle of the card.
    page.locator(".card:visible").filter(has_text=title).first.click(position={"x": 22, "y": 30})


def search(page, allowed):
    page.locator('a:visible[href*="/search"]').first.click()
    field = page.locator("#searchTextInput")
    field.fill("Workshop")
    field.press("Enter")
    page.get_by_text("Control Workshop", exact=True).first.wait_for()
    assert page.get_by_text("Orbit Workshop", exact=True).count() == int(allowed)


def check_web(base, passwords):
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        page = sign_in(browser, base, "viewer", passwords)
        open_card(page, "PBS KIDS")
        open_card(page, "Orbit Workshop")
        open_card(page, "Season 1")
        page.get_by_text("Counting Rings", exact=False).first.wait_for()
        assert "Many Moons" in page.locator("body").inner_text()
        print("Web: home tile to season and two episodes passed.")

        def playback(request):
            return urlsplit(request.url).path.lower().endswith("/playbackinfo")

        playing = "() => [...document.querySelectorAll('video')].some(v => !v.paused && v.currentTime > 1 && v.currentTime < 60)"
        with page.expect_request(playback) as first:
            page.locator('button:visible[title="Play"]').first.click()
        page.wait_for_function(playing)
        with page.expect_request(playback) as second:
            page.locator("video:visible").first.evaluate("v => v.currentTime = v.duration - 6")
        assert urlsplit(first.value.url).path != urlsplit(second.value.url).path
        page.wait_for_function(playing)
        print("Web: season Play, seek near end and automatic advance passed.")
        page.close()

        for name in ("viewer", "restricted"):
            page = sign_in(browser, base, name, passwords)
            if name == "restricted":
                assert "PBS KIDS" not in page.locator("body").inner_text()
            search(page, name == "viewer")
            page.close()
        print("Web: global search and restricted home passed.")
        browser.close()
