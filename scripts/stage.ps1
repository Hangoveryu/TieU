#requires -Version 7.0
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or (Get-Location).Path -ne $project) { throw '请在 Windows 上从贴友项目根目录执行' }
. (Join-Path $project 'installer\compiler.ps1')
. (Join-Path $PSScriptRoot 'payload.ps1')
$build = Join-Path $project 'src\TieU.Desktop\bin\Release\net48'
$out = Join-Path $project 'out'
$target = Join-Path $out 'publish'
Assert-PlainPath $project
Assert-PlainPath $build
Assert-PlainPath $out
Initialize-PackageDirectory $target
foreach ($item in Get-ChildItem -LiteralPath $target -Force) {
  Assert-PlainPath $item.FullName
  if ($item.PSIsContainer -or $item.Name -cnotin $allowed) {
    throw "暂存目录含有其他内容，已保护现有文件 $($item.Name)"
  }
}
# 只更新来自当前构建和仓库的已知文件。替换目录项，不改写可能被硬链接的原数据。
foreach ($name in $allowed) {
  $source = switch ($name) {
    'LICENSE.txt' { Join-Path $project 'LICENSE' }
    'ThirdPartyNotices.txt' { Join-Path $project 'installer\ThirdPartyNotices.txt' }
    '快速上手.txt' { Join-Path $project 'installer\快速上手.txt' }
    default { Join-Path $build $name }
  }
  Assert-PlainPath $source
  $destination = Join-Path $target $name
  $temporary = Join-Path $out ('stage-' + [Guid]::NewGuid().ToString('N'))
  [IO.File]::Copy($source, $temporary)
  try {
    if ($name -eq 'sqlite3.dll' -and (Get-FileHash -LiteralPath $temporary).Hash -ne $sqliteDigest) {
      throw 'SQLite 内容与固定摘要不符'
    }
    [IO.File]::Move($temporary, $destination, $true)
  } finally {
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
  }
}
$items = Get-ChildItem -LiteralPath $target -File
"已暂存 $($items.Count) 个文件，$((($items | Measure-Object -Property Length -Sum).Sum / 1MB).ToString('F3')) MiB"
