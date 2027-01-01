"""Read NSIS 3.13 solid LZMA streams and Shell Links. Never load a PE or resolve a link."""
import hashlib
import io
import lzma
from pathlib import Path
import stat
import struct
import sys
import zipfile

VERSION = "2.4.0"
PREVIOUS = "2.3.0"


def require(value, why):
    if not value:
        raise ValueError(why)


def dword(data, offset):
    return struct.unpack_from("<I", data, offset)[0]


def read_file(path):
    info = path.lstat()
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and 0 < info.st_size <= 32 << 20, path.name)
    require(not info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT, path.name)
    return path.read_bytes()


def blocks(image, uninstall=False):
    # The generated SFX has a fixed firstheader and one raw LZMA1 stream. Fail closed
    # on unsupported flags, dictionary sizes, trailing bytes or an oversized output.
    start = image.index(b"\xef\xbe\xad\xdeNullsoftInst") - 4
    require(start >= 0 and dword(image, start) == (9 if uninstall else 8), "NSIS flags")
    require(dword(image, start + 24) == len(image) - start, "NSIS image length")
    header_size = dword(image, start + 20)
    payload = image[start + 28:-4]
    require(payload[:5] == b"\x5d\x00\x00\x80\x00", "unexpected NSIS compression")
    decoder = lzma.LZMADecompressor(format=lzma.FORMAT_RAW, filters=[
        {"id": lzma.FILTER_LZMA1, "dict_size": 8 << 20, "lc": 3, "lp": 0, "pb": 2}
    ])
    data = decoder.decompress(payload[5:], max_length=48 << 20)
    require(decoder.eof and not decoder.unused_data, "invalid LZMA stream")
    files = []
    index = 0
    while index < len(data):
        size = dword(data, index)
        index += 4
        require(size > 0 and index + size <= len(data) and len(files) < 64, "NSIS data block")
        files.append(data[index:index + size])
        index += size
    require(len(files[0]) == header_size, "NSIS header size")
    return files


def inspect_package(root, digest, uninstaller, previous=False):
    lab = root / "out/installer-lab"
    scope = lab / "isolated"
    version = PREVIOUS if previous else VERSION
    image = read_file(lab / f"lab-release/tieu-setup-{version}-x64.exe")
    require(hashlib.sha256(image).hexdigest() == digest.lower(), "wrong installer hash")
    install = blocks(image)
    remove = blocks(install[-1], True)
    registration = r"Software\TieU.InstallerLab\V2\Uninstall"
    wide = lambda text: text.encode("utf-16-le")
    require(wide(str(scope / "Apps/TieU")) in install[0] and wide(registration) in install[0], "wrong NSIS target")
    for header in [install[0], remove[0]]:
        for text in ["贴友 2 · 隔离验证", "InstallAgent.exe"]:
            require(wide(text) in header, "unexpected installer identity")
        require(wide("现在启动贴友") not in header, "finish page can launch the app")
    agents = [block for block in install if block.startswith(b"MZ") and wide(registration) in block]
    require(len(agents) == 1 and remove.count(agents[0]) == 1, "inconsistent installer and uninstaller agents")
    agent = agents[0]
    for text in [r"Local\TieU.InstallerLab.2", r"Software\TieU.InstallerLab\V2\Run", "fail-after-register.flag"]:
        require(wide(text) in agent, "missing isolated identity")
    for text in [r"Local\TieU.Desktop.2", r"Software\Microsoft\Windows\CurrentVersion\Run",
                 "{E9B33837-7AA0-4F14-A4FA-8286F349F134}"]:
        require(all(wide(text) not in block for block in (install[0], remove[0], agent)), "production identity")
    location = str(scope).encode("utf-8")
    require(struct.pack("<I", len(location)) + location in agent, "wrong labroot resource")
    contents = {hashlib.sha256(block).hexdigest().upper() for block in install}
    files = {item.name: read_file(item) for item in (root / "out/publish").iterdir()}
    if previous:
        # Compare the archived installer to its matching portable payload,
        # never to the current staged binaries. No extraction or execution.
        zname = f"tieu-portable-{version}-x64.zip"
        data = read_file(lab / "lab-release" / zname)
        manifest = read_file(lab / f"lab-release/SHA256SUMS-{version}.txt").decode("ascii")
        require(manifest.splitlines() == [f"{digest.lower()}  tieu-setup-{version}-x64.exe",
                                          f"{hashlib.sha256(data).hexdigest()}  {zname}"], "archive identity")
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            require(sorted(archive.namelist()) == sorted([*files, "portable.flag"]), "archive names")
            require(sum(f.file_size for f in archive.infolist()) <= 32 << 20, "archive size")
            require(not archive.read("portable.flag"), "portable marker")
            files = {name: archive.read(name) for name in files}
    for name, data in files.items():
        value = hashlib.sha256(data).hexdigest().upper()
        require(value in contents and (name + "\t" + value).encode("utf-8") in agent, name)
        if previous and uninstaller:
            require(read_file(uninstaller.parent / name) == data, "installed old payload mismatch")
    if uninstaller:
        actual = read_file(uninstaller)
        require(blocks(actual, True) == remove, "installed uninstaller does not match this Lab package")


def inspect_shortcut(link, target):
    # Read MS-SHLLINK fields as data. No COM binding, link resolution, shell invocation or icon loading.
    data = read_file(link)
    require(dword(data, 0) == 76 and data[4:20] == bytes.fromhex("0114020000000000c000000000000046"), "link header")
    flags = dword(data, 20)
    require(flags & 2 and flags & 128, "missing local unicode link")
    offset = 76
    if flags & 1:
        offset += 2 + struct.unpack_from("<H", data, offset)[0]
    size = dword(data, offset)
    info = data[offset:offset + size]
    require(len(info) == size and dword(info, 8) & 1, "non-local link")
    unicode_start = dword(info, 28) if dword(info, 4) >= 36 else 0
    if unicode_start:
        destination = info[unicode_start:].decode("utf-16-le", "surrogatepass").split("\0", 1)[0]
    else:
        destination = info[dword(info, 16):].split(b"\0", 1)[0].decode("mbcs")
    require(destination == str(target / "TieU.exe"), "wrong shortcut target")
    offset += size
    fields = {}
    for flag in (4, 8, 16, 32, 64):
        if flags & flag:
            count = struct.unpack_from("<H", data, offset)[0] * 2
            offset += 2
            fields[flag] = data[offset:offset + count].decode("utf-16-le")
            offset += count
    require(fields.get(4) == "贴友 2" and fields.get(16) == str(target), "wrong shortcut metadata")
    require(not fields.get(32) and fields.get(64) == str(target / "TieU.exe"), "wrong shortcut arguments or icon")


def main():
    root = Path.cwd()
    require(Path(__file__).absolute().parent == root / "tools/install-lab", "run from repository root")
    action, digest, profile, *folders = sys.argv[1:]
    scope = root / "out/installer-lab/isolated"
    require(profile in ("TieU", "中文 目录"), "invalid isolated target")
    target = scope / "Apps" / profile
    if action in ("package", "uninstall", "previous", "previous-installed"):
        installed = action in ("uninstall", "previous-installed")
        inspect_package(root, digest, target / "uninstall.exe" if installed else None,
                        previous=action.startswith("previous"))
    elif action == "link" and folders:
        for folder in folders:
            require(folder in ("Desktop", "Programs"), "unexpected link folder")
            inspect_shortcut(scope / folder / "贴友 2.lnk", target)
    else:
        raise ValueError("unknown inspection")


if __name__ == "__main__":
    main()
