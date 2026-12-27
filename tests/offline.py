"""Check shared favorites, retention, manual selection and offline playback through Jellyfin Web."""
from hashlib import sha256
from secrets import token_urlsafe
from shutil import which

from playwright.sync_api import sync_playwright

from smoke import Client, docker, healthy, ids, require_denied, source, tree, wait_until
from web import open_card, sign_in


CONFIG = "/Plugins/c10c8181-0f53-41c4-b3c6-1e6dc1edb760/Configuration"
ROOT = "/config/data/peabeeess-kids/offline"
CUSTOM = "/downloads/Kids Media"


def configure(browser, base, passwords, enabled, previous="", folder="", enroll=False, keep=False):
    page = sign_in(browser, base, "setup", passwords)
    form = page.locator("#kidsOffline")
    try:
        page.goto(base + "/web/#/dashboard/plugins")
        page.locator('a[href*="/dashboard/plugins/"][href*="Peabeeess"]').first.click(timeout=25000)
        page.locator('a:visible[href*="configurationpage?name="]').filter(has_text="Settings").first.click(timeout=15000)
        form.wait_for(timeout=15000)
        save = form.get_by_role("button", name="Save and sync")
        form.locator("button[type=submit]:enabled").wait_for(timeout=15000)
        field = form.locator("#kidsFolder")
        assert field.input_value() == previous
        assert field.get_attribute("placeholder") == ROOT
        if folder == CUSTOM and not previous:
            field.fill("relative/path")
            save.click()
            form.get_by_role("status").filter(has_text="Could not save").wait_for(timeout=15000)
            field.fill(CUSTOM)
            form.get_by_role("button", name="Browse").click()
            picker = page.locator("#txtDirectoryPickerPath:visible")
            picker.wait_for()
            assert picker.input_value() == CUSTOM
            picker.press("Enter")
            picker.wait_for(state="hidden")
        else:
            field.fill(folder)
        assert not form.locator("input[value=reef]").is_checked()
        retention = form.locator("#kidsKeepAfterExpiry")
        if enroll:
            assert not retention.is_checked()
        if retention.is_checked() != keep:
            form.get_by_text("Keep downloads after they expire or leave the catalog", exact=True).click()
        assert retention.is_checked() == keep
        profiles = form.locator("#kidsFavoriteUsers")
        if enroll:
            assert profiles.locator("input:checked").count() == 0
            for name in ("viewer", "family"):
                profiles.get_by_text(name, exact=True).click()
        assert set(profiles.locator("label:has(input:checked) span").all_text_contents()) == {"viewer", "family"}
        if form.locator("input[value=orbit]").is_checked() != enabled:
            form.get_by_text("Orbit Workshop", exact=True).click(timeout=5000)
        assert form.locator("input[value=orbit]").is_checked() == enabled
        save.click(timeout=5000)
        form.get_by_role("status").filter(has_text="Saved. Check").wait_for(timeout=15000)
    except Exception:
        print(page.url.split('?')[0], page.locator('body').inner_text()[-580:])
        raise
    finally:
        page.close()
    print("Settings saved with two opted-in profiles. Manual selection:", enabled)


def sync_result(admin):
    task, = [task for task in admin.api("/ScheduledTasks") if task["Key"] == "PeabeeessKidsOffline"]
    return task.get("LastExecutionResult") or {}


def check_sync(admin, action):
    previous = sync_result(admin).get("EndTimeUtc")
    action()
    wait_until(lambda: sync_result(admin).get("EndTimeUtc") != previous, 30)
    result = sync_result(admin)
    assert result["Status"] == "Completed", result.get("LongErrorMessage")


