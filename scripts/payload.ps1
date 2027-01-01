# 供 Release 暂存和两个打包目标共用的白名单。不要自动枚举 bin 作为交付物。
$version = '2.4.0'
if (([xml](Get-Content 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version -ne $version) {
  throw '安装器版本和项目版本不符'
}
$sqliteDigest = '1f6993a4eb45403b6bf7145a1f08193634aea21b69b84ee8ce5ce2861e7ac94d'
$required = @(
  'TieU.exe', 'TieU.exe.config', 'TieU.Storage.dll', 'TieU.Input.dll', 'TieU.Capture.dll',
  'Microsoft.Data.Sqlite.dll', 'SQLitePCLRaw.core.dll', 'SQLitePCLRaw.provider.sqlite3.dll',
  'sqlite3.dll', 'System.Buffers.dll', 'System.Memory.dll', 'System.Numerics.Vectors.dll',
  'System.Runtime.CompilerServices.Unsafe.dll', 'LICENSE.txt', 'ThirdPartyNotices.txt'
)
$allowed = $required + @('快速上手.txt')

function Get-PayloadSource([string]$Root, [string]$Name) {
  switch ($Name) {
    'LICENSE.txt' { Join-Path $Root 'LICENSE' }
    'ThirdPartyNotices.txt' { Join-Path $Root 'installer\ThirdPartyNotices.txt' }
    '快速上手.txt' { Join-Path $Root 'installer\快速上手.txt' }
    default { Join-Path $Root "src\TieU.Desktop\bin\Release\net48\$Name" }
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

function New-PackageLease([string]$Directory) {
  $key = [Text.Encoding]::UTF8.GetBytes($Directory.ToUpperInvariant())
  $identity = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($key))
  $exclusive = $false
  $mutex = [Threading.Mutex]::new($false, "Local\TieU.Package.$identity", [ref]$exclusive)
  if (-not $exclusive) {
    $mutex.Dispose()
    throw '另一个任务正在更新同一目录'
  }
  return $mutex
}

# 发布目录可以有其他文件，只检查本版本的三个准确名称。缺失、错名、错误身份均不能覆盖。
function Get-ReleaseSet([string]$Directory, [switch]$Lab) {
  if (-not [IO.Directory]::Exists($Directory)) { return }
  Assert-PlainPath $Directory
  $setupName = "tieu-setup-$version-x64.exe"
  $zipName = "tieu-portable-$version-x64.zip"
  $names = @($setupName, $zipName, 'SHA256SUMS.txt')
  $entries = @(Get-ChildItem -LiteralPath $Directory -Force | Where-Object { $_.Name -in $names })
  if ($entries.Count -eq 0) { return }
  $conflict = '同名发布物不完整或归属不明，已保留原件。请先核对备份并移出冲突文件'
  if ($entries.Count -ne 3) { throw $conflict }
  $hashes = @{}
  foreach ($entry in $entries) {
    Assert-PlainPath $entry.FullName
    if ($entry.PSIsContainer -or $entry.Name -cnotin $names -or $entry.LinkType -or
        $entry.Length -le 0 -or $entry.Length -gt 32MB) { throw $conflict }
    $hashes[$entry.Name] = (Get-FileHash -LiteralPath $entry.FullName).Hash
  }
  # 校验完整清单字节，禁止忽略额外的校验行、说明或任意同名文本。
  $manifest = foreach ($name in @($setupName, $zipName)) { $hashes[$name].ToLowerInvariant() + '  ' + $name }
  $bytes = [Text.Encoding]::ASCII.GetBytes(($manifest -join [Environment]::NewLine) + [Environment]::NewLine)
  if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $hashes['SHA256SUMS.txt']) {
    throw $conflict
  }
  $product = if ($Lab) { '贴友 2 · 隔离验证' } else { '贴友 2' }
  $info = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $Directory $setupName))
  if ($info.ProductName -cne $product -or $info.ProductVersion -cne $version -or
      $info.CompanyName -cne 'TieU' -or $info.FileDescription -cne "$product 安装程序") { throw $conflict }
  $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $Directory $zipName))
  try {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $zip.Entries) {
      if (-not $seen.Add($item.FullName)) { throw $conflict }
      if ($item.FullName -ceq 'portable.flag') {
        if ($item.Length -ne 0) { throw $conflict }
      } elseif ($item.FullName -cnotin $allowed -or $item.Length -le 0 -or $item.Length -gt 32MB) {
        throw $conflict
      }
    }
    foreach ($name in ($required + @('portable.flag'))) { if (-not $seen.Contains($name)) { throw $conflict } }
  } finally { $zip.Dispose() }
  return $hashes
}
