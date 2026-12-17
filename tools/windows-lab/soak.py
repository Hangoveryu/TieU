"""Exercise the complete WPF app with a real private clipboard and no personal profile."""

import argparse
import hashlib
import json
import shutil
import sqlite3
import time
from pathlib import Path

import win32event
import win32process
from PIL import Image, ImageDraw

import desktop
import station


def run(minutes):
    station.verify()
    folder = station.lab / station.station_name()
    binary = Path("tests/TieU.Desktop.Tests/bin/Release/net48").resolve()
    staged = folder.with_name(folder.name + "-stage")
    staged.mkdir()
    hashes = {}
    for source in binary.iterdir():
        if not source.is_file() or source.suffix not in (".exe", ".config", ".dll"):
            continue
        dest = staged / source.name
        shutil.copyfile(source, dest)
        hashes[source.name] = hashlib.sha256(dest.read_bytes()).hexdigest()
    (staged / "components.json").write_text(json.dumps(hashes, indent=2), encoding="utf-8")
    log = folder.with_suffix(".log")
    marker = folder / "started"
    print("Run", folder.name, minutes)
    _, handle = station.start([staged / "TieU.Desktop.Tests.exe", "--soak", str(minutes)])

    def exited():
        return win32event.WaitForSingleObject(handle, 0) != win32event.WAIT_TIMEOUT

    try:
        desktop.wait(lambda: marker.exists() or exited(), 35)
        if not marker.exists():
            raise RuntimeError("App exited at launch")
        # 28 Unicode items, one DIB screenshot, a burst of 10 more items per minute.
        start = time.perf_counter()
        written = 0
        for minute in range(minutes):
            for tick in range(39):
                at = min(tick * 2, 56) if tick < 29 else 57.0 + (tick - 29) / 10.0
                due = start + minute * 60 + at
                time.sleep(max(0, due - time.perf_counter()))
                if exited():
                    raise RuntimeError(f"App exited in minute {minute + 1}")
                if tick == 15:
                    picture = Image.new("RGB", (960, 540), "#e2e8ea")
                    draw = ImageDraw.Draw(picture)
                    draw.rectangle((40, 40, 310, 110), fill=(minute % 256, 114, 201))
                    draw.text((80, 60), str(minute), fill=(255, 255, 255))
                    desktop.put(picture)
                else:
                    desktop.put(f"贴友测试  {minute}-{tick}   \r\n\tWindow station 🙂")
                written += 1
            (folder / "sent.txt").write_text(str(written), encoding="ascii")
        if win32event.WaitForSingleObject(handle, 35000) == win32event.WAIT_TIMEOUT:
            raise TimeoutError("Application shutdown")
        if win32process.GetExitCodeProcess(handle):
            raise RuntimeError("Non-zero exit code")
        database = folder / "history.sqlite3"
        connection = sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)
        try:
            check = connection.execute("PRAGMA integrity_check").fetchone()[0]
            count, images = connection.execute("SELECT count(*),sum(kind=2) FROM clips").fetchone()
            actual = set(c for c, in connection.execute("SELECT content FROM clips WHERE kind=0"))
            expected = {
                f"贴友测试  {m}-{i}   \r\n\tWindow station 🙂"
                for m in range(minutes) for i in range(39) if i != 15
            }
        finally:
            connection.close()
        print("delivered", count, "/", written, "images", images, "check", check)
        if count != written or images != minutes or check != "ok" or actual != expected:
            raise RuntimeError("Delivery mismatch")
        if (folder / "status.log").exists():
            raise RuntimeError("Unexpected diagnostic")
    finally:
        handle.Close()
        if log.is_file():
            print(log.read_text(encoding="utf-8"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--minutes", required=True, type=int)
    options = parser.parse_args()
    if not 1 <= options.minutes <= 720:
        parser.error("choose 1 to 720 minutes")
    station.run(lambda: run(options.minutes), 60 * options.minutes + 100)
