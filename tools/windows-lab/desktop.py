"""Run the 1.0.2 desktop process on a disposable, private clipboard.

Run from the repository root. Do not pass a profile or real database path.
"""

import hashlib, io, json, os, shutil, sqlite3, sys, time, winreg, tempfile, subprocess, pathlib
from statistics import median
import psutil
from PIL import Image, ImageDraw
import win32clipboard as cb, win32gui as wg, win32con, win32process
import station

clock = time.perf_counter
root = station.root
lab = station.lab
hashes = {
    "贴友.exe": "9B057FF7001DF0FEC363D5AAA2875621FF4B0D14C76D72A4139DDBB0C4EBD706",
    "resources/app.asar": "018621B0182D7A3B939B5E8EFFDBA0775BFD4F16D686954F78A88963A71114EC",
}


def wait(cond, timeout=6):
    end = clock() + timeout
    while clock() < end:
        value = cond()
        if value:
            return value
        time.sleep(0.005)
    raise TimeoutError(cond.__name__)


def panel(pid):
    found = []

    def check(w, _):
        if (
            win32process.GetWindowThreadProcessId(w)[1] == pid
            and wg.GetClassName(w) == "Chrome_WidgetWin_1"
            and wg.GetWindowText(w) == "贴友"
        ):
            found.append(w)

    wg.EnumWindows(check, None)
    return bool(found)


def put(obj, owner=0):
    station.verify()
    if isinstance(obj, Image.Image):
        buf = io.BytesIO()
        obj.save(buf, format="BMP")
        raw = buf.getvalue()[14:]
    cb.OpenClipboard(owner)
    try:
        cb.EmptyClipboard()
        if isinstance(obj, Image.Image):
            cb.SetClipboardData(win32con.CF_DIB, raw)
        else:
            cb.SetClipboardText(obj, win32con.CF_UNICODETEXT)
    finally:
        cb.CloseClipboard()


def sample(p):
    info = []
    for proc in [p] + p.children(recursive=True):
        try:
            with proc.oneshot():
                m = proc.memory_info()
                io = proc.io_counters()
                info.append(
                    (
                        m.rss,
                        m.private,
                        sum(proc.cpu_times()[:2]),
                        io.write_bytes,
                        io.write_count,
                        io.read_bytes,
                        io.read_count,
                    )
                )
        except psutil.Error:
            if proc.pid == p.pid:
                raise
    keys = (
        "workingSetMiB",
        "privateMiB",
        "cpuSeconds",
        "writeBytes",
        "writes",
        "readBytes",
        "reads",
    )
    out = dict(zip(keys, [sum(col) for col in zip(*info)]))
    for key in keys[:2]:
        out[key] = round(out[key] / 1048576, 3)
    out.update(
        mainWorkingSetMiB=round(info[0][0] / 1048576, 3),
        mainPrivateMiB=round(info[0][1] / 1048576, 3),
        processes=len(info),
    )
    return out


def stat(p, t):
    before = sample(p)
    start = clock()
    time.sleep(t)
    after = sample(p)
    elapsed = clock() - start
    delta = {
        k: after[k] - before[k]
        for k in ("cpuSeconds", "writeBytes", "writes", "readBytes", "reads")
    }
    return dict(
        before=before,
        after=after,
        elapsedSeconds=round(elapsed, 4),
        delta=delta,
        oneCorePercent=round(delta["cpuSeconds"] * 100 / elapsed, 3),
    )


def rows(db):
    if not db.exists():
        return []
    try:
        con = sqlite3.connect(db.as_uri() + "?mode=ro&immutable=1", uri=True)
        try:
            return con.execute(
                "select id,type,length(content),created_at from clips order by id"
            ).fetchall()
        finally:
            con.close()
    except sqlite3.Error:
        return []


def legacy_guard():
    station.verify()
    try:
        with winreg.OpenKey(
            winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Run"
        ) as key:
            value = winreg.QueryValueEx(key, "electron.app.Electron")[0]
            if "node_modules" in value.lower():
                raise RuntimeError("1.0.2 may rewrite an existing Run entry")
    except FileNotFoundError:
        pass


