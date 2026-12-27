"""Exercise an isolated Jellyfin server. No existing instance or user credentials required."""
import json
from pathlib import Path
import secrets
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode, urljoin
from urllib.request import Request, urlopen

from fixtures import generate


class Client:
    def __init__(self, base):
        self.base = base
        self.auth = (f'MediaBrowser Client="Kids smoke", Device="Test", '
                     f'DeviceId="{secrets.token_hex(8)}", Version="1.0"')

    def api(self, path, body=None, *, method=None, **params):
        headers = {"Authorization": self.auth, "Content-Type": "application/json",
                   "Accept": 'application/json; Profile="PascalCase"'}
        data = json.dumps(body).encode() if body is not None else None
        url = self.base + path + ("?" + urlencode(params) if params else "")
        with urlopen(Request(url, data=data, headers=headers, method=method), timeout=30) as response:
            raw = response.read()
            if response.headers.get_content_type() == "application/json":
                return json.loads(raw)
            return raw

    def login(self, name, password):
        result = self.api("/Users/AuthenticateByName", {"Username": name, "Pw": password})
        self.auth += f', Token="{result["AccessToken"]}"'
        self.user = result["User"]
        return self

    def items(self, path="/Items", **params):
        return self.api(path, **params)["Items"]


def setup(base, passwords):
    password = passwords["setup"]
    admin = Client(base)
    assert admin.api("/System/Info/Public")["Version"] == "12.4.0"
    admin.api("/Startup/User")
    admin.api("/Startup/User", {"Name": "setup", "Password": password})
    admin.api("/Startup/Complete", {})
    admin.login("setup", password)
    assert any(p["Name"] == "Peabeeess Kids" and p["Status"] == "Active" for p in admin.api("/Plugins"))
    admin.api("/Library/VirtualFolders", {"LibraryOptions": {
        "EnableRealtimeMonitor": False,
        "TypeOptions": [{"Type": kind, "MetadataFetchers": [], "ImageFetchers": []}
                        for kind in ["Series", "Season", "Episode"]]
    }}, name="Control TV", collectionType="tvshows", paths="/tv", refreshLibrary="true")
    channel, = admin.items("/Channels")
    for name in ["viewer", "restricted"]:
        user = admin.api("/Users/New", {"Name": name, "Password": passwords[name]})
        policy = user["Policy"]
        policy.update(EnableAllChannels=False, EnabledChannels=[channel["Id"]] if name == "viewer" else [])
        admin.api(f'/Users/{user["Id"]}/Policy', policy)
    return channel["Id"]


def ids(items):
    return {item["Id"] for item in items}


def wait_until(check, seconds=60):
    start = time.monotonic()
    while time.monotonic() - start < seconds:
        if check():
            return
        time.sleep(1)
    raise AssertionError(f"Timed out waiting for {check.__name__}")


def healthy(base):
    def ready():
        try:
            with urlopen(base + "/health", timeout=3) as response:
                return response.read() == b"Healthy"
        except (URLError, OSError):
            return False
    wait_until(ready, 100)


def tree(client, channel):
    shows = client.items("/Items", parentId=channel)
    assert {show["Name"] for show in shows} == {"Orbit Workshop", "Reef Rangers"}
    result = {"tile": channel}
    for show in shows:
        assert show["Type"] == "Series"
        sid = result[show["Name"]] = show["Id"]
        seasons = client.items(f"/Shows/{sid}/Seasons")
        expected = [1, 2] if show["Name"] == "Reef Rangers" else [1]
        assert sorted(s["IndexNumber"] for s in seasons) == expected
        for season in seasons:
            assert season["Type"] == "Season"
            season_id = result[show["Name"] + " S" + str(season["IndexNumber"])] = season["Id"]
            # Metadata refresh links a newly created season to its series asynchronously.
            def season_ready():
                return client.api("/Items/" + season_id).get("SeriesId") == sid

            wait_until(season_ready)
            episodes = client.items(f"/Shows/{sid}/Episodes", seasonId=season_id)
            if len(episodes) != 2:
                print("Waiting for episodes of", show["Name"], "after initial count", len(episodes))
                wait_until(lambda: len(client.items(f"/Shows/{sid}/Episodes", seasonId=season_id)) == 2)
                episodes = client.items(f"/Shows/{sid}/Episodes", seasonId=season_id)
            for episode in episodes:
                assert episode["Type"] == "Episode" and episode["RunTimeTicks"] == 3_600_000_000
                result[episode["Name"]] = episode["Id"]
            wait_until(lambda: ids(client.items(f"/Channels/{channel}/Items", folderId=season_id)) == ids(episodes))
            print(show["Name"], [e["Name"] for e in episodes])
    assert len(set(result.values())) == len(result) == 12
    return result


