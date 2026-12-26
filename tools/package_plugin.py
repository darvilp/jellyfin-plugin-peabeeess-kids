"""Build one production-only Jellyfin release ZIP and its repository manifest."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
from xml.etree import ElementTree
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src/PeabeeessKids.csproj"
RELEASES = "https://github.com/darvilp/jellyfin-plugin-peabeeess-kids/releases"
PLUGIN_ID = "c10c8181-0f53-41c4-b3c6-1e6dc1edb760"
NAME = "Peabeeess Kids"
DLL = "PeabeeessKids.dll"
FORBIDDEN = ("Orbit Workshop", "Reef Rangers", "fixture", "synthetic", "127.0.0.1:8088",
             "peabeeess-orbit", "peabeeess-reef", "KeepOrbit", "KeepReef", "PeabeeessKids.Local",
             "tvmaze.com", "thetvdb.com")


def version_number(value):
    if not re.fullmatch(r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){3}", value):
        raise ValueError("Expected a four-part version such as 1.0.1.0")
    parts = tuple(map(int, value.split(".")))
    if max(parts) > 65534 or not any(parts):
        raise ValueError("Invalid assembly version")
    return parts


def check_contents(filename, data):
    lower = data.lower()
    for encoding in ("utf-8", "utf-16-le"):
        for marker in FORBIDDEN:
            if marker.lower().encode(encoding) in lower:
                raise ValueError(f"Unexpected marker {marker!r} in {filename}")


def build(version, output):
    version_number(version)
    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        raise ValueError(f"Choose an empty output directory: {output}")
    reference = ElementTree.parse(PROJECT).find(".//PackageReference[@Include='Jellyfin.Controller']")
    # Only advertise the exact, pinned Jellyfin API this project compiles against.
    abi = reference.attrib["Version"].removeprefix("[").removesuffix("]")
    if reference.attrib["Version"] != f"[{abi}]" or not re.fullmatch(r"\d+\.\d+\.\d+", abi):
        raise ValueError("Expected an exact Jellyfin.Controller version")
    with tempfile.TemporaryDirectory(dir=output.parent) as folder:
        subprocess.run(["dotnet", "publish", str(PROJECT), "-c", "Release", "--no-restore",
                        f"-p:Version={version}", f"-p:AssemblyVersion={version}", f"-p:FileVersion={version}",
                        "-p:DebugType=None", "-o", folder], check=True)
        for file in Path(folder).rglob("*"):
            if file.is_file():
                check_contents(file.name, file.read_bytes())
        assembly = (Path(folder) / DLL).read_bytes()

    archive = output / f"PeabeeessKids_{version}.zip"
    # Allowlist just the self-contained plugin assembly at the ZIP root.
    with ZipFile(archive, "x") as package:
        package.writestr(ZipInfo(DLL), assembly, compress_type=ZIP_DEFLATED)
    with ZipFile(archive) as package:
        if package.namelist() != [DLL] or package.read(DLL) != assembly:
            raise ValueError("Archive verification failed")
    # Jellyfin 12.4 checks MD5 over the final ZIP, not the extracted DLL.
    checksum = hashlib.md5(archive.read_bytes(), usedforsecurity=False).hexdigest()
    manifest = [{
        "guid": PLUGIN_ID, "name": NAME, "owner": "darvilp", "category": "General",
        "overview": "Browse PBS KIDS episodes by series and season.",
        "description": "Unofficial PBS KIDS channel with optional server downloads and per-user favorites.",
        "versions": [{
            "version": version, "targetAbi": abi, "checksum": checksum,
            "sourceUrl": f"{RELEASES}/download/v{version}/{archive.name}",
            "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"),
            "changelog": f"{RELEASES}/tag/v{version}"
        }]
    }]
    (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"Verified {archive.name} and manifest.json for Jellyfin {abi}. ZIP contains only {DLL}.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", help="Four-part plugin version, without a leading v")
    parser.add_argument("--output", type=Path, default=ROOT / "dist", help="Empty destination directory")
    args = parser.parse_args()
    try:
        build(args.version, args.output)
    except ValueError as error:
        parser.error(str(error))
