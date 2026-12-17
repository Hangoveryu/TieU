"""Run the input transport fixture only in a new, noninteractive window station."""
import ctypes as c
import os
from pathlib import Path
import sys
import time
import traceback
import uuid

sys.dont_write_bytecode = True
root = Path.cwd()
if Path(__file__).resolve().parent != root / "tools" / "input-lab":
    raise RuntimeError("Run from the repository root")
sys.path.insert(0, str(root / "tools" / "windows-lab"))
import station
from station import win32event, win32job, win32process, win32service

exe = root / "tests/TieU.Input.Tests/bin/Release/net48/TieU.Input.Tests.exe"


def fixture():
    station.verify()
    import win32api
    import win32clipboard
    import win32gui

    if station.user32.CountClipboardFormats():
        raise RuntimeError("The synthetic station must start empty")
    instance = win32api.GetModuleHandle(None)
    send = station.user32.SendMessageW
    send.argtypes = (c.c_void_p, c.c_uint, c.c_size_t, c.c_ssize_t)
    send.restype = c.c_ssize_t
    expected = ""
    fragment = "  贴友 input 📝  "
    count = 0

    def write_sample():
        station.verify()
        win32clipboard.OpenClipboard(window)
        try:
            win32clipboard.EmptyClipboard()
            win32clipboard.SetClipboardText(fragment, 13)
        finally:
            win32clipboard.CloseClipboard()

    def own_text(handle):
        if handle not in (editor, other):
            raise RuntimeError("Only the two synthetic Edit controls may be inspected")
        text = c.create_unicode_buffer(512)
        send(handle, 0x000D, len(text), c.addressof(text))
        return text.value

    def messages(hwnd, msg, wparam, lparam):
        nonlocal fragment, count, expected
        if msg == 0x8001:
            expected += fragment
            if own_text(editor) != expected or own_text(other):
                return 0
            count += 1
            fragment = f"[{count:02d}]"
            write_sample()
            return 1
        if msg == 0x8002:
            win32gui.SetFocus(other)
            return int(win32gui.GetFocus() == other)
        if msg == 0x8003:
            win32gui.SetFocus(editor)
            send(editor, 0xCC, 0x25CF, 0)  # EM_SETPASSWORDCHAR
            return 1
        if msg in (0x8004, 0x8005):
            send(editor, 0xCC, 0, 0)
            send(editor, 0xCF, int(msg == 0x8004), 0)  # EM_SETREADONLY
            return 1
        if msg == 0x8006:
            win32gui.DestroyWindow(editor)
            return 1
        return win32gui.DefWindowProc(hwnd, msg, wparam, lparam)

    wc = win32gui.WNDCLASS()
    wc.hInstance = instance
    wc.lpszClassName = "TieU.Input.Synthetic"
    wc.lpfnWndProc = messages
    atom = win32gui.RegisterClass(wc)
    window = win32gui.CreateWindowEx(
        0, atom, "", 0x10CF0000, 48, 48, 560, 350, 0, 0, instance, None
    )
    try:
        def new_edit(y):
            return win32gui.CreateWindowEx(
                0x200, "EDIT", "", 0x50000080, 12, y, 465, 32, window, 0, instance, None
            )

        editor = new_edit(20)
        other = new_edit(74)
        win32gui.ShowWindow(window, 5)
        print("fixture visible flags", bool(win32gui.GetWindowLong(window, -16) & 0x10000000),
              bool(win32gui.IsWindowVisible(window)), bool(win32gui.IsWindowVisible(editor)))
        win32gui.SetActiveWindow(window)
        win32gui.SetFocus(editor)
        if win32gui.GetFocus() != editor:
            raise RuntimeError("Cannot focus synthetic editor")
        write_sample()
        env = {
            **os.environ,
            "TIEU_TEST_ROOT": str(window),
            "TIEU_TEST_EDIT": str(editor),
            "TIEU_TEST_OWNER": str(os.getpid()),
        }
        _, child = station.start([exe, "--private"], env)
        try:
            deadline = time.monotonic() + 15
            while win32event.MsgWaitForMultipleObjects(
                (child,), False, 100, 0x04FF
            ) != win32event.WAIT_OBJECT_0:
                win32gui.PumpWaitingMessages()
                if time.monotonic() >= deadline:
                    raise TimeoutError("private fixture timed out")
            code = win32process.GetExitCodeProcess(child)
            print("verified fixture deliveries", count)
            return code or (0 if count == 30 else 4)
        finally:
            child.Close()
    finally:
        win32gui.DestroyWindow(window)
        win32gui.UnregisterClass(wc.lpszClassName, instance)


def private_run():
    station.verify()
    path = exe.parent / (station.station_name() + ".fixture")
    with path.open("x", encoding="utf-8") as result:
        sys.stdout = sys.stderr = result
        try:
            return fixture()
        except BaseException:
            traceback.print_exc()
            return 1


def launch():
    # 复用 station 的建进程和验证函数。外层进程无需读取交互站的剪贴板序号。
    if not exe.is_file():
        raise FileNotFoundError("Build TieU.Input.Tests in Release first")
    name = "TieULab-" + uuid.uuid4().hex
    original = win32service.GetProcessWindowStation()
    private = win32service.CreateWindowStation(name, 0, 0x37F, None)
    try:
        private.SetProcessWindowStation()
        desktop = win32service.CreateDesktop("Synthetic", 0, 0x1FF, None)
    finally:
        original.SetProcessWindowStation()
    job = win32job.CreateJobObject(None, name + "-job")
    info = win32job.QueryInformationJobObject(job, win32job.JobObjectExtendedLimitInformation)
    info["BasicLimitInformation"]["LimitFlags"] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    win32job.SetInformationJobObject(job, win32job.JobObjectExtendedLimitInformation, info)
    env = {**os.environ, "TIEU_DESKTOP": name + r"\Synthetic", "PYTHONDONTWRITEBYTECODE": "1"}
    hp = ht = None
    try:
        hp, ht, _, _ = station.create(
            [sys.executable, "-B", "-X", "utf8", __file__, "--fixture"],
            env["TIEU_DESKTOP"], env, True
        )
        win32job.AssignProcessToJobObject(job, hp)
        win32process.ResumeThread(ht)
        if win32event.WaitForSingleObject(hp, 23000) != win32event.WAIT_OBJECT_0:
            raise TimeoutError("private test timed out")
        return win32process.GetExitCodeProcess(hp)
    finally:
        job.Close()
        if hp:
            hp.Close()
        if ht:
            ht.Close()
        desktop.CloseDesktop()
        private.CloseWindowStation()
        for suffix in (".fixture", ".report"):
            path = exe.parent / (name + suffix)
            if path.is_file() and path.resolve().parent == exe.parent.resolve():
                print(path.read_text(encoding="utf-8-sig", errors="replace"), end="")
                path.unlink()


if __name__ == "__main__":
    if sys.argv[1:] == ["--fixture"]:
        sys.exit(private_run())
    if sys.argv[1:] or "TIEU_DESKTOP" in os.environ:
        sys.exit(2)
    sys.exit(launch())
