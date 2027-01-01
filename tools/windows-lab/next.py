"""Exercise the unmodified 2.0 release binary on a private Win32 window station."""

from contextlib import closing
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
from statistics import median
import subprocess
import sys
import time
import uuid

import psutil
import pywintypes
import win32api
import win32con
import win32event
import win32gui
import win32process
from xml.etree import ElementTree

import desktop
import station

LAB = station.lab
SOURCE = station.root / "src/TieU.Desktop/bin/Release/net48"
MUTEX = r"Local\TieU.Desktop.2"
SQLITE = "1f6993a4eb45403b6bf7145a1f08193634aea21b69b84ee8ce5ce2861e7ac94d"
clock = time.perf_counter


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def safe(path):
    require(
        path.resolve() == path and not path.is_symlink() and not path.is_junction(),
        "Unexpected directory redirection",
    )
    if path.is_file():
        require(path.stat().st_nlink == 1, "A test file is linked elsewhere")
    return path


def test_root(name):
    require(re.fullmatch("[a-f0-9]{32}", name), "Invalid test directory")
    return safe(safe(LAB) / name)


def manifest(files):
    return {name: hashlib.sha256(data).hexdigest() for name, data in sorted(files.items())}


def snapshot():
    # Read once, so a concurrent rebuild cannot change what is exercised across rounds.
    files = {}
    for entry in safe(SOURCE).iterdir():
        require(
            entry.is_file() and entry.suffix.lower() in {".dll", ".pdb", ".config", ".exe"},
            "Unexpected item in Release output",
        )
        require(entry.resolve() == entry and not entry.is_symlink(), "Unexpected dependency link")
        files[entry.name] = entry.read_bytes()
    for literal in ("portable.flag", "history.sqlite3", "--autostart", MUTEX):
        require(literal.encode("utf-16le") in files["TieU.exe"], "Missing desktop entry point marker")
    require(manifest(files)["sqlite3.dll"] == SQLITE, "Unverified native SQLite")
    return files


def named_objects_present(data):
    suffix = hashlib.sha256(str(data).encode("utf-8")).hexdigest().upper()
    found = []
    for method, name in [(win32event.OpenMutex, MUTEX), (win32event.OpenEvent, MUTEX + ".Show." + suffix)]:
        try:
            h = method(win32con.SYNCHRONIZE, False, name)
        except pywintypes.error as error:
            if error.winerror != 2:
                raise
            found.append(False)
        else:
            h.Close()
            found.append(True)
    return tuple(found)


def panel(pid):
    found = []

    def check(hwnd, _):
        if win32process.GetWindowThreadProcessId(hwnd)[1] != pid:
            return
        kind = win32gui.GetClassName(hwnd)
        if kind.startswith("HwndWrapper[") and win32gui.GetWindowText(hwnd) == "贴友":
            # The ancestor desktop in this station is itself not visible.
            found.append(
                bool(win32gui.GetWindowLong(hwnd, win32con.GWL_STYLE) & win32con.WS_VISIBLE)
            )

    win32gui.EnumWindows(check, None)
    return found


def read(db, sql):
    station.verify()
    safe(db.parent)
    safe(db)
    # A live WAL must be read. immutable=1 would ignore newly committed frames.
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=0.3)) as connection:
        connection.execute("PRAGMA trusted_schema=OFF")
        connection.execute("PRAGMA query_only=ON")
        return connection.execute(sql).fetchall()


def diagnostics(folder):
    file = folder / "Data/status.log"
    if not file.exists():
        return []
    require(safe(file).stat().st_size < 100 * 1024, "Unexpected log size")
    codes = []
    for line in file.read_text("utf-8").splitlines():
        parts = line.split()
        if len(parts) >= 3:
            row = " ".join(parts[2:])
            if re.fullmatch(r"[a-zA-Z0-9. ]{1,96}", row):
                codes.append(row)
    return codes


def alive(handle):
    return win32event.WaitForSingleObject(handle, 0) == win32event.WAIT_TIMEOUT


