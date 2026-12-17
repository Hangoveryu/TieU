# 供 Release 暂存和两个打包目标共用的白名单。不要自动枚举 bin 作为交付物。
$version = '2.0.0'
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