def check_storage(browser, base, passwords, admin, viewer, server):
    from install import settings
    page = sign_in(browser, base, "setup", passwords)
    page.goto(base + "/web/#/dashboard/plugins")
    form = settings(page)
    maximum, reserve = form.locator("#kidsMaximum"), form.locator("#kidsReserve")
    assert maximum.input_value() == "20" and reserve.input_value() == "2"
    assert form.get_by_label("Maximum cache size (GB)").is_visible()
    assert form.get_by_label("Minimum free space (GB)").is_visible()
    assert form.locator("#kidsCount").inner_text() == "0 downloaded episodes"
    require_denied(viewer, CONFIG)
    orbit = form.locator("input[value=orbit]")

    def save(cap, floor, problem=None):
        maximum.fill(str(cap / 1024))
        reserve.fill(str(floor / 1024))
        before = sync_result(admin).get("EndTimeUtc")
        form.get_by_role("button", name="Save and sync").click()
        wait_until(lambda: sync_result(admin).get("EndTimeUtc") != before, 30)
        result = sync_result(admin)
        assert result["Status"] == ("Failed" if problem else "Completed"), result.get("ErrorMessage")
        config = admin.api(CONFIG)
        assert (config["MaximumCacheMiB"], config["MinimumFreeMiB"]) == (cap, floor)
        form.locator("#kidsRefresh").click()
        if problem:
            assert problem in config["Downloads"]["LastError"]
            form.locator("#kidsWarning").filter(has_text=problem).wait_for()
        return config["Downloads"]

    save(0, 0)
    assert maximum.input_value() == "0" and reserve.input_value() == "0"
    save(8705, 511)
    page.reload()
    form.locator("button[type=submit]:enabled").wait_for()
    assert (maximum.input_value(), reserve.input_value()) == ("8.501", "0.499")
    check_sync(admin, lambda: form.get_by_role("button", name="Save and sync").click())
    config = admin.api(CONFIG)
    assert (config["MaximumCacheMiB"], config["MinimumFreeMiB"]) == (8705, 511)
    orbit.check()
    assert save(1, 128, "Cache limit")["UsedBytes"] == 0
    assert save(32, 2147483647, "Free-space reserve")["UsedBytes"] == 0
    assert not docker("exec", server, "ls", ROOT)
    downloaded = save(32, 128)
    assert len(downloaded["Episodes"]) == 2 and not downloaded.get("LastError")
    assert downloaded["UsedBytes"] > sum(e["Bytes"] for e in downloaded["Episodes"])
    form.locator("#kidsCount").filter(has_text="2 downloaded episodes").click()
    form.locator("#kidsEpisodes").get_by_text("Many Moons", exact=False).wait_for()
    form.get_by_text("Keep downloads after they expire or leave the catalog", exact=True).click()
    assert save(1, 128)["UsedBytes"] == downloaded["UsedBytes"]
    form.locator("#kidsWarning").filter(has_text="Cache limit").wait_for()
    assert admin.api(CONFIG)["KeepAfterExpiry"]
    orbit.uncheck()
    form.get_by_text("Keep downloads after they expire or leave the catalog", exact=True).click()
    assert save(20480, 2048)["UsedBytes"] == 0
    page.close()
    print("Web storage limits paused safely, reported errors, resumed and preserved retained files above the cap.")


