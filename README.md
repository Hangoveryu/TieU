# 贴友 TieU

**在原输入框找回刚刚复制的内容。** 贴友是 Windows 本地剪贴板管理器。按 `Alt+C` 在鼠标指针附近打开面板，键入几个字，按 `Enter` 使用选中记录。固定面板后可连续贴回同一位置。无法确认目标时会保留复制结果，避免向不确定的窗口发送按键。

[下载 Windows 安装包 · 2.0.4](https://github.com/Hangoveryu/TieU/releases/download/v2.0.4/tieu-setup-2.0.4-x64.exe) · [便携版 ZIP](https://github.com/Hangoveryu/TieU/releases/download/v2.0.4/tieu-portable-2.0.4-x64.zip) · [SHA-256 校验文件](https://github.com/Hangoveryu/TieU/releases/download/v2.0.4/SHA256SUMS.txt)

**2.0.4 修复了两种聊天图片漏记。** 复制的图片同时带有文件列表或空文字时，贴友现在能记录其中的 PNG 或位图。应用只提供文件列表时，贴友不会按路径打开文件。升级后请重新复制图片。

[使用手册](docs/用户使用手册.md) · [图解 PDF](docs/用户使用手册.pdf) · [更新说明](docs/版本更新.md) · [2.0.4 验证与限制](docs/2.0.4聊天图片采集验证.md) · [性能对照](docs/新旧性能对比.md)

<img src="docs/screens/list.png" width="350" alt="浅色面板中的置顶内容、截图与最近文字"> <img src="docs/screens/night.png" width="350" alt="深色面板，选中一幅截图">

## 每天用到的操作

| 要做的事 | 操作 |
|---|---|
| 切换到 Win+V | 设置 → 常规 → 用 Win+V 唤起贴友。开启后暂停原键，关闭时恢复。退出贴友后 Win+V 回归系统，Windows 历史与同步设置不变 |
| 找回刚才的文字 | 唤起后直接打字。用方向键选择，按 Enter 回贴，Ctrl+C 仅复制 |
| 确认粘贴位置 | 底栏显示「粘贴到窗口」时，由原应用决定接收位置。需要严格核对原输入框时，可在「设置 → 常规」关闭「兼容粘贴到原窗口」 |
| 取列表前九条 | 按住 Alt，按主键盘 1 到 9，松开 Alt 执行 |
| 临时改写或查看大图 | F2 打开预览，Ctrl+Enter 使用编辑结果。图片可缩放或另存 PNG |
| 拼接多段内容 | Ctrl+单击或 Ctrl+M 依次选择，Enter 预览，Ctrl+Enter 使用 |
| 保留常用内容 | Ctrl+P 切换置顶。删除一条后 6 秒内可按 Ctrl+Z |
| 暂停记录 | 顶栏暂停按钮或托盘菜单。Ctrl+, 打开设置可排除特定程序 |

历史默认保留 5 天，置顶不参与自动清理。记录和独立备份使用本地明文。过滤无法识别所有敏感内容。复制秘密之前请暂停，导出或分享目录前请检查是否含有个人资料。

## 安装和迁移

适用于 Windows 10 / 11 x64，依赖 .NET Framework 4.8。先从托盘退出旧版。在 [GitHub Releases](https://github.com/Hangoveryu/TieU/releases/tag/v2.0.4) 下载并运行安装程序，或将便携版 ZIP 完整解压到本地可写目录，保留 `portable.flag` 并运行 `TieU.exe`。便携版不提供登录启动。发行文件未签名，可用同页的 SHA256SUMS.txt 核对下载是否完整。

无需旧记录可直接使用。若要导入 1.0.2 历史，请先退出旧版并备份整个 `%APPDATA%\history-clipboard`。两代程序使用不同安装位置。在「设置 → 数据 → 导入旧版或备份」选择 `clipboard.db`，同时保留旁边的原图目录。详见[迁移与回退](docs/用户使用手册.md#升级备份与回退)。不要同时启动两代程序。新版卸载保留本地数据。

## 源码和验证

在 Windows x64 项目根目录用 PowerShell 7.4 或更高版本构建。初次还原需要网络或预置的可信缓存。成品不依赖开发工具。

```powershell
pwsh -NoProfile -File scripts/build.ps1 -Package
pwsh -NoProfile -File scripts/verify-release.ps1
```

静态验包需要 Python。安装器尚未进行发行者签名。详见[构建与验证](docs/构建与验证.md)、[目录结构](docs/目录结构.md)、[技术规范](docs/技术规范.md)和[技术选型](docs/技术路线评估.md)。

- [需求](docs/需求规格.md) · [设计](docs/设计规范.md) · [计划](docs/执行计划.md) · [开发记录](devlog/2026-12-18.md)
- [1.0.2 历史源码](https://github.com/Hangoveryu/TieU/tree/d6cae31) · [许可证](LICENSE) · [第三方声明](installer/ThirdPartyNotices.txt)
