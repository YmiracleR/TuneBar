# AGENTS.md — BarTune 开发与协作规范

本文档面向参与 **BarTune** 后续维护与功能升级的 AI 助手与开发者。开工前请务必阅读并遵守以下架构约束与分支规范。

---

## 1. 项目定位与架构红线

- **应用定位**：Windows 11 轻量级任务栏歌词与音乐控制组件（`.NET 10` + WPF，输出可执行文件为 `BarTune.exe`）。
- **纯原生 WPF 常驻（绝对红线）**：
  - 任务栏歌词条、多屏镜像窗口、深色音乐控制面板、系统托盘右键菜单均采用 **纯原生 WPF** 渲染。
  - **禁止**在常驻任务栏界面或音乐控制面板中引入 WebView2（WebView2 仅允许在按需打开的 `SettingsWindow` 中使用，关闭设置窗后不常驻）。
  - 常驻私有内存目标控制在 **40 MB 以内**，日常运行期间新增 `msedgewebview2` 进程数必须为 **0**。
- **已清理模块（请勿擅自加回）**：
  - 桌面悬浮窗口模式（Floating Window）、音频频谱动效、上游自动更新器（`TaskbarLyrics.Updater`）、开始使用引导页、全局快捷键、单曲偏移、SMTC 监视器窗口、歌词匹配调试页、本地音乐/歌词文件夹扫描、任务栏悬浮切歌胶囊。
- **必须保护的既有体验**：
  - **多显示器镜像**（`LyricsMirrorWindow`）与 **多语言支持**（`text.yaml`：`Zh-CN`、`EN`、`Zh-Hant`；新增文案需同步维护三种语言）。
  - **Win11 原生任务栏避让与丝滑左移动画**：`EmbeddedTaskbarAnchor.cs` 中的两阶段关闭缓动与防回弹锁 + `MainWindow.xaml.cs` 的 `RegisterShellHookWindow` 零延迟监听。
  - **精确的单应用 WASAPI 音量控制**：`AppAudioVolumeService.cs` 必须使用精确进程名匹配（严禁子串模糊匹配导致 `QQMusic` 误调 `QQ` 音量）；`IAudioSessionEnumerator` COM GUID 必须保持 `E2F5BB11-0570-40CA-ACDD-3AA01277DEE8`。
  - **音频输出设备动态图标**：`AudioOutputDeviceService.cs` 依据 `PKEY_AudioEndpoint_FormFactor` 与设备名称动态区分扬声器/耳机图标。
  - **进度条拖动策略**：仅在 SMTC 明确报告 `IsPlaybackPositionEnabled == true` 时允许拖动（已知 QQ 音乐桌面端忽略外部 SMTC Seek，不可强行启用导致拖动后回弹）。
  - **托盘交互**：左键单击托盘图标直接打开设置窗口；右键弹出 6 项精简菜单。
  - **项目配置兼容**：`TaskbarLyrics.App.csproj` 保持 `<AssemblyName>BarTune</AssemblyName>` 与 `<RootNamespace>TaskbarLyrics.App</RootNamespace>`，避免破坏 `text.yaml` / `text.js` 嵌入式资源路径。

---

## 2. 核心文件地图

| 模块 | 关键文件 |
| :--- | :--- |
| 应用入口与生命周期 | `TaskbarLyrics.App/Program.cs`、`App.xaml.cs`、`AppCompositionRoot.cs` |
| 任务栏歌词视图 | `TaskbarLyrics.App/NativeTaskbarLyricsView.xaml` / `.cs` |
| 任务栏锚定与避让动画 | `TaskbarLyrics.App/EmbeddedTaskbarAnchor.cs`、`TaskbarOccupiedSpaceProvider.cs`、`TaskbarPlacementService.cs` |
| 主窗口与多屏镜像 | `TaskbarLyrics.App/MainWindow.xaml(.cs)`、`LyricsMirrorWindow.xaml(.cs)`、`LyricsWindowHost.cs` |
| 深色音乐控制面板 | `TaskbarLyrics.App/LyricsControlPanelWindow.xaml(.cs)`、`LyricsControlPanelPlacement.cs` |
| 音频输出切换与单应用音量 | `TaskbarLyrics.App/AudioOutputDeviceService.cs`、`AppAudioVolumeService.cs` |
| SMTC 媒体会话 | `TaskbarLyrics.App/SmtcMusicSessionProvider.cs`、`MediaPlaybackController.cs` |
| 系统托盘与菜单 | `TaskbarLyrics.App/TrayService.cs`、`TrayMenuWindow.xaml(.cs)` |
| 设置页与多语言 | `TaskbarLyrics.App/SettingsWindow.xaml(.cs)`、`Web/Settings/*`、`text.yaml` |
| 歌词检索与同步核心 | `TaskbarLyrics.Core/` |

---

## 3. Git 分支与协作规范

1. **分支角色**：
   - `main`：稳定发布分支，**严禁直接向 `main` 提交或推送**。
   - `dev`：日常开发与升级分支，所有功能增强、UI/动效改进、Bug 修复均在 `dev` 分支上完成（如需独立试验也可从 `main` 切短周期分支 `feat/*` 或 `fix/*`）。
2. **开发闭环流程**：
   - 开工前先拉取最新远程代码，确保基于最新状态开发：`git fetch origin`，并确认当前在 `dev` 分支。
   - 小步高频提交，提交信息遵循清晰前缀：`feat:`、`ui:`、`fix:`、`refactor:`、`docs:`。
   - 提交并推送至 `origin/dev` 后，交由维护者审查 diff、合入 `main` 并执行 Release 编译与冒烟测试。
3. **禁止提交的文件**：
   - 切勿提交 `bin/`、`obj/`、`_reference/`、临时日志或二进制大文件。

---

## 4. 构建与自检要求

在提交/推送 `dev` 之前，必须完成以下检查：

```powershell
# 1. Release 编译（要求 0 警告、0 错误）
dotnet build TaskbarLyrics.App/TaskbarLyrics.App.csproj -c Release

# 2. 若改动了设置页 JS，校验语法无误
node --check TaskbarLyrics.App/Web/Settings/settings.js
```

如遇 `BarTune.exe` 正在运行导致覆盖锁文件，可先使用 `-o <临时输出目录>` 验证编译通过，并提醒用户退出旧进程后再覆盖运行。
