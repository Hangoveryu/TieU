# 复测贴友 1.0.2 数据层

本工具与 [2.0 存储基准](../bench-storage/README.md) 共用 `out/legacy-store/` 中的旧版 Store、autoclean 和 sql.js。旧版基准在 `tools/bench-legacy/data/run-*` 中生成合成数据库和 PNG，用完删除。命令不接受数据库路径，不打开应用、不读取个人历史或系统剪贴板。

## 准备冻结的旧版模块

从 Windows x64 项目根目录使用 PowerShell 7.4+、Git、Node.js 24 和 npm。首次准备需要本地 Git 历史包含提交 `d6cae31f4850f3f2c432f8dcd963462d97445293`，且可访问 npm 官方仓库。已验证 Node.js 24.15.0、npm 11.12.1 和 sql.js 1.14.1。

```powershell
pwsh -NoProfile -File tools/bench-legacy/prepare.ps1
```

- [prepare.ps1](prepare.ps1) 从固定提交导出 `package.json`、`package-lock.json`、`src/main/store.js` 和 `src/main/autoclean.js`。对照 [fixture.json](fixture.json) 校验归档路径、文件 SHA-256、锁定来源及每个依赖的 SHA-512 完整性字段。
- 准备脚本先确认 npm 官方 HTTPS 地址及 `npm root` 指向本次专用目录，再在这个新目录执行 `npm ci --omit=dev --ignore-scripts --no-fund --no-audit`，只还原 sql.js。归档和独立 npm 缓存位于夹具的 `.restore/`，不安装 Electron。验收通过后在同一磁盘上重命名为 `out/legacy-store/`。
- 已存在的目录只读复核，可离线复用。若摘要、模块路径或版本不符，脚本不会改写旧目录。请单独核对冲突文件，移出需要保留的内容后再准备。中途失败的临时目录形如 `out/legacy-<随机标识>/`，不会自动用作下一轮输入。
- 两套基准均经 [fixture.cjs](fixture.cjs) 取得绝对路径。每个进程在使用前都会校验四份原件、sql.js 的包描述、JavaScript 入口及 WASM 摘要，并检查实际解析位置。缺件即停止，不从项目根的 Electron 源码、依赖或旧基准缓存回退。

## 运行

完成准备后，从当前项目根目录执行。

```powershell
node tools/bench-legacy/run.cjs --quick
node tools/bench-legacy/run.cjs
```

第一条只跑 100 条、1 轮及故障探针。第二条依次跑 100、1,000、10,000、100,000 条，每档 5 轮。两条命令都将结果 JSON 写到标准输出，进度写到标准错误。完整测试会多次重写约 25 MiB 的本地模拟库，宜在系统空闲时进行。

仅在要更新仓库基准时执行下方命令。四档全部通过后才会重写 [原始报告](../../docs/benchmarks/legacy-store.json)。同步更新 [结果解读](../../docs/benchmarks/legacy-store.md) 中的日期和数字。

```powershell
node tools/bench-legacy/run.cjs --write
```

## 跨实现复用

在新实现中复用 [workload.cjs](./workload.cjs) 的 `SIZES`、`NOW`、`DAY`、`QUERIES`、`row(id, size)`、`png(id, scale)`。生成器只依赖 Node 内置模块。其他语言可通过 Node 导出同一套合成样本。文本以原始 UTF-8 字节计算 SHA-256，图像以原图 PNG 字节计算。路径由各实现的隔离存储目录确定。

| 输入 | 可复核约定 |
| --- | --- |
| ID | 1 到 N，按 ID 递增写入。每 100 条的第 10 条是图，每 50 条的第 2 条是置顶文本 |
| 时间 | 固定为 2026-12-17 00:00 UTC。第 i 条时间为 `NOW - floor((N-i+0.5)*4*DAY/N)`，单位毫秒 |
| 图像 | `png(id, 4)` 生成 800×640 原图，`png(id, 1)` 生成 200×160 缩略图。1 位灰度，两份均可解码。每对合计 68,936 B |
| 启动 | 新进程打开已有库，5 天保留，自动清理 0 条，取前 200 条。计时从加载 Store 开始，进程创建与造数在计时外 |
| 列表 | 置顶优先，时间降序。分别取前 50、前 200、末 200。100 条场景的末页与首页相同 |
| 搜索 | 文本子串匹配，限 200 条。中文“剪贴板”命中 99%，小写“probe”命中含大写 PROBE 的 1%，“无匹配项”应为空 |
| 查询样本 | 首次读单独计时。热读每种查询预热一次，随后交替 4 轮。每档 5 个独立进程，热读合计 20 次 |
| 复制前定位 | 搜索 `#000001` 验证最早的普通记录存在，再按 ID 找它。旧版用 `getAll(10000).find(...)`，新实现可直接按 ID 取。必须同时报告命中与耗时 |
| 文本写入 | 重复写入已置顶的 ID N−48，再新增 `row(N+1,N).content`，将新记录置顶后删除。每步独立计时 |
| 图片写入 | 按 N+2 生成原图和缩略图，保存、以新路径写入同一组字节、删除。生成及事先落盘不计时，Store 读取、哈希、持久化和移除文件计时 |
| 过期 | 把保留时长改为 3 天，分别计时设置、计数、清理和关闭。校验置顶数量、总行数及剩余图片数量 |

## 质量与边界

- [run.cjs](./run.cjs) 调用旧 Store 创建真实表与索引，仅造数时使用事务批量插入。每轮恢复相同数据库快照和上一轮删除的图像。每轮完成后，父进程独立重开磁盘快照，运行 SQLite `quick_check`，核对剩余行数和保留天数。
- [measure.cjs](./measure.cjs) 在新进程内用 `performance.now()` 计时，固定 `Date.now()` 只用于控制业务日期和顺序。夹具摘要和模块解析检查位于计时前，实际加载 Store、autoclean、sql.js 与开库仍计入 `open`。校验读取可能预热文件缓存。读写断言在计时区间外，没有清除操作系统文件缓存。
- [probes.cjs](./probes.cjs) 只在一次性小库中注入读写失败，模拟图路径异常、图片缺失、删除不存在记录和搜索通配符。注入期间仅当前进程内对该临时文件的调用失败。
- 结果中的 `ms` 按毫秒记录，`rssBytes` 是 Node 子进程内存字节数。每项含按执行顺序排列的 `samples`、样本数 `count`、中位数 `p50` 和最大值 `max`。只有至少 20 次采样的项才给出按升序第 `ceil(0.95*n)` 项计算的 `p95`。
- 本测试不测窗口唤醒、UI 绘制、系统复制回贴或 PNG 编解码耗时。跨语言比较时应对齐数据量、计时边界、写入确认时机和成功条件，并分别列出运行时与应用整体内存。
