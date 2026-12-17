"""Cross-process delivery tests. A real listener and Python sender share only this private station."""

import io
import time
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
    data = (station.root / "assets/tieu-2/icon-256.png").read_bytes()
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
    requested = []
    slow_next = False
    slow_count = 0

    def require(condition, message):
        if not condition:
            raise AssertionError(message)

    def owner(hwnd, message, wparam, lparam):
        nonlocal slow_next, slow_count
        if message == 0x0305 and wparam in (history, png):  # WM_RENDERFORMAT
            station.verify()
            requested.append(wparam)
            cb.SetClipboardData(wparam, bytes(4) if wparam == history else data)
            return 0
        if message == 0x0307 and slow_next:  # WM_DESTROYCLIPBOARD
            slow_next = False
            slow_count += 1
            time.sleep(0.85)
            return 0
        return win32gui.DefWindowProc(hwnd, message, wparam, lparam)

    window_class = win32gui.WNDCLASS()
    window_class.lpszClassName = "TieU.ClipboardLab"
    window_class.lpfnWndProc = owner
    window_class.hInstance = win32gui.GetModuleHandle(None)
    win32gui.RegisterClass(window_class)
    sender = win32gui.CreateWindow(
        window_class.lpszClassName, "TieU sample", 0, 0, 0, 0, 0, 0, 0,
        window_class.hInstance, None
    )

    def put(text=None, fmt=None, img=None, delayed=None):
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
            if delayed:
                station.user32.SetClipboardData(delayed, None)
                require(cb.IsClipboardFormatAvailable(delayed), "missing delayed format")
        finally:
            cb.CloseClipboard()

    def respond(name):
        nonlocal slow_next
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
        elif name == "excluded_delayed":
            put("excluded", delayed=history)
        elif name in ("sensitive_png", "sensitive_dib", "mixed_opt_in"):
            put("验证码 3421", img=png if name == "sensitive_png" else flags.CF_DIB)
        elif name == "sensitive_delayed":
            put("验证码 3421", delayed=png)
        elif name == "verify_delayed":
            require(not requested, "blocked owner or mixed secret triggered rendering")
        elif name in ("mixed_regular", "mixed_no_dib", "mixed_no_png"):
            put("regular", img=png if name == "mixed_no_png" else flags.CF_DIB)
        elif name == "optout_even_unprotected":
            put("regular", fmt=excluded, img=png)
        elif name == "slow_owner":
            put("slow", fmt=excluded)
            slow_next = True
        elif name == "verify_slow":
            require(slow_count == 1, "old clipboard owner was not called")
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
        elif name in ("hold", "cancel_hold", "timeout_hold"):
            cb.OpenClipboard(sender)
        elif name in ("cancel_release", "timeout_release"):
            cb.CloseClipboard()
        elif name == "race":
            cb.EmptyClipboard()
            cb.SetClipboardData(excluded, bytes(4))
            cb.SetClipboardText("race", flags.CF_UNICODETEXT)
            cb.CloseClipboard()
        elif name == "burst":
            for n in range(20):
                put("burst-" + str(n))
                time.sleep(0.047)
        elif name in ["check_text", "check_image", "check_animation"]:
            cb.OpenClipboard(sender)
            try:
                require(cb.IsClipboardFormatAvailable(excluded), "history exclusion missing")
                require(cb.IsClipboardFormatAvailable(ignored), "viewer ignore missing")
                require(cb.GetClipboardData(history)[:4] == bytes(4), "history opt-out missing")
                require(cb.GetClipboardData(cloud)[:4] == bytes(4), "cloud opt-out missing")
                if name == "check_text":
                    require(cb.GetClipboardData(flags.CF_UNICODETEXT) == " \r\n原样 🙂 ", "text changed")
                else:
                    exported = cb.GetClipboardData(png)
                    with Image.open(io.BytesIO(exported)) as actual:
                        require(actual.n_frames == 1, "unexpected animation in output")
                        if name == "check_animation":
                            require(actual.size == (1, 1), "animation canvas changed")
                            require(actual.convert("RGBA").getpixel((0, 0)) == (255, 0, 0, 255), "wrong frame")
                            require(b"SYNTHETIC-TEST-ONLY" not in exported, "retained hidden text")
                        else:
                            with Image.open(io.BytesIO(data)) as original:
                                require(actual.size == original.size, "image dimensions changed")
                                require(actual.convert("RGBA").tobytes() == original.convert("RGBA").tobytes(),
                                        "image pixels changed")
                        size = actual.width * actual.height * 4 + 40
                    require(len(cb.GetClipboardData(flags.CF_DIB)) >= size, "truncated DIB output")
                    if name == "check_image":
                        before = station.user32.GetClipboardSequenceNumber()
                        for fmt in (flags.CF_BITMAP, 17):  # CF_DIBV5
                            require(cb.IsClipboardFormatAvailable(fmt), "synthesized image missing")
                            require(station.user32.GetClipboardData(fmt), "image conversion failed")
                            after = station.user32.GetClipboardSequenceNumber()
                            require(after == before, "synthesized image changed clipboard sequence")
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
            win32gui.PumpWaitingMessages()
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
