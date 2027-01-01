"""Exercise the two reviewed portable payloads, without running either desktop application."""
import argparse
import hashlib
import io
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[2]
LAB = ROOT / "out/installer-lab"
CSC = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
DLLS = ("TieU.Storage", "sqlite3", "Microsoft.Data.Sqlite", "SQLitePCLRaw.core",
        "SQLitePCLRaw.provider.sqlite3", "System.Memory", "System.Numerics.Vectors",
        "System.Runtime.CompilerServices.Unsafe", "System.Buffers")


def compile_probe(folder, version, digest):
    image = (LAB / "lab-release" / f"tieu-portable-{version}-x64.zip").read_bytes()
    if hashlib.sha256(image).hexdigest() != digest.lower():
        raise ValueError("Wrong portable ZIP digest " + version)
    target = folder / version
    target.mkdir()
    with zipfile.ZipFile(io.BytesIO(image)) as archive:
        if archive.read("portable.flag") or sum(f.file_size for f in archive.infolist()) > 32 << 20:
            raise ValueError("Unexpected archive")
        for name in DLLS:
            file = name + ".dll"
            (target / file).write_bytes(archive.read(file))
        (target / "Probe.exe.config").write_bytes(archive.read("TieU.exe.config"))
    define = "/define:PREVIOUS" if version == "2.3.0" else "/define:CURRENT"
    subprocess.run([CSC, "/nologo", "/codepage:65001", "/platform:x64", define,
                    "/reference:TieU.Storage.dll", "/reference:System.Drawing.dll", "/out:Probe.exe",
                    Path(__file__).resolve().with_name("StoreUpgrade.cs")], cwd=target, check=True, timeout=40)
    return target / "Probe.exe"


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--previous-zip-sha256", required=True)
    parser.add_argument("--current-zip-sha256", required=True)
    args = parser.parse_args()
    if Path.cwd() != ROOT or LAB.resolve() != LAB:
        raise ValueError("Run from repository root with local scratch directory")
    with tempfile.TemporaryDirectory(prefix="tieu-versions-", dir=LAB) as work:
        folder = Path(work)
        (folder / "lab.flag").touch(exist_ok=False)
        old = compile_probe(folder, "2.3.0", args.previous_zip_sha256)
        current = compile_probe(folder, "2.4.0", args.current_zip_sha256)
        for probe in (old, current, old):
            subprocess.run([probe], cwd=probe.parent, check=True, timeout=30)
        print("PASS 2.3.0 -> 2.4.0 -> 2.3.0: history, settings, pins, note, PNG, sync, backup and rollback")


if __name__ == "__main__":
    run()
