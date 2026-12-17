#requires -Version 7.4
# 只打包明确列出的文件。测试构建永远不能覆盖正式交付物。
[CmdletBinding()]
param(
  [switch]$Lab,
  [switch]$Offline,
  [ValidatePattern('^[a-f0-9]{32}$')][string]$CompileFixture
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if (-not $IsWindows -or (Get-Location).Path -ne $project) { throw '请在 Windows 上从贴友项目根目录执行' }
. (Join-Path $project 'installer\compiler.ps1')
. (Join-Path $PSScriptRoot 'payload.ps1')
$scratch = Join-Path $project 'out\installer-lab'
Assert-PlainPath $project
Assert-PlainPath (Join-Path $project 'out')
Initialize-PackageDirectory $scratch
$source = Join-Path $project 'out\publish'
$destination = Join-Path $project 'release'
if ($Lab) { $destination = Join-Path $scratch 'lab-release' }
if ($CompileFixture) {
  $fixture = Join-Path $scratch "fixture-$CompileFixture"
  Assert-PlainPath $fixture
  $source = Join-Path $fixture 'publish'
  $destination = Join-Path $fixture ('release-' + $(if ($Lab) { 'lab' } else { 'probe' }))
}

function Assert-X64([string]$Path) {
  $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
  try {
    if ($reader.ReadUInt16() -ne 0x5A4D) { throw "缺少 MZ 头 $Path" }
    $reader.BaseStream.Position = 0x3C
    $reader.BaseStream.Position = $reader.ReadUInt32()
    if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
      throw "只接受原生 x64 PE 文件 $Path"
    }
  } finally {
    $reader.Dispose()
  }
}

function Assert-AgentIdentity([string]$Path) {
  Assert-X64 $Path
  # 直接读 PE 的 UTF-16 字符串堆，不加载或执行安装辅助程序。
  $image = [IO.File]::ReadAllBytes($Path)
  $strings = [Text.Encoding]::Unicode.GetString($image) + [Text.Encoding]::Unicode.GetString($image,1,$image.Length-1)
  $production = @(
    'Local\TieU.Desktop.2','Software\Microsoft\Windows\CurrentVersion\Run',
    '{E9B33837-7AA0-4F14-A4FA-8286F349F134}'
  )
  $isolated = @('Local\TieU.InstallerLab.2','Software\TieU.InstallerLab\V2\Run','fail-after-register.flag')
  foreach ($signature in $production) {
    if ($strings.Contains($signature) -eq [bool]$Lab) { throw '安装组件混入错误的正式安装身份' }
  }
  foreach ($signature in $isolated) {
    if ($strings.Contains($signature) -ne [bool]$Lab) { throw '安装组件混入错误的测试身份' }
  }
}

function Assert-PayloadFile([string]$Path, [string]$Name) {
  if ($Name -eq 'sqlite3.dll') {
    Assert-X64 $Path
    if ((Get-FileHash -LiteralPath $Path).Hash -ne $sqliteDigest) { throw 'SQLite x64 摘要与固定版本不符' }
  } elseif ($Name -match '\.(exe|dll)$') {
    $identity = [Reflection.AssemblyName]::GetAssemblyName($Path)
    if ($identity.Name -ine [IO.Path]::GetFileNameWithoutExtension($Name)) { throw "程序集身份不符 $Name" }
    if ($Name -match '^TieU[.]') {
      Assert-X64 $Path
      if ($identity.Version.ToString(3) -ne $version) { throw "程序集版本不符 $Name" }
    }
  } else {
    $document = [IO.File]::ReadAllText($Path, [Text.UTF8Encoding]::new($false,$true))
    if ([string]::IsNullOrWhiteSpace($document) -or $document.Contains([char]0)) { throw "非预期文本 $Name" }
    if ($Name -eq 'TieU.exe.config' -and $document -notmatch '<configuration[>\s]') { throw '程序配置格式错误' }
  }
}

