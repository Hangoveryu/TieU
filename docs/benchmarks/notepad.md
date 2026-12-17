# Windows 10 记事本定向回贴验证

2026-12-17 在 Windows 10 专业版 22H2 x64（19045）、系统记事本 10.0.19041.1、.NET Framework 4.8、SDK 10.0.405、Python 3.13.5 和 pywin32 308 上实测。锁定依赖的 Release 构建为 0 警告、0 错误。

**常规样本 150/150 次完整接收。另 35 次换行探测中有 25 次由接收端转为 CRLF。** 这是独立窗口站中的真实记事本接收验证。实际前台激活、系统热键、生产剪贴板写入器和从面板点击到回贴的整条链路仍需另测。

## 隔离与判定

- [Python 夹具](../../tools/input-lab/notepad.py) 复用 [station.run](../../tools/windows-lab/station.py) 创建随机命名的非交互[窗口站](https://learn.microsoft.com/windows/win32/winstation/window-stations)、合成桌面和[独立 Job](https://learn.microsoft.com/windows/win32/procthread/job-objects)。每次只启动一个全新系统记事本和一个测试发送进程。先挂起子进程，核对映像路径、进程创建时间和 Job 归属，再放行。Job 关闭时销毁私有进程。没有打开或保存文档，不读取标题、不截图、不切换交互桌面、不发键。外层只比较交互站前后的[剪贴板序号](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getclipboardsequencenumber)，10 次前后一致，没有读取或改写交互站剪贴板内容。隔离工具临时状态报告由工具自身回收。
- 仅枚举新进程主线程的窗口，要求单独一个带 WS_VISIBLE 的 Notepad 顶层窗口、唯一直接 Edit 及可选原生状态栏。首次核对空白、未修改和未掩码状态。只把已确认属于新进程的窗口最大化。每条都核对窗口、进程、控件和上次完整接收结果，再在本次私有站发布合成 CF_UNICODETEXT 并读回确认。
- [C# 发送端](../../tests/TieU.Input.Tests/Notepad.cs) 重新验证站名、桌面、Job、PID、TID、程序路径、创建时间、父子关系、可写样式、线程焦点、最大化、私有剪贴板所有者和序号。仅在本站前台为空时调用生产 [WindowsFocusSystem.DirectPaste](../../src/TieU.Input/WindowsFocusSystem.cs)，使用一次 [WM_PASTE](https://learn.microsoft.com/windows/win32/dataxchg/wm-paste)，上限 110 毫秒，不补发。
- 接收核验由独立 Python 进程完成。逐次以 [WM_GETTEXT](https://learn.microsoft.com/windows/win32/winmsg/wm-gettext) 核对完整累计 UTF-16LE 字节和终止符，用 [EM_GETSEL](https://learn.microsoft.com/windows/win32/controls/em-getsel) 验证选区首尾均等于末尾码元索引。每条确认后才发送下一条。常规场景不接受任何换行转换，行尾探测单独分类。

## 常规样本

每轮 30 条连续插入，最后累计 393 个 UTF-16 码元。前 8 条覆盖中英文、全角及半角空格、首尾空白、Tab 与四空格缩进、Windows CRLF、多行及空行、纯空白、组合附加符、辅助平面汉字、表情和 ZWJ 表情。后 22 条使用各不相同的顺序标记。每次核验整个结果，可发现覆盖、截断、漏发、重发和乱序。

| 轮次 | 原样接收 | 首次 ms | P50 ms | P95 ms | 最大 ms |
|---|---:|---:|---:|---:|---:|
| 1 | 30/30 | 1.3541 | 0.2798 | 1.3541 | 1.9069 |
| 2 | 30/30 | 1.3865 | 0.2616 | 1.3865 | 1.9710 |
| 3 | 30/30 | 1.3932 | 0.3375 | 1.3932 | 2.0289 |
| 4 | 30/30 | 1.4516 | 0.2959 | 1.4516 | 2.0980 |
| 5 | 30/30 | 1.9463 | 0.3699 | 1.9463 | 2.3793 |

表中只计 DirectPaste 调用到消息返回，按轮取中位数及第 29 个有序样本作为 P95。剪贴板发布、收件校验、25 毫秒观察等待和应用启动不计入。单独的早期探路轮曾出现 25.1458 毫秒，未列入上述 5 轮固定流程，表中最大值不能当作延迟保证。

## 行尾和光标边界

行尾探测每轮另开新站和空白文档，每条发送前均再次确认私有剪贴板中的字符没有被转换。5 轮的结果相同。

| 输入行尾 | 记事本中读回的行尾 | 原样次数 |
|---|---|---:|
| 单 CRLF、连续两组 CRLF | 保持 CRLF 及行数 | 10/10 |
| 单 LF、单 CR、混合 LF/CR/CRLF、双 LF、双 CR | 每个换行均变为 CRLF，其他字符和行数相符 | 0/25 |

这项行为仅能说明该版本记事本在新建空白文档中的结果。不能据此更改原始记录或一律替换写入内容。

全部 185 次均保持最大化，线程活动窗口和焦点正确，逻辑插入点位于末尾。[EM_LINEFROMCHAR](https://learn.microsoft.com/windows/win32/controls/em-linefromchar) 在常规样本中报告第 0 至 10 行，在行尾探测中报告第 1 至 12 行。消息返回后另等 25 毫秒，[GetGUIThreadInfo](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-getguithreadinfo) 均给出控件范围内的光标矩形，但其物理坐标相对上一条没有移动。不能以此验证面板跟随真实屏幕光标。

非交互桌面祖先不可见。185 次的 `IsWindowVisible` 和生产 `Inspect` 的 NativeEdit 资格均为假，正式自动回贴没有获得授权。测试只验证直接指定已核验控件的传输能力。Windows 11 多标签记事本、真实前台、浏览器和跨屏显示不在本组覆盖范围。

## 从仓库根目录复测

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_HOME = Join-Path $PWD 'out/toolchain/home'
$env:NUGET_PACKAGES = Join-Path $PWD 'out/toolchain/packages'
$sdk = '.\out\toolchain\sdk\dotnet.exe'
$project = '.\tests\TieU.Input.Tests\TieU.Input.Tests.csproj'
& $sdk restore $project --locked-mode
if ($LASTEXITCODE) { throw '还原失败' }
& $sdk build $project --no-restore --disable-build-servers -c Release
if ($LASTEXITCODE) { throw '编译失败' }
foreach ($round in 1..5) {
  python -B -X utf8 .\tools\input-lab\notepad.py
  if ($LASTEXITCODE) { throw '常规接收失败' }
  python -B -X utf8 .\tools\input-lab\notepad.py --line-endings
  if ($LASTEXITCODE) { throw '行尾探测失败' }
}
```

普通模式要求 `PASS private Notepad`。另一个模式的 `COMPLETE EOL probe` 仅说明已完成分类，需同时查看 exact 数量及各项行尾结果。不要直接调用内部 `--private-notepad` 入口。
