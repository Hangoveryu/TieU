"""Verify profile-scoped repeated startup on one private Windows station.

Never opens the user's application or data. Both local app snapshots are synthetic.
"""

from contextlib import ExitStack
import os
from pathlib import Path
import time
import uuid

import win32event
import win32gui
import win32process

import desktop
import next as actual
import station


def isolated():
    station.verify()
    files = actual.snapshot()
    root = actual.safe(station.lab / (station.station_name() + "-profiles"))
    root.mkdir()
    temp = root / "Temp"
    temp.mkdir()
    env = {**os.environ, **{k: str(temp) for k in
           ("TEMP", "TMP", "APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOME")}}
    first = root / "便携 A"
    second = root / "便携 B"
    for folder in [first, second]:
        folder.mkdir()
        for name, payload in files.items():
            with (folder / name).open("xb") as f:
                f.write(payload)
        with (folder / "portable.flag").open("x", encoding="ascii") as f:
            f.write(uuid.uuid4().hex)

    def require(test, why):
        actual.require(test, "profile: " + why)

    def notice(pid):
        windows = []

        def inspect(hwnd, _):
            if win32process.GetWindowThreadProcessId(hwnd)[1] == pid:
                if win32gui.GetClassName(hwnd) == "#32770":
                    windows.append(hwnd)
            return True

        win32gui.EnumWindows(inspect, None)
        return len(windows) == 1

    directory = first / "Data"
    other = second / "Data"
    require(actual.named_objects_present(directory) == (False, False), "already running")
    with ExitStack() as guards:
        def launch(folder, quiet=False):
            actual.safe(folder)
            guards.enter_context(actual.safe(folder / "portable.flag").open("rb"))
            exe = actual.safe(folder / "TieU.exe")
            require(exe.read_bytes() == files["TieU.exe"], "changed binary")
            pid, handle = station.start([exe] + (["--autostart"] if quiet else []), env)
            guards.callback(handle.Close)
            return pid, handle

        db = directory / "history.sqlite3"
        directory.mkdir()
        lease = directory / "history.lock"
        with lease.open("xb"):
            _, blocked = launch(first, True)
            require(win32event.WaitForSingleObject(blocked, 6000) == 0 and
                    win32process.GetExitCodeProcess(blocked) == 2, "exclusive lease")
            require(not db.exists() and not (directory / "Runtime").exists(), "busy profile touched")
            require(lease.stat().st_size == 0, "lock not empty")
        print("PASS competing file handle blocks the profile before creating runtime or history")
        pid, owner = launch(first, True)
        desktop.wait(db.is_file, 12)
        try:
            lease.open("rb").close()
        except PermissionError:
            pass
        else:
            raise RuntimeError("missing live owner lock")
        time.sleep(4)
        require(actual.alive(owner) and not any(actual.panel(pid)), "unexpected foreground")
        require(actual.named_objects_present(directory) == (True, True), "missing first identity")
        require(actual.named_objects_present(other) == (True, False), "cross-profile signal")
        desktop.put("Private profile A")
        desktop.wait(lambda: actual.read(db, "SELECT count(*) FROM clips") == [(1,)])
        _, silent = launch(second, True)
        require(win32event.WaitForSingleObject(silent, 5000) == 0 and
                win32process.GetExitCodeProcess(silent) == 0, "quiet duplicate")
        pid2, foreign = launch(second)
        desktop.wait(lambda: notice(pid2), 8)
        require(not any(actual.panel(pid)) and actual.alive(foreign) and not any(actual.panel(pid2)),
                "duplicate exposed records")
        require(not other.exists(), "second profile created")
        print("PASS different profile cannot expose history or start recording")
        _, same = launch(first)
        desktop.wait(lambda: any(actual.panel(pid)), 8)
        require(win32event.WaitForSingleObject(same, 5000) == 0 and
                win32process.GetExitCodeProcess(same) == 0, "same profile did not return")
        require(actual.panel(pid) == [True] and not actual.diagnostics(first), "expected one visible owner")
        require(actual.read(db, "SELECT content FROM clips") == [("Private profile A",)], "history changed")
        print("PASS same profile shows the first panel with one history owner")


if __name__ == "__main__":
    station.run(isolated, 42)
