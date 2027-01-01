"""Compile TieU in an ASCII-only tree to avoid Windows AIDL depfile corruption."""
import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import urllib.request
from xml.etree import ElementTree

MOBILE = Path(__file__).resolve().parent
ZXING = "core-3.5.3.jar"
DIGEST = "8d8064c1636fdaef7189dd9055c7d59950a8940a12f2293956446ec3c109fd82"


def qr_library(offline):
    cache = MOBILE / ".gradle" / ZXING
    if cache.is_file():
        data = cache.read_bytes()
    elif offline:
        raise RuntimeError("Missing ZXing. Run once without --offline to seed the cache.")
    else:
        url = f"https://repo.maven.apache.org/maven2/com/google/zxing/core/3.5.3/{ZXING}"
        with urllib.request.urlopen(url, timeout=30) as response:
            data = response.read(1_000_000)
    if hashlib.sha256(data).hexdigest() != DIGEST:
        raise RuntimeError(f"Unexpected ZXing SHA-256. Check {cache}.")
    if not cache.exists():
        cache.parent.mkdir(exist_ok=True)
        cache.write_bytes(data)
    return data


def verify(apk, release=False, signed=True):
    tools = Path(os.environ["ANDROID_HOME"]) / "build-tools" / "36.0.0"
    signer = tools / ("apksigner.bat" if os.name == "nt" else "apksigner")
    aapt = tools / ("aapt.exe" if os.name == "nt" else "aapt")
    if signed:
        subprocess.run([str(signer), "verify", str(apk)], check=True)
    manifest = subprocess.check_output([str(aapt), "dump", "badging", str(apk)])
    identity = b"dev.tieu.android" if release else b"dev.tieu.mobile"
    if b"package: name='" + identity + b"'" not in manifest or b"application-debuggable" in manifest:
        raise RuntimeError("Check application ID and debuggable flag")
    if release and (b"versionCode='10000' versionName='1.0.0'" not in manifest
                    or b"launchable-activity: name='dev.tieu.mobile.MainActivity'" not in manifest):
        raise RuntimeError("Check release version or entry point")
    actual = set(re.findall(rb"uses-permission[^:]*: name='([^']+)'", manifest))
    expected = {
        b"android.permission.INTERNET", b"android.permission.CAMERA",
        b"android.permission.POST_NOTIFICATIONS", b"android.permission.FOREGROUND_SERVICE",
        b"android.permission.FOREGROUND_SERVICE_DATA_SYNC", b"moe.shizuku.manager.permission.API_V23",
    }
    if actual != expected:
        raise RuntimeError("Review changed permission list before packaging")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--gradle", default="gradle")
    parser.add_argument("--offline", action="store_true")
    parser.add_argument("--lint", action="store_true")
    parser.add_argument("--release", action="store_true", help="Test and build unsigned production APK")
    parser.add_argument("--ui-test", action="store_true", help="Allow UI capture only in the private lab emulator")
    args = parser.parse_args()
    if args.release and args.ui_test:
        parser.error("The isolated UI build cannot be released")
    destination = MOBILE.parent / "out" / "mobile"
    destination.mkdir(parents=True, exist_ok=True)
    name = "TieU-Android-ui-test" if args.ui_test else "TieU-Android"
    if args.release:
        name = "TieU-Android-unsigned"
        args.lint = True
    with tempfile.TemporaryDirectory(prefix="tieu-mobile-") as tmp:
        if not tmp.isascii():
            raise RuntimeError("Set TEMP to an ASCII path for Android Build Tools")
        base = Path(tmp)
        for file in ("build.gradle", "settings.gradle", "gradle.properties"):
            shutil.copy2(MOBILE / file, base)
        shutil.copytree(MOBILE / "app/src", base / "app/src")
        libs = base / "app/libs"
        libs.mkdir()
        (libs / ZXING).write_bytes(qr_library(args.offline))
        variant = "Release" if args.release else "Debug"
        command = [args.gradle, "--console=plain", f":app:test{variant}UnitTest", f":app:assemble{variant}"]
        if args.ui_test:
            command.append("-PisolatedUi")
        if args.offline:
            command.append("--offline")
        if args.lint:
            command.append(f":app:lint{variant}")
        result = subprocess.run(command, cwd=base)
        build = base / "app/build"
        report = build / f"reports/lint-results-{variant.lower()}.txt"
        if args.lint and report.exists():
            shutil.copy2(report, destination / f"{name}-lint.txt")
        result.check_returncode()
        suites = (build / f"test-results/test{variant}UnitTest").glob("TEST-*.xml")
        tests = sum(int(ElementTree.parse(t).getroot().get("tests")) for t in suites)
        if not tests:
            raise RuntimeError("No unit tests found")
        print(f"Passed {tests} unit tests")
        binary = build / ("outputs/apk/release/app-release-unsigned.apk" if args.release
                          else "outputs/apk/debug/app-debug.apk")
        verify(binary, release=args.release, signed=not args.release)
        if args.release:
            from zipfile import ZipFile
            with ZipFile(binary) as package:
                raw = b"".join(package.read(file) for file in package.namelist() if file.endswith(".dex"))
                if not raw or b"TieUWakeLab" in raw or b"0.1.11-preview" in raw:
                    raise RuntimeError("Test instrumentation or preview version in release")
        data = binary.read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        (destination / f"{name}.apk").write_bytes(data)
        (destination / f"{name}.sha256").write_text(f"{digest}  {name}.apk\n", encoding="ascii")
        print(f"{name}.apk {len(data)} bytes {digest}")


if __name__ == "__main__":
    main()
