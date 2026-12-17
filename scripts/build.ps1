#requires -Version 7.4
# 从 Windows x64 项目根目录执行。此脚本不会安装产品或启动交互式剪贴板测试。
[CmdletBinding()]
param(
  [switch]$Offline,
  [switch]$Integration,
  [switch]$Package,
  [switch]$Lab
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or -not [Environment]::Is64BitProcess -or (Get-Location).Path -ne $root) {
  throw '请从项目根目录用 Windows x64 PowerShell 7.4 或更高版本构建'
}
if ($Lab -and -not $Package) { throw '隔离包须同时指定 -Package -Lab' }

function Invoke-BuildTool {
  param([string]$File, [string[]]$Arguments)
  & $File @Arguments
  if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($File)) 退出码 $LASTEXITCODE" }
}

& (Join-Path $PSScriptRoot 'prepare-tools.ps1') -Offline:$Offline
$tools = Join-Path $root 'out\toolchain'
$dotnet = Join-Path $tools 'sdk\dotnet.exe'
$packages = Join-Path $tools 'packages'
$environment = @{
  DOTNET_CLI_HOME = Join-Path $tools 'home'
  DOTNET_CLI_TELEMETRY_OPTOUT = '1'
  DOTNET_NOLOGO = '1'
  DOTNET_CLI_UI_LANGUAGE = 'en-US'
  DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
  NUGET_PACKAGES = $packages
}
$saved = @{}
try {
  foreach ($name in $environment.Keys) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
  }
  $restore = @('restore', 'TieU.slnx', '--locked-mode')
  if ($Offline) {
    if (-not [IO.Directory]::Exists($packages)) { throw '请先在线还原锁定的 NuGet 包' }
    $restore += @('--source', $packages, '--no-http-cache', '-p:NuGetAudit=false')
    Write-Host '离线构建使用本地缓存，跳过在线 NuGet 公告查询'
  }
  Invoke-BuildTool $dotnet $restore
  $build = @('build','TieU.slnx','-c','Release','--no-restore','--nologo')
  # WPF incremental markup compilation may retain GeneratedInternalTypeHelper
  # from an earlier template. Ship the same bytes as a clean source archive.
  if ($Package) { $build += '--no-incremental' }
  Invoke-BuildTool $dotnet $build
  foreach ($test in 'Capture','Input','Storage','Foreground') {
    $name = "TieU.$test.Tests"
    Invoke-BuildTool (Join-Path $root "tests\$name\bin\Release\net48\$name.exe") @()
  }
  if ($Integration) {
    $python = (Get-Command python -CommandType Application | Select-Object -First 1).Source
    $py = @('-B', '-X', 'utf8')
    Invoke-BuildTool $python ($py + @('-c', 'import sys, psutil, win32api, PIL; assert sys.version_info >= (3,12) and sys.maxsize > 2**32'))
    foreach ($test in 'input-lab/run', 'windows-lab/clipboard', 'windows-lab/panel', 'windows-lab/profiles') {
      Invoke-BuildTool $python ($py + "tools/$test.py")
    }
    Invoke-BuildTool $python ($py + @('tools/windows-lab/next.py','--smoke'))
    $os = [Environment]::OSVersion.Version
    if ($os.Major -eq 10 -and $os.Build -ge 10240 -and $os.Build -le 19045 -and
        (Get-ItemPropertyValue 'HKLM:\SYSTEM\CurrentControlSet\Control\ProductOptions' 'ProductType') -eq 'WinNT') {
      Invoke-BuildTool $python ($py + 'tools/input-lab/notepad.py')
    } else {
      Write-Host '跳过仅兼容 Windows 10 客户端经典记事本的私有窗口站测试'
    }
  }
  & (Join-Path $PSScriptRoot 'stage.ps1')
  if ($Package) {
    & (Join-Path $PSScriptRoot 'package.ps1') -Lab:$Lab -Offline:$Offline
  }
} finally {
  foreach ($name in $saved.Keys) {
    [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process')
  }
}