def require_denied(client, path, body=None, **params):
    try:
        client.api(path, body, **params)
    except HTTPError as exc:
        assert exc.code in (401, 403, 404)
        return exc.code
    raise AssertionError("Expected denial for " + path)


def visibility(viewer, restricted, channel, catalog, control):
    for user in (viewer, restricted):
        assert not user.user["Policy"]["IsAdministrator"]
        for path in ["/Channels", "/UserViews"]:
            assert (channel in ids(user.items(path))) == (user is viewer)
        matches = user.items(recursive="true", searchTerm="Many Moons")
        assert control in ids(matches)
        assert (catalog["Many Moons"] in ids(matches)) == (user is viewer)
        hints = user.api("/Search/Hints", searchTerm="Many Moons")["SearchHints"]
        assert (catalog["Many Moons"] in ids(hints)) == (user is viewer)
    episode = catalog["Many Moons"]
    print("Restricted browse, item and playback responses:",
          require_denied(restricted, "/Items", parentId=channel),
          require_denied(restricted, "/Items/" + episode),
          require_denied(restricted, f"/Items/{episode}/PlaybackInfo", {}))
    print("Restricted channel-specific listing response:",
          require_denied(restricted, f"/Channels/{channel}/Items"))
    for user in (viewer, restricted):
        assert user.api(f"/Items/{control}/PlaybackInfo", {})["MediaSources"]
        assert user.api(f"/Videos/{control}/stream", static="true")[4:8] == b"ftyp"
    for item in [channel, catalog["Orbit Workshop"], catalog["Orbit Workshop S1"], episode]:
        assert viewer.api(f"/Items/{item}/Images/Primary").startswith(b"\x89PNG")


def user_state(client, catalog, control):
    first = [catalog["High Tide"], control[0]["Id"]]
    for item in first:
        assert client.api(f"/UserFavoriteItems/{item}", {})["IsFavorite"]
        state = dict(ItemId=item, MediaSourceId=item, PositionTicks=1_200_000_000, CanSeek=True)
        for action in ("", "/Progress", "/Stopped"):
            client.api("/Sessions/Playing" + action, state)
        assert client.api(f"/Items/{item}")["UserData"]["PlaybackPositionTicks"] == state["PositionTicks"]
    assert set(first) <= ids(client.items(recursive="true", filters="IsFavorite"))
    assert set(first) <= ids(client.items("/UserItems/Resume", mediaTypes="Video"))
    for item in first:
        assert client.api(f"/UserPlayedItems/{item}", {})["Played"]
    assert not set(first) & ids(client.items("/UserItems/Resume", mediaTypes="Video"))
    global_next = ids(client.items("/Shows/NextUp"))
    assert control[1]["Id"] in global_next
    assert catalog["Kelp Forest (ASL)"] in ids(client.items("/Shows/NextUp", seriesId=catalog["Reef Rangers"]))
    print("Favorites, 120s resume, completed and per-series Next Up passed.")
    print("Global Next Up included the control. Channel included:", catalog["Kelp Forest (ASL)"] in global_next)


def source(client, item):
    profile = {"MaxStreamingBitrate": 2000000, "TranscodingProfiles": [{
        "Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac",
        "Protocol": "hls", "Context": "Streaming", "MinSegments": 1, "SegmentLength": 6
    }]}
    return client.api(f"/Items/{item}/PlaybackInfo", {"DeviceProfile": profile})["MediaSources"]


def decode(client, item, variant):
    media, = source(client, item)
    assert media["Id"] == item and media["Path"].endswith(f"-{variant}.m3u8")
    url = media["TranscodingUrl"]
    for _ in range(2):
        manifest = client.api(url).decode()
        assert manifest.startswith("#EXTM3U")
        url = urljoin(url, next(line for line in manifest.splitlines() if line and not line.startswith("#")))
    segment = client.api(url)
    subprocess.run(["ffmpeg", "-v", "error", "-xerror", "-i", "pipe:0", "-map", "0:v:0",
                    "-map", "0:a:0", "-t", "2", "-f", "null", "-"], input=segment, check=True)
    print(f"Decoded {variant} HLS audio and video through Jellyfin.")


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


