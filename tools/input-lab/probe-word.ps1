#requires -Version 7.4
# 仅在新开的 Word 空白文档拥有前台焦点时运行。不会打开或关闭 Word。
[CmdletBinding()]
param([Parameter(Mandatory)][int]$WordProcessId)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ((Get-Location).Path -ne $root) { throw '请从项目根目录运行' }
$office = Get-Process -Id $WordProcessId
if ($office.ProcessName -ine 'WINWORD' -or $office.MainWindowHandle -eq 0 -or
    $office.StartTime -lt (Get-Date).AddMinutes(-5)) { throw '请选择刚创建的测试实例' }

$nonce = [guid]::NewGuid().ToString('N')
$exe = Join-Path $root 'tests\TieU.Input.Tests\bin\Release\net48\TieU.Input.Tests.exe'
$previous = $env:TIEU_DEMO_ID
try {
  $env:TIEU_DEMO_ID = $nonce
  $output = @($nonce, "$WordProcessId", 'capture', 'traits', 'capture', 'check', 'capture', 'check', 'done') |
    & $exe --editor-focus | ForEach-Object { $_ }
  $output
  if ($LASTEXITCODE -ne 0) { throw '测试已停止。请核实目标和前台窗口。' }
} finally {
  $env:TIEU_DEMO_ID = $previous
}
