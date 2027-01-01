#requires -Version 7.4
# 只接受 scripts/package.ps1 -Lab 生成的固定安装包。程序、启动项和快捷方式均不执行。
[CmdletBinding()]
param(
  [switch]$Lab,
  [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
  [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PreviousSha256,
  [switch]$InspectOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $Lab -or -not $Sha256 -or -not $IsWindows -or -not [Environment]::Is64BitProcess -or
    (Get-Location).Path -cne $project) {
  throw '必须从项目根目录使用 Windows x64 PowerShell 7.4+，传入 -Lab 和独立确认的 -Sha256'
}
. (Join-Path $project 'scripts\payload.ps1')
$scratch = Join-Path $project 'out\installer-lab'
$publish = Join-Path $project 'out\publish'
$release = Join-Path $scratch 'lab-release'
$setupName = "tieu-setup-$version-x64.exe"
$setup = Join-Path $release $setupName
$previousSetup = Join-Path $release 'tieu-setup-2.3.0-x64.exe'
$labTitle = '贴友 2 · 隔离验证'
$scope = Join-Path $scratch 'isolated'
$apps = Join-Path $scope 'Apps'
$desktop = Join-Path $scope 'Desktop\贴友 2.lnk'
$menu = Join-Path $scope 'Programs\贴友 2.lnk'
$ownerFile = Join-Path $scope '.lifecycle-owner'
$failFlag = Join-Path $scope 'fail-after-register.flag'
$marker = '.tieu-install.sha256'
$registryPath = 'Software\TieU.InstallerLab'
$registration = 'V2\Uninstall'
$runKey = 'V2\Run'
$labMutex = 'Local\TieU.InstallerLab.2'
$runId = [guid]::NewGuid().ToString('N')
$work = Join-Path $scratch "lifecycle-$runId"
$temporary = Join-Path $work 'tmp'
$report = Join-Path $work 'steps.jsonl'
$python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$inspector = Join-Path $PSScriptRoot 'inspect-lifecycle.py'
$registry = $null
$script:checks = 0
$script:steps = 0
$script:installedBytes = 0
$script:observedEmptyTemps = 0
$script:observedSelfCopies = 0
$knownNames = @('DisplayName','Publisher','DisplayVersion','DisplayIcon','InstallLocation','UninstallString',
  'QuietUninstallString','NoModify','NoRepair','EstimatedSize','ManifestSHA256','PreserveDirectory','DesktopSHA256','MenuSHA256')

function Assert-Lab([bool]$Pass, [string]$Message) {
  if (-not $Pass) { throw "隔离验证失败：$Message" }
  $script:checks++
}

function Test-PlainEntry([string]$Path) {
  try { $attributes = [IO.File]::GetAttributes($Path) }
  catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { return $false }
  Assert-Lab (($attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) "路径是重解析点 $Path"
  return $true
}

function Assert-DirectoryChain([string]$Path) {
  $directory = [IO.DirectoryInfo]::new($Path)
  if ($directory.Parent) { Assert-DirectoryChain $directory.Parent.FullName }
  Assert-Lab ((Test-PlainEntry $Path) -and [IO.Directory]::Exists($Path)) "目录不存在 $Path"
}

function Get-Digest([string]$Path) {
  Assert-Lab ((Test-PlainEntry $Path) -and [IO.File]::Exists($Path)) "缺少文件 $Path"
  return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Invoke-StaticCheck([string]$Mode, [string]$Profile, [string[]]$Links = @()) {
  & $python -I -B -X utf8 $inspector $Mode $Sha256 $Profile @Links
  Assert-Lab ($LASTEXITCODE -eq 0) "内部身份、清单或快捷方式核验未通过 $Mode"
}

function Assert-FreshLab {
  Assert-DirectoryChain $release
  Assert-DirectoryChain $publish
  Assert-Lab (Test-PlainEntry $setup) '找不到 Lab 安装包'
  Assert-Lab (-not (Test-PlainEntry $scope)) '已有 isolated 目录，拒绝复用或清理'
  Assert-Lab (-not (Test-PlainEntry $work)) '运行目录冲突'
  $existing = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($registryPath)
  if ($existing) { $existing.Dispose(); throw '已有 TieU.InstallerLab 登记，拒绝修改' }
  $held = $null
  if ([Threading.Mutex]::TryOpenExisting($labMutex, [ref]$held)) {
    $held.Dispose()
    throw '另有 Lab 安装任务'
  }
}

function Assert-LabPackage {
  Assert-Lab ((Get-Digest $setup) -eq $Sha256) '安装包和指定摘要不同'
  $sums = Join-Path $release 'SHA256SUMS.txt'
  Assert-Lab ((Test-PlainEntry $sums) -and ($Sha256.ToLowerInvariant() + '  ' + $setupName) -cin
    [IO.File]::ReadAllLines($sums)) '构建校验文件不符'
  $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($setup)
  Assert-Lab ($info.ProductName -ceq $labTitle -and $info.FileDescription -ceq "$labTitle 安装程序" -and
    $info.ProductVersion -ceq $version) '不是预期版本的 Lab 安装包'
  $files = @(Get-ChildItem -LiteralPath $publish -Force)
  foreach ($entry in $files) {
    Assert-Lab ($entry.Name -cin $allowed -and -not $entry.PSIsContainer -and (Test-PlainEntry $entry.FullName)) '发布清单外的文件'
  }
  foreach ($name in $required) { Assert-Lab ($name -cin $files.Name) "缺少 $name" }
  Invoke-StaticCheck package TieU
  if ($PreviousSha256) { Assert-PreviousLab }
}

function Assert-PreviousLab {
  Assert-Lab ((Get-Digest $previousSetup) -eq $PreviousSha256) '旧版 Lab 安装包和指定摘要不同'
  $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($previousSetup)
  Assert-Lab ($info.ProductName -ceq $labTitle -and $info.FileDescription -ceq "$labTitle 安装程序" -and
    $info.ProductVersion -ceq '2.3.0') '不是预期的旧版 Lab 安装包'
  & $python -I -B -X utf8 $inspector previous $PreviousSha256 TieU
  Assert-Lab ($LASTEXITCODE -eq 0) '旧版隔离标记、目录或归档内容不符'
}

function Assert-LabOwner {
  Assert-Lab ((Test-PlainEntry $ownerFile) -and [IO.File]::ReadAllText($ownerFile) -ceq $runId -and
    $registry.GetValue('Owner') -ceq $runId) '隔离区所有权已改变'
}

function New-LabText([string]$Path, [string]$Value) {
  Assert-Lab ($Path.StartsWith("$scope\", [StringComparison]::Ordinal) -and
    [IO.Path]::GetFullPath($Path) -ceq $Path -and -not (Test-PlainEntry $Path)) '夹具路径冲突'
  [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
  $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
  try { $stream.Write([Text.Encoding]::UTF8.GetBytes($Value)) } finally { $stream.Dispose() }
}

function Assert-LabText([string]$Path, [string]$Value) {
  Assert-Lab ((Test-PlainEntry $Path) -and [IO.File]::ReadAllText($Path) -ceq $Value) "合成文件变化 $Path"
}

function Remove-LabText([string]$Path, [string]$Value) {
  Assert-LabOwner
  Assert-LabText $Path $Value
  [IO.File]::Delete($Path)
}

function Read-LabValue([string]$Key, [string]$Name) {
  $handle = $registry.OpenSubKey($Key)
  if (-not $handle) { return $null }
  try { return $handle.GetValue($Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) }
  finally { $handle.Dispose() }
}

function Set-LabValue([string]$Key, [string]$Name, $Value, [Microsoft.Win32.RegistryValueKind]$Kind = 'String') {
  Assert-LabOwner
  Assert-Lab ($Key -cin @($registration,$runKey)) '不允许的子键'
  $handle = $registry.CreateSubKey($Key)
  try { $handle.SetValue($Name, $Value, $Kind) } finally { $handle.Dispose() }
}

function Assert-Startup([string]$Command = '', [string]$Kind = 'String') {
  $handle = $registry.OpenSubKey($runKey)
  try {
    Assert-Lab ($handle.GetValue('Other') -ceq $runId) '无关启动项被改写'
    if ($Command) {
      Assert-Lab ((Read-LabValue $runKey TieU) -ceq $Command -and $handle.GetValueKind('TieU').ToString() -ceq $Kind) '启动命令或类型改变'
    } else {
      Assert-Lab ('TieU' -cnotin $handle.GetValueNames()) '不应该存在启动命令'
    }
  } finally { $handle.Dispose() }
}

function Assert-NoRegistration {
  $key = $registry.OpenSubKey($registration)
  if ($key) { $key.Dispose(); throw '意外的卸载登记' }
}

function Get-InstallState([string]$Target) {
  $state = @(
    foreach ($key in @($registration,$runKey)) {
      $handle = $registry.OpenSubKey($key)
      if (-not $handle) { continue }
      try {
        foreach ($name in ($handle.GetValueNames() | Sort-Object)) {
          "$key\$name $($handle.GetValueKind($name)) $(Read-LabValue $key $name)"
        }
      } finally { $handle.Dispose() }
    }
    foreach ($path in @($desktop,$menu)) {
      if (Test-PlainEntry $path) { "$path $(Get-Digest $path)" }
    }
    foreach ($file in (Get-ChildItem -LiteralPath $Target -File -Force | Sort-Object Name)) {
      "$($file.Name) $(Get-Digest $file.FullName)"
    }
  )
  return $state -join [Environment]::NewLine
}

function Assert-Installed([string]$Target, [int]$Preserve, [bool]$Both = $true) {
  $exe = Join-Path $Target 'TieU.exe'
  $command = '"' + (Join-Path $Target 'uninstall.exe') + '"'
  $manifest = Join-Path $Target $marker
  $actual = @(Get-ChildItem -LiteralPath $Target -Force)
  $expected = @($payload.Keys) + @($marker,'uninstall.exe')
  Assert-Lab (-not (Compare-Object -CaseSensitive $expected $actual.Name)) '实际安装文件范围不符'
  $lines = [IO.File]::ReadAllLines($manifest)
  Assert-Lab ($lines.Length -eq ($expected.Count - 1)) '安装清单行数不符'
  foreach ($item in $actual) {
    if ($item.Name -ceq $marker) { continue }
    $digest = Get-Digest $item.FullName
    Assert-Lab (($item.Name + [char]9 + $digest) -cin $lines) "安装清单摘要不符 $($item.Name)"
    if ($item.Name -cne 'uninstall.exe') { Assert-Lab ($digest -ceq $payload[$item.Name]) "发布原件摘要不符 $($item.Name)" }
  }
  $script:installedBytes = ($actual | Measure-Object Length -Sum).Sum
  $values = @{
    DisplayName = '贴友 2'; Publisher = 'TieU'; DisplayVersion = $version
    InstallLocation = $Target; DisplayIcon = '"' + $exe + '",0'
    UninstallString = $command; QuietUninstallString = $command + ' /S'
    EstimatedSize = [int][Math]::Ceiling($script:installedBytes / 1024)
    NoModify = 1; NoRepair = 1; PreserveDirectory = $Preserve; ManifestSHA256 = Get-Digest $manifest
    MenuSHA256 = Get-Digest $menu
  }
  $folders = @('Programs')
  if ($Both) { $values['DesktopSHA256'] = Get-Digest $desktop; $folders += 'Desktop' }
  $handle = $registry.OpenSubKey($registration)
  try {
    Assert-Lab (-not (Compare-Object -CaseSensitive @($values.Keys) $handle.GetValueNames())) '登记字段不符'
    foreach ($name in $values.Keys) {
      $kind = if ($values[$name] -is [int]) { 'DWord' } else { 'String' }
      Assert-Lab ($handle.GetValueKind($name).ToString() -ceq $kind -and
        (Read-LabValue $registration $name) -ceq $values[$name]) "登记值不符 $name"
    }
  } finally { $handle.Dispose() }
  $profile = [IO.Path]::GetFileName($Target)
  Invoke-StaticCheck link $profile $folders
  Invoke-StaticCheck uninstall $profile
}

function Invoke-LabStep([string]$Case, [int]$Expected, [string]$Destination = '', [switch]$Uninstall, [switch]$Previous) {
  Assert-LabOwner
  Assert-DirectoryChain $temporary
  Assert-DirectoryChain $apps
  $arguments = '/S'
  $path = $setup
  if ($Previous) {
    Assert-Lab ($PreviousSha256 -and -not $Uninstall -and -not $Destination) '旧包只允许静默安装到隔离默认目录'
    Assert-PreviousLab
    $path = $previousSetup
  }
  if ($Destination) {
    Assert-Lab ($Destination.StartsWith("$scope\", [StringComparison]::Ordinal) -and
      [IO.Path]::GetFullPath($Destination) -ceq $Destination -and $Destination -notmatch '["\r\n]') '隔离目标越界'
  }
  if ($Uninstall) {
    Assert-Lab ($Destination -cin @($default,$custom) -and
      (Read-LabValue $registration InstallLocation) -ceq $Destination) '不是本次安装的卸载目录'
    Assert-DirectoryChain $Destination
    $path = Join-Path $Destination 'uninstall.exe'
    Assert-Lab ((Get-Digest $path) -ceq $script:uninstallerHash) '卸载器已被替换'
    Invoke-StaticCheck uninstall ([IO.Path]::GetFileName($Destination))
  } elseif ($Destination) {
    # /D 后面的整个剩余字符串都是目录，带空格的路径也不能加引号。
    $arguments += " /D=$Destination"
  }
  # Each invocation gets an empty TEMP so a previous NSIS self-copy cannot affect the next one.
  $stepTemp = Join-Path $temporary ('{0:d2}' -f ($script:steps + 1))
  [void](New-Item -ItemType Directory -Path $stepTemp)
  Assert-DirectoryChain $stepTemp
  $timer = [Diagnostics.Stopwatch]::StartNew()
  $settings = @{
    FilePath = $path; ArgumentList = $arguments; WorkingDirectory = $project
    Environment = @{ TEMP = $stepTemp; TMP = $stepTemp }
  }
  $process = Start-Process @settings -WindowStyle Hidden -Wait -PassThru
  try { $code = $process.ExitCode } finally { $process.Dispose() }
  $timer.Stop()
  $script:steps++
  $entry = [ordered]@{ step = $script:steps; case = $Case; expected = $Expected; actual = $code; ms = $timer.ElapsedMilliseconds }
  $entry['emptyTempDirectories'] = 0
  $entry['selfCopyBytes'] = 0
  foreach ($folder in (Get-ChildItem -LiteralPath $stepTemp -Force)) {
    Assert-Lab ($folder.PSIsContainer -and $folder.Name -match '^~?ns[a-z0-9]+\.tmp$' -and
      (Test-PlainEntry $folder.FullName)) '保留未知临时内容'
    $entries = @(Get-ChildItem -LiteralPath $folder.FullName -Force)
    if ($entries.Count -eq 0) {
      $entry['emptyTempDirectories']++
      $script:observedEmptyTemps++
    } else {
      Assert-Lab ($Uninstall -and $entries.Count -eq 1 -and $entries[0].Name -ceq 'Un.exe' -and
        (Get-Digest $entries[0].FullName) -ceq $script:uninstallerHash) '保留未知临时文件'
      $entry['selfCopyBytes'] = $entries[0].Length
      $script:observedSelfCopies++
      [IO.File]::Delete($entries[0].FullName)
    }
    [IO.Directory]::Delete($folder.FullName, $false)
  }
  [IO.Directory]::Delete($stepTemp, $false)
  [IO.File]::AppendAllText($report, ($entry | ConvertTo-Json -Compress) + [Environment]::NewLine)
  Write-Host "[$($script:steps)] $Case  $code  $($timer.ElapsedMilliseconds) ms"
  Assert-Lab ($code -eq $Expected) "$Case 的退出码 $code，应为 $Expected"
  Assert-LabOwner
  Assert-Lab (-not [IO.Directory]::GetFileSystemEntries($apps, '.tieu-*').Length) '事务目录残留'
  foreach ($path in $witnesses.Keys) { Assert-LabText $path $witnesses[$path] }
}

function Test-Rollback([string]$Target, [int]$Preserve) {
  # 替换 Lab 实装的一份说明，维护旧清单，让回滚和成功升级在字节上可区分。
  $document = if ($payload.ContainsKey('快速上手.txt')) { '快速上手.txt' } else { 'ThirdPartyNotices.txt' }
  $guide = Join-Path $Target $document
  $manifest = Join-Path $Target $marker
  Assert-Lab ((Get-Digest $guide) -ceq $payload[$document]) '不是本次部署的文档'
  [IO.File]::WriteAllText($guide, "合成的 2.0 同系列前置版本 · $runId")
  $change = [IO.File]::ReadAllText($manifest).Replace($payload[$document], (Get-Digest $guide))
  [IO.File]::WriteAllText($manifest, $change)
  Set-LabValue $registration ManifestSHA256 (Get-Digest $manifest)
  Set-LabValue $registration DisplayVersion '2.2.1'
  $size = (Get-ChildItem -LiteralPath $Target -File -Force | Measure-Object Length -Sum).Sum
  Set-LabValue $registration EstimatedSize ([int][Math]::Ceiling($size / 1024)) DWord
  $before = Get-InstallState $Target
  New-LabText $failFlag $runId
  try { Invoke-LabStep "登记完成后强制回滚，保留目录=$Preserve" 26 $Target }
  finally { Remove-LabText $failFlag $runId }
  Assert-Lab ((Get-InstallState $Target) -ceq $before) '回滚后原有程序、清单、快捷方式或登记发生变化'
  Invoke-LabStep "重试覆盖更新，保留目录=$Preserve" 0 $Target
  Assert-Installed $Target $Preserve ($Preserve -eq 0)
  Assert-Lab ((Get-Digest (Join-Path $Target 'uninstall.exe')) -ceq $script:uninstallerHash) '卸载器身份改变'
}

function Test-ProtectedTargets {
  Invoke-LabStep '拒绝旧程序目录' 21 $legacy
  Invoke-LabStep '拒绝便携版子目录' 21 (Join-Path $portable 'Data')
  Invoke-LabStep '拒绝混装' 22 $foreign
  $outside = Join-Path $scope 'NotApps'
  Invoke-LabStep '拒绝隔离根下非 Apps 目标' 21 $outside
  Assert-Lab (-not (Test-PlainEntry $outside)) '越界目录被创建'
  $junction = Join-Path $apps '模拟转向'
  $sink = Join-Path $apps '空白目标'
  [void][IO.Directory]::CreateDirectory($sink)
  [void](New-Item -ItemType Junction -Path $junction -Target $sink -ErrorAction Stop)
  try {
    Invoke-LabStep '拒绝目录重解析点' 21 $junction
    Assert-Lab (-not [IO.Directory]::GetFileSystemEntries($sink).Length) '转向目标被写入'
  } finally {
    $link = Get-Item -LiteralPath $junction -Force
    Assert-Lab ($link.LinkType -eq 'Junction' -and $link.Target -ceq $sink) '测试连接被替换'
    [IO.Directory]::Delete($junction, $false)
  }
  [IO.Directory]::Delete($sink, $false)
  Assert-NoRegistration
  $registry.CreateSubKey($registration).Dispose()
  Invoke-LabStep '拒绝接管既有空登记' 23
  $empty = $registry.OpenSubKey($registration)
  try { Assert-Lab ($null -ne $empty -and $empty.ValueCount -eq 0 -and $empty.SubKeyCount -eq 0) '原空登记未保留' }
  finally { if ($empty) { $empty.Dispose() } }
  $registry.DeleteSubKey($registration)
  New-LabText $failFlag $runId
  try { Invoke-LabStep '首次登记及快捷方式完成后注入故障' 26 }
  finally { Remove-LabText $failFlag $runId }
  Assert-Lab (-not (Test-PlainEntry $default) -and -not (Test-PlainEntry $desktop) -and -not (Test-PlainEntry $menu)) '首次安装失败残留'
  Assert-NoRegistration
  Assert-Startup
}

function Test-DefaultInstall {
  Invoke-LabStep '默认目录静默安装' 0
  Assert-Installed $default 0
  $script:uninstallerHash = Get-Digest (Join-Path $default 'uninstall.exe')
  Assert-Startup
  $command = '"' + (Join-Path $default 'TieU.exe') + '" --autostart'
  Set-LabValue $runKey TieU $command
  $before = Get-InstallState $default
  $created = $false
  $guard = [Threading.Mutex]::new($false, $labMutex, [ref]$created)
  try {
    Assert-Lab $created 'Lab 程序互斥量已占用'
    Invoke-LabStep '应用正在运行时拒绝升级' 20
  } finally { $guard.Dispose() }
  $locked = [IO.File]::Open((Join-Path $default 'TieU.exe'), 'Open', 'Read', 'Read')
  try { Invoke-LabStep '程序文件占用时拒绝升级' 20 }
  finally { $locked.Dispose() }
  Invoke-LabStep '拒绝与已登记安装位置冲突的目标' 23 $custom
  $extra = Join-Path $default '无关文件.txt'
  New-LabText $extra $runId
  try { Invoke-LabStep '更新时拒绝无关文件' 22 }
  finally { Remove-LabText $extra $runId }
  Set-LabValue $registration ManifestSHA256 ('0' * 64)
  try { Invoke-LabStep '拒绝登记摘要失配' 24 }
  finally { Set-LabValue $registration ManifestSHA256 (Get-Digest (Join-Path $default $marker)) }
  Set-LabValue $registration DisplayVersion "$version.1"
  try { Invoke-LabStep '拒绝覆盖更高版本' 25 }
  finally { Set-LabValue $registration DisplayVersion $version }
  Assert-Lab ((Get-InstallState $default) -ceq $before) '拒绝更新后状态变化'
  Test-Rollback $default 0
  Assert-Startup $command
  $reinstalled = Get-InstallState $default
  Invoke-LabStep '原位置重复安装同版本' 0
  Assert-Lab ((Get-InstallState $default) -ceq $reinstalled) '同版本安装后内容漂移'
  Invoke-LabStep '普通静默卸载' 0 $default -Uninstall
  Assert-NoRegistration
  Assert-Startup
  foreach ($path in @($default,$desktop,$menu)) { Assert-Lab (-not (Test-PlainEntry $path)) '遗留自有文件' }
}

function Test-PreviousUpgrade {
  # 使用留存的隔离旧包，旧包内容不依赖当前 out/publish 的文件摘要。
  Assert-Lab (Test-PlainEntry $previousSetup) '无法锁定旧版安装包'
  $held = [IO.File]::Open($previousSetup, 'Open', 'Read', 'Read')
  try { Invoke-LabStep '原始 2.3.0 隔离包安装' 0 -Previous }
  finally { $held.Dispose() }
  Assert-DirectoryChain $default
  & $python -I -B -X utf8 $inspector previous-installed $PreviousSha256 TieU
  Assert-Lab ($LASTEXITCODE -eq 0) '安装后的旧版文件与隔离归档不符'
  Assert-Lab ((Read-LabValue $registration DisplayVersion) -ceq '2.3.0') '旧版本登记不符'
  Assert-Startup
  $command = '"' + (Join-Path $default 'TieU.exe') + '" --autostart'
  Set-LabValue $runKey TieU $command
  $before = Get-InstallState $default
  New-LabText $failFlag $runId
  try { Invoke-LabStep '原始旧版升级登记后强制回滚' 26 $default }
  finally { Remove-LabText $failFlag $runId }
  Assert-Lab ((Get-InstallState $default) -ceq $before) '回滚后旧版程序、快捷方式或登记发生变化'
  Invoke-LabStep "原始 2.3.0 升级到 $version" 0 $default
  Assert-Installed $default 0
  Assert-Startup $command
  Invoke-LabStep '原始旧版升级后卸载' 0 $default -Uninstall
  Assert-NoRegistration
  Assert-Startup
  foreach ($path in @($default,$desktop,$menu)) { Assert-Lab (-not (Test-PlainEntry $path)) '升级后遗留自有文件' }
}

function Test-ExistingDirectory {
  Assert-Lab (-not (Test-PlainEntry $custom)) '用户目录模拟前已存在'
  [void][IO.Directory]::CreateDirectory($custom)
  New-LabText $desktop $runId
  $exact = '"' + (Join-Path $custom 'TieU.exe') + '" --autostart'
  Set-LabValue $runKey TieU $exact ExpandString
  Invoke-LabStep '自选中文空目录并保留同名外部快捷方式' 0 $custom
  Assert-Installed $custom 1 $false
  Assert-LabText $desktop $runId
  Assert-Startup $exact ExpandString
  Test-Rollback $custom 1
  Assert-LabText $desktop $runId
  Assert-Startup $exact ExpandString
  $modified = Join-Path $custom 'TieU.exe.config'
  [IO.File]::WriteAllText($modified, $runId)
  [IO.File]::WriteAllText($menu, $runId)
  $extra = Join-Path $custom '留存.txt'
  New-LabText $extra $runId
  Invoke-LabStep '卸载保留外部文件、改写过的自有文件与非 REG_SZ 启动项' 0 $custom -Uninstall
  Assert-NoRegistration
  Assert-Startup $exact ExpandString
  Assert-Lab ([IO.Directory]::GetFileSystemEntries($custom).Length -eq 2) '卸载残留文件计数不符'
  foreach ($path in @($menu,$desktop,$extra,$modified)) { Remove-LabText $path $runId }
  $other = '"' + (Join-Path $legacy '贴友.exe') + '" --autostart'
  Set-LabValue $runKey TieU $other
  Invoke-LabStep '复用用户空目录，保留异路径启动命令' 0 $custom
  Assert-Installed $custom 1
  Assert-Startup $other
  Invoke-LabStep '卸载后原空目录仍在' 0 $custom -Uninstall
  Assert-NoRegistration
  Assert-Startup $other
  Assert-Lab (-not [IO.Directory]::GetFileSystemEntries($custom).Length) '原空目录未保留'
  Assert-Lab (-not (Test-PlainEntry $desktop) -and -not (Test-PlainEntry $menu)) '快捷方式残留'
  [IO.Directory]::Delete($custom, $false)
}

function Close-LabRegistry {
  Assert-LabOwner
  foreach ($key in @($registration,$runKey,'V2')) {
    $handle = $registry.OpenSubKey($key, $true)
    if (-not $handle) { continue }
    try {
      $names = if ($key -ceq $registration) { $knownNames } elseif ($key -ceq $runKey) { @('TieU','Other') } else { '' }
      foreach ($name in $handle.GetValueNames()) {
        Assert-Lab ($name -cin $names -and $name.Length -gt 0) '隔离登记出现未知值，保留现场'
        $handle.DeleteValue($name)
      }
      Assert-Lab ($handle.SubKeyCount -eq 0) '隔离登记出现未知子键，保留现场'
    } finally { $handle.Dispose() }
    $registry.DeleteSubKey($key)
  }
  Assert-Lab ($registry.ValueCount -eq 1 -and $registry.SubKeyCount -eq 0) '隔离登记还有其他内容'
  $registry.DeleteValue('Owner')
  $registry.Dispose()
  [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($registryPath)
}

function Close-LabFiles {
  Assert-DirectoryChain $scope
  Assert-LabText $ownerFile $runId
  if (-not $completed) {
    # 限于本次独占的新目录。原样保留失败现场，下一轮不能意外使用这些文件。
    Assert-DirectoryChain $work
    $preserved = Join-Path $work 'failed-lab'
    Assert-Lab ((Resolve-Path -LiteralPath $scope).Path -ceq (Join-Path $scratch 'isolated') -and
      (Resolve-Path -LiteralPath $work).Path -ceq (Join-Path $scratch "lifecycle-$runId") -and
      -not (Test-PlainEntry $preserved)) '无法安全归档测试现场'
    [IO.Directory]::Move($scope, $preserved)
    return
  }
  foreach ($path in $witnesses.Keys) {
    Assert-LabText $path $witnesses[$path]
    [IO.File]::Delete($path)
  }
  foreach ($directory in @('Apps\便携\Data','Apps\便携','Apps\旧程序','Apps\已有内容','Apps','Desktop','Programs','Data\Backups','Data')) {
    $path = Join-Path $scope $directory
    Assert-DirectoryChain $path
    [IO.Directory]::Delete($path, $false)
  }
  Assert-Lab ([IO.Directory]::GetFileSystemEntries($scope).Length -eq 1) '隔离区有未知内容'
  [IO.File]::Delete($ownerFile)
  [IO.Directory]::Delete($scope, $false)
}

$default = Join-Path $apps 'TieU'
$custom = Join-Path $apps '中文 目录'
$legacy = Join-Path $apps '旧程序'
$portable = Join-Path $apps '便携'
$foreign = Join-Path $apps '已有内容'
$witnesses = @{
  (Join-Path $legacy '贴友.exe') = "legacy-$runId"
  (Join-Path $legacy 'clipboard.db') = "old-history-$runId"
  (Join-Path $portable 'portable.flag') = $runId
  (Join-Path $portable 'Data\history.sqlite3') = "portable-$runId"
  (Join-Path $foreign '已有.txt') = "third-party-$runId"
  (Join-Path $scope 'Data\history.sqlite3') = "history-$runId"
  (Join-Path $scope 'Data\Backups\备份.sqlite3') = "backup-$runId"
}
$completed = $false
$exclusive = $false
$mutex = [Threading.Mutex]::new($false, 'Local\TieU.InstallerLab.LifecycleHarness', [ref]$exclusive)
try {
  Assert-Lab $exclusive '另有生命周期测试正在运行'
  Assert-FreshLab
  $packageLock = [IO.File]::Open($setup, 'Open', 'Read', 'Read')
  try {
    Assert-LabPackage
    if ($InspectOnly) { Write-Host 'Lab 预检通过，未写入隔离区或运行安装程序。'; return }
    $payload = @{}
    foreach ($file in (Get-ChildItem -LiteralPath $publish -File -Force)) { $payload[$file.Name] = Get-Digest $file.FullName }
    Assert-FreshLab
    [void](New-Item -ItemType Directory -Path $work)
    [void](New-Item -ItemType Directory -Path $temporary)
    [void](New-Item -ItemType Directory -Path $scope)
    New-LabText $ownerFile $runId
    $registry = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($registryPath)
    Assert-Lab ($registry.ValueCount -eq 0 -and $registry.SubKeyCount -eq 0) '隔离登记未独占'
    $registry.SetValue('Owner', $runId, [Microsoft.Win32.RegistryValueKind]::String)
    Write-Host "本次隔离测试 $runId"
    try {
      foreach ($path in $witnesses.Keys) { New-LabText $path $witnesses[$path] }
      Set-LabValue $runKey Other $runId
      Test-ProtectedTargets
      Test-DefaultInstall
      if ($PreviousSha256) { Test-PreviousUpgrade }
      Test-ExistingDirectory
      $completed = $true
    } finally {
      Close-LabRegistry
      Close-LabFiles
    }
    Assert-Lab (-not (Test-PlainEntry $scope) -and -not [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($registryPath)) '隔离根未恢复'
    [IO.Directory]::Delete($temporary, $false)
    $summary = [ordered]@{
      run = $runId; setupSHA256 = $Sha256.ToLowerInvariant(); version = $version
      os = [Environment]::OSVersion.Version.ToString(); powershell = $PSVersionTable.PSVersion.ToString()
      setupBytes = $packageLock.Length; installedBytes = $script:installedBytes; payloadFiles = $payload.Count
      uninstallerSHA256 = $script:uninstallerHash
      observedEmptyTemps = $script:observedEmptyTemps; observedSelfCopies = $script:observedSelfCopies
      steps = $script:steps; checks = $script:checks; isolatedFilesAndRegistryReleased = $true
    }
    if ($PreviousSha256) { $summary['previousSHA256'] = $PreviousSha256.ToLowerInvariant() }
    [IO.File]::WriteAllText((Join-Path $work 'summary.json'), ($summary | ConvertTo-Json))
    $summary | ConvertTo-Json
  } finally { $packageLock.Dispose() }
} finally { $mutex.Dispose() }
