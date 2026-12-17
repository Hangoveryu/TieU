# 贴友 2.0 输入定位、快捷键与回贴验证

2026-12-17 在 Windows 10 专业版 22H2 x64、.NET Framework 4.8、.NET SDK 10.0.405 上运行。实现见 [TieU.Input](../../src/TieU.Input/)，测试见 [控制台检查](../../tests/TieU.Input.Tests/) 和 [独立窗口站夹具](../../tools/input-lab/run.py)。

## 结论与边界

锁定依赖的 Release 构建为 0 警告、0 错误。光标避让修复后连续复测 5 轮，每轮通过 111 项纯逻辑检查和 23 项私有站检查。每轮另有两类环境限制。受控 Edit 跨进程接收 150 次定向消息，逐条比对内容和顺序均相符，另一输入框始终为空。

| 校验层 | 可以确认 | 仍不能确认 |
|---|---|---|
| 纯逻辑 | 快捷键解析和冲突回滚、焦点和剪贴板变化、目标失效、过期、连续点击、超时、MTA 排队限制、7,500 组工作区坐标和 24,000 组最少遮挡检查 | 系统能否注册具体键、真实应用是否允许激活、真实双屏外观 |
| 非交互窗口站 | WPF 消息窗口分发、进程创建时间和焦点 HWND、原生编辑控件样式和掩码、光标矩形、WinEvent 对原控件销毁的回调、指定 Edit 收件 | 真实键盘事件、系统前台切换、锁屏和睡眠恢复、浏览器与聊天应用的输入兼容性 |
| 环境限制 | 私有站拒绝系统全局键注册，且系统前台为空。正式规则拒绝不可见目标 | 不能将模拟注册成功和直接投递当作用户从快捷键到真实回贴的端到端证明 |

