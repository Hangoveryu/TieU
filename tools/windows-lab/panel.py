"""Run the WPF integration test in an isolated window station."""

import time
from pathlib import Path

import win32clipboard as cb
import win32event
import win32gui
import win32process

import station
import desktop
from clipboard import put_files


def test_panel():
    station.verify()
    # Non-empty exclusion rules deliberately reject an unknown owner.
    owner = win32gui.CreateWindow("STATIC", "TieU demo", 0, 0, 0, 0, 0, 0, 0, 0, None)
    binary = Path("tests/TieU.Desktop.Tests/bin/Release/net48/TieU.Desktop.Tests.exe").resolve()
    outfile = station.lab / (station.station_name() + ".log")
    _, handle = station.start([binary])
    try:
        folder = station.lab / station.station_name()
        due = time.monotonic() + 110
        index = 0
        while win32event.WaitForSingleObject(handle, 30) == win32event.WAIT_TIMEOUT:
            win32gui.PumpWaitingMessages()
            if time.monotonic() >= due:
                raise TimeoutError("WPF test timed out")
            if index < 5 and (folder / f"privacy-{index}").is_file():
                desktop.put(f"隔离面板测试内容-{index}", owner)
                index += 1
            elif index == 5 and (folder / "privacy-5").is_file():
                station.verify()
                image = (station.root / "assets/tieu-2/icon-64.png").read_bytes()
                cb.OpenClipboard(owner)
                try:
                    cb.EmptyClipboard()
                    put_files()
                    cb.SetClipboardData(cb.RegisterClipboardFormat("PNG"), image)
                finally:
                    cb.CloseClipboard()
                index += 1
        if win32process.GetExitCodeProcess(handle):
            raise RuntimeError("WPF test failed")
    finally:
        win32gui.DestroyWindow(owner)
        handle.Close()
        if outfile.is_file():
            print(outfile.read_text(encoding="utf-8"))
            outfile.unlink()


if __name__ == "__main__":
    station.run(test_panel, 120)
