# 在已还原的 net48 引用程序集上直接调用项目 SDK 的 Roslyn，不在安装时调用 SDK。
function Invoke-InstallerCompiler {
  param([string]$Target, [string]$Output, [string[]]$Source, [string[]]$Options = @())

  $sdk = (Get-Content -LiteralPath 'global.json' -Raw | ConvertFrom-Json).sdk.version
  $hostPath = Join-Path $PWD 'out\toolchain\sdk\dotnet.exe'
  $compilerPath = Join-Path $PWD "out\toolchain\sdk\sdk\$sdk\Roslyn\bincore\csc.dll"
  $references = Join-Path $PWD 'out\toolchain\packages\microsoft.netframework.referenceassemblies.net48\1.0.3\build\.NETFramework\v4.8'
  if (-not ([IO.File]::Exists($compilerPath) -and [IO.File]::Exists((Join-Path $references 'mscorlib.dll')))) {
    throw '请先准备项目 SDK，并还原 net48 依赖'
  }
  $arguments = @(
    '/noconfig', '/nostdlib+', '/nologo', '/utf8output', '/platform:x64',
    '/deterministic+', '/optimize+', '/debug-', '/nullable:enable', '/warnaserror+',
    "/target:$Target", "/out:$Output", "/reference:$references\mscorlib.dll",
    "/reference:$references\System.dll", "/reference:$references\System.Core.dll"
  )
  & $hostPath $compilerPath @arguments @Options @Source
  if ($LASTEXITCODE -ne 0) { throw "C# 编译失败，退出码 $LASTEXITCODE" }
}

function Assert-PlainPath([string]$Path) {
  $item = Get-Item -LiteralPath $Path -Force
  if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw "拒绝重解析点 $Path"
  }
}

function Initialize-PackageDirectory([string]$Directory) {
  if (-not [IO.Directory]::Exists($Directory)) { [void][IO.Directory]::CreateDirectory($Directory) }
  Assert-PlainPath $Directory
}
