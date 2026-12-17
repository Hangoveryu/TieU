#requires -Version 7.0
# 缺少 ZIP 时从 NSIS 官方发布目录获取。已有缓存每次离线逐文件校验。
[CmdletBinding()]
param([switch]$VerifySource, [switch]$Offline)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$archiveName = 'nsis-3.13.zip'
$expectedDigest = 'ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8'
$project = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or (Get-Location).Path -ne $project) { throw '请在 Windows 上从贴友项目根目录执行' }
if ($VerifySource -and $Offline) { throw '无法在离线模式下复核网络来源' }
$lab = Join-Path $project 'out\installer-lab'
$root = Join-Path $lab 'nsis-3.13'
$inputPath = Join-Path $lab $archiveName

function Assert-OrdinaryItem([string]$Path) {
  if (([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw "不接受重解析点 $Path"
  }
}

Assert-OrdinaryItem $project
foreach ($parent in @((Join-Path $project 'out'), $lab)) {
  if (-not [IO.Directory]::Exists($parent)) { [void][IO.Directory]::CreateDirectory($parent) }
  Assert-OrdinaryItem $parent
}
if (-not [IO.File]::Exists($inputPath) -and $Offline) { throw "离线模式缺少 $inputPath" }
if ($VerifySource -or -not [IO.File]::Exists($inputPath)) {
  $directory = 'https://sourceforge.net/projects/nsis/files/NSIS%203/3.13/'
  $metadata = (Invoke-WebRequest -Uri $directory -TimeoutSec 30).Content
  $row = [regex]::Match($metadata, '"nsis-3\.13\.zip":\s*(\{[^}]*\})').Groups[1].Value
  if (-not $row -or ($row | ConvertFrom-Json).sha256 -ne $expectedDigest) {
    throw '官方文件目录的 SHA-256 无法确认，停止获取'
  }
  $landing = $directory + $archiveName + '/download'
  $payload = (Invoke-WebRequest -Uri $landing -TimeoutSec 30).Content
  if ($payload -is [string]) {
    $url = [Net.WebUtility]::HtmlDecode([regex]::Match($payload,'<meta http-equiv="refresh" content="\d+; url=([^"]+)"').Groups[1].Value)
    if ($url -cnotmatch '^https://downloads\.sourceforge\.net/project/nsis/NSIS%203/3\.13/nsis-3\.13\.zip\?') {
      throw '下载地址不符合 SourceForge 固定版本'
    }
    $payload = (Invoke-WebRequest -Uri $url -Headers @{ Referer=$landing } -TimeoutSec 45).Content
  }
  if ($payload -isnot [byte[]] -or $payload.Length -ne 2363925) { throw 'NSIS ZIP 类型或大小不符' }
  $inputStream = [IO.MemoryStream]::new([byte[]]$payload, $false)
  try {
    if ((Get-FileHash -InputStream $inputStream -Algorithm SHA256).Hash -ne $expectedDigest) {
      throw '下载内容的 SHA-256 与固定值不符'
    }
  } finally {
    $inputStream.Dispose()
  }
  if (-not (Test-Path -LiteralPath $inputPath)) {
    $destination = [IO.File]::Open($inputPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
      $destination.Write($payload, 0, $payload.Length)
    } finally {
      $destination.Dispose()
    }
  }
  '已核对 SourceForge 发布目录、NSIS 3.13 ZIP 和固定 SHA-256'
}
Assert-OrdinaryItem $inputPath
if ((Get-FileHash -LiteralPath $inputPath -Algorithm SHA256).Hash -ne $expectedDigest) {
  throw 'NSIS ZIP 与固定的 SourceForge SHA-256 不符'
}

$archive = [IO.Compression.ZipFile]::OpenRead($inputPath)
try {
  $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  $plan = [Collections.Generic.List[object]]::new()
  $total = [long]0
  if ($archive.Entries.Count -ne 441) { throw 'ZIP 条目数量异常' }
  foreach ($entry in $archive.Entries) {
    $path = $entry.FullName
    if ($path -cnotmatch '^nsis-3\.13/' -or $path -match '[\\:<>"|?*\x00-\x1f]') {
      throw "不安全的路径 $path"
    }
    foreach ($component in $path.Split('/')) {
      if (-not $component -or $component -match '[. ]$|^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)') {
        throw "不允许的路径分段 $path"
      }
    }
    $type = ($entry.ExternalAttributes -shr 16) -band 0xF000
    if ($type -ne 0x8000 -or ($entry.ExternalAttributes -band 0x400) -ne 0) {
      throw "拒绝非常规文件 $path"
    }
    $target = [IO.Path]::GetFullPath((Join-Path $lab $path))
    if (-not $target.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -or -not $paths.Add($target)) {
      throw "越界或名称冲突 $path"
    }
    $total += $entry.Length
    if ($total -gt 16MB -or $entry.Length -gt 4MB) { throw 'ZIP 展开大小异常' }
    # 保留命令行编译所需的运行文件、标准宏、界面资源和许可。
    if ($path -cmatch '^nsis-3\.13/(COPYING$|Bin/(makensis\.exe|zlib1\.dll)$|Include/|Stubs/|Plugins/x86-unicode/|Contrib/(Language files|Modern UI 2|Graphics|Modern UI|UIs)/)') {
      $plan.Add([pscustomobject]@{ Entry=$entry; Target=$target })
    }
  }
  if ($total -ne 7141489) { throw 'ZIP 解压总字节数不符' }
  foreach ($item in $plan) {
    $parent = $lab
    $components = $item.Entry.FullName.Split('/')
    foreach ($component in $components[0..($components.Length - 2)]) {
      $parent = Join-Path $parent $component
      if (-not [IO.Directory]::Exists($parent)) { [void][IO.Directory]::CreateDirectory($parent) }
      Assert-OrdinaryItem $parent
    }
    $stream = $item.Entry.Open()
    try {
      $digest = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
    } finally {
      $stream.Dispose()
    }
    if (-not [IO.File]::Exists($item.Target)) {
      [IO.Compression.ZipFileExtensions]::ExtractToFile($item.Entry, $item.Target, $false)
    }
    Assert-OrdinaryItem $item.Target
    if ((Get-FileHash -LiteralPath $item.Target -Algorithm SHA256).Hash -ne $digest) {
      throw "文件与压缩包不一致，已拒绝继续使用 $($item.Entry.FullName)"
    }
  }
  $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  foreach ($item in $plan) { [void]$allowed.Add($item.Target) }
  foreach ($it in Get-ChildItem -LiteralPath $root -Recurse -Force) {
    Assert-OrdinaryItem $it.FullName
    if (-not $it.PSIsContainer -and -not $allowed.Contains($it.FullName)) {
      throw "编译器目录中含额外文件 $($it.FullName)"
    }
  }
  "ZIP SHA-256 $expectedDigest"
  "检查 $($archive.Entries.Count) 项，选取并逐项复核 $($plan.Count) 个工具链文件"
} finally {
  $archive.Dispose()
}

foreach ($name in @('makensis.exe','zlib1.dll')) {
  $path = Join-Path $root "Bin\$name"
  $signature = Get-AuthenticodeSignature -LiteralPath $path
  if ($signature.Status -notin @('Valid','NotSigned')) {
    throw "$name 的 Authenticode 状态为 $($signature.Status)"
  }
  "$name SHA-256 $((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)"
  "$name Authenticode $($signature.Status)"
}
