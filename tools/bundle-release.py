"""Stage only the reviewed Windows payloads, signed Android app and short guide.

Run from the repository root after scripts/verify-release.ps1 and the two PDF builds.
This command never publishes anything and refuses to replace an existing directory.
"""
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from xml.etree import ElementTree
from zipfile import ZipFile


def check(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check_mobile(root, app):
    sys.path.insert(0, str(root / "mobile"))
    from build import verify
    verify(app, release=True)
    signer = Path(os.environ["ANDROID_HOME"]) / "build-tools/36.0.0/apksigner.bat"
    output = subprocess.check_output([str(signer), "verify", "--print-certs", str(app)])
    found = re.findall(rb"^Signer #\d+ certificate SHA-256 digest: ([0-9a-fA-F]{64})\s*$", output, re.M)
    pin = (root / "scripts/android-cert.sha256").read_bytes().strip().lower()
    check(len(found) == 1 and found[0].lower() == pin, "Unexpected APK signer")
    with ZipFile(app) as signed, ZipFile(app.with_name("TieU-Android-unsigned.apk")) as original:
        for archive in (original, signed):
            check(len(archive.namelist()) == len(set(archive.namelist())), "Duplicate archive member")
        signatures = {"META-INF/MANIFEST.MF", "META-INF/TIEU.SF", "META-INF/TIEU.RSA"}
        check(set(signed.namelist()) == set(original.namelist()) | signatures, "Unexpected APK entries")
        for name in original.namelist():
            check(original.read(name) == signed.read(name), f"APK payload differs at {name}")
        check(signed.read("assets/legal/TieU-MIT.txt") == (root / "LICENSE").read_bytes(), "License missing")


def main():
    root = Path.cwd()
    version = ElementTree.parse(root / "Directory.Build.props").findtext("PropertyGroup/Version")
    check(version and re.fullmatch(r"\d+\.\d+\.\d+", version), "Bad release version")
    windows = root / "release"
    files = [windows / f"tieu-setup-{version}-x64.exe", windows / f"tieu-portable-{version}-x64.zip"]
    app = root / "out/mobile/tieu-android-1.0.0.apk"
    guide = root / f"out/friend-guide/TieU-{version}-guide-zh-CN.pdf"
    destination = root / f"out/github-v{version}"
    check(not destination.exists(), "Destination already exists")
    subprocess.run(["pwsh", "-NoProfile", "-File", "scripts/verify-release.ps1"], check=True)
    check_mobile(root, app)
    files.extend([app, guide])
    readme = (root / "README.md").read_text(encoding="utf-8")
    sums = {}
    for path in files:
        check(path.is_file() and not path.is_symlink(), f"Invalid file {path.name}")
        check(f"/releases/download/v{version}/{path.name}" in readme, f"Missing {path.name} in README")
        sums[path.name] = digest(path)
    check(guide.read_bytes().startswith(b"%PDF-"), "Missing guide")
    destination.mkdir()
    for path in files:
        staged = destination / path.name
        shutil.copyfile(path, staged)
        check(digest(staged) == sums[path.name], "Copy failed")
    manifest = "".join(f"{value}  {name}\n" for name, value in sums.items())
    (destination / "SHA256SUMS.txt").write_bytes(manifest.encode("ascii"))
    print(destination.name, "ready for review")


if __name__ == "__main__":
    main()
