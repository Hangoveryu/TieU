# 贴友 2.0.0 打包与静态验证

**交付版复核。** 早期两份哈希仅适用于相应实验。最终版的源代码基于 `ad4087b`，工作目录曾多保留一个 WPF 生成的 `GeneratedInternalTypeHelper.g.cs`，导致主程序多 1,024 字节。`-Package` 改为强制完整编译后，工作目录与另一位置从以上提交的 Git 归档全新构建所得的安装包及便携 ZIP 两对文件均一致。正式静默安装、同版本覆盖、卸载也已完成。摘要和边界见[交付验收](../验收记录.md)。

2026 年 12 月 17 日在 Windows 10 22H2 x64、PowerShell 7.7、.NET SDK 10.0.405、NSIS 3.13 上复测。**正式和隔离两种安装身份均通过静态拆包，20 个拒绝或回滚场景、4 次样本打包全部通过。** 验证使用独立复制的源码和 Release 快照。此轮未启动任何生成的程序或安装器，未写入注册表，也未访问个人数据。安装、升级和卸载的运行结果另见[隔离安装验证](install-lab.md)。

## 推荐复查顺序

从项目根目录用 Windows x64 PowerShell 7.4 或以上版本执行。准备工具和联网条件见[构建与验证](../构建与验证.md)。常规构建及打包无需 Python。仅下面额外的 `verify-release.ps1` 使用 Python 3.12+ 标准库。

```powershell
pwsh -NoProfile -File scripts/build.ps1 -Package
pwsh -NoProfile -File scripts/verify-release.ps1
pwsh -NoProfile -File scripts/package.ps1 -Offline -Lab
pwsh -NoProfile -File scripts/verify-release.ps1 -Lab
pwsh -NoProfile -File tools/install-lab/test-package.ps1 -Offline
```

- 第一条会按锁文件还原、构建、测试、暂存并生成 `release` 下的安装器、便携 ZIP 和 `SHA256SUMS.txt`。已有完整缓存时可加 `-Offline`，离线模式会跳过在线 NuGet 公告查询。
- 第三条在同一份输入上生成 `out/installer-lab/lab-release`。变更源码或依赖后应重新构建。只改说明和许可时可用 `scripts/stage.ps1` 刷新暂存，再打包。
- 两次静态验证都要求当前 Release 文件、暂存文件、锁文件与对应包来自同一快照。只需核查构建输入时，单独运行 `pwsh -NoProfile -File scripts/verify-payload.ps1`。
- 最后一条使用单独的编译样本，安装器内有编译期退出保护。它不启动样本。请勿把 `fixture-*`、`lab-release`、`out/publish` 或开发目录当作交付物分发。

## 校验覆盖

| 环节 | 核对内容 |
| --- | --- |
| [原件](../../scripts/verify-payload.ps1) | 对照桌面项目的 [packages.lock.json](../../src/TieU.Desktop/packages.lock.json)，用固定 SDK 中 NuGet 的 `PackageArchiveReader.GetContentHash` 复算 9 个包的内容摘要。比对每个目标框架对应的 7 个分发 DLL，另外 2 个引用程序集包只用于构建。核对贴友 4 个程序集的身份和版本、SQLite x64 固定摘要、第三方声明中的组件版本及 16 个原件摘要。 |
| [暂存](../../scripts/stage.ps1) | 从白名单显式复制。先在同级新目录逐项核对，再通过目录重命名切换。相同的完整快照直接复用，变更时旧目录保留为 `out/publish-previous-<随机值>`。出现孤立文件、额外目录、链接或错误产品身份时停止，保留原位置。 |
| [打包](../../scripts/package.ps1) | 正式包和 Lab 包在编译前都将复制到工作目录的每件文件与当前原件重新比对，防止直接使用旧暂存。原件包括 `LICENSE`、`installer/ThirdPartyNotices.txt` 和 `installer/快速上手.txt`。核对安装助手中的互斥对象、注册表身份、测试标记和 x64 格式。 |
| [同名发布物](../../scripts/payload.ps1) | 输出目标允许有无关文件。三个同名产物若已存在，须全部齐备，校验清单逐字节匹配，安装器产品、版本、正式或隔离身份及 ZIP 文件表正确。替换前逐件移走旧文件再验摘要，新文件以禁止覆盖的方式移入，失败时反向恢复。 |
| [最终检查](../../scripts/verify-release.ps1)及[拆包器](../../tools/install-lab/inspect-release.py) | 重新比对原件、暂存和最终摘要。仅在内存中读取 NSIS，核验外层 CRC、LZMA 数据块、官方位图和插件、内嵌清单、安装与卸载共用助手、身份及启动选项，逐字节比对全部载荷。ZIP 中仅允许同样的文件和一个空 `portable.flag`。检查载荷是否意外包含当前构建根目录的绝对路径。 |

