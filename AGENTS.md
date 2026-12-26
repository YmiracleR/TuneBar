# AGENTS.md — TuneBar 项目架构与开发指南

本文档记录 **TuneBar** 的开发、验证、发布和分支约定。

---

## 开工前的 Git 分支约定

每次开始开发前，先查看当前分支和工作区状态，按下列约定选择分支，并在开工说明中写明所用分支。

- **UI 美化或功能变更**：布局、动效和交互的调整，以及功能的增加、删除或改动，都从 `main` 新建独立分支，例如 `ui/player-layout` 或 `feat/playback-control`。在该分支开发、验证并打包，先把可直接运行的 `TuneBar.exe` 路径、完整便携 ZIP、分支名和验证结果交给用户，由用户自行启动体验。根据反馈在同一分支修正并重新交付。只有用户明确确认验收通过、可以合并后，才将用户验收的改动合并回 `main`。
- **纯 Bug 修复**：恢复现有功能或界面的预期行为时，直接在 `main` 上修改和验证。待验收功能自身的 Bug 随该功能在原分支修复。
- **混合改动**：同一任务既修 Bug 又调整设计或功能时，按 UI 或功能变更流程走独立分支。
- **已有未提交改动**：切换分支前先检查工作区，保留现有改动。需要同时处理 `main` 上的 Bug 和待验收功能时，用独立工作树隔离两份改动。

---

## 1. 项目概况

- TuneBar 面向 Windows 11 x64，使用 .NET 10 和 WPF。解决方案为 `TuneBar.sln`，主分支为 `main`，当前远端为 `https://github.com/YmiracleR/TuneBar`。
- 任务栏歌词条支持旋转封面、单双行、翻译、逐字高亮、无播放自动隐藏和多屏镜像。组件会避让任务栏图标，并随任务栏布局更新平滑移动。
- 播放控制面板支持按配置点击或悬停封面和歌词呼出。面板、声音输出菜单和音量弹层共享配色。播放进度和循环模式的控制能力由播放器会话提供。
- 设置页支持简体中文、英文和繁体中文。播放源列表按窗口宽度调整列数，小窗口和长列表通过页面滚动访问。

---

## 2. 架构与兼容约定

- 任务栏歌词条、多屏镜像、播放控制面板和托盘菜单保持原生 WPF。WebView2 由 `SettingsWindow` 按需初始化，随窗口关闭释放。常驻私有内存以 40 MB 为目标，性能验收以本次测量为准。
- 桌面悬浮歌词、频谱、上游自动更新器、首次使用引导、全局快捷键、单曲偏移界面、SMTC 监视及歌词诊断页面、本地歌词和封面扫描、悬浮切歌胶囊和任务栏锚点滑块属于已移除功能。恢复这些功能需用户明确提出。
- 保持应用程序集名 `TuneBar`、根命名空间 `TuneBar.App` 与 `Text.cs` 的嵌入资源路径一致。UI 文案在 `TuneBar.App/text.yaml` 中同步维护 `Zh-CN`、`EN`、`Zh-Hant`。
- 现有设置优先读取 `%APPDATA%\TuneBar\settings.json`。首次迁移优先复制 BarTune 设置，其次查找 TaskbarLyrics 设置。已有歌词数据库沿用历史路径，新建数据库使用 `%APPDATA%\TuneBar\database`。
- 与 BarTune 共用单实例锁和激活管道，以协调改名前后的版本。启动项和安装升级逻辑继续识别旧名字，相关入口位于 `SingleInstanceService.cs`、`StartupService.cs` 和 `installer/TuneBar.iss`。

---

## 3. 核心文件地图

| 模块 | 关键文件 |
| :--- | :--- |
| 应用入口与生命周期 | `TuneBar.App/Program.cs`、`App.xaml.cs`、`AppCompositionRoot.cs` |
| 任务栏歌词视图 | `TuneBar.App/NativeTaskbarLyricsView.xaml` / `.cs` |
| 任务栏锚定与避让动画 | `TuneBar.App/EmbeddedTaskbarAnchor.cs`、`EmbeddedTaskbarPosition.cs`、`TaskbarOccupiedSpaceProvider.cs`、`TaskbarPlacementService.cs`、`TaskbarGlide.cs` |
| 主窗口与多屏镜像 | `TuneBar.App/MainWindow.xaml(.cs)`、`LyricsMirrorWindow.xaml(.cs)`、`LyricsWindowHost.cs` |
| 播放控制面板与封面 | `TuneBar.App/LyricsControlPanelWindow.xaml(.cs)`、`LyricsControlPanelPlacement.cs`、`PanelImageSource.cs` |
| 音频输出与单应用音量 | `TuneBar.App/AudioOutputDeviceService.cs`、`AppAudioVolumeService.cs` |
| SMTC 媒体会话 | `TuneBar.App/SmtcMusicSessionProvider.cs`、`MediaPlaybackController.cs` |
| 系统托盘与菜单 | `TuneBar.App/TrayService.cs`、`TrayMenuWindow.xaml(.cs)` |
| 设置页与多语言 | `TuneBar.App/SettingsWindow.xaml(.cs)`、`Web/Settings/`、`text.yaml` |
| 品牌图标资源 | `TuneBar.App/Assets/AppIcon/TuneBar.ico`、`Web/Settings/tunebar-icon.png` |
| 歌词检索与同步核心 | `TuneBar.Core/` |
| 本地发布与安装器 | `scripts/publish-release.ps1`、`scripts/restart-app.ps1`、`installer/TuneBar.iss` |

