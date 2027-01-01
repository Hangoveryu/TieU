# 贴友 TieU

**在电脑复制，在手机接着用。** 贴友是轻量的 Windows 剪贴板管理器。按 `Alt+C` 在鼠标旁找回文字、链接或图片，按 `Enter` 贴回原窗口。固定面板后可以连续粘贴。只用电脑时无需安装手机端或开启网络同步。

| 设备 | [正式版下载](https://github.com/Hangoveryu/TieU/releases/tag/v2.4.0) | 怎么选 |
|---|---|---|
| Windows 10 / 11 x64 | [安装版 2.4.0](https://github.com/Hangoveryu/TieU/releases/download/v2.4.0/tieu-setup-2.4.0-x64.exe) · 1.82 MiB | 日常使用推荐，支持登录时启动 |
| Windows 10 / 11 x64 | [便携版 2.4.0](https://github.com/Hangoveryu/TieU/releases/download/v2.4.0/tieu-portable-2.4.0-x64.zip) · 2.13 MiB | 完整解压到可写目录，运行 TieU.exe |
| Android 10 及以上 | [安卓版 1.0.0](https://github.com/Hangoveryu/TieU/releases/download/v2.4.0/tieu-android-1.0.0.apk) · 781 KiB | 安装「贴友 TieU」。支持本机使用或配对一台电脑 |

[校验文件 SHA-256](https://github.com/Hangoveryu/TieU/releases/download/v2.4.0/SHA256SUMS.txt) · [五页入门 PDF](https://github.com/Hangoveryu/TieU/releases/download/v2.4.0/TieU-2.4.0-guide-zh-CN.pdf) · [完整手册](docs/用户使用手册.md)（[PDF](docs/用户使用手册.pdf)） · [手机同步](docs/局域网同步.md) · [更新说明](docs/版本更新.md) · [验证与限制](docs/同步发布验收.md)

Windows 安装程序和应用均未签名。安卓 APK 使用贴友独立签名，可[核对证书指纹](scripts/android-cert.sha256)。请只从本仓库的发布页下载。

## 第一次把文字传到另一台设备

1. 电脑和手机连到同一可信局域网。电脑打开贴友，按 `Ctrl+,`，在「同步」里点「生成配对码」。
2. 手机打开贴友，选「扫码配对」，核对电脑地址后确认。首次建议让两端的已有历史选项保持关闭。
3. 电脑复制普通文字，等它出现在手机贴友里，轻点这条记录，再到其他应用粘贴。反过来，手机复制后点「发送剪贴板」，在电脑按 `Alt+C` 选择收到的记录。

传输只在配对设备之间进行，无需账号或云端。仅同步文字和链接，不同步图片、文件、备注或删除操作。已有历史按方向单独选择。文字正文保存在两端本地，处理敏感信息前请在两端分别暂停。

**想直接粘贴？** 手动互传无需 Shizuku。可选择开启[自动更新](docs/局域网同步.md#最后复制的文字优先)。手机后台读取是实验功能，需另行启动并授权 Shizuku。系统省电、锁屏和网络中断可能延迟或停止同步，粘贴前请核对内容。

<img src="docs/screens/2.3.0-notes.png" width="350" alt="浅色模式下的贴友圆角主面板"> <img src="docs/screens/2.3.0-dark.png" width="350" alt="深色模式下的贴友圆角主面板">

[查看六款主题的浅色与深色对照](docs/2.1.0预设主题验证.md#主题对照)

## 每天用到的操作

| 要做的事 | 操作 |
|---|---|
| 切换外观 | 按 Ctrl+, 打开设置，在「常规」向下滚动，单击主题或用方向键切换。「恢复经典」切回晴空蓝 |
| 切换到 Win+V | 设置 → 常规 → 用 Win+V 唤起贴友。开启后暂停原键，关闭时恢复。退出贴友后 Win+V 回归系统，Windows 历史与同步设置不变 |
| 找回刚才的文字 | 唤起后直接打字。用方向键选择，按 Enter 回贴，Ctrl+C 仅复制 |
| 按来源找回 | 点记录下方的来源名筛选，再点取消。滚动后点分类栏右侧的 ↑ 回顶 |
| 给记录起名字 | 选中后按 Ctrl+N，输入备注再按 Enter。文字、链接和图片都能按备注搜索，粘贴时不带备注 |
| 收起置顶 | 在未筛选的「全部」列表点「置顶记录」。下次打开仍收起，搜索和分类不受影响 |
| 临时看图或长文 | 鼠标悬停片刻即可预览，可在常规设置中关闭。右键图片选「贴到桌面」，滚轮缩放、双击关闭 |
| 拖到其他应用 | 直接拖动普通卡片。置顶记录按住 Shift 开始拖，普通拖动仍是排序。只提供文字或图像，目标应用需支持 |
| 让手机扫码 | 右键文字或链接选「生成二维码」，最多 512 个 UTF-8 字节。[查看示例](docs/screens/2.3.0-code.png) |
| 打开网页 | 选中网页链接后右键「打开链接」或按 Ctrl+O。单击仍是回贴 |
| 找回本地图片 | 在桌面或文件夹复制 PNG、JPEG、BMP 或 GIF 后，可从「图片」取回静态快照，即使原图已移走 |
| 只记录截图和剪贴板内的图片 | 在[设置 → 隐私](docs/screens/2.1.2-privacy.png)单独关闭「记录复制的图片文件」。此项默认随图片记录开启，每次最多 10 张，跳过剪切、混合文件和网络路径 |
| 确认粘贴位置 | 底栏显示「粘贴到窗口」时，由原应用决定接收位置。需要严格核对原输入框时，可在「设置 → 常规」关闭「兼容粘贴到原窗口」 |
| 取列表前九条 | 按住 Alt，按主键盘 1 到 9，松开 Alt 执行 |
| 整理文字或查看大图 | F2 打开预览，可去首尾空白、移除空行、合为一行或按行去重。Ctrl+Enter 使用选区或全文。图片可缩放或另存 PNG |
| 拼接多段内容 | Ctrl+单击或 Ctrl+M 依次选择，Enter 预览，可选分隔符和反转顺序。[查看示例](docs/screens/2.2.0-merge.png) |
| 排列常用内容 | Ctrl+P 置顶。直接拖动置顶卡片，也可用右键菜单或 Ctrl+Shift+↑/↓ 调整顺序 |
| 快速删除 | 鼠标中键单击记录，6 秒内可在面板按 Ctrl+Z 撤销 |
| 暂停记录 | 顶栏暂停按钮或托盘菜单。Ctrl+, 打开设置可排除特定程序 |

历史默认保留 5 天，可选 1、3、5、7、15 或 30 天。置顶不参与自动清理。记录和独立备份使用本地明文。过滤无法识别所有敏感内容。复制秘密之前请暂停，导出或分享目录前请检查是否含有个人资料。

## 安装和迁移

适用于 Windows 10 / 11 x64，依赖 .NET Framework 4.8。先从托盘退出旧版。在 [GitHub Releases](https://github.com/Hangoveryu/TieU/releases/tag/v2.4.0) 下载并运行安装程序，或将便携版 ZIP 完整解压到本地可写目录，保留 `portable.flag` 并运行 `TieU.exe`。便携版不提供登录启动。Windows 发行文件未签名，可用同页的 SHA256SUMS.txt 核对下载是否完整。

从 2.x 升级无需手动迁移。回退前先备份，妥善保管备份并在新版移除敏感备注。2.2.1 及更早版本删除记录可能留下明文备注。若选用了超过 5 天的保留期，2.0 或 2.1 会按 5 天自动清理。

无需旧记录可直接使用。若要导入 1.0.2 历史，请先退出旧版并备份整个 `%APPDATA%\history-clipboard`。两代程序使用不同安装位置。在「设置 → 数据 → 导入旧版或备份」选择 `clipboard.db`，同时保留旁边的原图目录。详见[迁移与回退](docs/用户使用手册.md#升级备份与回退)。不要同时启动两代程序。新版卸载保留本地数据。

## 源码和验证

在 Windows x64 项目根目录用 PowerShell 7.4 或更高版本构建。初次还原需要网络或预置的可信缓存。成品不依赖开发工具。

```powershell
pwsh -NoProfile -File scripts/build.ps1 -Package
pwsh -NoProfile -File scripts/verify-release.ps1
```

[Android 构建与许可](mobile/README.md)另见手机目录。静态验包需要 Python。安装器尚未进行发行者签名。详见[构建与验证](docs/构建与验证.md)、[目录结构](docs/目录结构.md)、[技术规范](docs/技术规范.md)和[技术选型](docs/技术路线评估.md)。

- [需求](docs/需求规格.md) · [设计](docs/设计规范.md) · [计划](docs/执行计划.md) · [开发记录](devlog/2027-01-02.md)
- [1.0.2 历史源码](https://github.com/Hangoveryu/TieU/tree/d6cae31) · [许可证](LICENSE) · [第三方声明](installer/ThirdPartyNotices.txt)
