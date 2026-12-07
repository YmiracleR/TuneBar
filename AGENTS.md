# AGENTS.md — BarTune 项目架构与开发指南（Codex 接管版）

本文档为 **BarTune** 的正式交接与开发规范。后续本项目的**功能开发、UI/动效优化、Bug 修复、测试验证与 Git 管理**均由 **Codex** 全权负责。

---

## 1. 项目定位与当前基线

- **仓库**：`https://github.com/YmiracleR/BarTune`（主分支 `main`，`.NET 10` + WPF，Windows 11 x64）
- **应用名称与产物**：**BarTune**（`v1.0.0`），Release 产物位于 `TaskbarLyrics.App/bin/Release/net10.0-windows10.0.22621.0/BarTune.exe`
- **当前已达成的核心体验**：
  - **纯原生 WPF 任务栏歌词条**：圆形旋转黑胶专辑封面、高对比度歌词与光晕阴影、逐字扫描高亮、双行/单行切换、无播放自动隐藏、多显示器镜像同步（`LyricsMirrorWindow`）。
  - **Win11 原生任务栏避让与丝滑左移动画**：任务栏应用关闭时拥有与原生应用一致的两阶段缓动与防回弹左移效果，以及全屏应用自动隐藏/恢复。
  - **深色统一音乐控制面板**：点击/悬停封面或歌词呼出（遵循用户配置的触发方式与区域），支持切歌、播放/暂停、循环模式切换、进度条拖动（在 SMTC 支持的播放器上生效）、COM 音频输出设备切换（扬声器/耳机动态图标），以及按应用独立的悬浮音量条（支持滚轮调节与点击静音）。
  - **系统托盘与精简设置页**：托盘左键单击直达设置页，右键弹出 6 项精简菜单；设置页保留 5 个核心页（播放源、歌词、显示与外观、常规、关于），保留中/英/繁三语支持。
  - **超轻量运行指标**：日常运行常驻私有内存约 **34 ~ 36 MB**，新增 `msedgewebview2` 进程为 **0**。

---

## 2. 架构红线（改动时务必守住）

1. **纯原生 WPF 常驻（绝对红线）**：
   - 任务栏歌词条、多屏镜像、深色音乐控制面板、托盘右键菜单必须保持 **纯原生 WPF**。
   - **严禁**在常驻界面引入 WebView2（WebView2 仅限按需打开的 `SettingsWindow`，关闭后即释放）。
   - 常驻私有内存目标控制在 **40 MB 以内**，日常运行新增 `msedgewebview2` 进程数必须为 **0**。
2. **已精简移除的模块（除非用户明确要求，请勿恢复）**：
   - 桌面悬浮窗口模式（Floating Window）、音频频谱动效、上游自动更新器（`TaskbarLyrics.Updater`）、开始使用引导页、全局快捷键、单曲偏移、SMTC 监视器窗口、歌词匹配调试页、本地歌词/封面文件夹扫描、任务栏悬浮切歌胶囊、任务栏水平/垂直锚点百分比滑块。
3. **关键配置与兼容约束**：
   - `TaskbarLyrics.App.csproj` 必须保持 `<AssemblyName>BarTune</AssemblyName>` 与 `<RootNamespace>TaskbarLyrics.App</RootNamespace>`，否则会破坏 `Text.cs` 加载 `TaskbarLyrics.App.text.yaml` / `text.js` 嵌入资源。
   - 新增 UI 文案需在 `TaskbarLyrics.App/text.yaml` 中同步维护 `Zh-CN`、`EN`、`Zh-Hant` 三种语言。
   - 保留多显示器同步镜像（`LyricsMirrorWindow`）能力。
   - 用户配置路径为 `%APPDATA%\BarTune\settings.json`（首次启动兼容自动迁移旧版 `%APPDATA%\TaskbarLyrics\settings.json`）。

---

## 3. 核心文件地图

| 模块 | 关键文件 |
| :--- | :--- |
| 应用入口与生命周期 | `TaskbarLyrics.App/Program.cs`、`App.xaml.cs`、`AppCompositionRoot.cs` |
| 任务栏歌词视图 | `TaskbarLyrics.App/NativeTaskbarLyricsView.xaml` / `.cs` |
| 任务栏锚定与避让动画 | `TaskbarLyrics.App/EmbeddedTaskbarAnchor.cs`、`EmbeddedTaskbarPosition.cs`、`TaskbarOccupiedSpaceProvider.cs`、`TaskbarPlacementService.cs` |
| 主窗口与多屏镜像 | `TaskbarLyrics.App/MainWindow.xaml(.cs)`、`LyricsMirrorWindow.xaml(.cs)`、`LyricsWindowHost.cs` |
| 深色音乐控制面板 | `TaskbarLyrics.App/LyricsControlPanelWindow.xaml(.cs)`、`LyricsControlPanelPlacement.cs` |
| 音频输出与单应用音量 | `TaskbarLyrics.App/AudioOutputDeviceService.cs`、`AppAudioVolumeService.cs` |
| SMTC 媒体会话 | `TaskbarLyrics.App/SmtcMusicSessionProvider.cs`、`MediaPlaybackController.cs` |
| 系统托盘与菜单 | `TaskbarLyrics.App/TrayService.cs`、`TrayMenuWindow.xaml(.cs)` |
| 设置页与多语言 | `TaskbarLyrics.App/SettingsWindow.xaml(.cs)`、`Web/Settings/*`、`text.yaml` |
| 品牌图标资源 | `TaskbarLyrics.App/Assets/AppIcon/BarTune.ico`、`Web/Settings/bartune-icon.png` |
| 歌词检索与同步核心 | `TaskbarLyrics.Core/` |