def check_asl(browser, base, passwords, admin, viewer, server, catalog, saved):
    # One series has a mix of editions. The other is saved solely by a favorite
    # and has no signed episodes, so the entire series disappears in Only mode.
    from install import settings
    page = sign_in(browser, base, "setup", passwords)
    page.goto(base + "/web/#/dashboard/plugins")
    form = settings(page)
    assert form.get_by_role("radio", name="All", exact=True).is_checked()
    # A season and an episode favorite are hidden in Only mode and must
    # survive a second sync when Jellyfin detaches their user data.
    season_fav = "/UserFavoriteItems/" + catalog["Reef Rangers S2"]
    episode_fav = "/UserFavoriteItems/" + catalog["High Tide"]
    check_sync(admin, lambda: viewer.api(season_fav, {}))
    check_sync(admin, lambda: viewer.api(episode_fav, {}))
    form.locator("input[value=reef]").check()

    def switch(mode):
        form.get_by_role("radio", name=mode, exact=True).check()
        check_sync(admin, lambda: form.get_by_role("button", name="Save and sync").click())
        assert admin.api(CONFIG)["AslEpisodes"] == mode

    season = catalog["Reef Rangers S1"]
    signed = catalog["Kelp Forest (ASL)"]
    standard = catalog["High Tide"]
    switch("Only")
    assert [e["Id"] for e in viewer.items(parentId=season)] == [signed]
    assert [s["Name"] for s in viewer.items(parentId=catalog["tile"])] == ["Reef Rangers"]
    assert source(viewer, signed)[0]["Protocol"] == "File"
    require_denied(viewer, f"/Items/{standard}/PlaybackInfo", {})
    form.locator("input[value=reef]").uncheck()
    switch("Only")  # Re-read favorites after Jellyfin detached all three hidden levels.
    stored = set(docker("exec", server, "ls", ROOT).splitlines())
    assert saved <= stored
    assert {f for f in stored - saved if f.endswith(".mp4")} == {
        "peabeeess-reef-tide.mp4", "peabeeess-reef-cove.mp4", "peabeeess-reef-open.mp4"
    }, stored

    form.locator("input[value=reef]").check()
    switch("None")
    assert [e["Id"] for e in viewer.items(parentId=season)] == [standard]
    assert not viewer.items(recursive="true", searchTerm="Kelp Forest")
    assert source(viewer, standard)[0]["Protocol"] == "File"
    require_denied(viewer, f"/Items/{signed}/PlaybackInfo", {})
    require_denied(viewer, f"/Videos/{signed}/stream", static="true", mediaSourceId=signed)
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == stored

    form.locator("input[value=reef]").uncheck()
    switch("All")
    page.close()
    expected = {catalog["High Tide"], catalog["Reef Rangers S2"]}
    assert ids(viewer.items(recursive="true", filters="IsFavorite", includeItemTypes="Season,Episode")) == expected
    assert tree(viewer, catalog["tile"]) == catalog
    docker("restart", server)
    healthy(base)
    admin = Client(base).login("setup", passwords["setup"])
    viewer = Client(base).login("viewer", passwords["viewer"])
    options = admin.api(CONFIG)
    check_sync(admin, lambda: admin.api(CONFIG, options))
    for item in expected:
        assert viewer.api("/Items/" + item)["UserData"]["IsFavorite"]
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == stored
    check_sync(admin, lambda: viewer.api(season_fav, method="DELETE"))
    assert {e["Title"] for e in admin.api(CONFIG)["Downloads"]["Episodes"]} == {
        "High Tide", "Many Moons", "Counting Rings"
    }
    check_sync(admin, lambda: viewer.api(episode_fav, method="DELETE"))
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
    print("ASL modes filtered folders, search, playback and new downloads. Hidden favorites survived restart.")
    return admin, viewer


