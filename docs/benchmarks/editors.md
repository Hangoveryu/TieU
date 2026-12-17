# 浏览器与 Word 编辑区域验证

2026-12-17，Windows 10 22H2 x64，单屏 1920 × 1080、100% 缩放。用真实前台、WinEvent、UI Automation 提供程序和[正式识别与复核代码](../../src/TieU.Input/FocusCoordinator.cs)检查编辑能力、光标与原目标。此实验只答两个问题，能否定位，以及同一窗口里换了输入框能否阻止回贴。[测试边界](../../tests/TieU.Input.Tests/EditorProbe.cs)禁止激活、读取或写入剪贴板、投递消息和按键，固定返回剪贴板序号 1。下文和 [CSV](editors.csv) 中的 `Sent` 表示通过最后一次发送前检查，接收效果另见[记事本实验](notepad.md)和[前台测试](foreground.md)。

## 浏览器

未强制开启无障碍，Chrome 159.0.8154.59 与 Edge 155.0.4283.62 各启动三个独立的临时实例。每个实例在 860 × 760 与 375 × 770 两种视口跑同一组，共 204 次。每次等待页面加载、焦点与颜色过渡完成，检查无横向溢出、脚本及控制台异常。窄视口仍使用 Windows 浏览器。未访问外部网页或已有浏览器配置。测试结束关闭页面、实例、驱动和仅监听 127.0.0.1 的临时服务。

| 场景 | Chrome | Edge | 观察 |
|---|---:|---:|---|
| 可写单行、多行、可编辑段落与空框 | 36/36 | 36/36 | 各 24 次拿到 1 × 21 光标，12 次空框用控件边界 |
| 密码、只读、非编辑组、类终端、按钮 | 30/30 拒绝 | 30/30 拒绝 | 不获得自动发送资格 |
| 切到同页另一编辑器 | 12/12 拒绝 | 12/12 拒绝 | 共用 HWND 也要复查运行时标识 |
| 识别后立刻变只读或密码 | 12/12 拒绝 | 12/12 拒绝 | 变更后不等待颜色动画，立即请求复核 |
| 保持相同编辑器 | 12/12 | 11/12 | 通过的复核中位数 111.05 / 109.29 ms |

六轮中五轮所有断言通过。Edge 第二轮宽视口的首次同框复核返回 `TargetChanged`，耗时 269.48 ms，夹具报告 `missed same`，按失败保留。未证明提供程序在任何网页、更新速度或机器负载下均及时响应。无障碍层和应用状态无法原子同步。

### 从异常到设计选择

- 第一次接入无障碍树时，一度出现 Edge 约 77 ms 未取得证据和 Chrome 首次约 73 ms 才完成。现在提前在桌面根元素初始化 UIA，不采集活动窗口。用 [CacheRequest](https://learn.microsoft.com/en-us/dotnet/framework/ui-automation/caching-in-ui-automation-clients) 在单元素范围批量取属性。第一次结果缺失且仍有预算时只对 Chromium 尝试一次补查。已经返回不可编辑的证据即拒绝。
- 两个浏览器都可能把可编辑段落暴露成 Group。仅在 Chrome 或 Edge、Chromium 根窗口且有可写文本模式及可信光标时接受 Group。通过 [GetSelection](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.textpattern.getselection?view=windowsdesktop-10.0) 验证单个退化范围，用[矩形集合](https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.text.textpatternrange.getboundingrectangles?view=windowsdesktop-10.0)中的唯一小矩形定位。允许空结果。全程不取文本内容、标题或输入值。空框、选区、缩放、文档及嵌套控件可能只获得编辑区域。
- 前置诊断里，改为只读后直接查询，Chrome 在 53.49 ms 仍报告原状态，84.33 ms 才观察到拒绝。Edge 的两次观察为 39.56 与 74.44 ms。这些是离散采样点。增加相隔至少 96 ms 的两次身份复核，任一次不一致就停止，总预算仍为 430 ms。代价是网页编辑框在最后一步多等约十分之一秒。原生 Edit 路径免除此等待。切换到其他程序或剪贴板变化会取消。
- 数据在加入 Word 预热等待调整前记录，浏览器在加载后已等 250 ms。该夹具随后将内部参数从 `--browser-focus` 改为 `--editor-focus`。测试数据保留此前严格模式的原始时序。

## Word

Microsoft Word 16.0.17932.20884，使用独立的[空白文档启动方式](https://support.microsoft.com/en-us/office/lifecycle/command-line-switches-for-microsoft-office-products)。起始页未获编辑资格。空白正文初测时，初始化与首个查询争用同一工作槽，前两次首查都未取得证据。改为在原 92 ms 内等根元素初始化完成，仍禁止在其他编辑器查询之后排队。

| 新观察进程 | 正文识别耗时，ms | 两次同框复核，ms |
|---|---|---|
| 1 | 68.09 / 12.49 / 4.72 | 11.77 / 5.34 |
| 2 | 66.77 / 12.13 / 4.61 | 14.82 / 5.30 |
| 3 | 59.13 / 11.40 / 5.38 | 10.58 / 5.05 |

同一空白 Word 正文，三个新观察进程共 9 次识别、6 次同框复核均通过，自动化类型 Document、光标尺寸 1 × 24。未测试保护视图、批注、表格、企业策略和真实文件，未发送按键。退出测试文档及专用实例。

## 复测

先从仓库根目录构建 Release。浏览器实验使用 Playwright 1.62.1 与本机正式通道，不随产品分发。在独立的可交互桌面上运行，一次只跑一项，切换到无关窗口会停止。`--timing` 仅作前置诊断，跳过双次复核及部分断言，不计验收。`--accessibility` 会改变浏览器启动参数。

```powershell
node tools/input-lab/browser.cjs msedge --strict
node tools/input-lab/browser.cjs chrome --strict
# 先新建空白 Word、保持正文为前台，将变量设为该测试实例 PID
pwsh -NoProfile -File tools/input-lab/probe-word.ps1 -WordProcessId $wordTestPid
```

[浏览器夹具](../../tools/input-lab/browser.cjs)只提供内嵌的单页、阻止外部页面请求，自动关闭服务。每轮输出只含合成控件代号、几何、计时、版本和结果。Word 脚本只允许近期启动的指定进程，输出仅含时序及控件类型等诊断，不读取文档正文。切勿在工作文档中试验。
