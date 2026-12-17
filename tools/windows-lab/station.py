"""Run local UI/clipboard tests in their own Win32 window station.
No data is read from or written to the interactive clipboard.
"""

import ctypes as c, os, sys, pathlib, uuid, subprocess, traceback
import win32con, win32job, win32process, win32service, win32event

root = pathlib.Path.cwd()
lab = root / "out/lab"
user32 = c.WinDLL("user32", use_last_error=True)


def station_name():
    name = c.create_unicode_buffer(256)
    h = win32service.GetProcessWindowStation()
    if not user32.GetUserObjectInformationW(
        c.c_void_p(int(h)), 2, name, c.sizeof(name), None
    ):
        raise c.WinError(c.get_last_error())
    return name.value


def create(argv, desktop, env, suspended=False):
    startup = win32process.STARTUPINFO()
    startup.lpDesktop = desktop
    cmdline = subprocess.list2cmdline([str(a) for a in argv])
    flags = (
        win32con.CREATE_NO_WINDOW
        | 0x400
        | (win32con.CREATE_SUSPENDED if suspended else 0)
    )
    return win32process.CreateProcess(
        None, cmdline, None, None, False, flags, env, str(root), startup
    )


def start(argv, env=None):
    verify()
    hp, ht, pid, _ = create(argv, os.environ["TIEU_DESKTOP"], env or dict(os.environ))
    ht.Close()
    return pid, hp


def verify():
    actual = station_name()
    expected = os.environ.get("TIEU_DESKTOP", "").split("\\")[0]
    if actual != expected or not actual.startswith("TieULab-") or len(actual) != 40:
        raise RuntimeError("This test requires a fresh private window station")


def run(main, timeout=90):
    if os.environ.get("TIEU_DESKTOP"):
        verify()
        p = pathlib.Path(os.environ["TIEU_REPORT"])
        if p.resolve() != (lab / (station_name() + ".txt")).resolve():
            raise RuntimeError("Invalid report location")
        with p.open("x", encoding="utf-8", buffering=1) as f:
            sys.stdout = sys.stderr = f
            try:
                print(
                    "isolated:",
                    station_name(),
                    user32.GetSystemMetrics(0),
                    user32.GetSystemMetrics(1),
                )
                if user32.CountClipboardFormats():
                    raise RuntimeError("unexpected content before test")
                main()
            except BaseException:
                traceback.print_exc()
                sys.exit(1)
        return
    lab.mkdir(exist_ok=True, parents=True)
    name = "TieULab-" + uuid.uuid4().hex
    path = lab / (name + ".txt")
    old = win32service.GetProcessWindowStation()
    station = win32service.CreateWindowStation(name, 0, 0x37F, None)
    try:
        station.SetProcessWindowStation()
        d = win32service.CreateDesktop("Synthetic", 0, 0x1FF, None)
    finally:
        old.SetProcessWindowStation()
    job = win32job.CreateJobObject(None, name + "-job")
    info = win32job.QueryInformationJobObject(
        job, win32job.JobObjectExtendedLimitInformation
    )
    info["BasicLimitInformation"][
        "LimitFlags"
    ] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    win32job.SetInformationJobObject(
        job, win32job.JobObjectExtendedLimitInformation, info
    )
    env = {**os.environ, "TIEU_DESKTOP": name + r"\Synthetic", "TIEU_REPORT": str(path)}
    env.pop("ELECTRON_RUN_AS_NODE", None)
    hp = ht = None
    rc = 1
    try:
        seq = user32.GetClipboardSequenceNumber()
        hp, ht, pid, tid = create(
            [sys.executable, "-X", "utf8", *sys.argv], env["TIEU_DESKTOP"], env, True
        )
        win32job.AssignProcessToJobObject(job, hp)
        win32process.ResumeThread(ht)
        state = win32event.WaitForSingleObject(hp, int(timeout * 1000))
        if state == win32event.WAIT_TIMEOUT:
            print("Test timed out after", timeout)
        else:
            rc = win32process.GetExitCodeProcess(hp)
        print(
            "interactive clipboard sequence unchanged:",
            user32.GetClipboardSequenceNumber() == seq,
        )
    finally:
        job.Close()
        if hp:
            hp.Close()
        if ht:
            ht.Close()
        d.CloseDesktop()
        station.CloseWindowStation()
        if path.is_file():
            print(path.read_text(encoding="utf-8", errors="replace"))
            path.unlink()
    sys.exit(rc)
