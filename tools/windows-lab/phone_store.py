"""Run the Android storage matrix on an empty, disposable AVD application UID."""
import argparse
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

from phone import adb, preflight, shell, until
import station

PACKAGE = "dev.tieu.avdstore"
ACTIVITY = PACKAGE + "/dev.tieu.mobile.StoreMatrix"
MOBILE = station.root / "mobile"


def build(root, gradle):
    # Use the production source tree and locked dependencies unchanged. Only
    # the manifest, app ID and matrix activity belong to this isolated fixture.
    sys.path.insert(0, str(MOBILE))
    from build import ZXING, qr_library
    for name in ("gradle.properties", "settings.gradle"):
        shutil.copy2(MOBILE / name, root)
    config = (MOBILE / "build.gradle").read_text(encoding="utf-8")
    config += f"\nproject(':app') {{ android.defaultConfig.applicationId = '{PACKAGE}' }}\n"
    (root / "build.gradle").write_text(config, encoding="utf-8")
    main = root / "app/src/main"
    shutil.copytree(MOBILE / "app/src/main", main)
    shutil.copy2(Path(__file__).with_name("StoreMatrix.java"), main / "java/dev/tieu/mobile")
    libs = root / "app/libs"
    libs.mkdir()
    (libs / ZXING).write_bytes(qr_library(offline=True))
    (main / "AndroidManifest.xml").write_text("""<manifest xmlns:android="http://schemas.android.com/apk/res/android"
    xmlns:tools="http://schemas.android.com/tools">
  <uses-permission tools:node="removeAll" />
  <application android:allowBackup="false">
    <provider tools:node="removeAll" />
    <activity android:name="dev.tieu.mobile.StoreMatrix" android:exported="true" />
  </application>
</manifest>
""", encoding="utf-8")
    subprocess.run([gradle, "--offline", "--console=plain", ":app:assembleDebug"],
                   cwd=root, timeout=150, check=True)
    apk, = (root / "app/build/outputs/apk/debug").glob("*.apk")
    aapt = Path(os.environ["ANDROID_HOME"]) / "build-tools/36.0.0/aapt.exe"
    info = subprocess.check_output([str(aapt), "dump", "badging", str(apk)])
    if not info.startswith(f"package: name='{PACKAGE}' ".encode()) or b"uses-permission" in info:
        raise RuntimeError("Unexpected lab app identity or permission")
    return apk


def exercise():
    station.verify()
    preflight()
    if shell("getprop ro.hardware") != "ranchu" or shell("pm path " + PACKAGE + " || true"):
        raise RuntimeError("Expected a dedicated AVD and fresh test package")
    with tempfile.TemporaryDirectory(prefix="tieu-matrix-") as tmp:
        apk = build(Path(tmp), options.gradle)
        preflight()
        if "Success" not in adb("install", str(apk)):
            raise RuntimeError("Could not install lab application")
        try:
            shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
            shell("am start -W -n " + ACTIVITY)

            def report():
                result = shell("dumpsys activity " + ACTIVITY + " | grep TIEU_STORE || true")
                match = re.fullmatch(r"TIEU_STORE (PASS|FAIL)((?: [0-9]+){2,4})", result)
                if not match:
                    return False
                if match[1] != "PASS":
                    raise RuntimeError("Store matrix failed after cases / line:" + match[2])
                cases, sent, received, pages = map(int, match[2].split())
                if (cases, sent, received, pages) != (20, 1036, 1036, 201):
                    raise RuntimeError("Unexpected test coverage")
                print(f"PASS Android SQLite: {cases} cases, {sent} outgoing, {received} incoming, "
                      f"{pages} replayed pages, cap, filtering, unlock row identity and reopen")
                return True

            until(report, "No completed device matrix", 150)
        finally:
            preflight()
            if "Success" not in adb("uninstall", PACKAGE):
                raise RuntimeError("Could not remove lab application")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--gradle", default="gradle")
    options = parser.parse_args()
    station.run(exercise, 360)
