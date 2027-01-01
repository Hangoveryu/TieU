"""Test Android clipboard formats on the disposable, private lab AVD only.

Run separately from phone.py, with the automatic reader stopped.
"""
import argparse
from pathlib import Path
import shutil
import subprocess
import tempfile

from phone import READER, adb, preflight, shell, tree, until
import station


PACKAGE = "dev.tieu.avdformats"
ACTIVITY = PACKAGE + "/dev.tieu.mobile.Formats"


def build(root, gradle):
    # Compile the actual guards into a disposable no-permission application.
    # Neither the lab activity nor its manifest is part of the shipped app.
    (root / "settings.gradle").write_text("rootProject.name = 'formats'", encoding="utf-8")
    shutil.copy2("mobile/gradle.properties", root)
    header, _ = Path("mobile/build.gradle").read_text(encoding="utf-8").split("project(':app')", 1)
    (root / "build.gradle").write_text(header + """
apply plugin: 'com.android.application'
repositories { google(); mavenCentral() }
android {
  namespace = 'dev.tieu.avdformats'
  compileSdk = 36
  defaultConfig { minSdk = 31; targetSdk = 36 }
}
""", encoding="utf-8")
    main = root / "src/main"
    java = main / "java/dev/tieu/mobile"
    java.mkdir(parents=True)
    for name in ("Clips.java", "TextPolicy.java"):
        shutil.copy2(Path("mobile/app/src/main/java/dev/tieu/mobile") / name, java)
    for helper in ("Formats.java", "Soak.java"):
        shutil.copy2(Path(__file__).with_name(helper), java)
    (main / "AndroidManifest.xml").write_text("""<manifest xmlns:android="http://schemas.android.com/apk/res/android">
  <application android:allowBackup="false">
    <activity android:name="dev.tieu.mobile.Formats" android:exported="true" />
    <activity android:name="dev.tieu.mobile.Soak" android:exported="true" android:launchMode="singleTop" />
  </application>
</manifest>
""", encoding="utf-8")
    subprocess.run([gradle, "--offline", "--console=plain", "assembleDebug"],
                   cwd=root, timeout=90, check=True)
    apk, = (root / "build/outputs/apk/debug").glob("*.apk")
    return apk


def exercise():
    station.verify()
    preflight()
    if shell("getprop ro.hardware") != "ranchu" or shell("pidof " + READER + " || true"):
        raise RuntimeError("Requires a disposable emulator with the reader stopped")
    if shell("pm path " + PACKAGE + " || true"):
        raise RuntimeError("Unexpected existing lab installation")
    with tempfile.TemporaryDirectory(prefix="tieu-formats-") as tmp:
        apk = build(Path(tmp), args.gradle)
        preflight()
        if "Success" not in adb("install", str(apk)):
            raise RuntimeError("Failed to install format checks")
        try:
            shell("am start -W -n " + ACTIVITY)

            def passed():
                for n in tree().iter("node"):
                    label = n.get("text", "")
                    if n.get("package") != PACKAGE or not label.startswith("Formats "):
                        continue
                    if label.startswith("Formats FAIL"):
                        raise RuntimeError("Format check failed after " + label.split()[-1] + " checks")
                    return label == "Formats PASS 9"
                return False

            until(passed, "Missing Android format report")
            print("PASS 9 Android clipboard format and ownership checks")
        finally:
            preflight()
            if "Success" not in adb("uninstall", PACKAGE):
                raise RuntimeError("Could not remove format test application")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--gradle", default="gradle")
    args = parser.parse_args()
    station.run(exercise, 135)
