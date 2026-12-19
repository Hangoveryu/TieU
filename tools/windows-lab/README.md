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

2.2.1 扩展 `python -B -X utf8 tools/windows-lab/qt-images.py`，在私有窗口站内分别检查纯文字和图片。贴友测试进程写入合成内容，Qt 编辑器在提交点接收本地事件。对比直接提交与正常等待，覆盖有无窗口句柄的读取方、延后占用、持续占用和目标窗口模式。输出中 locked、clear 表示协调器返回后探测到的状态，none 表示没有投递。对照组不计入通过率。仅验证 Qt 编辑器收到的合成内容，不向真实聊天窗口发键。

2.1.0 的 `python -B -X utf8 tools/windows-lab/panel.py` 在私有窗口站运行原生面板，生成 `theme-picker-*.png`、六组 `theme-*-light.png` 与 `theme-*-dark.png`，并检查快速切换、保存重开、紧凑窗口、文本对比度和高对比度资源。缩放截图来自 WPF 渲染，不改系统 DPI。详见[主题验证](../../docs/2.1.0预设主题验证.md)。

2.1.2 在私有窗口站内使用 Windows Shell 的 IDataObject 复制合成 PNG，检查只提供 CF_HDROP 时的采集和原文件列表。运行 `python -B -X utf8 tools/windows-lab/clipboard.py`，再加 `--qt` 检查 Qt 提供的文件列表和附带文字。用例只在本次 `out/lab` 子目录创建合成文件，要求支持目录联接和硬链接。没有创建文件符号链接的权限时单独报告跳过。`panel.py` 使用独立历史库，在移走原文件后检查缩略图、预览和 Ctrl+C 输出的图片像素。

2.0.4 增加图片附带文件列表的采集回归。上述两个发送端均复查同时提供图片和文件列表的情况，检查内存图片优先、延迟渲染时不请求附带的文件列表、私密组合不请求图片、允许的图片只记录一次。

2.0.3 另提供可选的 `python -B -X utf8 tools/windows-lab/qt-images.py`。先完成 Release 构建。仅测试环境需要 PyQt5 和 pywin32。用私有站的合成图片比较立即粘贴和等待读取线程释放剪贴板的行为，校验收到的图片数量和像素。焦点和发键边界由替身控制，只有自建 QTextEdit 接收 Qt 本地按键事件。详见[图片回贴验证](../../docs/2.0.3图片回贴验证.md)。

构建 Release 版 tests/TieU.Capture.Tests 后，从项目根执行 `python -X utf8 tools/windows-lab/clipboard.py`。测试进程对窗口站名进行二次验证。Python 发送端使用专用窗口拥有合成数据，检查 2.0 发出的文本、图片、隐私格式和取消行为。测试程序不会在交互站读写剪贴板。不会打开或修改任何真实数据库。纯解析用例可以直接运行无参数的 TieU.Capture.Tests.exe。

2026-12-17 复测三轮，每轮 597 个断言，其中 512 个为固定种子的非法位图输入。三轮的 20 条突发消息均按原顺序收到，间隔约 47 ms。它只验证采集模块，不含使用界面、磁盘持久化与目标接收。早期测试发现序号在 CloseClipboard 后发生变化，已改为关闭后在同一所有者前后核验最终序号，并加入外部写入抢先、取消操作、锁竞争、重复写与屏蔽来源的回归。

独立审查后新增组合文字与图片、延迟渲染、已排除来源、调色板与位掩码、静态输出、写入期间心跳与原序号失效等场景，复测 679 个断言通过。慢所有者用例中写入调用耗时 914 ms，UI 线程 1 ms 后已可执行下一次调度，未返回可以回贴的序号。空剪贴板后系统已经开始转移格式，此时的超时只能阻止后续发送，无法保证原内容不变。

## 2.0 WPF 窗口与长期运行

先构建 Release 版 tests/TieU.Desktop.Tests。从仓库根运行以下命令。

```powershell
python -X utf8 tools/windows-lab/panel.py
python -X utf8 tools/windows-lab/soak.py --minutes 120
```

第一项加载成品主题、原生窗口、数据队列与控件，在独立的 Data 目录下写合成样本，驱动 WPF 路由事件，输出窗口内容到 out/lab 下独立目录。放大图只是渲染比例测试，不能代替混合 DPI 物理显示器。第二项把编译结果复制到运行专用目录并存档组件摘要，用真实 App 入口、托盘、监听器、数据层和显示窗口，跳过 Program 的单实例锁与自启发现。每十秒显示与隐藏，交替搜索、预览与进入设置，每分钟 38 条文本、1 张合成 DIB，含 10 条 100 ms 间隔的突发。退出后对照全部文字、图片数量和库完整性。用 CSV 记录进程私有提交、工作集、CPU、句柄、GDI、USER 和渲染前到调度空闲的用时。测试中不强制 GC 或整理进程工作集。
