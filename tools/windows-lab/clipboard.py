"""Cross-process delivery tests. A real listener and Python sender share only this private station."""

import io
import time
import os
import win32clipboard as cb
import win32con as flags
import win32gui
import win32process
from PIL import Image
import station


def run_private():
    station.verify()
    work = station.lab / (station.station_name() + "-exchange")
    work.mkdir()
    data = (station.root / "assets/icon.png").read_bytes()
    raw = io.BytesIO()
    Image.new("RGB", (321, 137), "#6A4D33").save(raw, format="BMP")
    dib = raw.getvalue()[14:]
    png = cb.RegisterClipboardFormat("PNG")
    excluded = cb.RegisterClipboardFormat(
        "ExcludeClipboardContentFromMonitorProcessing"
    )
    ignored = cb.RegisterClipboardFormat("Clipboard Viewer Ignore")
    history = cb.RegisterClipboardFormat("CanIncludeInClipboardHistory")
    cloud = cb.RegisterClipboardFormat("CanUploadToCloudClipboard")
    sender = win32gui.CreateWindow(
        "Static", "TieU sample", 0, 0, 0, 0, 0, 0, 0, 0, None
    )

    def put(text=None, fmt=None, img=None):
        station.verify()
        cb.OpenClipboard(sender)
        try:
            cb.EmptyClipboard()
            if fmt:
                cb.SetClipboardData(fmt, bytes(4))
            if text is not None:
                cb.SetClipboardText(text, flags.CF_UNICODETEXT)
            if img:
                cb.SetClipboardData(img, data if img == png else dib)
        finally:
            cb.CloseClipboard()

    def respond(name):
        station.verify()
        if name in ["unicode", "duplicate"]:
            put(" \t原文 😊\r\n ")
        elif name == "secret":
            put("验证码 3421")
        elif name in ["private", "history", "ignore"]:
            put(
                "opted-out",
                {"private": excluded, "history": history, "ignore": ignored}[name],
            )
        elif name == "private_image":
            put(fmt=excluded, img=png)
        elif name in ["excluded", "pause", "after_close"]:
            put(name)
        elif name == "locked":
            put("released")
            try:
                cb.OpenClipboard(sender)
            except cb.error:
                pass
            else:
                time.sleep(0.09)
                cb.CloseClipboard()
        elif name == "dib":
            put(img=flags.CF_DIB)
        elif name in ["png", "after"]:
            put(img=png)
        elif name == "hold":
            cb.OpenClipboard(sender)
        elif name == "race":
            cb.EmptyClipboard()
            cb.SetClipboardData(excluded, bytes(4))
            cb.SetClipboardText("race", flags.CF_UNICODETEXT)
            cb.CloseClipboard()
        elif name == "burst":
            for n in range(20):
                put("burst-" + str(n))
                time.sleep(0.047)
        elif name in ["check_text", "check_image"]:
            cb.OpenClipboard(sender)
            try:
                assert cb.IsClipboardFormatAvailable(excluded)
                assert cb.IsClipboardFormatAvailable(ignored)
                assert cb.GetClipboardData(history)[:4] == bytes(4)
                assert cb.GetClipboardData(cloud)[:4] == bytes(4)
                if name == "check_text":
                    assert cb.GetClipboardData(flags.CF_UNICODETEXT) == " \r\n原样 🙂 "
                else:
                    assert cb.GetClipboardData(png).startswith(data)
                    assert len(cb.GetClipboardData(flags.CF_DIB)) >= 256 * 256 * 4 + 40
            finally:
                cb.CloseClipboard()
        else:
            raise ValueError("unknown request")
        time.sleep(0.035)

    put("Predates the listener")
    exe = (
        station.root
        / "tests/TieU.Capture.Tests/bin/Release/net48/TieU.Capture.Tests.exe"
    )
    pid, handle = station.start([exe, "--private"])
    end = time.perf_counter() + 50
    try:
        while (
            win32process.GetExitCodeProcess(handle) == 259 and time.perf_counter() < end
        ):
            for signal in work.glob("*.request"):
                done = signal.with_suffix(".done")
                if not done.exists():
                    respond(signal.stem)
                    done.touch()
            time.sleep(0.005)
    finally:
        win32gui.DestroyWindow(sender)
        log = work / "log.txt"
        if log.is_file():
            print(log.read_text("utf-8"))
    if win32process.GetExitCodeProcess(handle):
        raise RuntimeError("Clipboard integration failed")


if __name__ == "__main__":
    station.run(run_private)