---

## 4. 实现约定

- 进度条仅在当前 SMTC 会话上报 `IsPlaybackPositionEnabled == true` 时开放拖动。循环模式同样由会话的控制标志决定。播放器更新后以当前会话的上报和实机行为为准。
- 单应用音量优先匹配完整进程名和已知别名。保留特定长标识的前缀匹配，以及缺少进程名时对会话路径中的完整可执行文件名进行匹配。测试时确认 QQ 音乐与 QQ 的音频会话能各自识别。输出设备图标根据端点类型和设备名称判定。
- Explorer 可能先报告任务栏的最终布局，再报告动画的中间位置。保留 Shell 事件时钟、关闭时的左移防回弹逻辑和动画中途更新目标位置的能力，并遵守 Windows 的动画开关。具体时序以 `TaskbarGlide.cs` 和 `EmbeddedTaskbarAnchor.cs` 为准。
- 任务栏与播放控制面板共享 `PanelImageSource`。JPEG 遇到读取异常时会尝试忽略颜色配置重新解码。

---

## 5. 构建与验证

按改动范围选择检查。源码改动先运行 Release 构建，改动设置页脚本时检查语法。

```powershell
dotnet build TuneBar.App/TuneBar.App.csproj -c Release
node --check TuneBar.App/Web/Settings/settings.js
```

- `scripts/verify.ps1` 提供定向、按项目和全量验证，日志保存于 `tmp/verify-logs/`。运行 .NET 验证前先恢复相应项目的依赖。Web 测试使用 Vitest。
- 可用 `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify.ps1 -Tier Targeted -Area Web -Filter tests/web/playback-panel-settings.test.js` 运行当前播放面板的网页测试。
- 部分遗留测试与 WebView2 布局探针仍依赖已经移除的界面，例如浮窗预览和更新提示。交付时报告实际跑过的测试及阻塞原因。设置页改动优先用真实 WebView2 检查，测试窗口使用隔离配置。
- 桌面冒烟检查关注启动是否稳定、任务栏歌词与托盘是否正常、打开及关闭设置时的 WebView2 生命周期。日志在运行程序所在目录的 `Logs/`。需要隔离真实启动时，使用独立 Windows 用户或隔离环境，避免测试写入日常用户的配置和开机启动项。

---

## 6. 打包与回滚

- 使用 `scripts/publish-release.ps1 -Version <版本号>` 生成 `publish/TuneBar-<版本号>/` 和同名 ZIP。需要安装包时加 `-Installer`。覆盖同版本产物用 `-Force`。
- UI 和功能验收包直接从当前功能分支生成。交付时提供打包目录下的 `TuneBar.exe` 路径，并保留同目录内的运行依赖。验收包使用与现有正式产物不冲突的版本号。默认由用户自行启动。仅在用户要求代为启动时使用 `-StartApp`，该选项会退出当前 Windows 会话中的 TuneBar 或旧版 BarTune，打包成功后启动新便携版。
- 正式版本从已提交的源码打包，记录版本号、实际源码提交及对应标签。打包脚本生成本地文件。推送 Git 提交和标签、上传 GitHub Releases 附件是各自独立的步骤。
- 从 **1.0.10** 开始，后续更新每次在新版通过验证后，把被替换的旧正式版便携 ZIP 和已有安装包上传到 `origin` 的 GitHub Releases。已有产物的源码提交无法核实时，在发布说明中注明，备份原始发布包。
- 核对远端附件及其 SHA-256 与本地发布包一致后，删除本地旧版的解压目录、ZIP 和安装包。`publish/` 只保留当前正式版本的发布产物。上传或校验失败时，保留旧包直到备份成功。
- 需要回滚时，从 GitHub Releases 下载对应的历史发布包。视改动范围检查设置和数据库的兼容性。

---

## 7. 开源许可与源码沿革

本项目采用 **MIT License**。「关于」页面介绍 TuneBar。许可与源码沿革在 `LICENSE`、`README.md` 和来源记录中维护。随源码和发布包保留适用的版权及许可声明。仅凭重命名、重排或界面变化不能判定沿用代码已经替换。