function New-PortableZip([string]$Path, [string]$Folder, [string[]]$Names) {
  $zip = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
  try {
    foreach ($name in ($Names + @('portable.flag'))) {
      $entry = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
      $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
      $stream = $entry.Open()
      try {
        if ($name -ne 'portable.flag') {
          $inputFile = [IO.File]::OpenRead((Join-Path $Folder $name))
          try { $inputFile.CopyTo($stream) } finally { $inputFile.Dispose() }
        }
      } finally {
        $stream.Dispose()
      }
    }
  } finally {
    $zip.Dispose()
  }
}

function Publish-Artifacts([string]$Folder, [string]$Target, [string[]]$Names) {
  Initialize-PackageDirectory $Target
  $changes = [Collections.Generic.Stack[object]]::new()
  $fresh = Get-ReleaseSet $Folder -Lab:$Lab
  if (-not $fresh) { throw '新生成的发布物不完整' }
  $mutex = New-PackageLease $Target
  try {
    $old = Get-ReleaseSet $Target -Lab:$Lab
    # 先移走并复核旧版，再以不覆盖模式放入新文件。出现同名冲突时绝不改写现场。
    if ($old) {
      foreach ($name in $Names) {
        $current = Join-Path $Target $name
        $saved = Join-Path $Folder "old-$name"
        [IO.File]::Move($current, $saved)
        $changes.Push(@($saved, $current, $null))
        Assert-PlainPath $saved
        if ((Get-FileHash -LiteralPath $saved).Hash -cne $old[$name]) { throw '旧发布物在替换过程中发生变化' }
      }
    }
    foreach ($name in $Names) {
      $from = Join-Path $Folder $name
      $to = Join-Path $Target $name
      [IO.File]::Move($from, $to)
      $changes.Push(@($to, $from, $fresh[$name]))
    }
  } catch {
    $failed = $false
    while ($changes.Count) {
      $from,$to,$digest = $changes.Pop()
      try {
        Assert-PlainPath $from
        if ($digest -and (Get-FileHash -LiteralPath $from).Hash -cne $digest) { throw '新产物已改变' }
        [IO.File]::Move($from, $to)
      } catch { $failed = $true }
    }
    if ($failed) { throw "发布回滚未完成，请保留并检查工作目录 $Folder" }
    throw
  } finally { $mutex.Dispose() }
}