def check_favorites(browser, base, passwords, admin, viewer, server, catalog, saved):
    passwords["family"] = token_urlsafe(18)
    admin.api("/Users/New", {"Name": "family", "Password": passwords["family"]})
    family = Client(base).login("family", passwords["family"])
    assert not family.user["Policy"]["IsAdministrator"]
    orbit = "/UserFavoriteItems/" + catalog["Orbit Workshop"]
    reef = "/UserFavoriteItems/" + catalog["Reef Rangers"]
    assert not admin.api(CONFIG)["FavoriteUserIds"]
    tide = "/UserFavoriteItems/" + catalog["High Tide"]
    season = "/UserFavoriteItems/" + catalog["Reef Rangers S1"]

    def videos():
        return {e["Title"] for e in admin.api(CONFIG)["Downloads"]["Episodes"]}

    def original_file():
        return docker("exec", server, "stat", "-c", "%i %Y", ROOT + "/peabeeess-reef-tide.mp4")

    # Pre-existing hearts are picked up only for profiles selected by the admin.
    admin.api(orbit, {})
    viewer.api(tide, {})
    check_sync(admin, lambda: configure(browser, base, passwords, False, enroll=True))
    assert not admin.api(CONFIG)["OfflineSeries"]
    assert videos() == {"High Tide"}
    assert source(viewer, catalog["High Tide"])[0]["Protocol"] == "File"
    assert source(viewer, catalog["Kelp Forest (ASL)"])[0]["Protocol"] == "Http"
    assert source(viewer, catalog["Many Moons"])[0]["Protocol"] == "Http"
    check_sync(admin, lambda: viewer.api(tide, method="DELETE"))
    assert not videos()

    def heart_on(name):
        page = sign_in(browser, base, "viewer", passwords)
        page.goto(base + "/web/#/details?id=" + catalog[name])
        check_sync(admin, page.locator("button.btnUserRating:visible").first.click)
        assert viewer.api("/Items/" + catalog[name])["UserData"]["IsFavorite"]
        page.close()

    heart_on("High Tide")
    assert videos() == {"High Tide"}
    original = original_file()
    heart_on("Reef Rangers S1")
    first_season = {"High Tide", "Kelp Forest (ASL)"}
    assert videos() == first_season
    check_sync(admin, lambda: family.api(reef, {}))
    assert videos() == first_season | {"Coral Cove", "Open Water"}
    check_sync(admin, lambda: family.api(reef, method="DELETE"))
    assert videos() == first_season
    check_sync(admin, lambda: viewer.api(season, method="DELETE"))
    assert videos() == {"High Tide"} and original_file() == original
    check_sync(admin, lambda: family.api(tide, {}))
    check_sync(admin, lambda: viewer.api(tide, method="DELETE"))
    assert videos() == {"High Tide"} and original_file() == original
    check_sync(admin, lambda: family.api(tide, method="DELETE"))
    assert not videos()
    print("Web episode and season hearts, series overlap, file reuse and last-request cleanup passed.")

    page = sign_in(browser, base, "viewer", passwords)
    open_card(page, "PBS KIDS")
    open_card(page, "Orbit Workshop")
    page.get_by_text("Season 1", exact=True).first.wait_for()
    heart = page.locator("button.btnUserRating:visible").first
    check_sync(admin, heart.click)
    assert viewer.api("/Items/" + catalog["Orbit Workshop"])["UserData"]["IsFavorite"]
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
    assert source(viewer, catalog["Many Moons"])[0]["Protocol"] == "File"
    print("Web series heart queued a download. Unenrolled favorites ignored.")
    check_sync(admin, lambda: family.api(orbit, {}))
    check_sync(admin, heart.click)
    assert not viewer.api("/Items/" + catalog["Orbit Workshop"])["UserData"]["IsFavorite"]
    page.close()
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
    print("Second profile kept the shared files after the first removed its heart.")

    options = admin.api(CONFIG)
    check_sync(admin, lambda: admin.api(CONFIG, {**options, "KeepAfterExpiry": True}))
    check_sync(admin, lambda: family.api(reef, {}))
    check_sync(admin, lambda: viewer.api(tide, {}))
    assert len(videos()) == 6
    check_sync(admin, lambda: family.api(reef, method="DELETE"))
    assert videos() == {"High Tide", "Many Moons", "Counting Rings"}
    check_sync(admin, lambda: viewer.api(tide, method="DELETE"))
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
    print("Retention kept only requested episodes after the series heart was removed.")
    check_sync(admin, lambda: admin.api(CONFIG, options))

    settings = admin.api(CONFIG)
    def save_profiles(*profiles):
        selected = [profile.user["Id"] for profile in profiles]
        check_sync(admin, lambda: admin.api(CONFIG, {**settings, "FavoriteUserIds": selected}))

    save_profiles(viewer)
    assert not docker("exec", server, "ls", ROOT)
    assert family.api("/Items/" + catalog["Orbit Workshop"])["UserData"]["IsFavorite"]
    save_profiles(viewer, family)
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
    print("Opt-out released the cache without changing the heart. Opt-in picked up the existing favorite.")

    policy = family.user["Policy"]
    policy_url = "/Users/" + family.user["Id"] + "/Policy"
    admin.api(policy_url, {**policy, "EnableAllChannels": False, "EnabledChannels": []})
    save_profiles(viewer, family)
    assert not docker("exec", server, "ls", ROOT)
    admin.api(policy_url, policy)
    save_profiles(viewer, family)
    assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
    print("Revoked channel access excluded the saved favorite until access was restored.")