---

## 4. 已验证的底层技术事实与避坑指南

1. **QQ 音乐桌面端 SMTC 限制**：
   - `QQMusic.exe` 在 Windows SMTC 中上报 `AutoRepeatMode=null`、`IsShuffleActive=null`、`IsRepeatEnabled=False`、`IsPlaybackPositionEnabled=False`、`MaxSeekTime=0`，且即使调用 `TryChangePlaybackPositionAsync` 返回 `True` 也会被客户端忽略。
   - 因此进度条仅在 `IsPlaybackPositionEnabled == true` 时允许拖动（浏览器、Spotify、Apple Music 等正常支持），切勿强行解锁导致拖动后回弹。
2. **WASAPI 单应用音量精确匹配（`AppAudioVolumeService.cs`）**：
   - `IAudioSessionEnumerator` COM GUID 必须为 `E2F5BB11-0570-40CA-ACDD-3AA01277DEE8`（此前 1 位拼写错误曾导致 `E_NOINTERFACE`）。
   - 必须使用**精确进程名匹配**，严禁使用 `Contains` 子串匹配（否则调节 `QQMusic` 音量会误调腾讯 `QQ.exe` 音量）。
3. **扬声器 / 耳机图标动态识别（`AudioOutputDeviceService.cs`）**：
   - 通过 `PKEY_AudioEndpoint_FormFactor` 结合设备名称关键词共同判定 `IsHeadphone`，准确区分扬声器与耳机图标。
4. **Win11 任务栏关闭防回弹左移动画（`EmbeddedTaskbarAnchor.cs` & `MainWindow.xaml.cs`）**：
   - Win11 任务栏关闭其他应用时，XAML 会在 `t=0ms` 先报告最终位置、约 `172ms` 后再报告中间过渡位置；当前已通过 `RegisterShellHookWindow` 零延迟监听 + 两阶段缓动（`115ms` 图标收缩停顿 + `215ms` `Cubic-Out`）+ `650ms` 单调防回弹锁彻底解决左右跳动，修改锚定逻辑时请保留该机制。
5. **遗留测试工程说明**：
   - `TaskbarLyrics.App.Tests/` 中仍保留部分上游时期针对已删除模块（悬浮窗/频谱/更新器）的旧测试文件；新增测试（如 `NativeTaskbarLyricsViewTriggerTests.cs`）正常维护，若需整仓运行 `dotnet test`，可先清理旧测试文件。
6. **本地参考目录**：
   - 仓库上一层目录 `..\_reference\AF-Media-Bar` 仅作为本地参考保留，已在 `.gitignore` 中排除，切勿合入本仓库。

---

## 5. 构建与测试验证标准

每次修改完成后，建议按以下清单完成验证：

```powershell
# 1. Release 编译（要求 0 警告、0 错误）
dotnet build TaskbarLyrics.App/TaskbarLyrics.App.csproj -c Release

# 2. 若修改了设置页 JS，校验语法
node --check TaskbarLyrics.App/Web/Settings/settings.js
```

### 隔离冒烟测试建议
启动前将 `$env:APPDATA` 与 `$env:LOCALAPPDATA` 临时重定向到空目录，启动 `BarTune.exe` 运行 3~5 秒后检查：
1. 进程存活且无崩溃弹窗；
2. 临时目录下无任何 `*error*.log` 错误输出；
3. 常驻私有内存 `< 40 MB`，且新增 `msedgewebview2` 进程数为 `0`。

> 为用户打包可直接测试的可执行文件时，使用 `scripts/publish-release.ps1 -Version <版本号> -StartApp`。脚本会退出当前 Windows 会话中运行的 BarTune，打包成功后启动生成的便携版。

---

## 6. 开源协议与致谢

本项目采用 **MIT License**。请保留 `README.md` 与 `关于` 页面中对上游开源项目 `ANYNC/TaskbarLyrics` 与 `af-desktop/AF-Media-Bar` 的致谢信息。
