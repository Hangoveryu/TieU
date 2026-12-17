"""Measure production WPF list behavior in disposable noninteractive stations."""
import argparse
from collections import defaultdict
from contextlib import closing
from datetime import datetime, timezone
from hashlib import sha256
import json
import math
import os
from pathlib import Path
import shutil
import sqlite3
import struct
import subprocess
import sys
import time
import uuid
import zlib

sys.dont_write_bytecode = True
import win32con
import win32event
import win32job
import win32process
import win32service

ROOT = Path.cwd().resolve()
BASE = ROOT / "out/reviews/scale"
BUILD = BASE / "build/bin/TieU.Desktop.Tests/release"
SIZES = (100, 1000, 10000, 100000)
DAY = 86_400_000
EXPAND = [sum(15 << (4 * n) for n in range(8) if value & (1 << n)).to_bytes(4, "big")
          for value in range(256)]


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def images(index):
    """The same numbered grayscale pattern as tools/bench-legacy/workload.cjs."""
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    def png(factor, raw):
        header = struct.pack(">IIBBBBB", 200 * factor, 160 * factor, 1, 0, 0, 0, 0)
        return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
                + chunk(b"IDAT", zlib.compress(raw, 0)) + chunk(b"IEND", b""))

    thumb, full = bytearray(), bytearray()
    for y in range(160):
        row = bytes(((index >> ((column % 3) * 8)) ^ y) & 255 for column in range(25))
        thumb.extend(b"\0" + row)
        full.extend((b"\0" + b"".join(EXPAND[x] for x in row)) * 4)
    return png(1, thumb), png(4, full)


def check_db(db):
    require(db.execute("PRAGMA integrity_check").fetchall() == [("ok",)] and
            not db.execute("PRAGMA foreign_key_check").fetchall(), "bad synthetic database")


