"""Publish to a fresh directory and fail if any local test marker or removed provider endpoint reaches the output."""
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]
markers = ["Orbit Workshop", "Reef Rangers", "fixture", "synthetic", "127.0.0.1:8088",
           "peabeeess-orbit", "peabeeess-reef", "KeepOrbit", "KeepReef", "PeabeeessKids.Local",
           "tvmaze.com", "thetvdb.com"]
with tempfile.TemporaryDirectory(dir=root.parent) as folder:
    subprocess.run(["dotnet", "publish", str(root / "src"), "-c", "Release", "--no-restore", "-o", folder], check=True)
    files = [path for path in Path(folder).rglob("*") if path.is_file()]
    assert (Path(folder) / "PeabeeessKids.dll").is_file()
    for path in files:
        data = path.read_bytes().lower()
        for marker in markers:
            for encoding in ("utf-8", "utf-16-le"):
                if marker.lower().encode(encoding) in data:
                    raise SystemExit(f"Unexpected marker {marker!r} in {path.name}")
    print("No fixture markers or third-party artwork endpoints in", ", ".join(path.name for path in files))