Assert-PlainPath $source
$files = @(Get-ChildItem -LiteralPath $source -Force)
foreach ($file in $files) {
  Assert-PlainPath $file.FullName
  if ($file.PSIsContainer -or $file.Name -cnotin $allowed) { throw "发布目录包含清单外的文件或目录 $($file.Name)" }
  if ($file.Length -le 0 -or $file.Length -gt 32MB) { throw "文件大小异常 $($file.Name)" }
}
foreach ($name in $required) {
  if ($name -cnotin $files.Name) { throw "缺少必备文件 $name" }
}
$names = @($allowed | Where-Object { $_ -cin $files.Name })
$setup = "tieu-setup-$version-x64.exe"
$portable = "tieu-portable-$version-x64.zip"
$sumFile = 'SHA256SUMS.txt'
$null = Get-ReleaseSet $destination -Lab:$Lab
if (-not $CompileFixture) {
  $expected = & (Join-Path $PSScriptRoot 'verify-payload.ps1') -PassThru
  if ($names.Count -ne $expected.Count) { throw '暂存清单与当前构建不符，请重新暂存' }
}
$work = Join-Path $scratch ('work-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $work 'payload'
Initialize-PackageDirectory $work
Initialize-PackageDirectory $payload
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$published = $false
try {
  $env:TEMP = $env:TMP = $work
  $manifest = foreach ($name in $names) {
    $path = Join-Path $payload $name
    [IO.File]::Copy((Join-Path $source $name), $path)
    Assert-PayloadFile $path $name
    $hash = (Get-FileHash -LiteralPath $path).Hash
    if (-not $CompileFixture -and $hash -cne $expected[$name]) { throw "暂存文件与当前原件不符 $name，请重新暂存" }
    $name + [char]9 + $hash
  }
  $manifestPath = Join-Path $work 'payload.sha256'
  [IO.File]::WriteAllLines($manifestPath,[string[]]$manifest,[Text.UTF8Encoding]::new($false))
  $fileList = foreach ($name in $names) {
    'File "' + [IO.Path]::GetRelativePath($project,(Join-Path $payload $name)) + '"'
  }
  [IO.File]::WriteAllLines((Join-Path $work 'payload.nsh'),[string[]]$fileList,[Text.UTF8Encoding]::new($true))
  & (Join-Path $PSScriptRoot 'prepare-nsis.ps1') -Offline:$Offline
  $compiler = Join-Path $scratch 'nsis-3.13\Bin\makensis.exe'
  $compilerVersion = & $compiler /VERSION
  if ($LASTEXITCODE -ne 0 -or $compilerVersion.Trim() -ne 'v3.13') { throw 'NSIS 编译器版本不匹配' }
  $nsisArgs = @(
    '/NOCONFIG','/NOCD','/WX','/V3','/INPUTCHARSET','UTF8','/OUTPUTCHARSET','UTF8',
    "/DBUILD=$([IO.Path]::GetRelativePath($project,$work))", "/DVERSION=$version", "/DSETUP=$setup"
  )
  $cscArgs = @("/resource:$manifestPath,payload")
  if ($Lab) {
    $labRoot = Join-Path $scratch 'isolated'
    if ($labRoot.Contains('$')) { throw '隔离目录不能包含 NSIS 变量字符' }
    $nsisArgs += "/DLABROOT=$labRoot"
    $labFile = Join-Path $work 'labroot.txt'
    [IO.File]::WriteAllText($labFile,$labRoot)
    $cscArgs += @('/define:INSTALL_LAB', "/resource:$labFile,labroot")
  }
  if ($CompileFixture) { $nsisArgs += '/DCOMPILE_ONLY' }
  Invoke-InstallerCompiler -Target winexe -Output (Join-Path $work 'InstallAgent.exe') -Source @(
    'installer\InstallAgent.cs','installer\InstallPaths.cs','installer\ShellLink.cs'
  ) -Options $cscArgs
  Assert-AgentIdentity (Join-Path $work 'InstallAgent.exe')
  & $compiler @nsisArgs 'installer\TieU.nsi'
  if ($LASTEXITCODE -ne 0) { throw "NSIS 编译失败，退出码 $LASTEXITCODE" }
  New-PortableZip (Join-Path $work $portable) $payload $names
  $checksums = foreach ($name in @($setup,$portable)) {
    $path = Join-Path $work $name
    if ($name -eq $setup -and (Get-Item -LiteralPath $path).Length -ge 10MB) { Write-Warning '安装包达到或超过 10 MiB 目标' }
    (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() + '  ' + $name
  }
  [IO.File]::WriteAllLines((Join-Path $work $sumFile),[string[]]$checksums,[Text.UTF8Encoding]::new($false))
  Publish-Artifacts $work $destination @($setup,$portable,$sumFile)
  $published = $true
  "已生成 $destination"
  $checksums
} finally {
  $env:TEMP = $oldTemp
  $env:TMP = $oldTmp
  # 若发布回滚本身失败，留下备份供人工恢复。只清理本次独立构建产生的普通文件。
  if (($work -cmatch '\\work-[a-f0-9]{32}$') -and ((Split-Path -Parent $work) -eq $scratch)) {
    Assert-PlainPath $work
    Assert-PlainPath $payload
    foreach ($name in $names) { [IO.File]::Delete((Join-Path $payload $name)) }
    if (-not [IO.Directory]::GetFileSystemEntries($payload).Length) { [IO.Directory]::Delete($payload) }
    foreach ($name in @('payload.sha256','payload.nsh','InstallAgent.exe','labroot.txt',$setup,$portable,$sumFile)) {
      [IO.File]::Delete((Join-Path $work $name))
    }
    if ($published) {
      foreach ($name in @($setup,$portable,$sumFile)) { [IO.File]::Delete((Join-Path $work "old-$name")) }
    }
    if (-not [IO.Directory]::GetFileSystemEntries($work).Length) { [IO.Directory]::Delete($work) }
  }
}
