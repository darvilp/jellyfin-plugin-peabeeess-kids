"""Make synthetic media for a disposable channel and equivalent ordinary TV library."""
from pathlib import Path
import hashlib
import shutil
import subprocess


def ffmpeg(*args):
    subprocess.run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-nostdin", "-y", *args], check=True)


def generate(directory: Path):
    fixtures = directory / "fixtures"
    fixtures.mkdir()
    for key, title, color in [
        ("channel", "PBS KIDS  /  TEST", "162946"),
        ("orbit", "Orbit Workshop", "41367c"),
        ("reef", "Reef Rangers", "006664"),
    ]:
        ffmpeg("-f", "lavfi", "-i", f"color=c=0x{color}:s=640x360",
               "-vf", f"drawtext=fontfile=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf:text='{title}':fontsize=46:fontcolor=white:x=(w-tw)/2:y=(h-th)/2",
               "-frames:v", "1", fixtures / f"{key}.png")

    control = directory / "tv" / "Control Workshop" / "Season 01"
    control.mkdir(parents=True)
    for number, title in enumerate(["Many Moons", "Counting Rings"], 1):
        movie = control / f"Control Workshop - S01E0{number} - {title}.mp4"
        # Long enough to trigger Jellyfin's default resume rules. Frame counter shows motion.
        ffmpeg("-f", "lavfi", "-i", "color=c=0x162946:s=480x270:r=12",
               "-f", "lavfi", "-i", f"sine=frequency={220 * number}:sample_rate=48000",
               "-t", "360", "-vf", f"drawtext=fontfile=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf:text='Fixture {number}    frame %{{n}}':"
               "fontsize=26:fontcolor=white:x=(w-tw)/2:y=(h-th)/2",
               "-c:v", "libx264", "-preset", "veryfast", "-g", "72", "-sc_threshold", "0",
               "-c:a", "aac", "-af", "volume=0.03", "-ac", "2", "-b:a", "48k", movie)
        playlist = fixtures / f"video{number}.m3u8"
        ffmpeg("-i", movie, "-c", "copy", "-f", "hls", "-hls_time", "6", "-hls_playlist_type",
               "vod", "-hls_segment_filename", fixtures / f"video{number}-%03d.ts", playlist)
        for episode in [("orbit-moons", "reef-tide"), ("orbit-rings", "reef-kelp")][number - 1]:
            (fixtures / f"peabeeess-{episode}.mp4").hardlink_to(movie)
            (fixtures / f"peabeeess-{episode}.sha256").write_text(hashlib.sha256(movie.read_bytes()).hexdigest())
            shutil.copyfile(playlist, fixtures / f"peabeeess-{episode}-v1.m3u8")
