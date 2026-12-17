# 贴友 1.0.2 → 2.0.0 隔离迁移回归

在项目根目录运行，默认复测固定提交 30125a3，也可显式选择当前工作目录中的实现。脚本不接受数据库路径。

~~~powershell
python -X utf8 tools/migration-lab/run.py
python -X utf8 tools/migration-lab/run.py --current
~~~

本地需要旧版 dist/win-unpacked/resources 下的 app.asar 和 sql.js/sql-wasm.wasm、可在本地读取的 Git 提交 30125a3、已准备的 out/toolchain 中的 .NET SDK、NuGet 包缓存及 sqlite3.dll。测试环境使用 Windows x64、.NET Framework 4.8、Node 24.15、Python 3.13、pywin32 和 Pillow。无需 npm install。缺失验证过的旧版发布文件或本地依赖时应停止，不要求历史用户数据。

## 安全边界

- 每次使用 out/reviews/migration 下新建的随机目录。脚本不接受外部数据源、备份或程序路径，也不操作正在运行的贴友。
- 旧程序在启动时会检查系统自启项。禁止启动其 EXE。脚本校验旧包摘要，只取原版 Store、SQL.js 与 WASM，由 Node 在指定合成目录中读写，使用 Node 权限限制写入。图片由 Pillow 生成。
- 新版默认从固定 Git 提交提取，产品代码保持不改。可选的 --current 模式复制项目源码、资源和锁文件，同时记录 source.json 文件清单及其摘要。测试会额外核对缺原图、超长文字、图片校验失败各自的设置页提示。源码在复制中途变化时应重新运行。
- 锁定还原只配置现有本地包目录，构建限定 Release x64。显式指定程序集版本来源，避免上层仓库的 HEAD 改变已提取程序的版本标识。测试使用该版已有的测试友元程序集，进入 [私有窗口站](../windows-lab/station.py)，由测试入口和便携标记再次核验。不会启动正式单实例入口、托盘、全局按键或采集器。自动启动选项通过便携模式的不可用分支处理。
- 旧库和图片保持共享只读句柄直至 WPF 测试结束。原版 Store 的 init 会主动写盘，回读验证只在额外副本进行。旧图片记录带绝对路径，测试只使用本轮合成目录内的文件。
- 新版使用 HistorySession.ImportAsync，验证实际设置页、历史列表、预览、备份和失败状态。原生文件选择器与确认框不触发。手动备份通过 WPF 按钮路由事件触发。部分失败用例复用设置页的文件操作方法。
- 旧库合成场景、独立数据库检查和图片解码见 [verification.py](verification.py)。输出只写本轮隔离目录，退出码非零即未通过。成功后 result.json 包含组件摘要、分场景计数及单次耗时，checks.txt 包含断言概况。结果不含真实用户历史。

[结果与已知边界](../../docs/benchmarks/migration.md)
