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

## 3. Git 分支与协作分工（非常重要）

1. **明确分工（Zcode 研发 vs Antigravity 合并与测试）**：
   - **Zcode（研发侧）**：负责在 `dev` 分支上完成功能升级、UI/动画改进与 Bug 修复，完成基础自检（编译 0 警告 0 错误、JS 语法无误）后提交并推送到 `origin/dev`。**请勿自行将 `dev` 合并到 `main`，请勿切换或推送 `main`，也请勿自行打发布标签（tag）。**
   - **Antigravity（集成、测试与发布侧）**：全权负责审查 `origin/dev` 的代码变更、将 `dev` 合并到 `main`、执行 Release 构建与隔离冒烟测试（核验错误日志为 0、常驻内存与 0 常驻 WebView2 进程），验收通过后由 Antigravity 推送 `origin/main` 并打版本标签。
2. **分支角色**：
   - `main`：稳定发布分支，由 **Antigravity** 独占合入与发布权限，**严禁在开发会话中直接向 `main` 提交或推送**。
   - `dev`：日常开发与升级分支，所有代码改动均在 `dev` 分支上进行（每次开始新任务前先执行 `git fetch origin` 并拉齐最新状态，确保与 `origin/main` 同步）。
3. **开发闭环流程**：
   - 小步高频提交，提交信息遵循清晰前缀：`feat:`、`ui:`、`fix:`、`refactor:`、`docs:`。
   - 推送 `git push origin dev` 后，在回复中简要说明本轮改动点与涉及文件，方便用户交给 **Antigravity** 进行代码审查、测试和合入 `main`。
4. **禁止提交的文件**：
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