def exercise(base, server, directory, web, manual, offline):
    healthy(base)
    passwords = {name: secrets.token_urlsafe(18) for name in ("setup", "viewer", "restricted")}
    channel = setup(base, passwords)
    viewer = Client(base).login("viewer", passwords["viewer"])
    restricted = Client(base).login("restricted", passwords["restricted"])
    print("Cold search for Orbit Workshop:", len(viewer.items(recursive="true", searchTerm="Orbit Workshop")))
    admin = Client(base).login("setup", passwords["setup"])
    admin.api("/Library/Refresh", {})

    # The scan creates control items before assigning their episode numbers.
    def controls():
        rows = viewer.items(recursive="true", includeItemTypes="Episode", searchTerm="Control Workshop")
        return sorted((row for row in rows if row.get("RunTimeTicks") and row.get("IndexNumber")),
                      key=lambda row: row["IndexNumber"])

    wait_until(lambda: [e["IndexNumber"] for e in controls()] == [1, 2])
    control = controls()
    if manual:
        print("Open", base + "/web/")
        for name in ("setup", "viewer", "restricted"):
            print(name, passwords[name])
        input("Press Enter to stop and remove this disposable server. ")
        return
    if offline:
        from offline import check_offline
        check_offline(base, server, directory, passwords, channel)
        return
    if web:
        from web import check_web
        check_web(base, passwords)
    catalog = tree(viewer, channel)
    print("Channel, two series, three seasons and six episodes indexed.")
    visibility(viewer, restricted, channel, catalog, control[0]["Id"])
    user_state(viewer, catalog, control)

    episode = catalog["Many Moons"]
    missing = catalog["High Tide"]
    decode(viewer, episode, "v1")
    assert source(viewer, missing)
    fixtures = directory / "fixtures"
    (fixtures / "peabeeess-orbit-moons-v1.m3u8").rename(fixtures / "peabeeess-orbit-moons-v2.m3u8")
    (fixtures / "peabeeess-reef-tide-v1.m3u8").unlink()
    assert source(viewer, episode)[0]["Path"].endswith("-v1.m3u8")
    assert source(viewer, missing)[0]["Path"].endswith("-v1.m3u8")
    print("Both stale sources still advertised immediately after rotation and removal.")
    docker("restart", server)
    healthy(base)
    viewer = Client(base).login("viewer", passwords["viewer"])
    assert tree(viewer, viewer.items("/Channels")[0]["Id"]) == catalog
    assert viewer.api(f"/Items/{missing}")["UserData"]["IsFavorite"]
    decode(viewer, episode, "v2")
    assert not source(viewer, missing)
    print("Restart preserved IDs and favorite. Missing episode still listed, no playable source.")


def main(web, manual, offline=False):
    root = Path(__file__).resolve().parents[1]
    dll = root / "tests/Local/bin/Release/net10.0/PeabeeessKids.Local.dll"
    if not dll.exists():
        raise SystemExit("Build first with dotnet build tests/Local -c Release")
    with tempfile.TemporaryDirectory(dir=root.parent) as work:
        directory = Path(work)
        print("Generating local test media...")
        generate(directory)
        assets = f"{directory}/fixtures:/fixtures:ro"
        downloads = directory / "downloads"
        (downloads / "Kids Media").mkdir(parents=True)
        # Share one network namespace. Only Jellyfin is published, on host loopback.
        origin = docker("run", "-d", "--rm", "-p", "127.0.0.1::8096", "-v", assets,
                        "python:3.13-alpine", "python", "-m", "http.server", "8088",
                        "--bind", "127.0.0.1", "--directory", "/fixtures")
        try:
            address = docker("port", origin, "8096/tcp")
            assert address.startswith("127.0.0.1:")
            server = docker("run", "-d", "--rm", "--network", "container:" + origin,
                            "-v", assets, "-v", f"{directory}/tv:/tv:ro", "-v", f"{downloads}:/downloads",
                            "-v", f"{dll}:/config/plugins/Kids/{dll.name}:ro", "jellyfin/jellyfin:12.4")
            try:
                exercise("http://" + address, server, directory, web, manual, offline)
            finally:
                docker("stop", server)
        finally:
            docker("stop", origin)


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--web", action="store_true", help="Also exercise Jellyfin Web in headless Chromium")
    mode.add_argument("--offline", action="store_true", help="Test saving a fixture series and playing it offline")
    mode.add_argument("--manual", action="store_true", help="Wait for manual testing on loopback")
    main(**vars(parser.parse_args()))
