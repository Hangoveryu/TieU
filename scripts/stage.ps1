#requires -Version 7.4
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
$expected = & (Join-Path $PSScriptRoot 'verify-payload.ps1') -PassThru

function Test-ExistingStage {
  if (-not [IO.Directory]::Exists($target)) { return $false }
  Assert-PlainPath $target
  $items = @(Get-ChildItem -LiteralPath $target -Force)
  if (-not $items.Count) { return $false }
  foreach ($item in $items) {
    Assert-PlainPath $item.FullName
    if ($item.PSIsContainer -or $item.Name -cnotin $allowed -or $item.LinkType -or $item.Length -gt 32MB) {
      throw "暂存目录含有其他内容，已保护现有文件 $($item.Name)"
    }
  }
  foreach ($name in $required) {
    if ($name -cnotin $items.Name) { throw '暂存目录内有孤立文件，无法确认归属，已保留原件' }
  }
  $info = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $target 'TieU.exe'))
  if ($info.ProductName -cne '贴友 TieU' -or $info.CompanyName -cne 'TieU') {
    throw '暂存目录的程序身份不符，已保留原件'
  }
  if ($items.Count -ne $expected.Count) { return $false }
  foreach ($item in $items) {
    if ((Get-FileHash -LiteralPath $item.FullName).Hash -cne $expected[$item.Name]) { return $false }
  }
  return $true
}

# 只在新目录里组装快照。切换时保留旧目录，既允许正常更新说明和依赖，也不删除原来的文件。
$id = [Guid]::NewGuid().ToString('N')
$next = Join-Path $out "stage-$id"
$previous = Join-Path $out "publish-previous-$id"
$mutex = New-PackageLease $target
try {
  $exists = [IO.Directory]::Exists($target)
  if (-not (Test-ExistingStage)) {
    if ((Test-Path -LiteralPath $next) -or (Test-Path -LiteralPath $previous)) { throw '暂存工作目录冲突' }
    Initialize-PackageDirectory $next
    foreach ($name in $allowed) {
      $source = Get-PayloadSource $project $name
      Assert-PlainPath $source
      $temporary = Join-Path $next $name
      [IO.File]::Copy($source, $temporary)
      if ((Get-FileHash -LiteralPath $temporary).Hash -cne $expected[$name]) {
        throw "暂存期间来源文件已变化 $name"
      }
    }
    if ($exists) {
      $null = Test-ExistingStage
      [IO.Directory]::Move($target, $previous)
    }
    try {
      [IO.Directory]::Move($next, $target)
    } catch {
      if ($exists) {
        try { [IO.Directory]::Move($previous, $target) }
        catch { throw "暂存切换失败，请保留并检查旧快照 $previous" }
      }
      throw
    }
    if ($exists) { "旧暂存快照已保留 $previous" }
  }
} finally { $mutex.Dispose() }
$items = Get-ChildItem -LiteralPath $target -File
"已暂存 $($items.Count) 个文件，$((($items | Measure-Object -Property Length -Sum).Sum / 1MB).ToString('F3')) MiB"
