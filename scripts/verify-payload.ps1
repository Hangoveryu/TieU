#requires -Version 7.4
# 只读复验原件，禁止加载待发布的程序集。使用锁定 SDK 的 NuGet API 计算签名包内容摘要。
[CmdletBinding()]
param([switch]$PassThru)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or (Get-Location).Path -ne $root) { throw '请在 Windows 上从贴友项目根目录执行' }
. (Join-Path $root 'installer\compiler.ps1')
. (Join-Path $PSScriptRoot 'payload.ps1')

function Assert-InputFile([string]$Path) {
  $relative = [IO.Path]::GetRelativePath($root, $Path)
  if ([IO.Path]::IsPathRooted($relative) -or $relative.StartsWith('..')) { throw '来源超出项目根目录' }
  $current = $root
  foreach ($part in $relative.Split('\')) {
    $current = Join-Path $current $part
    Assert-PlainPath $current
  }
  if (-not [IO.File]::Exists($current)) { throw "缺少来源文件 $relative" }
}

Assert-PlainPath $root
$expected = @{}
foreach ($name in $allowed) {
  $source = Get-PayloadSource $root $name
  Assert-InputFile $source
  $size = [IO.FileInfo]::new($source).Length
  if ($size -le 0 -or $size -gt 32MB) { throw "来源文件大小异常 $name" }
  if ($name -cmatch '^TieU\..*(?:exe|dll)$') {
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($source)
    $identity = [Reflection.AssemblyName]::GetAssemblyName($source)
    if ($info.ProductName -cne '贴友 TieU' -or $info.CompanyName -cne 'TieU' -or
        $identity.Name -cne [IO.Path]::GetFileNameWithoutExtension($name) -or $identity.Version.ToString(3) -cne $version) {
      throw "Release 程序集的应用身份或版本不符 $name"
    }
  }
  $expected[$name] = (Get-FileHash -LiteralPath $source).Hash
}
if ($expected['sqlite3.dll'] -ne $sqliteDigest) { throw 'SQLite 内容与固定摘要不符' }
$notices = [IO.File]::ReadAllText((Get-PayloadSource $root 'ThirdPartyNotices.txt'), [Text.UTF8Encoding]::new($false, $true))
foreach ($text in @('@fluentui/svg-icons 1.1.348', 'SQLite 3.55.0', 'NSIS 3.13', 'Apache License', 'MIT License')) {
  if (-not $notices.Contains($text)) { throw "缺少第三方声明 $text" }
}

# 前两项仅用于编译，不随包发布。其他程序集必须与所选目标框架的 NuGet 原件完全相同。
$assets = @{
  'Microsoft.NETFramework.ReferenceAssemblies' = ''
  'Microsoft.NETFramework.ReferenceAssemblies.net48' = ''
  'Microsoft.Data.Sqlite.Core' = 'lib/netstandard2.0/Microsoft.Data.Sqlite.dll'
  'SQLitePCLRaw.core' = 'lib/netstandard2.0/SQLitePCLRaw.core.dll'
  'SQLitePCLRaw.provider.sqlite3' = 'lib/netstandard2.0/SQLitePCLRaw.provider.sqlite3.dll'
  'System.Buffers' = 'lib/net462/System.Buffers.dll'
  'System.Memory' = 'lib/net462/System.Memory.dll'
  'System.Numerics.Vectors' = 'lib/net462/System.Numerics.Vectors.dll'
  'System.Runtime.CompilerServices.Unsafe' = 'lib/net462/System.Runtime.CompilerServices.Unsafe.dll'
}
$lock = Join-Path $root 'src\TieU.Desktop\packages.lock.json'
Assert-InputFile $lock
$dependencies = (Get-Content -LiteralPath $lock -Raw | ConvertFrom-Json -AsHashtable).dependencies
$locked = $dependencies['.NETFramework,Version=v4.8']
$packages = @($locked.Keys | Where-Object { $locked[$_].type -ne 'Project' })
if ((Compare-Object -CaseSensitive @($assets.Keys) $packages) -or
    $dependencies['.NETFramework,Version=v4.8/win-x64'].Count -ne 0) {
  throw '锁文件的包清单发生变化，请重新核对依赖、发布清单和许可'
}
$tools = Join-Path $root 'out\toolchain'
$sdk = (Get-Content 'global.json' -Raw | ConvertFrom-Json).sdk.version
$api = Join-Path $tools "sdk\sdk\$sdk\NuGet.Packaging.dll"
Assert-InputFile $api
if ((Get-FileHash -LiteralPath $api).Hash -cne '5E2F8610D3F902350078A57B443F2AED56E714876312F77F51F1E07D59F062DE') {
  throw 'NuGet 校验组件不匹配，请检查 SDK 版本和缓存'
}
[void][Reflection.Assembly]::LoadFrom($api)
if ([NuGet.Packaging.PackageArchiveReader].Assembly.Location -ne $api) { throw 'NuGet 校验组件来源不符' }
foreach ($package in $packages) {
  $pin = $locked[$package]
  $revision = $pin.resolved
  if ($revision -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$') { throw "异常的依赖版本 $package" }
  $lower = $package.ToLowerInvariant()
  $archive = Join-Path $tools "packages\$lower\$revision\$lower.$revision.nupkg"
  Assert-InputFile $archive
  $stream = [IO.File]::OpenRead($archive)
  try {
    $reader = [NuGet.Packaging.PackageArchiveReader]::new($stream, $true)
    try {
      if ($reader.GetContentHash([Threading.CancellationToken]::None, $null) -cne $pin.contentHash) {
        throw "NuGet 包内容与锁文件不符 $package"
      }
    } finally { $reader.Dispose() }
    $asset = $assets[$package]
    if (-not $asset) { continue }
    if (-not $notices.Contains("$package $revision")) { throw "第三方声明缺少 $package $revision" }
    $stream.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
    try {
      $entry = $zip.GetEntry($asset)
      if (-not $entry -or $entry.Length -gt 32MB) { throw "NuGet 缺少目标程序集 $asset" }
      $content = $entry.Open()
      try { $hash = (Get-FileHash -InputStream $content).Hash } finally { $content.Dispose() }
      if ($expected[$entry.Name] -cne $hash) { throw "Release 程序集与锁定 NuGet 原件不符 $asset" }
    } finally { $zip.Dispose() }
  } finally { $stream.Dispose() }
}
if ($PassThru) { return $expected }
"已核对 $($packages.Count) 个锁定的 NuGet 包、7 个分发程序集、SQLite 和 $($expected.Count) 个发布原件"
