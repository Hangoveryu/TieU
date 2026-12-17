"""Static TieU release inspection. No PE loading, link resolution or extraction."""
import hashlib
import io
import json
from pathlib import Path
import runpy
import struct
import sys
import zipfile
import zlib


def require(value, why):
    if not value:
        raise ValueError(why)


def digest(blob):
    return hashlib.sha256(blob).hexdigest().upper()


def wide(text):
    return text.encode("utf-16-le")


def inspect_zip(image, files):
    with zipfile.ZipFile(io.BytesIO(image)) as archive:
        expected = {**files, "portable.flag": b""}
        require(archive.namelist() == list(expected), "unexpected portable entries or order")
        for item in archive.infolist():
            original = expected[item.filename]
            require(item.orig_filename == item.filename and item.file_size == len(original), item.filename)
            require(item.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED), "compression")
            require(not (item.flag_bits & 1 or item.external_attr & 0x400), "link or encrypted entry")
            require(((item.external_attr >> 16) & 0xF000) in (0, 0x8000), "non-regular entry")
            with archive.open(item) as stream:
                require(stream.read(len(original) + 1) == original, item.filename)


def inspect_installer(image, lab, mode, files, blocks, read_file):
    require(image.startswith(b"MZ") and zlib.crc32(image[512:-4]) == int.from_bytes(image[-4:], "little"),
            "NSIS 3.13 CRC")
    install = blocks(image)
    remove = blocks(install[-1], True)
    require(len(install) == len(files) + 7 and len(remove) == 3, "unexpected NSIS block count")
    # NSIS 3.13 header, bitmap, nsDialogs, System, helper, ordered payload, icon patch, uninstaller.
    tools = read_file(lab / "nsis-3.13.zip")
    require(digest(tools) == "BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8", "NSIS source")
    with zipfile.ZipFile(io.BytesIO(tools)) as nsis:
        for slot, path in enumerate(("Contrib/Graphics/Wizard/win.bmp", "Plugins/x86-unicode/nsDialogs.dll",
                                     "Plugins/x86-unicode/System.dll"), 1):
            require(install[slot] == nsis.read("nsis-3.13/" + path), path)
    agent = install[4]
    require(agent.startswith(b"MZ") and remove[1:] == [install[3], agent], "uninstaller helper mismatch")
    require(install[5:-2] == list(files.values()), "missing, modified or extra NSIS payload")
    manifest = "".join(name + "\t" + digest(data) + "\r\n" for name, data in files.items()).encode("utf-8")
    require(struct.pack("<I", len(manifest)) + manifest in agent, "incorrect embedded payload manifest")
    production = (r"Software\Microsoft\Windows\CurrentVersion\Uninstall\{E9B33837-7AA0-4F14-A4FA-8286F349F134}",
                  r"Software\Microsoft\Windows\CurrentVersion\Run", r"Local\TieU.Desktop.2")
    isolated = (r"Software\TieU.InstallerLab\V2\Uninstall", r"Software\TieU.InstallerLab\V2\Run",
                r"Local\TieU.InstallerLab.2", "fail-after-register.flag")
    is_lab = mode == "lab"
    present, absent = (isolated, production) if is_lab else (production, isolated)
    require(all(wide(name) in agent for name in present) and wide(present[0]) in install[0], "wrong registration")
    for block in (install[0], remove[0], agent):
        require(all(wide(name) not in block for name in absent), "mixed Lab and production identities")
    for header in (install[0], remove[0]):
        require(wide("InstallAgent.exe") in header and (wide("隔离验证") in header) == is_lab, "wrong NSIS title")
    require((wide("现在启动贴友") in install[0]) != is_lab, "wrong launch option")
    if is_lab:
        actual = str(lab / "isolated").encode("utf-8")
        require(struct.pack("<I", len(actual)) + actual in agent, "wrong Lab root")
        require(wide(str(lab / "isolated/Apps/TieU")) in install[0], "wrong Lab destination")
    else:
        require(wide(r"Programs\TieU") in install[0] and b"labroot" not in agent, "wrong production destination")


def main():
    root = Path.cwd()
    require(Path(__file__).resolve().parent == root / "tools/install-lab", "repository root required")
    mode, = sys.argv[1:]
    require(mode in {"production", "lab"}, "expected production or lab")
    helpers = runpy.run_path(str(Path(__file__).with_name("inspect-lifecycle.py")))
    read_file = helpers["read_file"]
    lab = root / "out/installer-lab"
    release = lab / "lab-release" if mode == "lab" else root / "release"
    publish = root / "out/publish"
    for folder in (lab, release, publish):
        require(folder.resolve() == folder and folder.is_dir(), "unexpected directory")
    known = json.load(sys.stdin)
    names = ("TieU.exe", "TieU.exe.config", "TieU.Storage.dll", "TieU.Input.dll", "TieU.Capture.dll",
             "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.core.dll", "SQLitePCLRaw.provider.sqlite3.dll",
             "sqlite3.dll", "System.Buffers.dll", "System.Memory.dll", "System.Numerics.Vectors.dll",
             "System.Runtime.CompilerServices.Unsafe.dll", "LICENSE.txt", "ThirdPartyNotices.txt", "快速上手.txt")
    require({p.name for p in publish.iterdir()} == set(names) == set(known["files"]), "unexpected staged files")
    files = {name: read_file(publish / name) for name in names}
    require({name: digest(blob) for name, blob in files.items()} == known["files"], "staged payload changed")
    for name, blob in files.items():
        require(str(root).encode("utf-8") not in blob and wide(str(root)) not in blob,
                "absolute build path in " + name)
    version = helpers["VERSION"]
    setup = f"tieu-setup-{version}-x64.exe"
    portable = f"tieu-portable-{version}-x64.zip"
    outputs = {name: read_file(release / name) for name in (setup, portable, "SHA256SUMS.txt")}
    require({name: digest(blob) for name, blob in outputs.items()} == known["packages"], "release changed")
    inspect_zip(outputs[portable], files)
    inspect_installer(outputs[setup], lab, mode, files, helpers["blocks"], read_file)
    print("PASS", mode, "NSIS identity, uninstall helper, package manifests and portable ZIP")
    for name in (setup, portable):
        print(digest(outputs[name]).lower(), len(outputs[name]), name)


if __name__ == "__main__":
    main()
