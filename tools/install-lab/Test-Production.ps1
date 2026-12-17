#requires -Version 7.4
# 正式包只能使用单独核对过的摘要。无 -Execute 时不创建目录、互斥量或登记。
[CmdletBinding(PositionalBinding=$false)]
param([string]$Sha256, [switch]$Execute)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$relative = 'out\installer-lab\production-' + [guid]::NewGuid().ToString('N')
$work = Join-Path $project $relative
$target = Join-Path $work 'TieU Test'
$copy = Join-Path $work 'uninstall.exe'
$report = [ordered]@{
  execute = [bool]$Execute; elevated = $null; target = "$relative\TieU Test"
  sha256 = $false; release = $false; preflight = $false; installed = $false
  upgraded = $false; uninstalled = $false; cleaned = $false
  lastStarted = 0; lastExited = 0; possibleResidue = $false
  phase = 'requirements'; gate = 'environment'; ok = $false
}

# 延用 Lab 的只读 NSIS 和 Shell Link 解析器。路径与校验结果经 stdin 传递。
# 不解析快捷方式指向的对象，不执行注册表里的命令，不枚举无关的启动项或用户文件。
$probe = @'
import ctypes as C
import hashlib
import json
from pathlib import Path
import runpy
import stat
import struct
import sys
import winreg as reg
import zlib

cfg = json.load(sys.stdin)
result = {"ok": False, "gate": "probe", "elevated": None}
kernel = C.WinDLL("kernel32", use_last_error=True)
advapi = C.WinDLL("advapi32", use_last_error=True)
kernel.OpenMutexW.restype = C.c_void_p
base = r"Software\Microsoft\Windows\CurrentVersion"
registration = base + r"\Uninstall\{E9B33837-7AA0-4F14-A4FA-8286F349F134}"
root = Path.cwd()
work = root / cfg["work"]
target = work / "TieU Test"
marker = ".tieu-install.sha256"
helpers = runpy.run_path(str(root / "tools/install-lab/inspect-lifecycle.py"))
read = helpers["read_file"]
check = helpers["require"]

def digest(blob):
    return hashlib.sha256(blob).hexdigest().upper()

def elevation():
    token, flag, size = C.c_void_p(), C.c_ulong(), C.c_ulong()
    check(advapi.OpenProcessToken(C.c_void_p(-1), 8, C.byref(token)), "token")
    try:
        check(advapi.GetTokenInformation(token, 20, C.byref(flag), 4, C.byref(size)) and size.value == 4, "elevation")
        return bool(flag.value)
    finally:
        kernel.CloseHandle(token)

def exists(path):
    try:
        info = path.lstat()
    except FileNotFoundError:
        return False
    check(not info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT, "reparse")
    return True

def directory(path):
    device = C.create_unicode_buffer(1024)
    check(path.is_absolute() and len(path.drive) == 2 and len(str(path)) <= 192, "path")
    check(all("~" not in p and not p.endswith((" ", ".")) for p in path.parts), "aliases")
    check(kernel.GetDriveTypeW(path.anchor) == 3 and kernel.QueryDosDeviceW(path.drive, device, len(device))
          and device.value.startswith("\\Device\\"), "local volume")
    for node in (*reversed(path.parents), path):
        check(exists(node) and node.is_dir(), "folder")

def file_id(path):
    info = path.lstat()
    check(info.st_ino != 0, "file id")
    return str((info.st_dev, info.st_ino))

def package():
    # NSIS 3.13 的卸载器由同一 PE 前缀、图标补丁和独立压缩流组成。
    # 从已固定摘要的安装包还原整个文件，不能只相信实装目录中的清单或后半段压缩流。
    image = read(root / "release" / cfg["setup"])
    check(digest(image) == cfg["sha"], "setup")
    blocks = helpers["blocks"](image)
    check(len(blocks) == len(cfg["names"]) + 7, "inventory")
    files = dict(zip(cfg["names"], map(digest, blocks[5:-2])))
    stub = bytearray(image[:image.index(b"\xef\xbe\xad\xdeNullsoftInst") - 4])
    patch, content = blocks[-2:]
    index = 0
    while index + 8 <= len(patch):
        size, offset = struct.unpack_from("<II", patch, index)
        index += 8
        check(0 < size <= len(patch) - index and offset + size <= len(stub), "icon")
        stub[offset:offset + size] = patch[index:index + size]
        index += size
    check(patch[index:] == bytes(4), "patch end")
    stub.extend(content)
    check(zlib.crc32(stub[512:-4]) == int.from_bytes(stub[-4:], "little"), "uninstaller CRC")
    files["uninstall.exe"] = digest(stub)
    manifest = "".join(name + "\t" + value + "\r\n" for name, value in files.items()).encode("utf-8")
    files[marker] = digest(manifest)
    return files

