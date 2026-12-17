# 贴友 Windows 数据库选型实验

2026-12-17 在 Windows 10 22H2 x64、.NET Framework 4.8 上实测。测试仅用原型和合成数据，没有启动贴友、读写用户历史或访问系统剪贴板。以下为选型建议，正式应用仍需单独验收。

**建议随包带固定版本的 x64 SQLite，使用 Microsoft.Data.Sqlite.Core，图片存入同库独立表。** 这套组合的 8 个运行时 DLL 共 3.96 MiB。相比系统库，主要收益是能统一版本、控制补丁并复现查询行为。两者在索引合理时速度接近。影响中文短词搜索最大的因素是去重索引列次序。

| 首版建议 | 实测理由 |
| --- | --- |
| 唯一索引用 `(digest, kind)`，排序用 `(pinned DESC, created_at DESC, id DESC)` | 随包版本在 10 万条下查“项目”，类型在前时中位 417.81 ms，摘要在前时 0.34 ms |
| 首批只取可见数据，末页用游标，复制按 ID 读 | 随包版本读取末 200 条约 0.34 ms，按 ID 查最早普通记录约 0.03 ms |
| 用转义后的参数化 LIKE，精确计数单独执行 | 一字和两字能命中，三元全文索引的 MATCH 在两种引擎上均漏掉它们 |
| 后台串行队列、私有连接、2 MiB 页缓存，固定 3.55.0 时优先评估 WAL + FULL | 单条事务中位约 2 ms。把缓存增至 8 MiB 未稳定提速 |
| 单独的 `image_data` 表，先放缩略图，按需取原图 | 1,000 组小图实测分配空间较少，取缩略图更快。大图写入及批量回收应分段调度 |

## 1. 构建与体积

使用项目内 .NET SDK 10.0.405，目标 `net48`、Release、x64。用 `Microsoft.NETFramework.ReferenceAssemblies.net48 1.0.3` 编译。两个控制台程序分别加载系统和随包库，在生成的运行时配置中保留自动程序集绑定重定向。还原、构建均通过，原型在本机实际 CLR 上执行。核对了已加载模块的完整路径、C API 版本、SQL 返回值和编译选项。参考 [微软的定制 SQLite 说明](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions)。

| 部署组合 | 运行时实际加载 | 随包 DLL 数 | 随包字节 | 仅 DLL 的 ZIP 字节 |
| --- | --- | ---: | ---: | ---: |
| Core + provider.winsqlite3 | System32 下的 winsqlite3.dll 3.43.2 | 7 | 566,704 | 229,468 |
| Core + provider.sqlite3 | 程序目录下的 sqlite3.dll 3.55.0 | 8 | 4,156,336 | 1,758,523 |

ZIP 用 .NET ZipArchive 的 Optimal 档独立压缩，未计业务程序、配置、声明文件和安装器。两组托管依赖均为 566,704 字节。直接调用原生 C API 最多可省掉这部分托管 DLL，另需自行实现参数绑定、编码、句柄释放、错误上报和备份。本次没有对手写封装做性能估计。