def exercise(p, measure_rows):
    result = dict(emptyIdle=stat(p, 4))
    latencies = []
    first = "    Hello, 贴友！   \r\n"
    last = "这是一份静态的测试文本"
    for i, s in enumerate([first, "今天 15:00 在图书馆二层集合", last]):
        before = clock()
        put(s)
        wait(lambda: len(measure_rows()) == i + 1)
        latencies.append(round((clock() - before) * 1000, 2))
        time.sleep(0.16)
    result["textObservedMs"] = latencies
    previous = measure_rows()
    result["whitespacePreserved"] = previous[0][2] == len(first)
    put(last)
    time.sleep(0.9)
    current = measure_rows()
    result["repeatRefreshed"] = len(current) == 3 and previous[-1][3] < current[-1][3]
    result["textIdle"] = stat(p, 5)
    image = Image.new("RGB", (960, 540), "#2a62a2")
    ImageDraw.Draw(image).ellipse((50, 50, 300, 300), fill="#fbc757")
    before = clock()
    put(image)
    wait(lambda: len(measure_rows()) == 4)
    result["imageObservedMs"] = round((clock() - before) * 1000, 2)
    time.sleep(0.8)
    result["imageIdle"] = stat(p, 8)
    for i in range(20):
        put("TieU burst sample " + str(i))
        time.sleep(0.1)
    time.sleep(1.5)
    result["observedBurstOf20"] = len(measure_rows()) - 4
    result["afterBurst"] = sample(p)
    return result


def legacy():
    legacy_guard()
    base = pathlib.Path(os.environ["TIEU_TESTROOT"]).resolve()
    if base.parent != lab.resolve() or not base.name.startswith("bench-"):
        raise RuntimeError("Invalid path")
    profile = pathlib.Path(tempfile.mkdtemp(dir=base, prefix="profile-"))
    db = profile / "clipboard.db"
    exe = base / "original/贴友.exe"
    start = clock()
    pid, h = station.start(
        [exe, f"--user-data-dir={profile}"],
        {**os.environ, "TEMP": str(profile), "TMP": str(profile)},
    )
    p = psutil.Process(pid)
    wait(db.is_file)
    db_time = round((clock() - start) * 1000, 2)
    wait(lambda: panel(pid))
    window_time = round((clock() - start) * 1000, 2)
    time.sleep(2.5)
    result = exercise(p, lambda: rows(db))
    result.update(dbCreatedMs=db_time, panelHwndMs=window_time)
    result["profileBytes"] = sum(
        f.stat().st_size for f in profile.rglob("*") if f.is_file()
    )
    (profile / "result.json").write_text(json.dumps(result), encoding="utf-8")


def measure(repeat, run_one, product, prepare):
    lab.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(
        dir=lab, prefix="bench-", ignore_cleanup_errors=True
    ) as d:
        base = pathlib.Path(d).resolve()
        prepare(base)
        for i in range(repeat):
            print("sample", i + 1, "of", repeat, flush=True)
            subprocess.run(
                [sys.executable, "-X", "utf8", sys.argv[0], run_one],
                env={**os.environ, "TIEU_TESTROOT": str(base)},
                check=True,
            )
        samples = [
            json.loads(p.read_text("utf-8"))
            for p in sorted(
                base.glob("profile-*/result.json"), key=lambda p: p.stat().st_mtime_ns
            )
        ]
        if len(samples) != repeat:
            raise RuntimeError("Missing measurement")
        for condition in ("emptyIdle", "textIdle", "imageIdle"):
            print(
                condition,
                [
                    median(s[condition]["after"][k] for s in samples)
                    for k in ("processes", "workingSetMiB", "privateMiB")
                ],
                median(s[condition]["oneCorePercent"] for s in samples),
            )
        output = lab / (product + "-desktop.json")
        output.write_text(
            json.dumps(dict(product=product, samples=samples), indent=2) + "\n", "utf-8"
        )
        print("wrote", output.name)


def prepare_legacy(base):
    original = root / "dist/win-unpacked"
    for rel, digest in hashes.items():
        if hashlib.sha256((original / rel).read_bytes()).hexdigest().upper() != digest:
            raise SystemExit("Expected 1.0.2 build")
    shutil.copytree(original, base / "original", ignore=shutil.ignore_patterns("*.log"))


if __name__ == "__main__":
    if sys.argv[1:] == ["--isolated-legacy"]:
        station.run(legacy)
    elif sys.argv[1:] in ([], ["--quick"]):
        measure(
            1 if "--quick" in sys.argv else 5,
            "--isolated-legacy",
            "legacy",
            prepare_legacy,
        )
    else:
        raise SystemExit("See README")