def key(hive, path, view):
    try:
        return reg.OpenKey(hive, path, 0, reg.KEY_QUERY_VALUE | view)
    except FileNotFoundError:
        return None

def identities(installed):
    records = []
    for hive in (reg.HKEY_CURRENT_USER, reg.HKEY_LOCAL_MACHINE):
        for view in (reg.KEY_WOW64_64KEY, reg.KEY_WOW64_32KEY):
            result["gate"] = "startup"
            for suffix in (r"\Run", r"\Explorer\StartupApproved\Run", r"\Explorer\StartupApproved\Run32"):
                handle = key(hive, base + suffix, view)
                if handle is not None:
                    with handle:
                        # 只查 TieU 是否存在，连值的数据都不读取。仅 ERROR_FILE_NOT_FOUND 允许通过。
                        size = C.c_ulong()
                        check(advapi.RegQueryValueExW(C.c_void_p(int(handle)), "TieU", None, None, None, C.byref(size)) == 2,
                              "startup")
            result["gate"] = "uninstall-registration"
            handle = key(hive, registration, view)
            if handle is None:
                check(not installed or hive != reg.HKEY_CURRENT_USER or view != reg.KEY_WOW64_64KEY, "missing")
                continue
            with handle:
                check(installed and hive == reg.HKEY_CURRENT_USER, "occupied")
                children, count, _ = reg.QueryInfoKey(handle)
                check(children == 0 and count == 14, "fields")
                values = dict()
                for index in range(count):
                    name, value, kind = reg.EnumValue(handle, index)
                    values[name] = (value, kind)
                check(values.get("InstallLocation") == (str(target), reg.REG_SZ), "location")
                records.append(values)
    return records

def installation(files, links, records):
    result["gate"] = "installed-files"
    directory(target)
    check({p.name for p in target.iterdir()} == set(files), "file set")
    total, ids = 0, []
    for name, expected in files.items():
        path = target / name
        data = read(path)
        check(digest(data) == expected, "file")
        total += len(data)
        ids.append(file_id(path))
    exe = str(target / "TieU.exe")
    command = '"' + str(target / "uninstall.exe") + '"'
    values = dict(DisplayName="贴友 2", Publisher="TieU", DisplayVersion=cfg["version"], InstallLocation=str(target),
                  DisplayIcon='"' + exe + '",0', UninstallString=command, QuietUninstallString=command + " /S",
                  EstimatedSize=(total + 1023) // 1024, NoModify=1, NoRepair=1, PreserveDirectory=0,
                  ManifestSHA256=files[marker])
    result["gate"] = "shortcut"
    link_ids = []
    for name, link in zip(("DesktopSHA256", "MenuSHA256"), links):
        check(exists(link) and link.lstat().st_size <= 65536, "link")
        values[name] = digest(read(link))
        check(records[0].get(name) == (values[name], reg.REG_SZ), "ownership")
        helpers["inspect_shortcut"](link, target)
        link_ids.append((file_id(link), values[name]))
    result["gate"] = "registration-values"
    expected = {n: (v, reg.REG_DWORD if isinstance(v, int) else reg.REG_SZ) for n, v in values.items()}
    check(records and all(r == expected for r in records), "registration")
    result["links"] = digest(repr((link_ids, len(records))).encode())
    result["directory"] = file_id(target)
    result["files"] = digest(repr(ids).encode())