def exercise(folder, mode):
    station.verify()
    marker = safe(folder / "portable.flag")
    require(marker.read_text("ascii") == folder.name, "Portable marker is missing")
    files = {p.name: safe(p).read_bytes() for p in folder.iterdir() if p != marker}
    require(
        manifest(files) == json.loads(os.environ["TIEU_NEXT_MANIFEST"]), "Unexpected program bytes"
    )
    exe = folder / "TieU.exe"
    declared = ElementTree.parse(station.root / "Directory.Build.props").findtext("./PropertyGroup/Version")
    require(re.fullmatch(r"2\.\d+\.\d+", declared or ""), "Expected a TieU 2.x version")
    major, minor, patch = map(int, declared.split("."))
    actual = win32api.GetFileVersionInfo(str(exe), "\\")
    require(actual["FileVersionMS"] == (major << 16 | minor) and actual["FileVersionLS"] == patch << 16,
            "Desktop executable does not match Directory.Build.props")
    data = folder / "Data"
    db = data / "history.sqlite3"
    require(not data.exists(), "Only blank profiles are accepted")
    temp = folder / "Temp"
    temp.mkdir()
    env = dict(os.environ)
    for key in ("TEMP", "TMP", "LOCALAPPDATA", "APPDATA", "USERPROFILE", "HOME"):
        env[key] = str(temp)
    require(
        named_objects_present(data) == (False, False),
        "An existing TieU instance would receive the activation",
    )
    quiet = mode == "autostart"
    with marker.open("rb"):
        start = clock()
        pid, handle = station.start([exe] + (["--autostart"] if quiet else []), env)
        process = psutil.Process(pid)
        require(Path(process.exe()).resolve() == exe, "Unexpected launched binary")

        def running():
            require(alive(handle), "Test process exited during initialization")
            require(not diagnostics(folder), "Unexpected diagnostic codes")

        def wait_for(predicate):
            def poll():
                running()
                return predicate()

            desktop.wait(poll, 12)
            return round((clock() - start) * 1000, 2)

        db_time = wait_for(db.is_file)
        hwnd_time = wait_for(lambda: bool(panel(pid))) if not quiet else None
        visible_time = wait_for(lambda: any(panel(pid))) if not quiet else None
        time.sleep(2.5)
        running()
        require(
            named_objects_present(data) == (True, True), "Application ownership could not be verified"
        )
        require(read(db, "PRAGMA application_id") == [(0x54494555,)], "Wrong database")
        require(read(db, "PRAGMA user_version") == [(2,)], "Wrong schema")
        require(read(db, "PRAGMA journal_mode") == [("wal",)], "Not an active WAL")
        visible = any(panel(pid))
        require(not quiet or not visible, "Autostart displayed a panel")

        def rows():
            return read(db, "SELECT id,kind,length(content),created_at FROM clips ORDER BY id")

        require(rows() == [], "Expected an empty initial history")
        if mode == "smoke":
            desktop.put("TieU startup smoke sample")
            wait_for(lambda: len(rows()) == 1)
            result = {"startupWriteObserved": True}
        else:
            result = desktop.exercise(process, rows)
            data_rows = read(db, "SELECT content FROM clips WHERE kind=0 ORDER BY id")
            burst = ["TieU burst sample " + str(i) for i in range(20)]
            result["burstInOrder"] = [row[0] for row in data_rows[3:]] == burst
            result["exactWhitespace"] = data_rows[0][0] == "    Hello, 贴友！   \r\n"
            require(
                read(db, "SELECT width,height FROM clips WHERE kind=2") == [(960, 540)],
                "Unexpected captured image",
            )
            require(
                read(db, "SELECT count(*) FROM image_data WHERE length(png)>0 AND length(thumb)>0")
                == [(1,)],
                "Image attachment missing",
            )
        result.update(
            dbCreatedMs=db_time,
            panelHwndMs=hwnd_time,
            visibleHwndMs=visible_time,
            visibleAfterStartup=visible,
            mode=mode,
        )
        if quiet:
            require(not any(panel(pid)), "Capture showed the panel during autostart")
            require(alive(handle) and named_objects_present(data) == (True, True), "Instance was lost")
            signal = clock()
            _, second = station.start([exe], env)
            wait_for(lambda: any(panel(pid)))
            result["secondLaunchToVisibleMs"] = round((clock() - signal) * 1000, 2)
            require(
                win32event.WaitForSingleObject(second, 5000) == win32event.WAIT_OBJECT_0
                and win32process.GetExitCodeProcess(second) == 0,
                "Second launch did not exit cleanly",
            )
            second.Close()
            require(alive(handle) and len(panel(pid)) == 1, "Expected a single original window")
        require(read(db, "PRAGMA quick_check") == [("ok",)], "Invalid database")
        require(read(db, "PRAGMA foreign_key_check") == [], "Invalid attachments")
        running()
        result["profileBytes"] = sum(safe(f).stat().st_size for f in data.rglob("*") if f.is_file())
        result["portable"] = marker.read_text("ascii") == folder.name
        result["statusCodes"] = diagnostics(folder)
        handle.Close()
        return result


def main():
    station.verify()
    folder = test_root(os.environ["TIEU_NEXT_ID"])
    try:
        result = exercise(folder, sys.argv[2])
        with (folder / "result.json").open("x", encoding="utf-8") as stream:
            json.dump(result, stream)
    except BaseException:
        print("Isolated application status codes", diagnostics(folder))
        raise