这里的 7 个分发程序集为 Microsoft.Data.Sqlite、SQLitePCLRaw.core、SQLitePCLRaw.provider.sqlite3、System.Buffers、System.Memory、System.Numerics.Vectors 和 System.Runtime.CompilerServices.Unsafe。NuGet 锁定的是包内容摘要，校验通过 SDK 完成。已比对这轮随包声明与 Fluent UI System Icons 1.1.348 的许可原文及 NSIS 3.13 的 COPYING 原文。自动检查会确认当前仓库文本与交付文本相同，更新依赖时仍需人工复核新增许可和声明。

## 回归证据

[编译夹具](../../tools/install-lab/test-package.ps1)验证了以下场景。

- 7 类意外文件、Data 子目录、缺少许可、替换 SQLite 以及托管程序集身份错误，共 11 项。
- 三件交付物各自单独存在，或原本完整的三件套中任意一件被改写，共 6 项。每次拒绝后逐文件比对名称、摘要和无关文件。
- 发布时以读锁占用第二个文件，验证第一个文件已经移走时仍能回滚。再交换两组完整且摘要自洽的样本，两个方向都必须拒绝错误身份，共 3 项。
- 两种样本各打包两遍，同一组的两次摘要完全一致。隔离样本还覆盖省略快速上手文本的旧版清单兼容路径。正常正式构建包含完整说明。

在项目副本中另做了 6 个异常检查。单独更改暂存许可或主程序、改动 Release 的 System.Memory.dll、改动 NuGet 锁值、删除仓库声明内的图标版本标识，均在发布前被拒绝。改写 ZIP 内第三方声明并重新生成相符的 SHA-256 清单后，独立拆包检查仍能发现与原件不符。另验证暂存目录里单独遗留的 `LICENSE.txt` 未被改写，修改和还原快速上手文本时都能成功切换并保留上一份快照。

## 结果的适用范围

接入主工作区后，重新执行 `scripts/build.ps1 -Offline -Package -Lab`、`scripts/verify-release.ps1 -Lab` 及 `tools/install-lab/test-package.ps1 -Offline` 均成功。Release 已关闭自动查询父仓库和附加 Git 修订号，明确约定许可和随包文本的 LF 行尾。`b70712e` 在工作目录离线重建与另一目录的 Git 归档在线还原对照中，首轮两份载荷各有约 70 字节不同，定位到一份 C# 源文件含混合行尾。统一为 Git 所存 LF 后复测一致。该次安装包 1,700,020 字节，便携 ZIP 2,009,595 字节，分别与另一个目录得到的成品 SHA-256 相同。此处数字只对应本次对照。

- 此次对照使用同一机器、同一份二进制和文档、同一版本压缩工具，重复打包字节一致。重新编译时 Git 修订号、工具版本、文档或换行变化都可能改变结果。Lab 安装助手还嵌入了工作区路径。正式交付请使用当次构建的完整校验值。
- 文件清单和摘要帮助识别意外改写。未使用发布者代码签名，无法单凭同目录校验文件认证发布者。静态检查不执行安装逻辑，不能取代 Windows 上的安装、卸载与实际启动测试。
- 使用可信、当前用户可写的独立构建目录。多文件替换和两次目录重命名之间存在短暂窗口。若断电、外部并发修改或回滚失败，保留 `out/publish-previous-*`、`out/stage-*` 以及 `out/installer-lab/work-*` 现场，核对原件和摘要后再继续。旧快照会占用磁盘，确认无需回退后再自行整理。