def seed(path, count):
    now = int(time.time() * 1000)
    with closing(sqlite3.connect(path.as_uri() + "?mode=rw", uri=True)) as db:
        require(db.execute("SELECT count(*) FROM clips").fetchone() == (0,), "nonempty seed")
        # The schema was created by ClipStore. Fixture construction is outside the timings.
        db.execute("PRAGMA foreign_keys=ON")
        db.execute("PRAGMA max_page_count=65536")
        for begin in range(1, count + 1, 1000):
            clips, pictures = [], []
            for i in range(begin, min(begin + 1000, count + 1)):
                if i % 100 == 10:
                    thumb, blob = images(i)
                    pictures.append((i, thumb, blob))
                    body, kind, width, height = None, 2, 800, 640
                else:
                    body = (f"剪贴板样本 #{i:06d} · 进度更新\n"
                            f"Local history, sample text for repeated searches. 项目记录 {i}。")
                    if i % 100 == 1:
                        body += " PROBE"
                    if i % 20 == 0:
                        body += "\r\n" + "    合成长文本 反复核对缩进和换行。\r\n" * 100 + "深处标记"
                    blob = body.encode("utf-8")
                    kind, width, height = 0, 0, 0
                age = int((count - i + .5) * 4 * DAY / count)
                # Keep the three-day boundary stable for independent runs of the same seed.
                age = max(age, 3 * DAY + 3600000) if i <= count // 4 else min(age, 3 * DAY - 3600000)
                clips.append((i, kind, body, sha256(blob).digest(), "", now - age,
                              int(i % 50 == 2), width, height, len(blob)))
            with db:
                db.executemany("INSERT INTO clips(id,kind,content,digest,source,created_at,pinned,width,height,byte_count)"
                               " VALUES(?,?,?,?,?,?,?,?,?,?)", clips)
                db.executemany("INSERT INTO image_data(clip_id,thumb,png) VALUES(?,?,?)", pictures)
        require(db.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchone()[0] == 0, "WAL checkpoint failed")
        check_db(db)
        totals = db.execute("SELECT count(*),sum(pinned),sum(kind=2),sum(kind=0 AND byte_count>4000),"
                            "sum(byte_count),max(CASE WHEN kind=0 THEN byte_count END) FROM clips").fetchone()
        require(totals[:4] == (count, count // 50, count // 100, count // 20), "seed ratios")
        require(db.execute("SELECT count(*) FROM image_data").fetchone()[0] == totals[2], "missing images")
    require(path.stat().st_size < 256 * 1024**2, "seed over budget")
    return dict(rows=count, pinned=totals[1], images=totals[2], longTexts=totals[3],
                contentBytes=totals[4], maxTextBytes=totals[5], fileBytes=path.stat().st_size)


def verify_clear(path, count):
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
        check_db(db)
        require(db.execute("SELECT count(*),sum(pinned),sum(id%50=2) FROM clips").fetchone() ==
                (count // 50,) * 3, "pinned history changed")
        require(db.execute("SELECT count(*) FROM image_data").fetchone() == (0,), "orphan images")


def launch(work, name, phase, count):
    """Suspended creation in a fresh station, assignment before first instruction."""
    old = win32service.GetProcessWindowStation()
    station = win32service.CreateWindowStation(name, 0, 0x37F, None)
    desktop = job = event = hp = ht = None
    try:
        try:
            station.SetProcessWindowStation()
            desktop = win32service.CreateDesktop("Synthetic", 0, 0x1FF, None)
        finally:
            old.SetProcessWindowStation()
        job = win32job.CreateJobObject(None, name + "-job")
        limit = win32job.JobObjectExtendedLimitInformation
        info = win32job.QueryInformationJobObject(job, limit)
        info["BasicLimitInformation"]["LimitFlags"] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        win32job.SetInformationJobObject(job, limit, info)
        event = win32event.CreateEvent(None, True, False, "Local\\TieU.Scale." + name)
        startup = win32process.STARTUPINFO()
        startup.lpDesktop = name + r"\Synthetic"
        env = {**os.environ, "TIEU_DESKTOP": startup.lpDesktop, "TIEU_SCALE_ID": work.name[4:],
               "TIEU_SCALE_PHASE": phase}
        exe = str(work / "bin/TieU.Desktop.Tests.exe")
        cmd = subprocess.list2cmdline([exe, "--scale", str(count)])
        flags = win32con.CREATE_NO_WINDOW | 0x400 | win32con.CREATE_SUSPENDED
        start = time.perf_counter()
        hp, ht, _, _ = win32process.CreateProcess(exe, cmd, None, None, False, flags, env, str(work), startup)
        try:
            win32job.AssignProcessToJobObject(job, hp)
        except BaseException:
            win32process.TerminateProcess(hp, 1)
            raise
        win32process.ResumeThread(ht)
        startup_ms = None
        if phase == "trial":
            state = win32event.WaitForMultipleObjects([event, hp], False, 30000)
            if state == win32event.WAIT_OBJECT_0:
                startup_ms = round((time.perf_counter() - start) * 1000, 4)
            else:
                require(state != win32event.WAIT_TIMEOUT, "first-list timeout")
        require(win32event.WaitForSingleObject(hp, 150000) == win32event.WAIT_OBJECT_0, "trial timeout")
        require(win32process.GetExitCodeProcess(hp) == 0, "test process failed")
        peak = win32job.QueryInformationJobObject(job, limit)["PeakProcessMemoryUsed"]
        return startup_ms, round(peak / 1024**2, 4)
    finally:
        for handle in (job, event, hp, ht):
            if handle:
                handle.Close()
        if desktop:
            desktop.CloseDesktop()
        station.CloseWindowStation()


def sample(work, count, source=None):
    require(shutil.disk_usage(work).free > 1024**3, "need at least 1 GiB of free space")
    name = "TieULab-" + uuid.uuid4().hex
    folder = work / "out/lab" / name
    folder.mkdir()
    path = folder / "history.sqlite3"
    log = folder.with_suffix(".log")
    require(folder.resolve() == folder and log.resolve() == log, "unexpected redirect")
    if source:
        shutil.copyfile(source, path)
    try:
        startup, peak = launch(work, name, "trial" if source else "schema", count)
        lines = log.read_text(encoding="utf-8-sig").splitlines()
        if not source:
            require(lines[-1] == "SCHEMA", "schema phase failed")
            return path
        require(startup and lines[-1].startswith(f"PASS scale {count} checks "), "missing trial result")
        metrics = defaultdict(list)
        metrics["processToListMs"].append(startup)
        metrics["peakCommitMiB"].append(peak)
        metrics["checks"].append(int(lines[-1].split()[-1]))
        for line in lines[1:-1]:
            if line.startswith("scale "):
                _, key, number = line.split()
                value = float(number)
                require(math.isfinite(value), "invalid measurement")
                metrics[key].append(value)
        verify_clear(path, count)
        return metrics
    except BaseException:
        if log.is_file():
            lines = log.read_text(encoding="utf-8-sig", errors="replace").splitlines()
            print("\n".join(line for line in lines[-48:] if not line.startswith(("   ", "--- "))))
        raise
    finally:
        if source:
            discard_db(path, work)


def discard_db(path, work):
    require(path.parent.parent == work / "out/lab" and path.name == "history.sqlite3" and
            path.parent.name.startswith("TieULab-") and path.resolve() == path, "unexpected database path")
    for suffix in ("", "-wal", "-shm", "-journal"):
        file = path.with_name(path.name + suffix)
        require(file.resolve() == file, "redirected synthetic file")
        file.unlink(missing_ok=True)


def summarize(trials):
    require(all(t.keys() == trials[0].keys() for t in trials), "inconsistent metrics")
    stats = {}
    for key in sorted(trials[0]):
        values = sorted(v for trial in trials for v in trial[key])
        n = len(values)
        stats[key] = dict(n=n, p50=values[math.ceil(n * .5) - 1], p95=values[math.ceil(n * .95) - 1],
                          min=values[0], max=values[-1], samples=[trial[key] for trial in trials])
    return stats


def write_report(work, report):
    # Keep all trials for verification while limiting the diff to one line per metric.
    lines = json.dumps({k: v for k, v in report.items() if k != "sizes"}, indent=2)[:-2]
    blocks = []
    for size, data in report["sizes"].items():
        metrics = ",\n".join(f'        "{k}": {json.dumps(v)}' for k, v in data["metrics"].items())
        blocks.append(f'    "{size}": {{\n      "fixture": {json.dumps(data["fixture"])},\n'
                      '      "metrics": {\n' + metrics + "\n      }\n    }")
    content = lines + ',\n  "sizes": {\n' + ",\n".join(blocks) + "\n  }\n}\n"
    require(json.loads(content) == report, "invalid report serialization")
    (work / "report.json").write_text(content, encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sizes", type=int, nargs="+", choices=SIZES, default=SIZES)
    parser.add_argument("--rounds", type=int, choices=range(1, 21), default=5)
    args = parser.parse_args()
    require(Path(__file__).resolve() == ROOT / "tools/windows-lab/scale.py", "run from repository root")
    require(not os.environ.get("TIEU_DESKTOP") and len(set(args.sizes)) == len(args.sizes), "invalid arguments")
    require(BUILD.resolve() == BUILD and (BUILD / "TieU.Desktop.Tests.exe").is_file(), "build isolated Release first")
    nonce = uuid.uuid4().hex
    work = BASE / ("run-" + nonce)
    work.mkdir()
    (work / "bin").mkdir()
    (work / "out/lab").mkdir(parents=True)
    (work / "nonce").write_text(nonce, encoding="ascii")
    components = {}
    for source in sorted(BUILD.iterdir()):
        if source.suffix.lower() in (".dll", ".exe", ".config"):
            require(source.resolve() == source and source.is_file(), "unexpected build artifact")
            target = work / "bin" / source.name
            shutil.copyfile(source, target)
            components[source.name] = sha256(target.read_bytes()).hexdigest()
    print("Snapshot", work.relative_to(ROOT), flush=True)
    report = dict(startedUtc=datetime.now(timezone.utc).isoformat(timespec="seconds"),
                  osBuild=sys.getwindowsversion().build, seedSqlite=sqlite3.sqlite_version, rounds=args.rounds,
                  quantiles="nearest rank, pooled by action", componentsSha256=components, sizes={})
    for count in args.sizes:
        path = sample(work, count)
        try:
            fixture = seed(path, count)
            trials = []
            print(f"{count:6} seed {fixture['fileBytes'] / 1024**2:.2f} MiB", flush=True)
            for r in range(args.rounds):
                trial = sample(work, count, path)
                trials.append(trial)
                print(f"{count:6} {r + 1}/{args.rounds}  startup {trial['processToListMs'][0]:.1f} ms  "
                      f"containers {trial['maxContainers'][0]:.0f}  peak commit {trial['peakCommitMiB'][0]:.1f} MiB",
                      flush=True)
            report["sizes"][str(count)] = dict(fixture=fixture, metrics=summarize(trials))
            report["finishedUtc"] = datetime.now(timezone.utc).isoformat(timespec="seconds")
            write_report(work, report)
        finally:
            discard_db(path, work)


if __name__ == "__main__":
    main()
