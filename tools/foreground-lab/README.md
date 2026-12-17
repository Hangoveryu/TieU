# 贴友受控前台测试

这是开发夹具。默认只检查纯逻辑。每个实测模式都需要单独显式调用。前台实测会暂时占用两个罕用热键、显示和切换测试窗口。两个回贴模式还会改写 Windows 剪贴板并尝试还原。只在得到当次明确授权、无人操作的 Windows 10/11 x64 测试会话中运行。禁用自动重试，禁止把实测开关放进常规构建或持续集成。

## 从仓库根目录构建

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = (Resolve-Path '.\out\toolchain\home').Path
$env:NUGET_PACKAGES = (Resolve-Path '.\out\toolchain\packages').Path
& '.\out\toolchain\sdk\dotnet.exe' build '.\tests\TieU.Foreground.Tests\TieU.Foreground.Tests.csproj' -c Release --disable-build-servers
$fixture = '.\tests\TieU.Foreground.Tests\bin\Release\net48\TieU.Foreground.Tests.exe'
& $fixture
```

| 调用 | 行为 |
|---|---|
| 无参数 | 合成序号、所有者、格式、回执、测试令牌与组合键。不会读取真实剪贴板或启动图形窗口 |
| `& $fixture --focus-only` | 仅测试自建窗口的焦点、定位和热键。跳过预检和写入器，不查询剪贴板序号，不调用回贴 API |
| `& $fixture --preflight` | 打开剪贴板，枚举格式，验证可在内存中完整备份和逐字节重建，释放副本。不调用清空和设置接口 |
| `& $fixture --controlled-foreground` | 本次会重新预检。仅对由它创建并完成管道握手的接收进程执行以下实测 |
| `& $fixture --controlled-notepad` | 单独预检。仅 Windows 10 x64 客户端，本次新建一个无文件的经典记事本进程 |
| 其他参数 | 拒绝。内部子进程入口要求重定向管道、会话随机值和父进程自有窗口上的对应属性 |

只接受退出码 0 和对应的 PASS 标识。回贴模式还应有 `RESTORE Restored`。拒绝时只报告抽象原因，失败时只报告测试环节。遇到拒绝、意外窗口、恢复失败或不确定的结果，停止回贴实验，保留当前剪贴板，禁止先清空再试。不得将真实剪贴板的内容、格式名、窗口标题、所有者、序号、摘要或截图写入报告。

## 仅测试焦点

`--focus-only` 使用自建窗口，不启动记事本。实际注册、测试冲突及注销，向当前测试进程新建并核验过的消息窗口同步模拟 [WM_HOTKEY](https://learn.microsoft.com/windows/win32/inputdev/wm-hotkey)。经生产 `GlobalHotKey.Pressed`、`FocusCoordinator.CaptureAsync` 和 `PanelPlacement.GetBounds` 核对捕获和定位。用测试端的 SetForegroundWindow 在面板和已知目标之间切换，核对普通框连续两次及 RichEdit 一次的真实焦点、光标、最大化和空白状态。检查只读和密码拒绝、同窗切换控件及切换到另一自建窗口后的资格撤销。

此入口不获取写入器窗口、不建立剪贴板租约、不创建监听器、不调用 `TryPasteAsync`，不会发送 WM_PASTE、键盘或鼠标输入。只检查自建控件的长度是否仍为零。成功标识为 `PASS FOCUS_ONLY`，不应输出 RESTORE。该结果不验证系统实际派发物理热键、生产回贴流程里的激活步骤或文本接收。

## 自建窗口范围

- 调用生产 `GlobalHotKey`，依次检查 Ctrl+Alt+Shift+F23 和 F22 的实际注册、冲突、保留原值、注销和重新申请。不会模拟按键，也不证明物理按键投递。
- 接收进程包含一个最大化 WinForms 窗口、两个普通 Edit、一个以 [EM_SETTEXTMODE](https://learn.microsoft.com/windows/win32/controls/em-settextmode) 切为纯文本的 RichEdit、只读框、密码框及另一个顶层窗口。匿名管道只传本次随机值、自建窗口标识、命令及合成测试串。接收端只返回匹配结果，不传编辑框原文。
- 前台初始必须属于测试面板。只有当前前台所属的测试进程才能请求切到另一个自建窗口。无提权、线程输入队列绑定和强制模拟按键。系统[拒绝前台切换](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setforegroundwindow)时停止。切出白名单窗口即停止，不尝试找回用户原窗口。
- 通过生产 `FocusCoordinator.CaptureAsync`、`PanelPlacement.GetBounds`、`ClipboardWriter.GetOwnerAsync`、`WriteTextAsync` 及 `TryPasteAsync`，核对实际焦点、普通框系统光标物理位置、工作区以及最大化保持。RichEdit 允许生产实现回退到控件边界。写入前限定原生控件类，走定向 WM_PASTE。一次捕获连续回贴两次，再切换 RichEdit 回贴一次，每次都核对接收结果。
- 只读和密码控件先验证不可回贴。同窗换框和切换到第二个窗口时，先确认旧目标已经失效，再验证从面板重试得到 Cancelled。所有控件的结果必须符合预期。未覆盖网页 UIA、组合键注入、外部应用和真实内容。

## Windows 10 记事本

1. 只允许 10.0.10240 至 10.0.19045 x64 工作站。使用带显式路径的 [CreateProcessW](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw) 启动系统目录的 notepad.exe，命令行只有带引号的程序路径。没有文件参数，也不查找旧窗口。保留原始进程和线程句柄，核验可执行路径、PID、TID，仅[枚举本次主线程的窗口](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-enumthreadwindows)。拒绝交给其他进程、多个可见顶层窗口或未知控件。要求唯一 Notepad 顶层窗口和唯一直接子 Edit，另允许其原生状态栏。初始须为空、未修改、无选区、已最大化且焦点确在编辑框。
2. 最初的真实注册、冲突和释放检查与自建窗口一致。随后从刚创建的 `GlobalHotKey` 实例读取内部消息窗口句柄，仅向本进程的该句柄模拟一条 WM_HOTKEY。第一个注册 ID 和消息参数须匹配现有生产绑定，生产 `Pressed` 触发真实捕获。无物理键盘事件。仅对当前测试进程调用 [AllowSetForegroundWindow](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-allowsetforegroundwindow)，系统拒绝切换就停止。
3. 同一目标连续回贴两个不同的一次性令牌，核对内容依次等于第一个和两个串联的结果。先核验长度，再以受限的 [WM_GETTEXT](https://learn.microsoft.com/windows/win32/winmsg/wm-gettext) 缓冲直接比对字符并清零。不会读取窗口标题或将返回内容构造为字符串。每次要求焦点、光标末端、最大化状态都正确。
4. 从启动前起，仅以 [GetLastInputInfo](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getlastinputinfo) 的本会话最后输入时刻判断是否有人打断，不读键值或鼠标位置。出现变化即停止。恢复剪贴板后再次核对窗口、身份、内容和选区。未修改的空白窗口只请求 WM_CLOSE。仅当已知收到本次唯一令牌且未被打断时，才对保留的原始进程句柄调用 [TerminateProcess](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-terminateprocess) 并等待退出，避免代替用户操作保存对话框。无法证明归属或内容时输出 `NOTEPAD LEFT_UNTOUCHED` 并保留现场，不强退。核验和结束进程之间没有操作系统级原子保证，必须保持会话无人操作。
5. 成功要求退出码 0、`RESTORE Restored` 和 `PASS NOTEPAD`。Windows 11、现代多标签记事本、文件保存和其他应用均不在此模式范围。测试不会改系统设置或读写任何文档，操作系统和记事本自身的常规启动行为不受测试程序控制。

## 内存保护复用

[ClipboardLease.cs](ClipboardLease.cs) 只依赖 BCL 与 Win32。链接到测试项目，在同一控制线程串行调用。备份窗口必须属于本进程且保持到确认恢复结果。写入窗口可以是本进程的另一个专用窗口。

```csharp
IntPtr writer = await ClipboardWriter.GetOwnerAsync();
using var lease = ClipboardLease.Acquire(panelHandle);
try
{
  string token = lease.ArmExternal(writer, ownProcessId);
  uint before = lease.Sequence;
  uint sequence = await lease.WriteAsync(writer,
    guard => ClipboardWriter.WriteTextAsync(writer, token, guard, before), controlledTargetStillValid);
  if (sequence == 0 || !lease.IsCurrent) return;
  // 此时才可对已核对的自建目标使用 sequence。回贴时继续检查 lease.IsCurrent。
}
finally
{
  RestoreResult result = lease.Restore();
  // 实测有写入时只认可 Restored。其他结果一律报告，禁止补写。
}
```

专用写入线程可能已完成不可中断的清空和发布，但因超时返回 0。提前取得一次性令牌可在完整核验后仅恢复剪贴板，调用方依然必须取消回贴。生产写入器须先取变化序号、再调用 guard，并在实际持锁清空前核验同一序号。

跨进程测试仅允许本次创建的隔离进程。保留对应进程对象和已验证的专用写入窗口，以 `ArmExternal(writerHwnd, writerPid)` 申请一个不可复用的随机 ASCII 令牌。从受控输入路径交给成品，禁止把真实用户数据设置成令牌。触发前检查 `IsCurrent`。触发后应等待确切的生产写入完成信号，再一次性调用 `AcceptExternal()`。中间轮询 `IsCurrent` 会使观察到的不明变化永久失效。跨进程接管只能保护后续验收和恢复。生产端也应核对相同的写前基线，否则触发前检查与生产端开始写入之间仍有竞争窗口。

接管时要求锁内所有者 HWND、PID、变化后的非零序号、四种标准文本格式、四个生产隐私标记与随机令牌都吻合。Unicode 和两个单字节文本表示均须匹配，终止符后只允许零填充。所有标记须为零，语言区域数据须符合大小要求，不允许其他格式。锁内前后与释放锁后再核验序号和所有者。严禁仅按进程名、窗口名、格式数量或最新序号猜测成功。

## 拒绝和恢复边界

1. [枚举格式](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-enumclipboardformats)包含系统可合成的格式。仅接受空列表或以下格式的组合。文本组需要 CF_UNICODETEXT、CF_TEXT、CF_OEMTEXT、CF_LOCALE 完整存在。已知注册格式限 HTML Format、Rich Text Format、PNG、CanIncludeInClipboardHistory、CanUploadToCloudClipboard、ExcludeClipboardContentFromMonitorProcessing 及 Clipboard Viewer Ignore。皆须是可锁定的非空 HGLOBAL，总量不超过 32 MiB。未识别注册格式、文件、位图及其合成组、GDI、私有句柄和所有者显示格式一律拒绝。
2. 只读原始字节，保留格式枚举次序及 [GlobalSize](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-globalsize) 返回的全部字节。先分配 GMEM_MOVEABLE 副本，逐个核验，再重新读取原始列表并复核。副本仅在内存中使用，结束即清零并释放自有缓冲。延迟呈现可能唤起原提供方，若读取不稳定、尺寸不符或[序号](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getclipboardsequencenumber)发生变化则拒绝。
3. 在写入前、等待中、收到生产回执后及恢复持锁后复核序号和[所有者](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getclipboardowner)。不明变化永久撤销资格。恢复只清空一次，将已验证的内存块按原次序交给 [SetClipboardData](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setclipboarddata)，先在锁内校验，再重新打开核对格式和所有字节。新内容已出现时绝不补写。
4. `Unchanged` 表示没有取得写入回执且基线未变。`PreservedNewClipboard` 表示观察到其他状态或无法证明归属，未清空该状态。`Failed` 表示无法取得恢复锁、还原或验证失败，当前状态不确定。`Restored` 仅证明本次核验时格式顺序和字节一致。
5. Windows 剪贴板没有事务回滚。内存预检不能保证未来系统调用成功。原窗口所有权、序号、延迟提供方式、历史事件和云同步状态无法还原。系统或第三方监听器仍可能观察到恢复事件，详见[剪贴板格式和历史控制](https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats)。应用不会持久化备份。异常终止、系统资源耗尽、旧持有者长时间阻塞或恢复期间系统拒绝设置数据都可能导致无法完成还原。不要在已开始写入或恢复时强行结束进程。