- 托管包锁定 [Microsoft.Data.Sqlite.Core 10.0.16](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.16)、[SQLitePCLRaw.provider.sqlite3 3.0.5](https://www.nuget.org/packages/SQLitePCLRaw.provider.sqlite3/3.0.5) 或同版本 provider.winsqlite3。实际传递依赖为 SQLitePCLRaw.core 3.0.5、System.Memory 4.6.3、System.Buffers 4.6.1、System.Numerics.Vectors 4.6.1 和 System.Runtime.CompilerServices.Unsafe 6.1.2。NuGet 包清单中微软组件标注 MIT，SQLitePCLRaw 标注 Apache-2.0。发布时应保留相应声明。SQLite 上游另有[分发说明](https://www.sqlite.org/copyright.html)。
- 本次随包原生 DLL 为 3,589,632 字节，SHA-256 为 `1F6993A4EB45403B6BF7145A1F08193634AEA21B69B84EE8CE5CE2861E7AC94D`。产品宜从受控的绝对路径加载、校验位数和版本，缺失时明确提示。原型只验证了正常路径。参见 [Windows 加载搜索范围](https://learn.microsoft.com/en-us/windows/win32/api/libloaderapi/nf-libloaderapi-loadlibraryexw)。
- 在构造首个连接前调用 `SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3())` 和 `SQLitePCL.raw.FreezeProvider()`。系统组替换为 `SQLite3Provider_winsqlite3`。两组均为 `Pooling=False`、私有缓存、外键开启，`trusted_schema=OFF`、`mmap_size=0`。数据库工作放在后台，微软明确说明[异步接口仍会同步执行](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async)。

## 2. 样本与测量边界

复用[旧版合成生成器](../../tools/bench-legacy/workload.cjs)的 100,000 行，含 99,000 条文本、1,000 组 PNG、2,000 条置顶，时间覆盖 4 天。两套独立进程分别用预编译语句和单次事务写入相同数据。数据库页为 4,096 字节，摘要按 32 字节 BLOB 保存。未加入图片附件与 FTS 时，两者初始库均为 26,968,064 字节。机器为 Ryzen 7 5700X，约 32 GiB 内存。

计时用 Stopwatch，读查询含命令创建、参数绑定、执行和结果列物化，未计界面绘制、PNG 解码或进程冷启动。默认预热两次后采样 20 次，报告中位数，P95 取升序第 19 项。各项在同一进程内重复，未清空系统文件缓存。不同配置依次运行，小差异会受缓存和系统负载影响。原型与[旧版数据层基线](./legacy-store.md)的启动口径不同。

## 3. 索引、分页与中文搜索

比较两个去重索引时，仅对照组调整两列顺序。保持 `kind=0` 与参数化 `content LIKE @p ESCAPE '\'`，按置顶、时间和 ID 倒序，限 200 条。旧顺序把低区分度的类型放在前面，两个引擎的 `EXPLAIN QUERY PLAN` 都先按类型遍历去重索引，再回表并用临时 B 树排序。换成摘要优先后，两者直接扫描排序索引，凑满 200 条即可返回。统计总数转为顺序扫描表。

| 操作（ms） | 系统中位 | 系统 P95 | 随包中位 | 随包 P95 |
| --- | ---: | ---: | ---: | ---: |
| 类型优先，查“项目”，8 次 | 438.284 | — | 417.806 | — |
| 类型优先，ANALYZE 后再查，8 次 | 0.412 | — | 417.745 | — |
| 摘要优先，查“项目” | 0.409 | 0.491 | 0.344 | 0.430 |
| 摘要优先，查不存在的“无匹” | 52.469 | 59.050 | 49.800 | 55.486 |
| 摘要优先，精确统计“项目” | 28.764 | 30.858 | 31.510 | 37.257 |
| 摘要优先，按摘要及类型找 ID | 0.031 | 0.048 | 0.053 | 0.101 |
| 重开连接、配置、取前 200 条并关闭 | 1.291 | 1.495 | 2.027 | 2.383 |
| 首页 50 条 | 0.142 | 0.193 | 0.116 | 0.190 |
| 首页 200 条 | 0.366 | 0.615 | 0.335 | 0.438 |
| 末 200 条，OFFSET 99800 | 5.130 | 5.576 | 5.344 | 6.041 |
| 末 200 条，已知上一页游标 | 0.382 | 0.446 | 0.344 | 0.452 |
| 按主键取最早普通记录 | 0.049 | 0.084 | 0.033 | 0.041 |

建议使用以下结构。添加唯一索引前需检查历史空摘要和重复项，避免在旧库直接执行结构改写。游标以最后一条的三列为界，置顶或复制导致排序变化时刷新对应页。参见 [SQLite 行值分页](https://www.sqlite.org/rowvalue.html)。

```sql
CREATE UNIQUE INDEX clip_digest ON clips(digest, kind);
CREATE INDEX clip_order ON clips(pinned DESC, created_at DESC, id DESC);
CREATE INDEX clip_expiry ON clips(created_at) WHERE pinned=0;

SELECT id, kind, content, created_at, pinned
FROM clips
WHERE (pinned, created_at, id) < (@pinned, @time, @id)
ORDER BY pinned DESC, created_at DESC, id DESC
LIMIT @limit;
```

以下是另一组搜索对照。为固定查询计划，LIKE 对照强制沿排序索引读取。FTS5 使用外部内容表和 trigram 分词，先按引号包裹的文本 MATCH，再回表校验字面 LIKE 并排序。正式实现可用上面的索引列序自然选择计划，避免依赖 [INDEXED BY 强制指定索引](https://www.sqlite.org/lang_indexedby.html)。

| 搜索词及总命中数 | 系统 LIKE / FTS（ms） | 随包 LIKE / FTS（ms） |
| --- | ---: | ---: |
| 贴，99,000 | 0.420 / 漏检 | 0.355 / 漏检 |
| 项目，99,000 | 0.472 / 漏检 | 0.405 / 漏检 |
| 剪贴板，99,000 | 0.342 / 50.607 | 0.424 / 41.715 |
| probe，1,000 | 15.781 / 5.613 | 13.181 / 4.857 |
| #000001，1 | 50.919 / 0.389 | 46.184 / 0.388 |
| 无匹配项，0 | 53.752 / 0.153 | 48.345 / 0.123 |

两组均验证了字面百分号、下划线、反斜杠及 ASCII 大小写。参数预处理先转义反斜杠，再转义百分号和下划线，最后在两端加百分号。[默认 LIKE 的大小写规则](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/collation)限于 ASCII。不要向用户承诺所有文字均有完整的大小写折叠。

系统和随包的 FTS 首次建索引分别用时 1.56 秒和 1.16 秒，额外占用 25.97 MiB 和 25.97 MiB。短于三个 Unicode 字符时，两个引擎的 MATCH 都返回零条。系统版本在 `trusted_schema=OFF` 下插入触发 FTS 同步时报错，随包版本成功。建议保留普通 LIKE 作为首版搜索，只在后续确有大量低命中长词查询时再评估双路径。参见 [FTS5 对短词与 ESCAPE 的限制](https://www.sqlite.org/fts5.html#the_trigram_tokenizer)。

## 4. 缓存、提交和备份

随包版本在三个不同缓存设置下各做 12 次查询。缓存统计来自 [SQLITE_DBSTATUS_CACHE_USED](https://sqlite.org/c3ref/c_dbstatus_options.html)，只覆盖连接页缓存。它与应用工作集、图片解码缓存分开。

| 目标缓存 | 完成扫描后实占 | 两字未命中中位（ms） | 全数统计中位（ms） |
| --- | ---: | ---: | ---: |
| 2 MiB | 2.06 MiB | 48.45 | 27.71 |
| 8 MiB | 8.23 MiB | 50.28 | 29.61 |
| 32 MiB | 20.95 MiB | 32.32 | 19.94 |

三组首次取 200 行后的页缓存都是 905,944 字节，执行 `PRAGMA shrink_memory` 后都是 5,080 字节。可先按连接设 `cache_size=-2048`，长期空闲且确有回收需要时再收缩。搜索未命中时仍需扫描全表，应丢弃过时请求的结果。

以下每次事务以 `BEGIN IMMEDIATE` 开始，按 ID 更新 1 或 100 条时间戳并提交。单条测 40 次，批量测 20 次，表内是整笔事务的中位耗时。每种配置还检查回滚、关闭后重开、2,243 行已提交更新及 `quick_check`。单连接测试未模拟断电或多进程并发。

| 日志及同步方式 | 系统 1 / 100 条（ms） | 随包 1 / 100 条（ms） |
| --- | ---: | ---: |
| DELETE + FULL | 7.018 / 8.917 | 7.018 / 8.990 |
| WAL + FULL | 1.979 / 2.995 | 1.982 / 3.033 |
| WAL + NORMAL | 0.063 / 0.613 | 0.081 / 0.735 |

WAL + NORMAL 在系统崩溃或断电后可能失去已提交更新。建议随包固定内核优先试 WAL + FULL，明确检查点和备份逻辑。两组 WAL 主实验结束时日志均为 2,991,152 字节，随包 FULL 的一次截断检查点耗时 5.20 ms，未计入前表。上游对多连接 WAL 重置问题列明了修复版本，仅凭系统 DLL 版本无法断定微软的回移情况。参见 [同步语义](https://www.sqlite.org/pragma.html#pragma_synchronous) 和 [WAL 说明](https://www.sqlite.org/wal.html)。

另用随包引擎关闭自动检查点，在未合入主文件的 WAL 中提交一条特殊标记。通过 [BackupDatabase](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/backup) 备份成功，约 25.76 MiB 的测试库用时 67.96 ms。重开副本确认 10 万行、该标记及完整性检查均正确。备份期间写操作可能等待，宜安排在后台。

## 5. 图片存储

同一批 1,000 对 PNG 的原图均为 64,708 字节，缩略图为 4,228 字节，另用 2,881,298 字节的 1,200×800 合成图测试大图读写。两组均以 `clip_id INTEGER PRIMARY KEY REFERENCES clips(id) ON DELETE CASCADE` 关联到独立表，表内先放缩略图再放原图。文件组存受控相对文件名，BLOB 组存图像字节。主表常规查询不取图像。

随包引擎在 DELETE + FULL 下，外部文件方案的数据库和 2,000 个附件逻辑合计 91.50 MiB，实际分配 96.09 MiB。BLOB 组逻辑 92.14 MiB，分配 92.19 MiB。分配量取自 Windows 各文件的 AllocationSize，不含目录索引、日志或备份。文件系统和样本尺寸变化会改变结论。

| 随包 3.55.0 中位耗时（ms） | 外部文件 | 同库 BLOB |
| --- | ---: | ---: |
| 随机读取缩略图，100 次 | 0.155 | 0.044 |
| 随机读取小原图，100 次 | 0.177 | 0.082 |
| 读取 2.75 MiB 原图 | 0.679 | 2.121 |
| 小图增加与删除两笔事务 | 20.088 | 14.016 |
| 大图增加与删除两笔事务 | 21.024 | 24.113 |
| 一次批删 250 对图，单次观察 | 112.867 | 52.043 |

读图含查询文件名或 BLOB 并物化字节。循环写入只对附件表操作，外部文件每次先写两个临时文件、分别刷盘并改名，再提交相对路径。删除时先提交删除，再移除文件。BLOB 方案可与主记录放在同一事务内，减少孤立文件和跨目录误删风险。两组都通过字节比较、删除级联、外键检查和重开检查。大图频繁写入或追求删除后立即释放磁盘时，外部文件更有优势。

**补充测试。** 随包版本启用 WAL + FULL、`secure_delete=ON` 和建表前设定的 `auto_vacuum=INCREMENTAL`。小图写删中位为文件 11.04 ms、BLOB 4.05 ms。大图写删为文件 12.03 ms、BLOB 30.06 ms。BLOB 批删 250 组用时 185.96 ms，随后 WAL 为 19.95 MiB。分 20 次执行 `incremental_vacuum(256)`，每次中位 5.98 ms、P95 为 16.04 ms。截断检查点后主文件释放了 19.39 MiB，其中包含此前测试释放的 706 个空闲页。

建议限制单图字节和解码像素，后台分批清理，在空闲时按空页数触发小批空间回收。对删除内容启用页内清零仍需考虑 WAL、备份和其他存储副本，不能承诺彻底擦除。参见 [增量回收](https://www.sqlite.org/pragma.html#pragma_incremental_vacuum) 和 [删除时清零的限制](https://www.sqlite.org/pragma.html#pragma_secure_delete)。

## 6. 证据与剩余范围

完整原型和逐次记录只保留在本机忽略目录 `out/db-prototype/`，包含系统组、随包组和追加 WAL 组。三组均以 `all_checks_passed` 结束，另用 Node 内置 SQLite 对最终 21 份磁盘数据库只读核对行数、外键及 `quick_check`。复测可按本文参数和[合成样本协议](../../tools/bench-legacy/README.md)重建。未覆盖新系统版本、真实安装升级、拔电、磁盘满、跨进程冲突或实际用户图片分布。正式采用时应在应用层复测这些场景。