正式回归不访问 WinSta0 交互桌面的剪贴板、前台或键鼠，不调用真实 UI Automation 或 SendInput。纯逻辑测试用替身提供 UIA 属性和结果，实际只有测试站中的标准 Edit 收到 `WM_PASTE`。定向消息返回成功也不足以证明任意外部应用已经插入内容。[窗口站说明](https://learn.microsoft.com/en-us/windows/win32/winstation/window-stations) · [WM_PASTE](https://learn.microsoft.com/en-us/windows/win32/dataxchg/wm-paste) · [SendMessageTimeout](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendmessagetimeoutw)

2026-12-17 后续增加浏览器光标位置、异步可编辑性与首次初始化检查，Release 复测通过 126 项纯逻辑与 24 项隔离检查，另 30 次真实接收。独立的[实际前台验证](foreground.md)与[编辑区域测试](editors.md)使用不同夹具，分别标出接收、焦点和发送前判断。

## 正式实现与防误贴规则

全局快捷键还需保留面板本地已用的 F2、F5、Shift+F10、Ctrl+M、Ctrl+0/1、Ctrl+F/P 等，以免在面板内意外触发全局关闭。保留的组合连同非法格式共检查 43 个反例。

1. [全局键](../../src/TieU.Input/GlobalHotKey.cs) 使用独立的消息窗口和 `MOD_NOREPEAT`。解析支持 Ctrl、Alt、Shift、A–Z、0–9 和 F1–F24 的合理组合。保留普通输入、常用复制粘贴、Alt 数字快选、F12 等冲突键。默认值由应用层提供。新组合注册成功后才释放旧键，提交失败尝试撤销临时注册。消息须同时匹配生效的 ID 与组合。[RegisterHotKey](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey)
2. [定位和身份](../../src/TieU.Input/WindowsFocusSystem.cs) 在面板获取焦点前捕获根窗口、GUI 线程、进程创建时间和焦点句柄。进程名仅对外提供不带目录及扩展名的名称。不读取用户窗口标题、编辑器正文或输入值。窗口和输入框不可用、完整性级别无法核实或高于本进程、终端等风险宿主，均不授权自动回贴。普通 Edit 和识别出的 RichEdit 同时检查只读、密码样式和动态密码掩码。[光标与线程状态](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getguithreadinfo) · [密码掩码](https://learn.microsoft.com/en-us/windows/win32/controls/em-getpasswordchar)
3. [补充识别](../../src/TieU.Input/EditorInspector.cs) 在非原生输入框使用独立 MTA 工作线程。只在原窗口为前台时查询焦点元素。核对 PID、原生句柄归属、Edit、Document 或通过[附加验证](editors.md)的浏览器可编辑段落类型、区域、启用状态、键盘焦点、非密码、非只读和运行时标识，识别到终端类名时拒绝。控件未提供足够依据即回退仅复制。不尝试终止挂起的提供程序，已有查询未返回时不再积压新任务。这种情形可能暂时或持续影响其他需要 UIA 的窗口，原生 Edit 快速路径不受队列影响。[UIA 线程要求](https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-threading)
4. [会话保护](../../src/TieU.Input/FocusCoordinator.cs) 保留 90 秒有效期，成功发送后续期。再次唤起、取消、关闭或原目标失效均撤销旧资格。候选存在时才使用[事件订阅](../../src/TieU.Input/WindowWatch.cs)，观察前台离开、原程序焦点变化和 HWND 销毁。固定面板切到无关窗口后，即使回到贴友也不能再次抢回旧目标。隐藏和锁屏仍需应用层调用 `Cancel()`。[WinEvent](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwineventhook)
5. 用户选卡并写入剪贴板后，提交前校验会话、调用方有效性、剪贴板序列号、进程和焦点。前台只允许贴友自身或原目标。通过 `SetForegroundWindow` 最多尝试一次，拒绝、最小化或指向其他控件时停止。不使用模拟 Alt、线程输入绑定、强制切窗或还原最大化操作。原控件暂未收到焦点时短等。必要时再次核验 UIA 元素身份。原生编辑框使用定向消息，可信的非原生输入框使用一次完整 `SendInput`。结果不明或超时均不补发。[前台规则](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setforegroundwindow) · [SendInput 返回语义及权限](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput)
6. [面板布局](../../src/TieU.Input/PanelPlacement.cs) 先把光标所属窗口的逻辑坐标映射为物理像素。按锚点与屏幕的实际交集选屏。锚点无效或原屏已拔除且旧坐标与所有屏幕分离时，改用原窗口当前所在屏，再回退到鼠标所在屏。仅按目标 DPI 缩放尺寸和间距。依次考虑下、上、右、左，始终限制在工作区。[选屏依据](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-monitorfromrect) · [工作区坐标](https://learn.microsoft.com/windows/win32/api/winuser/ns-winuser-monitorinfo) · [高 DPI 指南](https://learn.microsoft.com/en-us/windows/win32/hidpi/high-dpi-desktop-application-development-on-windows)

当前唤起识别预算为 92 毫秒，初始化占用的时间也算在内。一次提交总预算 430 毫秒，包含等修饰键松开至多 180 毫秒、激活后等待原焦点至多 120 毫秒、再次 UIA 查询至多 90 毫秒和定向消息至多 110 毫秒。对 Chromium 还要求间隔 96 毫秒再次复核，这次查询至多 155 毫秒。子阶段受剩余总预算限制，不能将上限简单相加。计时器和任务调度可能晚于预计时刻，发送前按截止时间再判断。外部窗口或剪贴板仍可能在最终检查与系统处理消息之间更改，系统没有跨进程原子提交保证。

| `PasteOutcome` | 调用方应如何解释 |
|---|---|
| Sent | 已发出消息或键序列。没有目标应用的统一收件回执 |
| Unconfirmed | 已尝试传输，结果不确定。不要自动重发 |
| Cancelled / Busy | 操作已取消、已被替换或前次提交未结束 |
| TargetChanged / ClipboardChanged | 原控件身份或系统剪贴板版本已变化，停止本次回贴 |
| ModifiersHeld / TimedOut / Blocked | 键仍按下、期限已过或系统拒绝。保留手动操作路径 |

## 光标避让回归

在 96 DPI、工作区 1366 × 728、光标矩形 (675, 350, 2, 19)、面板 414 × 544 的条件下，先运行新增测试得到旧结果 (675, 176, 414, 544)，光标被覆盖。修复后为 (685, 176, 414, 544)，光标右缘与面板左缘相隔 8 像素。

- 优先在上下方保留 8 DIP 间距和外侧留白。上下均无足够空间时依次尝试右、左。如果某一侧能放下面板但留白不足，选余量最大的侧面，将剩余空间分配给光标间距和外侧留白。极限情况下允许贴着工作区边界。
- 如果四个方向都无法完全避让，在面板尺寸已适配工作区后，分轴求与输入区域重叠最少的位置。单轴的重叠长度在移动范围的端点之一取得最小值，两轴重叠长度的乘积为实际遮挡面积。如果原先的对齐方式已是最小值，保留该方向的原对齐。
- [专项检查](../../tests/TieU.Input.Tests/Program.cs) 覆盖上下左右顺序、部分跨屏、边缘间距为零、单像素工作区、失效坐标、负坐标和 100% 至 300% 的常用缩放。另以固定种子生成 24,000 组几何，覆盖 48 至 960 DPI 的 12 档输入，每组都再做一次坐标平移检查。全部与最小遮挡面积一致，其中 19,372 组完全避开，4,628 组确实没有无交叠解。包含 1,200 组小工作区逐像素枚举所有可行位置。5 轮复用相同种子。
- 模拟几何验证了可见边界和位置选择，私有站实测仅 96 DPI。真实多显示器热拔插、混合缩放和显示效果未由这组测试覆盖。

## 受控原生消息测试

复用 [station.py](../../tools/windows-lab/station.py) 的 `create`、`start`、`verify` 创建随机命名的窗口站与独立桌面，使用独立 Job 清理子进程。外层不采样交互站剪贴板序列号。测试进程核对窗口站、专用桌面、自建窗口、控件和 PID。Python 夹具自己提供一对输入框，写入私有剪贴板，并且只读取这两个自有普通控件来核对首尾空格、中文、表情及后续标记。

私有桌面自身不可见，即使窗口带有 `WS_VISIBLE`，`IsWindowVisible` 也会返回 false。先验证正式入口拒绝此窗口，再仅对两个已核验的自建窗口用自身样式模拟可见性。其余 Win32 身份、样式、坐标和消息均走实际接口。正式应用没有这项替换。系统全局键注册在这种窗口站返回 1459，测试另用模拟登记和真实的 WPF 消息窗口校验消息路由。[可见性规则](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-iswindowvisible) · [错误 1459](https://learn.microsoft.com/en-us/windows/win32/debug/system-error-codes--1300-1699-)

每轮 30 次。单位为毫秒。识别从已知顶层 HWND 调用 `Inspect`，包括进程、权限、GUI 及样式检查，前面已有一次建模。投递从调用 `DirectPaste` 到定向消息返回，排除剪贴板写入、前台恢复和内容核验。每次收到确认后才做下一条。下表保留首次 88 项纯逻辑检查时的隔离站基线，按各轮单独排序计算分位数。光标避让修复后的 5 轮复测均收到 30/30 条，识别 P95 为 0.1316 至 0.3446 毫秒，投递 P95 为 0.0804 至 0.3343 毫秒。该计时不含面板布局。

| 轮次 | 识别 P50 | 识别 P95 | 识别最大 | 投递 P50 | 投递 P95 | 投递最大 | 正确接收 |
|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | 0.0644 | 0.0821 | 0.0922 | 0.0418 | 0.0590 | 0.1373 | 30/30 |
| 2 | 0.0616 | 0.0808 | 0.2026 | 0.0385 | 0.0585 | 0.1495 | 30/30 |
| 3 | 0.0634 | 0.0841 | 0.0852 | 0.0383 | 0.0652 | 0.1786 | 30/30 |
| 4 | 0.0674 | 0.1073 | 0.1479 | 0.0453 | 0.0541 | 0.1557 | 30/30 |
| 5 | 0.0621 | 0.0821 | 0.0943 | 0.0398 | 0.0531 | 0.1412 | 30/30 |

## 先前原型对实现的影响

同机较早的选型实验在 14 个私有站中创建最小 WPF 单文本框面板，仅计 `Show()` 到调度器空闲。无预热 5 轮中位约 504 毫秒。另 3 轮先排版，前置耗时中位约 446 毫秒，随后显示约 86 毫秒。再加离屏绘制的 3 轮显示约 48 毫秒，透明显示再隐藏的 3 轮约 7 毫秒。透明显示仍涉及实际可见窗口语义，静默启动优先考虑先排版。不能从这些数值得出完整客户端首帧达标的结论。

当时只对自建 Edit 的指定句柄做过 UIA 属性实验。首次调用约 67.5–78.8 毫秒，重复调用约 0.74–0.97 毫秒。即使线程焦点 HWND 正确，私有站的 UIA 键盘焦点仍可为 false。由此决定原生控件独立验证，并将 UIA 结果限制为辅助证据。正式回归没有对个人应用运行 UIA。

## 复现

从仓库根目录运行。使用对应 .NET 10 SDK、.NET Framework 4.8、Python 和 pywin32。以下示例使用项目本地 SDK。没有此本地缓存时，使用匹配 `global.json` 的 `dotnet`，可按常规 NuGet 流程还原。

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $PWD 'out/toolchain/home'
$env:NUGET_PACKAGES = Join-Path $PWD 'out/toolchain/packages'
$sdk = '.\out\toolchain\sdk\dotnet.exe'
$project = '.\tests\TieU.Input.Tests\TieU.Input.Tests.csproj'
& $sdk restore $project --locked-mode
if ($LASTEXITCODE) { throw '还原失败' }
& $sdk build $project --no-restore -c Release --disable-build-servers
if ($LASTEXITCODE) { throw '构建失败' }
foreach ($round in 1..5) {
  & '.\tests\TieU.Input.Tests\bin\Release\net48\TieU.Input.Tests.exe'
  if ($LASTEXITCODE) { throw '纯逻辑测试失败' }
  python -B -X utf8 .\tools\input-lab\run.py
  if ($LASTEXITCODE) { throw '私有站测试失败' }
}
```

交互环境仍需单独验证真实组合键冲突和释放、浏览器同窗换框、目标最大化、固定面板切换应用、中文输入法、系统锁屏、Windows 11 和混合 DPI 多屏。对未覆盖或不能确认的目标应保留仅复制路径。
