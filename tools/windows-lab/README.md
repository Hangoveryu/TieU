# Windows 隔离采集基准

## 正式身份测试

`phone.py --isolated-avd --release` 选择正式的 Android 应用身份。先在专用模拟器安装经验证的正式 APK。配合 `--authorized` 时，确保只在该模拟器运行非 Root Shizuku 服务。模拟器内每轮重新准备空白数据，禁用主机剪贴板共享，预先授予通知权限。不要混用 `--upgrade` 或 `--wake-trace`。内部身份和正式身份没有数据共享。`--desktop-only` 仍使用独立窗口站即可。

## 快速解锁对照

只在下方的独立模拟器中使用。先检查两端测试时钟、宿主剪贴板共享已关、通知可用、Shizuku 正常。普通包用 `--wake-series`，加 `--wake-rounds 2` 或 `3` 重复十轮交替样本。加 `--wake-settled` 在末尾另测五次等 4.5 秒再亮屏，两类数据分开计数。每轮首贴都不等收件。间隔较长也须靠时间线核实亮屏前是否已入库。

要分段计时，用 `python -B -X utf8 tools/windows-lab/wake_trace.py --gradle <Gradle路径>` 生成 `out/android-lab/wake-lab.apk`。只在临时源码副本增加固定阶段和开机以来的毫秒计时，标记版本后缀为 `-wake-lab`，不会写入常规打包目录。仅在确认过名称的空白 TieUClipboardLab 上安装此包。计时包不得分发、用于用户设备或用于升级测试。

```powershell
python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --wake-series --wake-settled --wake-trace
```

打开计时后先核实息屏。用同一条设备 shell 命令内的开机时钟夹住按键命令，完成首次粘贴后再读测试标签。以请求亮屏为零点，负数表示亮屏请求之前。时钟分辨率 10 毫秒。区间只界定按键注入，无法给出实际读取剪贴板的精确时刻。若写入与区间重叠，不能仅凭计时判断先后。错误只输出类别，首次测试的上一条内容未知。普通包回归去掉 `--wake-trace`，保留原速度。

普通包可先做 `--unlock --unlock-restart --upgrade`，再于同一命令追加 `--wake-series --wake-settled`。前半段验证覆盖升级、锁屏跨页、读取进程恢复、末条优先和离线历史保护，明确等待服务恢复，不计为快速解锁。后半段使用新编号，仍在首次恢复焦点时立即注入粘贴。

## 跨端隔离测试

先构建 Release 桌面测试工程。以下脚本使用独立窗口站。不得用真实设备、个人资料库或真实剪贴板代替测试环境。

持续收发和开机接续各使用一份空白普通 APK，模拟器为隔离的 TieUClipboardLab，调试端口 5586，禁用与宿主共享剪贴板。先按[构建说明](../../docs/构建与验证.md)准备工具链、离线依赖和专用模拟器的 Shizuku。涉及构建的命令可追加 `--gradle` 和本机 Gradle 路径。以下命令分开执行。

```powershell
python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --startup --startup-asleep --cold-desktop --upgrade
python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --wake-series
python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --sustained 100
python -B -X utf8 tools/windows-lab/phone_store.py
python -B -X utf8 tools/windows-lab/phone_formats.py
```

- 进程恢复。首条命令用空白 0.1.10 普通预览包开始，升级至待测包。若从空白待测版本开始则去掉 `--upgrade`。加 `--cold-desktop` 时，每次先等测试宿主彻底退出，再在系统设置搜索框复制合成样本。启动新进程，不显示面板，沿用原配对和库。先查失效末条，随后三个不同网址分别多等待 32、34、36 秒，在每次启动发起约 5 秒时固定粘贴一次，再核对收件进度。超过 5.5 秒视为调度超时。未传此开关时只重建监听，等到收到结果才首贴，不能混用两种计时。两者均不会启动用户的贴友或替用户重启系统。
- 单独的 `--wake-series` 用空白待测包。手机息屏后电脑生成不同文字，交替选择立即唤醒和复制后等待一秒再唤醒。拿到搜索框焦点就粘贴一次，不在解锁后额外等待。若首次错过，只在报告初次结果后另测延迟到达，不修改该轮失败。两项分开计数。
- 持续收发。每向相隔 10 秒，两向错开 5 秒。用 `--sustained 2` 可先试跑。Windows 在独立窗口站写入模拟文字并调用复制通知和入队路径，未启动桌面全局采集。安卓普通 APK 使用授权读取，另一个临时应用只在收到变化时调用 EditText 粘贴，随后按编号模拟复制。电脑用原生编辑框粘贴。遇到错贴或调度超时立即失败，不追赶错过的采样。结尾检查电脑全量编号、收发序号和手机末对历史。延迟从发出测试命令至控制端核对成功，含自动化和轮询，用最近秩计算 P95。
- 独立存储。先停测试应用读取。手机矩阵将正式源文件与测试入口一起编入独立包，不请求应用权限。每组向手机预置规定数量的合成历史，手机端仅在已授权时排入上传队列。下载方向由测试端按电脑是否授权决定注入集合，不能因此声称已验证实际网络授权。手机端核对分页、重放、游标、保留顺序和解绑，另测上限、过滤与重新打开。Windows 侧两份独立库通过存储测试工程核对。格式检查另用临时包。测试包都不随产品分发。

