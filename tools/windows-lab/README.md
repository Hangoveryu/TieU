# Windows 隔离采集基准

在 Windows 10 x64、Python 3.13.5、psutil 5.9.0、Pillow 11.1.0、pywin32 308 下运行。建议在非生产虚拟机或专用测试账户复测。只从仓库根目录启动。

```powershell
python -X utf8 tools/windows-lab/desktop.py --quick
python -X utf8 tools/windows-lab/desktop.py
```

第一条跑 1 轮，第二条跑 5 轮。需原始 1.0.2 的 `dist/win-unpacked`。脚本校验 EXE 和 asar 摘要，在 `out/lab/bench-*` 生成临时程序副本和一次性配置。结果写入 `out/lab/legacy-desktop.json`，不自动替换已归档的初测样本。

[station.py](station.py) 为每轮创建单独的 [Windows 窗口站](https://learn.microsoft.com/windows/win32/winstation/window-stations)和桌面。子进程启动前加入独立 Job，作业关闭后剩余进程终止。子进程校验窗口站名称和空剪贴板，合成内容只写入该站。父进程仅在前后比较交互站剪贴板序号，不读取内容。其他应用也可能改变序号。窗口站不能隔离文件、注册表、命名对象或网络。只运行已核验的本项目程序。1.x 的自启清理代码存在误删开发项的风险，检测到相关自启项立即中止。

空库首次启动计时从 CreateProcess 前开始，轮询间隔约 5 ms。比较数据库文件出现、面板 HWND 出现，参考 [桌面基线](../../docs/benchmarks/legacy-desktop.md)。`exercise` 取样步骤为等 2.5 秒、静置 4 秒、3 条文字、重复末条、静置 5 秒、960×540 的 CF_DIB、静置 8 秒、每 100 ms 发一条不同文字共 20 条、等 1.5 秒。每次写入都由真实进程的监听器接收。旧版用只读连接轮询导出结果，记录从生成并写入样本到看到新增行的时间，包含构造位图和采样成本。

只比较测试代码定义的结果。此环境不能证明实际可见、热键注册、前台切换、真实机器输入法和多屏。单次进程基准用关闭 Job 结束，不测正常退出时的 IO。

## 2.0 消息与格式

构建 Release 版 tests/TieU.Capture.Tests 后，从项目根执行 `python -X utf8 tools/windows-lab/clipboard.py`。测试进程对窗口站名进行二次验证。Python 发送端使用专用窗口拥有合成数据，检查 2.0 发出的文本、图片、隐私格式和取消行为。测试程序不会在交互站读写剪贴板。不会打开或修改任何真实数据库。纯解析用例可以直接运行无参数的 TieU.Capture.Tests.exe。

2026-12-17 复测三轮，每轮 597 个断言，其中 512 个为固定种子的非法位图输入。三轮的 20 条突发消息均按原顺序收到，间隔约 47 ms。它只验证采集模块，不含使用界面、磁盘持久化与目标接收。早期测试发现序号在 CloseClipboard 后发生变化，已改为关闭后在同一所有者前后核验最终序号，并加入外部写入抢先、取消操作、锁竞争、重复写与屏蔽来源的回归。