def probe():
    result["elevated"] = elevation()
    result["gate"] = "package"
    files = package()
    result["uninstaller"] = files["uninstall.exe"]
    result["gate"] = "paths"
    directory(work.parent)
    check(len(str(target)) <= 192 and not any(c in str(target) for c in '~"\r\n'), "destination")
    links = []
    for folder in cfg["folders"]:
        folder = Path(folder)
        directory(folder)
        links.append(folder / "贴友 2.lnk")
    check(links[0] != links[1], "folders")
    result["folders"] = digest(repr([(str(p.parent), file_id(p.parent)) for p in links]).encode())
    if cfg.get("original"):
        check(result["folders"] == cfg["original"], "redirected folders")
    before = cfg["phase"] == "preflight"
    installed = cfg["phase"] in ("installed", "before-upgrade", "upgraded", "before-uninstall")
    copied = cfg["phase"] in ("before-uninstall", "removed")
    result["gate"] = "workspace"
    if before:
        check(not exists(work), "collision")
    else:
        directory(work)
        expected = {"tmp1", "tmp2", "tmp3"}
        if installed:
            expected.add(target.name)
        if copied:
            expected.add("uninstall.exe")
            check(digest(read(work / "uninstall.exe")) == files["uninstall.exe"], "copy")
        check({p.name for p in work.iterdir()} == expected, "unexpected workspace entry")
        ids = [file_id(work)]
        for name in ("tmp1", "tmp2", "tmp3"):
            d = work / name
            directory(d)
            check(not any(d.iterdir()), "temporary directory")
            ids.append(file_id(d))
        result["workspace"] = digest(repr(ids).encode())
    records = identities(installed)
    if installed:
        installation(files, links, records)
    else:
        result["gate"] = "shortcut"
        check(all(not exists(link) for link in links), "occupied")
    result["gate"] = "app-mutex"
    handle = kernel.OpenMutexW(0x100000, False, r"Local\TieU.Desktop.2")
    error = C.get_last_error()
    if handle:
        kernel.CloseHandle(C.c_void_p(handle))
    check(not handle and error == 2, "mutex")
    result.update(ok=True, gate="passed")

try:
    probe()
except Exception:
    pass
print(json.dumps(result))
'@

function Confirm-PlainDirectory([string]$Path) {
  $folder = [IO.DirectoryInfo]::new($Path)
  if ($folder.Parent) { Confirm-PlainDirectory $folder.Parent.FullName }
  if (-not $folder.Exists -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'directory' }
}

function Open-VerifiedFile([string]$Path, [string]$Expected = '') {
  $item = Get-Item -LiteralPath $Path -Force
  if ($item.PSIsContainer -or $item.LinkType -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
      $item.Length -le 0 -or $item.Length -gt 32MB) { throw 'file' }
  $stream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
  try {
    if ($Expected -and (Get-FileHash -InputStream $stream).Hash -cne $Expected) { throw 'hash' }
    return $stream
  } catch { $stream.Dispose(); throw }
}

function Get-Validation([string]$Phase) {
  $report.phase = $Phase
  $report.gate = 'probe'
  $folders = foreach ($name in 'DesktopDirectory','Programs') {
    [Environment]::GetFolderPath([Environment+SpecialFolder]$name, [Environment+SpecialFolderOption]::DoNotVerify)
  }
  $original = if ($Phase -ne 'preflight') { $initial.folders }
  $inputData = @{
    phase = $Phase; work = $relative; folders = $folders; original = $original
    setup = $setupName; sha = $Sha256; names = $allowed; version = $version
  } | ConvertTo-Json -Compress -EscapeHandling EscapeNonAscii
  $line = $inputData | & $python -I -B -X utf8 -c $probe 2>&1
  if ($LASTEXITCODE -ne 0 -or $line -isnot [string]) { throw 'probe' }
  $state = $line | ConvertFrom-Json -AsHashtable
  $report.gate = $state.gate
  if ($Phase -eq 'preflight') { $report.elevated = $state.elevated }
  if (-not $state.ok -or $state.elevated -isnot [bool]) { throw 'validation' }
  $report.gate = 'ownership'
  if ($Phase -ne 'preflight' -and ($state.elevated -ne $report.elevated -or
      $state.folders -cne $initial.folders -or $state.uninstaller -cne $initial.uninstaller)) { throw 'changed' }
  if ($Phase -notin @('preflight','ready') -and $state.workspace -cne $ready.workspace) { throw 'workspace' }
  return $state
}

function Invoke-CheckedStep([int]$Step) {
  $report.gate = 'launch'
  $path = if ($Step -eq 3) { $copy } else { $setup }
  # NSIS 要求 /D 或 _?= 在命令最后，含空格也不能另加引号。
  $arguments = if ($Step -eq 3) { "/S _?=$target" } else { "/S /D=$target" }
  $temp = Join-Path $work "tmp$Step"
  $process = Start-Process -FilePath $path -ArgumentList $arguments -WorkingDirectory $temp -WindowStyle Hidden -PassThru -Environment @{ TEMP = $temp; TMP = $temp }
  $report.lastStarted = $Step
  $report.possibleResidue = $true
  try {
    if (-not $process.WaitForExit(120000)) { $report.gate = 'timeout'; throw 'timeout' }
    $report.lastExited = $Step
    if ($process.ExitCode -ne 0) { $report.gate = 'exit-' + $process.ExitCode; throw 'exit' }
  } finally { $process.Dispose() }
}

