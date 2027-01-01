#requires -Version 7.4
# 本地试用包，不装机、不发布、不替换任何已有版本。
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or (Get-Location).Path -ne $root) { throw '请在 Windows 上从项目根目录执行' }
. (Join-Path $root 'installer\compiler.ps1')
. (Join-Path $PSScriptRoot 'payload.ps1')
$mobile = Join-Path $root 'out\mobile'
$source = Join-Path $root 'out\publish'
$apk = Join-Path $mobile 'TieU-Android.apk'
$sum = Join-Path $mobile 'TieU-Android.sha256'
$guide = Join-Path $root 'docs\手机长期试用.md'
foreach ($path in @($root, "$root\out", $mobile, $source, $apk, $sum, "$root\docs", $guide)) {
  Assert-PlainPath $path
}
$gradle = Get-Content -LiteralPath 'mobile\build.gradle' -Raw
if ($gradle -cnotmatch "(?m)^\s*versionName\s*=\s*'(\d+\.\d+\.\d+)-preview'\s*$") { throw '非试用版本' }
$preview = $Matches[1]
$target = Join-Path $mobile "preview-$preview"
if (Test-Path -LiteralPath $target) { throw '已存在同版本试用包，保留原件' }
if ((Get-Content -LiteralPath $guide -First 1) -cne "# 贴友 $preview 长期试用") { throw '请更新试用说明' }
$androidHash = (Get-FileHash -LiteralPath $apk).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath $sum -Raw).Trim() -cne "$androidHash  TieU-Android.apk") { throw 'APK 摘要不符' }
$aapt = Join-Path $env:ANDROID_HOME 'build-tools\36.0.0\aapt.exe'
# aapt 对含中文的 Windows 绝对路径可能报编码错误。入口已经限定项目根目录。
$manifest = & $aapt dump badging 'out\mobile\TieU-Android.apk'
if ($LASTEXITCODE -or !$manifest[0].StartsWith("package: name='dev.tieu.mobile' ") -or
  !$manifest[0].Contains("versionName='$preview-preview'") -or $manifest -match '^application-debuggable') {
  throw 'APK 版本或身份不符'
}
$expected = & (Join-Path $PSScriptRoot 'verify-payload.ps1') -PassThru
foreach ($name in $allowed) { Assert-PlainPath (Join-Path $source $name) }
$work = Join-Path $mobile ('package-' + [Guid]::NewGuid().ToString('N'))
Initialize-PackageDirectory $work
$zipName = "TieU-$version-preview-win-x64.zip"
$zipPath = Join-Path $work $zipName
New-PortableZip $zipPath $source $allowed
$zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
  if ($zip.Entries.Count -ne $allowed.Count + 1 -or $zip.GetEntry('portable.flag').Length -ne 0) {
    throw '便携标记或文件数异常'
  }
  foreach ($name in $allowed) {
    $stream = $zip.GetEntry($name).Open()
    try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
    if ($hash -cne $expected[$name]) { throw "便携包内容与构建不符 $name" }
  }
} finally { $zip.Dispose() }
[IO.File]::Copy($apk, "$work\TieU-Android.apk")
[IO.File]::Copy($guide, "$work\使用说明.txt")
if ((Get-FileHash -LiteralPath "$work\TieU-Android.apk").Hash -ne $androidHash) { throw 'APK 已变化' }
$checks = foreach ($name in @($zipName, 'TieU-Android.apk', '使用说明.txt')) {
  (Get-FileHash -LiteralPath (Join-Path $work $name)).Hash.ToLowerInvariant() + "  $name"
}
[IO.File]::WriteAllLines("$work\SHA256SUMS.txt", [string[]]$checks)
[IO.Directory]::Move($work, $target)
"已生成本地试用包 $target"
