"""Cross-process delivery tests. A real listener and Python sender share only this private station."""

import io
import struct
import sys
import time
import win32clipboard as cb
import win32con as flags
import win32gui
import win32process
from PIL import Image
import station


def put_files(effect=None, paths=None):
    station.verify()
    # Only disposable files in this private lab. Most combinations need no real file.
    if paths is None:
        paths = [station.lab / station.station_name() / "不存在.png"]
    names = ("\0".join(map(str, paths)) + "\0\0").encode("utf-16-le")
    cb.SetClipboardData(flags.CF_HDROP, struct.pack("<IiiII", 20, 0, 0, 0, 1) + names)
    if effect is not None:
        cb.SetClipboardData(cb.RegisterClipboardFormat("Preferred DropEffect"), struct.pack("<I", effect))


def run_private():
    station.verify()
    import _winapi
    import pythoncom
    from win32com.shell import shell

    pythoncom.OleInitialize()
    qt = None
    if sys.argv[1:] == ["--qt"]:
        from PyQt5.QtCore import QMimeData, QUrl, qVersion
        from PyQt5.QtGui import QImage
        from PyQt5.QtWidgets import QApplication

        qt = QApplication([])
        print("Qt sender", qVersion(), qt.platformName())
    elif sys.argv[1:]:
        raise ValueError("Only --qt is supported")
    work = station.lab / (station.station_name() + "-exchange")
    work.mkdir()
    data = (station.root / "assets/tieu-2/icon-256.png").read_bytes()
    sample = work / "合成 图片.PNG"
    sample.write_bytes(data)
    (work / "broken.png").write_bytes(b"invalid image data")
    (work / "folder.png").mkdir()
    (work / "target.png").write_bytes(data)
    (work / "hardlink.png").hardlink_to(work / "target.png")
    (work / "real").mkdir()
    (work / "real" / "inside.png").write_bytes(data)
    _winapi.CreateJunction(str(work / "real"), str(work / "junction"))
    try:
        (work / "link.png").symlink_to(sample)
    except OSError as error:
        if error.winerror != 1314:
            raise
        print("SKIP file symlink creation needs permission")
    with (work / "huge.png").open("xb") as file:
        file.truncate(32 * 1024 * 1024 + 1)
    others = [work / ("第二张." + ext) for ext in ["jpg", "bmp", "gif"]]
    for index, path in enumerate(others):
        Image.new("RGB", (80 + index, 50), "#635122").save(path)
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
        if message == 0x0305 and wparam in (history, png, flags.CF_HDROP):  # WM_RENDERFORMAT
            station.verify()
            requested.append(wparam)
            if wparam == flags.CF_HDROP:
                put_files()
            else:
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

    def put(text=None, fmt=None, img=None, delayed=None, files=False, effect=None, paths=None):
        station.verify()
        cb.OpenClipboard(sender)
        try:
            cb.EmptyClipboard()
            if files or paths:
                put_files(effect, paths)
            elif effect is not None:
                cb.SetClipboardData(cb.RegisterClipboardFormat("Preferred DropEffect"), struct.pack("<I", effect))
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
        elif name in ["private", "history", "cloud", "ignore"]:
            put(
                "opted-out",
                {"private": excluded, "history": history, "cloud": cloud, "ignore": ignored}[name],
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
        elif name == "files_dib" and qt:
            # Let Qt choose the Windows formats and lazily render its own image.
            payload = QMimeData()
            payload.setUrls([QUrl.fromLocalFile(str(sample))])
            picture = QImage(321, 137, QImage.Format_RGB32)
            picture.fill(0xFF6A4D33)
            payload.setImageData(picture)
            qt.clipboard().setMimeData(payload)
            require(cb.IsClipboardFormatAvailable(flags.CF_HDROP), "missing file companion")
            require(cb.IsClipboardFormatAvailable(flags.CF_DIB), "missing bitmap")
            print("Qt CF_HDROP=True CF_DIB=True PNG=" + str(bool(cb.IsClipboardFormatAvailable(png))))
        elif name == "files_dib":
            put(files=True, img=flags.CF_DIB)
        elif name == "files_png":
            put("synthetic name", files=True, img=png, effect=1)
        elif name == "empty_caption":
            put("", img=png)
        elif name == "empty_text":
            put("")
        elif name == "files_only":
            put(files=True)
        elif name == "files_text":
            put("synthetic name", files=True)
        elif name == "files_move":
            put(files=True, effect=2, delayed=png)
        elif name == "files_copy_move":
            put(files=True, effect=3, delayed=png)
        elif name == "files_ignored":
            put(files=True, fmt=ignored, delayed=png)
        elif name == "files_private":
            put(files=True, fmt=excluded, delayed=png)
        elif name == "files_history":
            put(files=True, fmt=history, delayed=png)
        elif name == "files_secret":
            put("验证码 3421", files=True, delayed=png)
        elif name == "files_disabled":
            put("synthetic name", files=True, delayed=png)
        elif name == "files_excluded":
            put(files=True, delayed=png)
        elif name == "deferred_files":
            put(img=png, delayed=flags.CF_HDROP)
        elif name == "deferred_image":
            put(files=True, delayed=png)
        elif name == "verify_requests":
            require(requested == [png], "unexpected rendering of a file list or blocked image")
        elif name == "shell_image":
            # Use the Windows Shell's real IDataObject, with an isolated OLE clipboard.
            pidl, _ = shell.SHParseDisplayName(str(sample), 0)
            folder = shell.SHGetDesktopFolder().BindToObject(pidl[:-1], None, shell.IID_IShellFolder)
            _, obj = folder.GetUIObjectOf(0, [pidl[-1:]], pythoncom.IID_IDataObject, 0)
            pythoncom.OleSetClipboard(obj)
            offered = [bool(cb.IsClipboardFormatAvailable(f)) for f in (flags.CF_HDROP, png, flags.CF_DIB, 17)]
            print("Windows Shell HDROP / PNG / DIB / DIBV5", offered)
            require(offered == [True, False, False, False], "expected a file-only Windows Shell copy")
        elif name == "shell_verify":
            cb.OpenClipboard(sender)
            try:
                require(cb.GetClipboardData(flags.CF_HDROP) == (str(sample),), "file copy changed")
                require(not cb.IsClipboardFormatAvailable(png), "listener replaced the clipboard")
            finally:
                cb.CloseClipboard()
        elif name == "local_batch":
            put(paths=others, effect=5)
        elif name == "local_chat" and qt:
            payload = QMimeData()
            payload.setUrls([QUrl.fromLocalFile(str(sample))])
            payload.setText("合成图片")
            qt.clipboard().setMimeData(payload)
            require(cb.IsClipboardFormatAvailable(flags.CF_HDROP), "Qt file list missing")
            require(not any(cb.IsClipboardFormatAvailable(f) for f in (png, flags.CF_DIB, 17)), "Qt offered pixels")
            print("Qt file list with caption, no pixels")
        elif name == "local_chat":
            put("合成图片", paths=[sample])
        elif name == "local_disabled_image":
            put(paths=[sample], img=flags.CF_DIB)
        elif name == "local_partial":
            put(paths=[work / "broken.png", work / "huge.png", work / "missing.jpg", sample])
        elif name == "local_path_text":
            put(str(sample))
        elif name == "local_mixed":
            put(paths=[sample, work / "不是图片.txt"])
        elif name == "local_excess":
            put(paths=[sample] * 11)
        elif name.startswith("local_blocked_"):
            put("合成图片", paths=[sample])
        elif name == "local_cut":
            put(effect=2, delayed=flags.CF_HDROP)
        elif name == "local_private":
            put(fmt=excluded, delayed=flags.CF_HDROP)
        elif name == "local_optout":
            put(fmt=history, delayed=flags.CF_HDROP)
        elif name == "local_secret":
            put("验证码 3421", delayed=flags.CF_HDROP)
        elif name.startswith("local_delayed_"):
            put(delayed=flags.CF_HDROP)
        elif name == "local_verify":
            require(requested == [png], "blocked file list triggered delayed rendering")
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
            if qt:
                qt.processEvents()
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
