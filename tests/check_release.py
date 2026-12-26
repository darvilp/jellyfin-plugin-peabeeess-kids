"""Check the same production publish and archive that the release workflow uses."""
from pathlib import Path
import subprocess
import sys
import tempfile

root = Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory() as folder:
    subprocess.run([sys.executable, str(root / "tools/package_plugin.py"), "1.0.0.0",
                    "--output", folder], check=True)
