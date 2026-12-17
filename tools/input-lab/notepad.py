"""Exercise only a fresh Win10 Notepad in station.run's noninteractive desktop and Job."""
import ctypes as c
import math
import os
from pathlib import Path
import statistics
import sys
import time

sys.dont_write_bytecode = True
root = Path.cwd()
if Path(__file__).resolve().parent != root / "tools" / "input-lab" or sys.argv[1:] not in ([], ["--line-endings"]):
    raise RuntimeError("Run from the repository root, optionally with --line-endings")
sys.path.insert(0, str(root / "tools" / "windows-lab"))
import station

sender = root / "tests/TieU.Input.Tests/bin/Release/net48/TieU.Input.Tests.exe"
samples = [
    "  贴友　中文  ",
    "\r\n\t第一层\r\n    第二层\r\n",
    "  中文和 English  ",
    "📝😀👩‍💻 𠮷",
    "\r\n\r\n",
    "\t  ",
    "e\u0301 — 中文标点，。！\r\n",
    "\tif (就绪) {\r\n    return \"完成\";\r\n}\r\n",
] + [f"  [{i:02d}] 连续📎  " for i in range(1, 23)]
probe_endings = bool(sys.argv[1:])
if probe_endings:
    samples = ["a\nb", "c\rd", "e\r\nf", "g\nh\ri\r\nj", "k\n\nl", "m\r\rn", "o\r\n\r\np"]


