#requires -Version 7.0
# 仅编译与静态读取，绝不启动样本、安装器、卸载器或安装辅助程序。
[CmdletBinding()]
param([switch]$Offline)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ((Get-Location).Path -ne $project) { throw '请在项目根目录运行' }
. (Join-Path $project 'installer\compiler.ps1')
$package = Join-Path $project 'scripts\package.ps1'
$scratch = Join-Path $project 'out\installer-lab'
$id = [guid]::NewGuid().ToString('N')
$fixture = Join-Path $scratch "fixture-$id"
$source = Join-Path $fixture 'publish'
Assert-PlainPath $project
Assert-PlainPath (Join-Path $project 'out')
Initialize-PackageDirectory $scratch
Initialize-PackageDirectory $fixture
Initialize-PackageDirectory $source
$probe = Join-Path $fixture 'fixture.cs'
[IO.File]::WriteAllText($probe, @'
using System.Reflection;
[assembly: AssemblyVersion("2.0.0.0")]
internal static class Fixture
{
  public static int Main() => 99;
}
'@)
$assemblies = @(
  'TieU.exe','TieU.Storage.dll','TieU.Input.dll','TieU.Capture.dll','Microsoft.Data.Sqlite.dll',
  'SQLitePCLRaw.core.dll','SQLitePCLRaw.provider.sqlite3.dll','System.Buffers.dll',
  'System.Memory.dll','System.Numerics.Vectors.dll','System.Runtime.CompilerServices.Unsafe.dll'
)
foreach ($name in $assemblies) {
  $kind = if ($name.EndsWith('.exe')) { 'winexe' } else { 'library' }
  Invoke-InstallerCompiler -Target $kind -Output (Join-Path $source $name) -Source @($probe)
}
$sqlite = Join-Path $project 'out\toolchain\sqlite\sqlite3.dll'
Assert-PlainPath $sqlite
[IO.File]::Copy($sqlite,(Join-Path $source 'sqlite3.dll'))
[IO.File]::WriteAllText((Join-Path $source 'TieU.exe.config'),'<configuration></configuration>')
foreach ($name in @('LICENSE.txt','ThirdPartyNotices.txt','快速上手.txt')) {
  [IO.File]::WriteAllText((Join-Path $source $name),'仅供验证编译和打包，禁止运行。')
}

function Assert-Refusal([string]$Pattern) {
  try {
    & $package -CompileFixture $id -Offline | Out-Null
  } catch {
    if ($_.Exception.Message -notmatch $Pattern) { throw }
    return
  }
  throw "未拦截异常输入 $Pattern"
}

function Assert-Archive([string]$Directory) {
  $exe = Join-Path $Directory 'tieu-setup-2.0.0-x64.exe'
  $zipPath = Join-Path $Directory 'tieu-portable-2.0.0-x64.zip'
  if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion -ne '2.0.0') { throw '安装文件版本不匹配' }
  $hashes = @(Get-Content -LiteralPath (Join-Path $Directory 'SHA256SUMS.txt'))
  if ($hashes.Count -ne 2) { throw '交付文件摘要数量不符' }
  foreach ($path in @($exe,$zipPath)) {
    $record = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($path)
    if ($record -cnotin $hashes) { throw "交付物校验失败 $path" }
  }
  $expected = @((Get-ChildItem -LiteralPath $source -File -Force).Name) + @('portable.flag')
  $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
  try {
    if ($zip.Entries.Count -ne $expected.Count -or
        (Compare-Object -CaseSensitive $expected @($zip.Entries.FullName))) { throw '便携版内容与预期不同' }
    foreach ($entry in $zip.Entries) {
      if ($entry.FullName -ceq 'portable.flag') {
        if ($entry.Length -ne 0) { throw '便携标记不是空文件' }
        continue
      }
      $stream = $entry.Open()
      try {
        $digest = (Get-FileHash -InputStream $stream).Hash
      } finally {
        $stream.Dispose()
      }
      if ($digest -ne (Get-FileHash -LiteralPath (Join-Path $source $entry.FullName)).Hash) {
        throw "便携包条目内容不符 $($entry.FullName)"
      }
    }
  } finally {
    $zip.Dispose()
  }
  "通过 $Directory · 安装样本 $((Get-Item -LiteralPath $exe).Length) 字节，便携 ZIP 共 $($expected.Count) 项"
}

foreach ($name in @('history.db','clipboard.db-wal','build.log','TieU.pdb','extra.dll','portable.flag','desktop.ini')) {
  $path = Join-Path $source $name
  [IO.File]::WriteAllText($path,'合成的拒绝样本')
  Assert-Refusal '清单外'
  [IO.File]::Delete($path)
}
$data = Join-Path $source 'Data'
[void][IO.Directory]::CreateDirectory($data)
Assert-Refusal '清单外'
[IO.Directory]::Delete($data)
$license = Join-Path $source 'LICENSE.txt'
[IO.File]::Delete($license)
Assert-Refusal '缺少必备文件'
[IO.File]::WriteAllText($license,'合成许可')
$native = Join-Path $source 'sqlite3.dll'
[IO.File]::AppendAllText($native,'changed')
Assert-Refusal 'SQLite x64 摘要'
[IO.File]::Copy($sqlite,$native,$true)
$capture = Join-Path $source 'TieU.Capture.dll'
[IO.File]::Copy((Join-Path $source 'TieU.Input.dll'),$capture,$true)
Assert-Refusal '程序集身份不符'
Invoke-InstallerCompiler -Target library -Output $capture -Source @($probe)

& $package -CompileFixture $id -Offline:$Offline
Assert-Archive (Join-Path $fixture 'release-probe')
$first = Get-Content -LiteralPath (Join-Path $fixture 'release-probe\SHA256SUMS.txt') -Raw
# 第二次覆盖同名样本，应当只更新三个正式命名的构建结果。
& $package -CompileFixture $id -Offline | Out-Null
Assert-Archive (Join-Path $fixture 'release-probe')
if ($first -cne (Get-Content -LiteralPath (Join-Path $fixture 'release-probe\SHA256SUMS.txt') -Raw)) {
  throw '同一套输入重复打包产生了不同的摘要'
}
[IO.File]::Delete((Join-Path $source '快速上手.txt'))
& $package -CompileFixture $id -Lab -Offline
Assert-Archive (Join-Path $fixture 'release-lab')
'11 个反例和 3 次打包通过。样本安装器内设编译期退出保护。未运行安装或卸载。'