- 0.1.10 从空白 0.1.9 普通 APK 覆盖升级。用 `python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --startup --upgrade` 核对模拟登录首贴及手机亮屏首贴。另加 `--startup-asleep` 覆盖手机复制后息屏再启动电脑监听。计时包括控制往返和焦点核对，不代表真实启动时间。用另一份空白应用状态将 `--startup` 换为 `--week --downlink`，在开启七天统计期间升级。详见[构建与验证](../../docs/构建与验证.md)。

- `python -B -X utf8 tools/windows-lab/phone.py --desktop-only` 在回环接口验证证书绑定、错误凭据、重放、暂停、自动替换保护和重启恢复。运行前确保 TCP 39768 未占用。
- `python -B -X utf8 tools/windows-lab/phone.py --isolated-avd` 要求独立、没有宿主剪贴板共享的 TieUClipboardLab，Android API 36 Google APIs x86_64，端口 5586，英文系统界面。使用全新安装的 [UI 测试包](../../mobile/README.md)，仅在此模拟器预先允许通知。需要 OpenCV 和 NumPy。内存解码 WPF 二维码，经标准输入送进手动配对流程。验证双向历史、分页、主动发送、暂停、进程终止与两端断线队列。每次从空应用开始。
- 在上条命令追加 `--authorized` 时，需在该一次性模拟器内预先启动官方 Shizuku 13 的非 Root 服务。会在此模拟器的授权对话框内选择允许，使用系统设置的搜索框复制合成文本、粘贴新条目并检查结果。禁止对真机执行此脚本。
- `python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --recovery` 要求实验模拟器已允许贴友通知。进行三次读取进程中断。第一次保持系统设置搜索框在前台，等待新进程出现，仅复制一次新样本，核对电脑收件。第二次退出后立即暂停，观察 12 秒，核对暂停期间复制的样本未送达，继续同步后新样本能到达。第三次在熄屏状态下中断，观察 5 秒，唤醒并解除模拟器锁屏，检查常驻通知恢复和随后第一条新样本。最后停止本轮模拟器上的 Shizuku 服务，观察 20 秒，检查首页及通知显示「已连接电脑」和「需启动 Shizuku」，并验证手动发送。仅向专用 AVD 内通过 UID 2000、进程全名、PID 及启动时间检查的 `dev.tieu.mobile:reader` 和 `shizuku_server` 发 TERM。复跑前需重新启动 Shizuku。脚本轮询进程存在性，只能发现观察期内可见的重启，不能据此证明内部未重试或真机长期稳定。
- `python -B -X utf8 tools/windows-lab/phone.py --isolated-avd --authorized --recovery --diagnostics` 使用同样的隔离条件。先核对「运行统计」默认关闭，主动开启后在 Windows 测试宿主暂停和恢复监听，再执行上述回归。暂停并重启应用，核对电脑断线和自动重连至少各一次、读取中断 3 或 4 次、自动恢复恰好 2 次、系统到限和异常结束均为 0 次。第二次退出和手动暂停先后顺序不固定，手动继续不计自动恢复。停止并清空统计后再次重启，检查统计保持关闭，配对、暂停状态和手动样本仍在。最后重新启用，模拟一次未暂停的应用强停，连续两次启动确认仅记一次异常，未误记为自动恢复。脚本不打印界面正文，不代表真机长期运行验收。
- 仅在机主明确同意、可信局域网、双方仅使用测试文本时，可运行 `python -B -X utf8 tools/windows-lab/phone_trial.py --private-wifi`。它选择首个私网 IPv4，在私有窗口站打开一次临时会话，电脑可见窗口只显示短期二维码和状态。手机手动确认配对及授权。桌面测试端只接纳 TieU1、TieU2 和 TieU4 三个固定样本，收到 TieU2 后再发送 TieU3。不启动桌面采集器或热键，结束时解除桌面测试配对。结束后需另外确认手机端清理情况。

## 本机采集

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
