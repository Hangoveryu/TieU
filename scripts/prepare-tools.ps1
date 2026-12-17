#requires -Version 7.4
# 项目内工具链。只解压已固定摘要的 ZIP，不修改系统 PATH、全局 SDK 或 Windows 功能。
[CmdletBinding()]
param([switch]$Offline)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or -not [Environment]::Is64BitProcess -or (Get-Location).Path -ne $root) {
  throw '请在 Windows x64 上用 PowerShell 7.4 或更高版本从项目根目录执行'
}
. (Join-Path $root 'installer\compiler.ps1')
. (Join-Path $PSScriptRoot 'payload.ps1')
$tools = Join-Path $root 'out\toolchain'
Assert-PlainPath $root
Initialize-PackageDirectory (Join-Path $root 'out')
Initialize-PackageDirectory $tools
$sdkVersion = (Get-Content -LiteralPath 'global.json' -Raw | ConvertFrom-Json).sdk.version
if ($sdkVersion -cne '10.0.405') { throw '改变 SDK 时也需核对微软发布元数据和固定摘要' }

function Get-PinnedArchive {
  param([string]$Name,[uri]$Url,[string]$Digest,[string]$Algorithm,[long]$Size)
  $path = Join-Path $tools $Name
  if (-not [IO.File]::Exists($path)) {
    if ($Offline) { throw "离线模式缺少 $path" }
    $partial = Join-Path $tools ('.fetch-' + [guid]::NewGuid().ToString('N'))
    $stream = [IO.File]::Open($partial,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    $client = [Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromMinutes(10)
    try {
      # 支持返回完整内容或部分内容的下载节点。每次必须从前次结束位置继续。
      while ($stream.Position -lt $Size) {
        $offset = $stream.Position
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,$Url)
        $request.Headers.Range = [Net.Http.Headers.RangeHeaderValue]::new($offset, $Size - 1)
        $response = $null
        try {
          $response = $client.Send($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead)
          $null = $response.EnsureSuccessStatusCode()
          if ($response.RequestMessage.RequestUri.Scheme -cne 'https') { throw '下载地址并非 HTTPS' }
          if ($response.StatusCode -eq [Net.HttpStatusCode]::PartialContent) {
            $range = $response.Content.Headers.ContentRange
            if (-not $range -or $range.From -ne $offset -or $range.Length -ne $Size -or $range.To -ge $Size) {
              throw '下载节点返回的文件范围不连续'
            }
          } elseif ($offset -ne 0 -or $response.StatusCode -ne [Net.HttpStatusCode]::OK) {
            throw '下载节点不支持继续获取'
          }
          $body = $response.Content.ReadAsStream()
          $buffer = [byte[]]::new(256KB)
          try {
            while (($length = $body.Read($buffer,0,$buffer.Length)) -gt 0) {
              if ($stream.Position + $length -gt $Size) { throw '归档文件超过预期大小' }
              $stream.Write($buffer,0,$length)
            }
          } finally { $body.Dispose() }
          if ($stream.Position -eq $offset) { throw '下载无进展' }
        } finally {
          if ($response) { $response.Dispose() }
          $request.Dispose()
        }
      }
      $stream.Flush($true)
      $stream.Dispose()
      if ((Get-FileHash -LiteralPath $partial -Algorithm $Algorithm).Hash -ne $Digest) {
        throw "下载摘要不符 $Name"
      }
      [IO.File]::Move($partial,$path)
    } finally {
      $stream.Dispose()
      $client.Dispose()
      if ([IO.File]::Exists($partial)) { [IO.File]::Delete($partial) }
    }
  }
  Assert-PlainPath $path
  if ((Get-Item -LiteralPath $path).Length -ne $Size -or
      (Get-FileHash -LiteralPath $path -Algorithm $Algorithm).Hash -ne $Digest) {
    throw "本地 ZIP 与固定摘要不符 $path"
  }
  return $path
}

# 固定 ZIP 经整体哈希确认后，在已存在的缓存中也逐项比较。只创建缺少的文件。
function Expand-VerifiedTools {
  param([string]$Path,[string]$Destination,[string]$Only)
  Initialize-PackageDirectory $Destination
  $archive = [IO.Compression.ZipFile]::OpenRead($Path)
  $directories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  $count = 0
  try {
    foreach ($entry in $archive.Entries) {
      if (-not $entry.Name -or ($Only -and $entry.FullName -cne $Only)) { continue }
      $file = [IO.Path]::GetFullPath((Join-Path $Destination $entry.FullName))
      if (-not $file.StartsWith($Destination + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw '工具文件超出暂存区'
      }
      $directory = $Destination
      $relative = [IO.Path]::GetRelativePath($Destination,[IO.Path]::GetDirectoryName($file))
      if ($relative -ne '.') {
        foreach ($part in $relative.Split('\')) {
          $directory = Join-Path $directory $part
          if ($directories.Add($directory)) { Initialize-PackageDirectory $directory }
        }
      }
      if ([IO.File]::Exists($file)) {
        if (([IO.File]::GetAttributes($file) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
          throw "拒绝重定向 $file"
        }
        $expected = $entry.Open()
        $current = [IO.File]::OpenRead($file)
        try {
          if ($entry.Length -ne $current.Length -or
              [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($expected)) -cne
              [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($current))) {
            throw "缓存已变化，未覆盖原文件 $file"
          }
        } finally {
          $expected.Dispose()
          $current.Dispose()
        }
      } else {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$file,$false)
      }
      $count++
    }
    if ($count -eq 0) { throw 'ZIP 中缺少所需文件' }
    "校验 $([IO.Path]::GetFileName($Path)) 和 $count 个文件完成"
  } finally { $archive.Dispose() }
}

$dotnetSource = "https://builds.dotnet.microsoft.com/dotnet/Sdk/$sdkVersion/dotnet-sdk-$sdkVersion-win-x64.zip"
$dotnetHash = '0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282'
$sqliteSource = 'https://www.sqlite.org/2026/sqlite-dll-win-x64-3550000.zip'
$sqliteHash = '7a33322371a02704554eace07eeb93d05f424533bd58ca4208c982d944e5e046'
$sdk = Get-PinnedArchive 'sdk.zip' $dotnetSource $dotnetHash 'SHA512' 303609984
$native = Get-PinnedArchive 'sqlite.zip' $sqliteSource $sqliteHash 'SHA256' 1482779
Expand-VerifiedTools $sdk (Join-Path $tools 'sdk')
Expand-VerifiedTools $native (Join-Path $tools 'sqlite') 'sqlite3.dll'
if ((Get-FileHash -LiteralPath (Join-Path $tools 'sqlite\sqlite3.dll')).Hash -ne $sqliteDigest) {
  throw '原生数据库组件与清单不符'
}
