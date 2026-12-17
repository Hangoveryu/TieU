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
