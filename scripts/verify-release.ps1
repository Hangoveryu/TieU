#requires -Version 7.4
# 只读检查产物。不会执行安装器、卸载器或被检查的程序。
[CmdletBinding()]
param([switch]$Lab)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or (Get-Location).Path -ne $root) { throw '请在 Windows 上从贴友项目根目录执行' }
. (Join-Path $root 'installer\compiler.ps1')
. (Join-Path $PSScriptRoot 'payload.ps1')
$expected = & (Join-Path $PSScriptRoot 'verify-payload.ps1') -PassThru
$labPath = Join-Path $root 'out\installer-lab'
Assert-PlainPath (Join-Path $root 'out')
Assert-PlainPath $labPath
$mode = if ($Lab) { 'lab' } else { 'production' }
$target = if ($Lab) { Join-Path $labPath 'lab-release' } else { Join-Path $root 'release' }
$hashes = Get-ReleaseSet $target -Lab:$Lab
if (-not $hashes) { throw '未找到待验证的完整发布物' }
$inspector = Join-Path $root 'tools\install-lab\inspect-release.py'
$python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
# 传递复核过的快照，独立检查安装器实际嵌入的载荷，不从待发布程序获取任何命令。
$inventory = @{ files = $expected; packages = $hashes } | ConvertTo-Json -Compress -Depth 3 -EscapeHandling EscapeNonAscii
$inventory | & $python -I -B -X utf8 $inspector $mode
if ($LASTEXITCODE -ne 0) { throw "发布静态检查未通过 $mode" }
"已验证 $mode 版本 $version 的安装包、便携 ZIP、9 个锁定的依赖包与 $($expected.Count) 项原件"