function Confirm-SameInstallation($Before, $After, [switch]$Updated) {
  if ($Before.links -cne $After.links -or ($Before.directory -cne $After.directory) -ne [bool]$Updated -or
      ($Before.files -cne $After.files) -ne [bool]$Updated) { throw 'unexpected replacement' }
}

$locks = [Collections.Generic.List[IDisposable]]::new()
try {
  if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or
      [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64' -or
      (Get-Location).Path -cne $project -or $project -cnotmatch '^[a-zA-Z]:\\') { throw 'environment' }
  $report.gate = 'expected-sha256'
  if ($Sha256 -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'digest required' }
  $Sha256 = $Sha256.ToUpperInvariant()
  $report.gate = 'project'
  foreach ($name in 'LocalApplicationData','ApplicationData') {
    $protected = [Environment]::GetFolderPath([Environment+SpecialFolder]$name, [Environment+SpecialFolderOption]::DoNotVerify)
    if (-not $protected -or "$project\".StartsWith($protected.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
      throw 'profile'
    }
  }
  Confirm-PlainDirectory $PSScriptRoot
  Confirm-PlainDirectory (Join-Path $project 'scripts')
  Confirm-PlainDirectory (Join-Path $project 'installer')
  Confirm-PlainDirectory (Split-Path -Parent $work)
  $release = Join-Path $project 'release'
  Confirm-PlainDirectory $release
  . (Join-Path $project 'scripts\payload.ps1')
  if ($version -cne '2.0.1') { throw 'version' }
  $setupName = "tieu-setup-$version-x64.exe"
  $setup = Join-Path $release $setupName
  $report.gate = 'sha256'
  $locks.Add((Open-VerifiedFile $setup $Sha256))
  $report.sha256 = $true
  $report.gate = 'verify-release'
  foreach ($file in "tieu-portable-$version-x64.zip",'SHA256SUMS.txt') {
    $locks.Add((Open-VerifiedFile (Join-Path $release $file)))
  }
  $python = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
  $null = & (Join-Path $project 'scripts\verify-release.ps1') *>&1
  if ($LASTEXITCODE -ne 0) { throw 'release' }
  $report.release = $true
  $initial = Get-Validation preflight
  $report.preflight = $true
  if ($Execute) {
    $report.phase = 'prepare'
    $report.gate = 'lease'
    $created = $false
    $locks.Add([Threading.Mutex]::new($false, 'Local\TieU.ProductionLifecycle.2', [ref]$created))
    if (-not $created) { throw 'busy' }
    $report.gate = 'workspace'
    foreach ($directory in $work,"$work\tmp1","$work\tmp2","$work\tmp3") {
      [void](New-Item -ItemType Directory -Path $directory -ErrorAction Stop)
      Confirm-PlainDirectory $directory
    }
    $ready = Get-Validation ready
    Invoke-CheckedStep 1
    $first = Get-Validation installed
    $report.installed = $true

    Confirm-SameInstallation $first (Get-Validation before-upgrade)
    Invoke-CheckedStep 2
    $second = Get-Validation upgraded
    Confirm-SameInstallation $first $second -Updated
    $report.upgraded = $true

    $report.gate = 'uninstaller-copy'
    [IO.File]::Copy((Join-Path $target 'uninstall.exe'), $copy, $false)
    $guard = Open-VerifiedFile $copy $initial.uninstaller
    try {
      Confirm-SameInstallation $second (Get-Validation before-uninstall)
      Invoke-CheckedStep 3
      $null = Get-Validation removed
      $report.uninstalled = $true
    } finally { $guard.Dispose() }

    # 异常不会进入清理。只删本次的已验证副本和已确认空目录。
    $report.gate = 'cleanup'
    Confirm-PlainDirectory $work
    (Open-VerifiedFile $copy $initial.uninstaller).Dispose()
    [IO.File]::Delete($copy)
    foreach ($directory in "$work\tmp1","$work\tmp2","$work\tmp3",$work) {
      Confirm-PlainDirectory $directory
      [IO.Directory]::Delete($directory, $false)
    }
    $report.cleaned = $true
    $report.possibleResidue = $false
  }
  $report.phase = 'complete'
  $report.gate = 'passed'
  $report.ok = $true
} catch {
  # 不回显可能含本机目录或注册表内容的异常文本，也不尝试自动修复。
  $report.ok = $false
} finally {
  foreach ($item in $locks) { $item.Dispose() }
}
$report | ConvertTo-Json -Compress
if (-not $report.ok) { exit 1 }
