#requires -Version 7.4
# 只在新建的隔离目录运行 npm ci。已存在的夹具只读复验，失败保留现场。
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $IsWindows -or (Get-Location).Path -cne $project -or $project -cnotmatch '^[A-Za-z]:\\' -or
    $project -match '[&|<>^%!\r\n]') { throw '请在 Windows 的本地项目根目录执行，避免 cmd 特殊字符' }

function Test-PlainDirectory([string]$Path) {
  try { $attributes = [IO.File]::GetAttributes($Path) }
  catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { return $false }
  if (-not ($attributes -band [IO.FileAttributes]::Directory) -or
      ($attributes -band [IO.FileAttributes]::ReparsePoint)) { throw '拒绝非目录或重解析路径' }
  return $true
}

function Confirm-Path([string]$Path) {
  $parent = [IO.Directory]::GetParent($Path)
  if ($parent) { Confirm-Path $parent.FullName }
  if (-not (Test-PlainDirectory $Path)) { throw '缺少预期目录' }
}

Confirm-Path $PSScriptRoot
$out = Join-Path $project 'out'
if (-not (Test-PlainDirectory $out)) { [void](New-Item -Path $out -ItemType Directory) }
Confirm-Path $out
$destination = Join-Path $out 'legacy-store'
$validator = Join-Path $PSScriptRoot 'fixture.cjs'
if (Test-PlainDirectory $destination) {
  & node.exe $validator
  if ($LASTEXITCODE -ne 0) { throw '已有夹具未通过检查，已保留。请先单独核对 out/legacy-store' }
  '已复核 out/legacy-store，无需重新安装依赖'
  return
}

$pins = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'fixture.json') -Raw | ConvertFrom-Json -AsHashtable
$files = @('package.json', 'package-lock.json', 'src/main/store.js', 'src/main/autoclean.js')
if ($pins.commit -cne 'd6cae31f4850f3f2c432f8dcd963462d97445293' -or
    (Compare-Object -CaseSensitive $files @($pins.sources.Keys))) { throw '旧版基准清单异常' }
$id = [guid]::NewGuid().ToString('N')
$stage = Join-Path $out "legacy-$id"
$restore = Join-Path $stage '.restore'
foreach ($folder in $stage, $restore, "$stage\src", "$stage\src\main") {
  [void](New-Item -ItemType Directory -Path $folder)
  Confirm-Path $folder
}

$archive = Join-Path $restore 'legacy.zip'
& git.exe --no-replace-objects -c core.autocrlf=false -c core.eol=lf archive --format=zip "--output=$archive" $pins.commit -- @files
if ($LASTEXITCODE -ne 0) { throw '无法导出冻结提交，请确认本地 Git 历史包含 d6cae31' }
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
  $entries = @($zip.Entries | Where-Object { $_.FullName -cnotin 'src/', 'src/main/' })
  if (Compare-Object -CaseSensitive $files $entries.FullName) { throw '归档包含意外路径' }
  foreach ($name in $files) {
    $item = $zip.GetEntry($name)
    if ($item.Length -le 0 -or $item.Length -gt 256KB) { throw "归档大小异常 $name" }
    $stream = $item.Open()
    try { $digest = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
    if ($digest -ne $pins.sources[$name]) { throw "归档摘要不符 $name" }
    # 使用固定目标名，不展开来自归档的路径、链接或权限。
    $path = Join-Path $stage $name
    [IO.Compression.ZipFileExtensions]::ExtractToFile($item, $path, $false)
    if ((Get-FileHash -LiteralPath $path).Hash -ne $digest) { throw "写入后校验失败 $name" }
  }
} finally { $zip.Dispose() }

$lock = Get-Content -LiteralPath (Join-Path $stage 'package-lock.json') -Raw | ConvertFrom-Json -AsHashtable
$runtime = foreach ($entry in $lock.packages.GetEnumerator()) {
  if ($entry.Key -ceq '') { continue }
  $package = $entry.Value
  if ($package.resolved -cnotmatch '^https://registry\.npmjs\.org/' -or
      $package.integrity -cnotmatch '^sha512-[a-zA-Z0-9+/]{86}==$') { throw '锁定依赖缺少官方来源或完整性摘要' }
  if (-not $package['dev']) { $entry.Key }
}
$sql = $lock.packages['node_modules/sql.js']
if ($lock.lockfileVersion -ne 3 -or (@($runtime) -join ',') -cne 'node_modules/sql.js' -or
    $sql.version -cne '1.14.1' -or $sql.resolved -cne 'https://registry.npmjs.org/sql.js/-/sql.js-1.14.1.tgz') {
  throw '旧版运行依赖不符'
}

# 明确指定前缀、配置与缓存。先让 npm 自己报告最终目标，防止 ci 清空既有依赖。
$options = @(
  '--prefix', $stage, '--cache', "$restore\cache", '--userconfig', "$restore\user.npmrc",
  '--globalconfig', "$restore\global.npmrc", '--global=false', '--workspaces=false',
  '--no-update-notifier', '--logs-max=0', '--strict-ssl=true', '--replace-registry-host=never'
)
$registry = & npm.cmd config get registry @options
if ($LASTEXITCODE -ne 0 -or $registry -cne 'https://registry.npmjs.org/') { throw 'npm registry 不是官方 HTTPS 地址' }
$modules = & npm.cmd root @options
if ($LASTEXITCODE -ne 0 -or $modules -cne (Join-Path $stage 'node_modules')) { throw 'npm 安装目录异常' }
Confirm-Path $stage
if (Test-PlainDirectory $modules) { throw '临时目录已有依赖，拒绝覆盖' }
& npm.cmd ci @options --registry=https://registry.npmjs.org/ --omit=dev --ignore-scripts --no-fund --no-audit
if ($LASTEXITCODE -ne 0) { throw '旧版锁定依赖还原失败' }
& node.exe $validator $id
if ($LASTEXITCODE -ne 0) { throw '准备目录未通过路径和摘要校验' }
Confirm-Path $stage
if ([IO.Directory]::GetParent($stage).FullName -cne $out -or [IO.Directory]::GetParent($destination).FullName -cne $out -or
    (Test-PlainDirectory $destination)) { throw '目标目录发生冲突，未替换' }
[IO.Directory]::Move($stage, $destination)
& node.exe $validator
if ($LASTEXITCODE -ne 0) { throw '最终夹具校验失败' }
'已准备 out/legacy-store，包含冻结的 1.0.2 Store、autoclean 和 sql.js 1.14.1'
