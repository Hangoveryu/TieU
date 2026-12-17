# 贴友 2.0 存储层复测

只在 Windows x64 的项目根目录执行。所有输入由[确定性生成器](../bench-legacy/workload.cjs)和旧版 Store 现场生成，不接受数据库路径。测试不会打开桌面窗口、读取系统剪贴板或查看个人历史。测试和基准各自使用输出目录下的一次性随机子目录，成功或失败均尝试清理自己创建的临时数据。完整基准请预留约 2 GiB 盘上空闲空间。

## 环境与构建

需要 .NET Framework 4.8、仓库的 .NET 10 SDK、固定版本 SQLite x64 及 Node.js 24。缺少旧版生成器时，还需要 npm 和含旧版本提交的 Git 历史。使用的原生库来源和校验值见 [SQLite 对照](../../docs/benchmarks/sqlite-choice.md)。以下命令假定 SDK 已放到 `out/toolchain/sdk/`，原生组件位于 `out/toolchain/sqlite/sqlite3.dll`。

```powershell
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path (Get-Location) 'out\toolchain\home'
$env:NUGET_PACKAGES = Join-Path (Get-Location) 'out\toolchain\packages'
$dotnet = '.\out\toolchain\sdk\dotnet.exe'
foreach ($project in 'tests\TieU.Storage.Tests\TieU.Storage.Tests.csproj', 'tools\bench-storage\TieU.Storage.Bench.csproj') {
  & $dotnet restore $project --locked-mode
  if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
  & $dotnet build $project -c Release --no-restore
  if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
& '.\tests\TieU.Storage.Tests\bin\Release\net48\TieU.Storage.Tests.exe'
```

控制台测试失败返回非零。模拟空间不足时只限制测试连接的 SQLite 页数。强制退出场景在单独的测试副本内运行，子进程只结束自身。测试目录需支持硬链接以验证目录逃逸保护。

## 准备合成输入

两套基准共用 [旧版模块准备脚本](../bench-legacy/README.md#准备冻结的旧版模块)。在当前项目根目录执行一次。首次准备会从 Git 提交 `d6cae31f4850f3f2c432f8dcd963462d97445293` 提取四份固定文件，核对摘要，在独立的新目录中仅还原 sql.js 1.14.1。已准备好的目录可离线复核。

```powershell
pwsh -NoProfile -File tools/bench-legacy/prepare.ps1
```

[fixture.cjs](../bench-legacy/fixture.cjs) 只接受 `out/legacy-store/` 中经内容和路径校验的模块。不会从根目录或历史 `obj/legacy/` 缓存加载旧版文件。所有旧版模块校验均在生成样本前完成，不计入 C# 开库、迁移或交互耗时。

## 采样

```powershell
node tools/bench-storage/run.cjs --quick
node tools/bench-storage/run.cjs
```

第一条只跑 100 条和一个新进程。第二条依次运行四档，每档有一次完整迁移、遍历、导出、合并、清空和五轮独立存储进程。进度写标准错误，原始 JSON 写标准输出。使用 `node tools/bench-storage/run.cjs --write` 才会在所有断言通过后替换 [storage-v2.json](../../docs/benchmarks/storage-v2.json)，复测后应同步更新[结果解读](../../docs/benchmarks/storage-v2.md)。

- [run.cjs](run.cjs) 用冻结的 sql.js Store 创建真实 1.0.2 表和索引，批量写入模拟行。各档图片、置顶、时间和关键字与[旧版基线](../bench-legacy/README.md)一致。完成迁移后比对旧库的 SHA-256。每轮从同一份已关闭的 2.0 库复制新快照。
- [Program.cs](Program.cs) 在独立的 .NET Framework 进程里调用正式 `ClipStore`，使用 `Stopwatch` 分段计时。导入解码回调为 `System.Drawing`，仅接触生成器产出的 800×640 PNG，原样保留原图，重新生成 200×160 缩图。项目桌面端采用自己的受限图像解码器，二者计时不可等同。
- 每次导出或导入前备份完成后，正式存储层都会重新打开副本校验结构、SQLite 完整性、外键、行数和各记录摘要。完整测试每档在子进程关闭后由 Node 内置 SQLite 以只读模式再次核验五份准备阶段数据库和十份运行后数据库的 `quick_check`、外键、总行数、图片数、置顶数及保留设置。
- `oneOffMs` 是各档单次结果。`ms` 和 `bytes` 中的 `samples` 保留原始顺序，`count` 为样本数，`p50` 为中位数，`max` 为最大值。至少 20 个样本才报告升序第 `ceil(0.95×n)` 个值为 `p95`。热读各预热一次后交替测四轮，每档共 20 次。写入及启动没有预热，按五进程分别计时。
- `expiryBatch` 仅记实际删除了记录的批次。默认每批最多 500 条，整轮计时 `cleanExpired` 包含必要的终止查询。`maintain` 和 `close` 单独计时。记录完内存后另取一份原始快照，只改保留天数，按桌面端每批 128 条重测清理与维护，键名后缀为 `128`。基准没有插入桌面端为交互让出的等待时间。
- 环境未强制清空系统文件缓存，未计进程创建、窗口绘制、外部应用回贴或系统剪贴板延迟。进程工作集及私有提交量包含控制台运行时，不能推断整套桌面应用的常驻内存。