def check_offline(base, server, directory, passwords, channel):
    admin = Client(base).login("setup", passwords["setup"])
    viewer = Client(base).login("viewer", passwords["viewer"])
    require_denied(viewer, CONFIG, {"EnableChannel": True, "OfflineSeries": ["orbit"], "OfflineFolder": CUSTOM,
                                    "FavoriteUserIds": [viewer.user["Id"]], "KeepAfterExpiry": True})
    assert not admin.api(CONFIG)["KeepAfterExpiry"]
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=which("chromium"))
        saved = {f"peabeeess-orbit-{name}{suffix}" for name in ("moons", "rings")
                 for suffix in (".mp4", ".json", "-poster.png", "-thumb.png")}
        image = (directory / "fixtures/orbit.png").read_bytes()
        catalog = tree(viewer, channel)
        check_storage(browser, base, passwords, admin, viewer, server)
        check_favorites(browser, base, passwords, admin, viewer, server, catalog, saved)
        admin, viewer = check_asl(browser, base, passwords, admin, viewer, server, catalog, saved)
        assert source(viewer, catalog["Many Moons"])[0]["Path"].startswith(ROOT + "/")
        original = {f.name: sha256(f.read_bytes()).digest()
                    for f in (directory / "fixtures").glob("peabeeess-orbit-*.mp4")}
        # Only remove generated data in this disposable test. Control TV is independent.
        for media in (directory / "fixtures").iterdir():
            if media.suffix in {".m3u8", ".mp4", ".ts"}:
                media.unlink()
        (directory / "fixtures/orbit.png").unlink()
        (directory / "fixtures/orbit.unlisted").touch()
        # Simulate one elapsed listing and one early catalog removal, without changing the clock.
        metadata = "peabeeess-orbit-moons.json"
        past = "2000-01-01T00:00:00Z"
        docker("exec", server, "sed", "-i", f's/"Expires":"[^"]*"/"Expires":"{past}"/', f"{ROOT}/{metadata}")
        assert past in docker("exec", server, "cat", f"{ROOT}/{metadata}")
        print("One copy expired, both unlisted, origin media removed. Enabling retention and moving downloads...")
        check_sync(admin, lambda: configure(browser, base, passwords, False, folder=CUSTOM, keep=True))
        wait_until(lambda: admin.api(CONFIG)["ActiveOfflineFolder"] == CUSTOM, 45)
        folder = directory / "downloads/Kids Media"
        wait_until(lambda: not docker("exec", server, "ls", ROOT), 15)
        assert {f.name for f in folder.iterdir()} == saved | {".peabeeess-kids-storage"}
        assert past in (folder / metadata).read_text()
        assert {f.name: sha256(f.read_bytes()).digest() for f in folder.glob("*.mp4")} == original
        assert source(viewer, catalog["Many Moons"])[0]["Path"].startswith(CUSTOM + "/")
        print("Both files matched and playback uses the new mount immediately. Restarting...")
        docker("restart", server)
        healthy(base)
        viewer = Client(base).login("viewer", passwords["viewer"])
        admin = Client(base).login("setup", passwords["setup"])
        assert admin.api(CONFIG)["OfflineFolder"] == CUSTOM
        assert admin.api(CONFIG)["ActiveOfflineFolder"] == CUSTOM
        assert admin.api(CONFIG)["KeepAfterExpiry"]
        assert len(admin.api(CONFIG)["FavoriteUserIds"]) == 2 and not admin.api(CONFIG)["OfflineSeries"]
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
            assert media["Protocol"] == "File" and media["Path"].startswith(CUSTOM + "/")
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
        configure(browser, base, passwords, True, previous=CUSTOM, folder="", keep=True)
        wait_until(lambda: admin.api(CONFIG)["ActiveOfflineFolder"] == ROOT, 45)
        wait_until(lambda: not list(folder.glob("peabeeess-*")))
        assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
        assert source(viewer, catalog["Many Moons"])[0]["Path"].startswith(ROOT + "/")
        print("Clearing the folder moved files back to the server default.")
        family = Client(base).login("family", passwords["family"])
        check_sync(admin, lambda: family.api("/UserFavoriteItems/" + catalog["Orbit Workshop"], method="DELETE"))
        assert set(docker("exec", server, "ls", ROOT).splitlines()) == saved
        print("Manual selection retained the series after the last opted-in user unfavorited it.")
        check_sync(admin, lambda: configure(browser, base, passwords, True, keep=False))
        wait_until(lambda: not docker("exec", server, "ls", ROOT), 15)
        assert admin.api(CONFIG)["OfflineSeries"] == ["orbit"]
        assert not source(viewer, catalog["Many Moons"]) and not source(viewer, catalog["Counting Rings"])
        print("Turning retention off removed expired and unlisted files while the series was still selected.")
        browser.close()
