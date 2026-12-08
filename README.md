# TuneBar

**TuneBar** 是一款专为 **Windows 11** 打造的轻量级任务栏歌词与音乐控制工具，采用纯原生 WPF 渲染，常驻内存约 30 MB，日常使用零 WebView2 进程常驻。

## 核心特性

- **纯原生任务栏歌词**：支持双行/单行歌词、外语翻译、逐字扫描高亮、多显示器同步显示与智能防遮挡。
- **旋转黑胶封面 & 原生避让动画**：模拟 Windows 11 原生应用切换/关闭时的丝滑左移动画与入场/退场动效。
- **统一深色音乐控制面板**：点击任务栏封面或歌词即可呼出，支持切歌、播放/暂停、循环模式切换、进度条拖动（视播放器 SMTC 支持情况）、扬声器/耳机输出设备一键切换，以及单应用独立的悬浮音量调节（支持滚轮调节与点击静音）。
- **多播放器支持**：支持 QQ 音乐、网易云音乐、酷狗音乐、Spotify、Apple Music、汽水音乐、foobar2000、浏览器媒体会话及自定义播放器优先级排序。
- **便捷系统托盘**：左键单击托盘图标直达设置页，右键快速切换显示/隐藏、翻译、逐字高亮与声音输出设备。

## 构建说明

环境要求：Windows 11 + [.NET 10 SDK](https://dotnet.microsoft.com/)。

```powershell
dotnet build TuneBar.App/TuneBar.App.csproj -c Release
```

构建产物位于 `TuneBar.App/bin/Release/net10.0-windows10.0.22621.0/TuneBar.exe`。

## 本地打包

在仓库根目录运行以下命令生成 Windows x64 自包含 ZIP，解压后运行 `TuneBar.exe`。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish-release.ps1 -Version 1.0.7
```

打包完成后，`publish` 目录会包含 `TuneBar-1.0.7.zip` 和同名的解压目录，脚本会输出 ZIP 的 SHA-256 并将项目版本同步为指定版本。覆盖同版本的产物时加 `-Force`。

本地试用时加 `-StartApp`，脚本会先退出当前 Windows 会话中的 TuneBar，打包完成后启动新生成的便携版。

需要 Windows 安装包时加 `-Installer`，并安装 Inno Setup 7。若编译器不在默认位置，可用 `-InnoSetupCompiler` 指定 `ISCC.exe` 的完整路径。安装包输出为 `publish/TuneBar-1.0.7-Setup.exe`。设置窗口需要 WebView2 Runtime。

## 开源许可与源码沿革

本项目基于 [MIT License](LICENSE) 开源。

- 核心歌词与任务栏框架基于 [ANYNC/TaskbarLyrics](https://github.com/ANYNC/TaskbarLyrics) 深度定制与精简重构。
- 音频输出设备快速切换功能参考了 [af-desktop/AF-Media-Bar](https://github.com/af-desktop/AF-Media-Bar) 的实现思路。

当前实现及已替换部分见[源码来源核查](docs/source-provenance.md)。
