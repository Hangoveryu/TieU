"""One-off instrumented apk for the disposable wake lab. Never package this build."""
import argparse
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
MOBILE = ROOT / "mobile"
TAG = "TieUWakeLab"

# Only fixed labels, no values from callbacks. Refuse to guess if source moved.
MARKS = {
    "SyncService": [
        ("main.removeCallbacks(unlock);", "broadcast"),
        ("if (screenOn) sync.screenOn();", "wakecheck"),
    ],
    "SyncLink": [
        ("Wire.Batch batch = wire.exchange", "request"),
        ("wake.succeeded(batch.after);", "reply"),
        ("downlink.exchanged(", "merged"),
    ],
    "Sync": [
        ("unlockedAt = SystemClock.elapsedRealtime();", "unlocked"),
        ("week.count(WeekStats.Counter.HELD, 1);", "held"),
        ("copy.row = row;", "row"),
        ("if (copy == null || !readyForUnlock(copy)", "check"),
        ("try { stored = store.remoteText(", "read"),
        ("access.apply(link, null,", "release"),
        ("if (!automatic || !receiving) { showReceipt", "arrived"),
    ],
    "ClipboardAccess": [("remote.apply(text,", "authorized")],
    "AuthorizedReader": [
        ("boolean attempted = false, confirmed = false;", "reader"),
        ("Clips.write(manager, text, tag);", "writing"),
        ("ClipDescription written = manager.getPrimaryClipDescription();", "written"),
    ],
}


def instrument(src):
    for cls, points in MARKS.items():
        path = src / "main/java/dev/tieu/mobile" / (cls + ".java")
        source = path.read_text(encoding="utf-8")
        for fragment, name in points:
            anchor = r"^([ ]*)(?=" + re.escape(fragment) + ")"
            marker = f'android.util.Log.i("{TAG}", "{name} " + android.os.SystemClock.elapsedRealtime());'
            source, count = re.subn(anchor, lambda m: m[1] + marker + "\n" + m[1], source, flags=re.M)
            if count != 1:
                raise RuntimeError(f"Review trace point {cls}.{name}: found {count}")
        path.write_text(source, encoding="utf-8")


def build(gradle):
    # The ordinary build script resolves its input and output relative to itself.
    with tempfile.TemporaryDirectory(prefix="tieu-timing-") as temp:
        root = Path(temp)
        work = root / "mobile"
        shutil.copytree(MOBILE / "app/src", work / "app/src")
        instrument(work / "app/src")
        for name in ("build.py", "build.gradle", "settings.gradle", "gradle.properties",
                     ".gradle/core-3.5.3.jar"):
            (work / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(MOBILE / name, work / name)
        gradle_file = work / "build.gradle"
        original = gradle_file.read_text(encoding="utf-8")
        labeled = original.replace("-preview'", "-wake-lab'")
        if labeled == original:
            raise RuntimeError("Cannot mark timing build")
        gradle_file.write_text(labeled, encoding="utf-8")
        subprocess.run([sys.executable, str(work / "build.py"), "--offline", "--gradle", gradle],
                       cwd=root, check=True)
        target = ROOT / "out/android-lab/wake-lab.apk"
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(root / "out/mobile/TieU-Android.apk", target)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--gradle", default="gradle")
    build(parser.parse_args().gradle)