def run_once(files, mode):
    folder = test_root(uuid.uuid4().hex)
    folder.mkdir()
    try:
        with (folder / "portable.flag").open("x", encoding="ascii") as marker:
            marker.write(folder.name)
        for name, data in files.items():
            with (folder / name).open("xb") as stream:
                stream.write(data)
        env = {
            **os.environ,
            "TIEU_NEXT_ID": folder.name,
            "TIEU_NEXT_MANIFEST": json.dumps(manifest(files)),
        }
        child = subprocess.run(
            [sys.executable, "-X", "utf8", sys.argv[0], "--isolated", mode],
            env=env,
            capture_output=True,
            encoding="utf-8",
        )
        print(child.stdout, child.stderr, flush=True)
        require(child.returncode == 0, "Private window station failed")
        result = json.loads(safe(folder / "result.json").read_text("utf-8"))
        result["interactiveClipboardSequenceUnchanged"] = (
            "interactive clipboard sequence unchanged: True" in child.stdout
        )
        return result
    finally:
        require(test_root(folder.name) == folder, "Unexpected test folder")
        require(
            safe(folder / "portable.flag").read_text("ascii") == folder.name,
            "Missing cleanup marker",
        )
        for _ in range(40):
            try:
                shutil.rmtree(folder)
                break
            except PermissionError:
                time.sleep(0.1)
        else:
            raise RuntimeError("Unable to remove the isolated test files")


def validate(report, count):
    """Fail a release check if a sample disappeared or the functional criteria regressed."""
    for key in ("samples", "autostart"):
        quiet = key == "autostart"
        require(len(report[key]) == count, "Incomplete set of trials")
        for sample in report[key]:
            require(sample["mode"] == ("autostart" if quiet else "normal"), "Wrong startup mode")
            require(sample["portable"] and not sample["statusCodes"], "Unexpected runtime status")
            require(sample["visibleAfterStartup"] != quiet, "Wrong startup visibility")
            if quiet:
                require(sample["secondLaunchToVisibleMs"] > 0, "Reactivation was not observed")
            else:
                require(
                    sample["visibleHwndMs"] >= sample["panelHwndMs"] >= sample["dbCreatedMs"] > 0,
                    "Missing initialization milestone",
                )
            require(
                sample["exactWhitespace"] and sample["repeatRefreshed"], "Text fidelity regression"
            )
            require(
                sample["burstInOrder"] and sample["observedBurstOf20"] == 20,
                "Not all burst copies reached history in order",
            )
            require(
                len(sample["textObservedMs"]) == 3
                and max(*sample["textObservedMs"], sample["imageObservedMs"]) <= 1000,
                "Slow or missing clipboard capture",
            )


def measure(option):
    require(Path(__file__).resolve().parents[2] == station.root, "Run from the repository root")
    require(not os.environ.get("TIEU_DESKTOP"), "Run once from the project root")
    LAB.mkdir(exist_ok=True, parents=True)
    files = snapshot()
    report = {
        "product": "TieU Release x64 portable",
        "startedAt": datetime.now(timezone.utc).isoformat(),
        "sha256": manifest(files),
        "samples": [],
        "autostart": [],
    }
    if option == "--smoke":
        print(run_once(files, "smoke"))
        return
    count = 1 if option == "--quick" else 5
    for key, mode in (("samples", "normal"), ("autostart", "autostart")):
        for i in range(count):
            print(mode, i + 1, "of", count, flush=True)
            sample = run_once(files, mode)
            report[key].append(sample)
            print(
                "text ms",
                sample["textObservedMs"],
                "image ms",
                sample["imageObservedMs"],
                "burst",
                sample["observedBurstOf20"],
                flush=True,
            )
        for state in ("emptyIdle", "textIdle", "imageIdle"):
            print(
                state,
                [
                    median(s[state]["after"][field] for s in report[key])
                    for field in ("processes", "workingSetMiB", "privateMiB")
                ],
                flush=True,
            )
    report["finishedAt"] = datetime.now(timezone.utc).isoformat()
    validate(report, count)
    output = LAB / "desktop-v2.json"
    if option == "--write":
        output = station.root / "docs/benchmarks/desktop-v2.json"
    safe(output).write_text(
        json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n"
    )


if __name__ == "__main__":
    if (
        len(sys.argv) == 3
        and sys.argv[1] == "--isolated"
        and sys.argv[2] in ("smoke", "normal", "autostart")
    ):
        station.run(main, timeout=65)
    elif sys.argv[1:] in ([], ["--smoke"], ["--quick"], ["--write"]):
        measure(sys.argv[1] if len(sys.argv) == 2 else "")
    else:
        raise SystemExit("Expected --smoke, --quick, --write or no arguments")