def require(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def fixture():
    station.verify()
    import pywintypes
    import win32api
    import win32clipboard as clip
    import win32gui as gui
    from station import win32con, win32event, win32job, win32process

    version = sys.getwindowsversion()
    require(version.major == 10 and version.minor == 0 and 10240 <= version.build <= 19045
            and version.product_type == 1 and c.sizeof(c.c_void_p) == 8, "Win10 x64 client required")
    require(station.user32.CountClipboardFormats() == 0, "station must be empty")
    desktop = os.environ["TIEU_DESKTOP"]
    name = station.station_name()
    require(desktop == name + r"\Synthetic", "unexpected desktop")
    notebook = Path(win32api.GetSystemDirectory()) / "notepad.exe"
    require(notebook.is_file() and sender.is_file(), "missing system Notepad or Release test binary")
    kernel = c.WinDLL("kernel32", use_last_error=True)
    user = station.user32
    send = user.SendMessageTimeoutW
    send.argtypes = (c.c_void_p, c.c_uint, c.c_size_t, c.c_ssize_t, c.c_uint, c.c_uint, c.POINTER(c.c_size_t))
    send.restype = c.c_ssize_t

    def member(process):
        job = win32job.OpenJobObject(4, False, name + "-job")
        try:
            require(win32job.IsProcessInJob(process, job), "outside private job")
            info = win32job.QueryInformationJobObject(job, win32job.JobObjectExtendedLimitInformation)
            require(info["BasicLimitInformation"]["LimitFlags"] & win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                    "missing private job cleanup")
        finally:
            job.Close()

    def launch(argv, env):
        station.verify()
        hp, ht, pid, tid = station.create(argv, desktop, env, True)
        try:
            member(hp)
            path = c.create_unicode_buffer(1024)
            length = c.c_uint(len(path))
            handle = c.c_void_p(int(hp))
            require(kernel.QueryFullProcessImageNameW(handle, 0, path, c.byref(length))
                    and Path(path.value) == argv[0], "unexpected child image")
            times = [c.c_ulonglong() for _ in range(4)]
            require(kernel.GetProcessTimes(handle, *(c.byref(v) for v in times)), "creation time unavailable")
            win32process.ResumeThread(ht)
            return hp, pid, tid, times[0].value
        finally:
            ht.Close()

    member(win32api.GetCurrentProcess())
    app, pid, tid, birth = launch([notebook], dict(os.environ))

    def ours(hwnd):
        return tuple(win32process.GetWindowThreadProcessId(hwnd)) == (tid, pid)

    def locate():
        station.verify()
        require(win32event.WaitForSingleObject(app, 0) == win32event.WAIT_TIMEOUT, "Notepad exited")
        windows = []
        try:
            gui.EnumThreadWindows(tid, lambda h, _: windows.append(h) or True, None)
        except pywintypes.error as error:
            if error.winerror == 0:
                return None
            raise
        visible = [h for h in windows if gui.GetWindowLong(h, -16) & 0x10000000]
        if not visible:
            return None
        require(len(visible) == 1, "ambiguous main window")
        top = visible[0]
        require(ours(top) and gui.GetClassName(top) == "Notepad" and not gui.GetWindow(top, 4),
                "unexpected main window")
        children = []
        gui.EnumChildWindows(top, lambda h, _: children.append(h) or True, None)
        edits = []
        for h in children:
            require(ours(h) and gui.GetParent(h) == top, "unexpected control parent")
            kind = gui.GetClassName(h)
            require(kind in ("Edit", "msctls_statusbar32"), "unexpected control")
            if kind == "Edit":
                edits.append(h)
        require(len(edits) <= 1, "ambiguous Edit")
        if not edits:
            return None
        return top, edits[0]

    deadline = time.monotonic() + 5
    pair = locate()
    while not pair and time.monotonic() < deadline:
        time.sleep(.02)
        pair = locate()
    require(pair, "no new Notepad/Edit pair")
    top, edit = pair
    if not user.IsZoomed(c.c_void_p(top)):
        require(user.ShowWindowAsync(c.c_void_p(top), 3), "maximize failed")
    while not user.IsZoomed(c.c_void_p(top)) and time.monotonic() < deadline:
        time.sleep(.02)

    def inspect(msg, wparam=0, lparam=0):
        require(ours(edit) and gui.GetParent(edit) == top, "lost editor")
        result = c.c_size_t()
        require(send(edit, msg, wparam, lparam, 0x23, 300, c.byref(result)), "editor query timed out")
        return result.value

    def exact_text(expected):
        require(locate() == pair and user.IsZoomed(c.c_void_p(top)), "identity or maximization changed")
        raw = expected.encode("utf-16-le")
        units = len(raw) // 2
        if inspect(0x000e) != units:
            return False
        text = c.create_string_buffer(len(raw) + 4)
        if inspect(0x000d, units + 2, c.addressof(text)) != units or text.raw[:len(raw) + 2] != raw + b"\0\0":
            return False
        require(inspect(0x00b0) == ((units << 16) | units), "selection not collapsed at end")
        return True

    require(exact_text(""), "nonempty Notepad")
    require(inspect(0x00b8) == 0 and inspect(0x00d2) == 0, "non-empty or protected control")
    cumulative = ""
    elapsed, evidence, endings, rows = [], [], [], []
    pending = False
    failure = None

    def protocol(hwnd, message, index, payload):
        nonlocal pending, cumulative, failure
        if message not in (0x8101, 0x8102):
            return gui.DefWindowProc(hwnd, message, index, payload)
        try:
            station.verify()
            require(index == len(elapsed) and 0 <= index < len(samples), "unexpected delivery index")
            if message == 0x8101:
                require(not pending and not failure, "duplicate write")
                require(exact_text(cumulative), "changed between writes")
                clip.OpenClipboard(hwnd)
                try:
                    clip.EmptyClipboard()
                    clip.SetClipboardText(samples[index], win32con.CF_UNICODETEXT)
                finally:
                    clip.CloseClipboard()
                require(clip.GetClipboardOwner() == hwnd, "lost synthetic owner")
                # Exclude any conversion by the synthetic publisher itself before attributing an EOL change.
                clip.OpenClipboard(hwnd)
                try:
                    require(clip.GetClipboardData(win32con.CF_UNICODETEXT) == samples[index],
                            "clipboard readback differs from synthetic input")
                finally:
                    clip.CloseClipboard()
                pending = True
                return clip.GetClipboardSequenceNumber()
            require(pending and not failure, "missing write")
            sample = samples[index]
            options = [("exact", sample)]
            if probe_endings:
                lines = sample.replace("\r\n", "\n").replace("\r", "\n")
                for kind, separator in (("CRLF", "\r\n"), ("LF", "\n"), ("CR", "\r")):
                    options.append((kind, lines.replace("\n", separator)))
            for kind, value in options:
                if exact_text(cumulative + value):
                    cumulative += value
                    endings.append(kind)
                    break
            else:
                raise RuntimeError(f"UTF-16 mismatch at item {index + 1}")
            pending = False
            elapsed.append((payload >> 8) / 10000)
            evidence.append(payload & 255)
            rows.append(inspect(0x00c9, -1))  # EM_LINEFROMCHAR for the collapsed selection
            return 1
        except Exception as error:
            failure = error
            return 0

    window = win32api.GetModuleHandle(None)
    wc = gui.WNDCLASS()
    wc.hInstance, wc.lpszClassName, wc.lpfnWndProc = window, "TieU.Notepad." + name, protocol
    atom = gui.RegisterClass(wc)
    host = gui.CreateWindowEx(0, atom, "", 0, 0, 0, 0, 0, -3, 0, window, None)
    try:
        ids = dict(PID=pid, TID=tid, ROOT=top, EDIT=edit, BIRTH=birth, RUNNER=os.getpid(), HOST=host, COUNT=len(samples))
        env = {**os.environ, **{"TIEU_NP_" + k: str(v) for k, v in ids.items()}}
        child, _, _, _ = launch([sender, "--private-notepad"], env)
        try:
            deadline = time.monotonic() + 12
            while win32event.MsgWaitForMultipleObjects(
                    (child,), False, 100, 0x04ff) != win32event.WAIT_OBJECT_0:
                gui.PumpWaitingMessages()
                require(time.monotonic() < deadline, "isolated sender timed out")
            code = win32process.GetExitCodeProcess(child)
            if failure:
                raise failure
            require(code == 0, f"sender rejected at stage {code}, accepted {len(elapsed)}")
            require(not pending and len(elapsed) == len(samples), "missing acknowledgements")
            if probe_endings:
                print("EOL probe LF CR CRLF mixed LF2 CR2 CRLF2", endings)
            else:
                require(exact_text("".join(samples)), "final UTF-16 mismatch")
            print("Notepad direct", len(elapsed), "exact", endings.count("exact"),
                  "maximized and selection at end", len(elapsed),
                  "UTF16 units", len(cumulative.encode("utf-16-le")) // 2)
            labels = ("active", "focus", "caret", "caret_inside", "visible", "native_eligible", "caret_moved")
            print("GUI", {label: sum(bool(flag & 1 << i) for flag in evidence) for i, label in enumerate(labels)})
            print("selected line range", min(rows), max(rows), "distinct lines", len(set(rows)))
            print(f"DirectPaste ms first={elapsed[0]:.4f} p50={statistics.median(elapsed):.4f}",
                  f"p95={sorted(elapsed)[math.ceil(len(elapsed) * .95) - 1]:.4f} max={max(elapsed):.4f}")
            print("COMPLETE EOL probe" if probe_endings else "PASS private Notepad")
        finally:
            child.Close()
    finally:
        app.Close()
        gui.DestroyWindow(host)
        gui.UnregisterClass(wc.lpszClassName, window)


if __name__ == "__main__":
    station.run(fixture, timeout=25)
