"""Run the WPF integration test in an isolated window station."""

import io
import time
from pathlib import Path

import win32clipboard as cb
import win32con as flags
import win32event
import win32gui
import win32process
from PIL import Image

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
            elif index in (5, 6) and (folder / f"privacy-{index}").is_file():
                station.verify()
                image = (station.root / "assets/tieu-2/icon-64.png").read_bytes() if index == 5 else None
                cb.OpenClipboard(owner)
                try:
                    cb.EmptyClipboard()
                    if image is not None:
                        put_files()
                        cb.SetClipboardData(cb.RegisterClipboardFormat("PNG"), image)
                    else:
                        put_files(effect=5, paths=[folder / "合成 图片.PNG"])
                finally:
                    cb.CloseClipboard()
                index += 1
            elif index == 7 and (folder / "privacy-7").is_file():
                station.verify()
                cb.OpenClipboard(owner)
                try:
                    if cb.IsClipboardFormatAvailable(flags.CF_HDROP):
                        raise AssertionError("snapshot re-copy exported file paths")
                    exported = cb.GetClipboardData(cb.RegisterClipboardFormat("PNG"))
                    dib = cb.GetClipboardData(flags.CF_DIB)
                finally:
                    cb.CloseClipboard()
                with Image.open(io.BytesIO(exported)) as actual, Image.open(folder / "moved.png") as expected:
                    if actual.size != expected.size or actual.convert("RGBA").tobytes() != expected.convert("RGBA").tobytes():
                        raise AssertionError("snapshot re-copy changed pixels")
                    if len(dib) < 40 + actual.width * actual.height * 4:
                        raise AssertionError("snapshot re-copy truncated DIB")
                (folder / "snapshot-verified").touch()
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
