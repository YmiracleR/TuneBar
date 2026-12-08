# TuneBar 源码来源核查

对照的是 2026 年 12 月 4 日的 TaskbarLyrics 提交 `3fea8c117ad6c73df9ec68e30b5393a856abb8cd`，以及本地 AF-Media-Bar 参考副本的提交 `0114d7e`。TaskbarLyrics 的源码按对应路径比对，忽略项目名前缀、行首尾空白和空行。资源按文件内容比对。行相似度用于发现应继续审查的实现。 [TaskbarLyrics 对照提交](https://github.com/ANYNC/TaskbarLyrics/commit/3fea8c117ad6c73df9ec68e30b5393a856abb8cd) · [AF-Media-Bar 参考提交](https://github.com/af-desktop/AF-Media-Bar/commit/0114d7e)

## 已处理

- 重新实现歌词 JSON 缓存。保留现有 JSON 格式、大小写无关的键、首次磁盘命中和后续内存命中的区分。读写和清除在同一锁内更新缓存，磁盘文件经临时文件原子替换。
- 移除已停用的本地歌词扫描、媒体索引、设置诊断服务和上游更新页面的剩余实现。开发用 `TuneBar.Diagnostics` 命令行项目仍在解决方案中。
- 在 AF-Media-Bar 对照中，唯一发现的连续十行以上 C# 或 XAML 匹配位于音频策略 COM 接口的声明。TuneBar 现在只声明默认设备切换所需的方法，通过 COM 槽位保留 Windows 接口兼容。在两份项目的源码资源目录内未发现完全相同的图像或图标文件。 [COM 接口虚表说明](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/qualify-net-types-for-interoperation#define-com-interfaces-in-net)
- 设置「关于」展示 TuneBar 的功能、版本、渲染技术、许可类型和项目链接。根目录的 TaskbarLyrics 版权和完整许可随应用构建及发布。 [TaskbarLyrics 许可](https://github.com/ANYNC/TaskbarLyrics/blob/main/LICENSE) · [AF-Media-Bar 许可](https://github.com/af-desktop/AF-Media-Bar/blob/main/LICENSE)

## 仍沿用的内容

| 区域 | 本轮发现 |
| --- | --- |
| 歌词匹配与解析 | `LyricMatcher.cs` 与对照版本一致。检索协调、在线来源、翻译与逐字歌词处理还有大段共有实现。 |
| 歌词时间轴 | `Services.LyricSyncService.cs` 的去空白行比对相似度约 99%。 |
| Windows 媒体和任务栏 | `SmtcMusicSessionProvider.cs` 约 93%，`TaskbarOccupiedSpaceProvider.cs` 约 88%。 |
| 设置与项目工具 | 设置 HTML、样式、脚本，以及诊断工具、测试、构建脚本和历史文档仍有沿用内容。 |
| 打包资源 | 发现八个播放器图标、默认播放器图标及部分 Lucide 图标与参考仓库文件完全相同。播放器品牌素材和 Lucide 图标应分别核查其授权及来源。 |

按上述文本比对规则，`TuneBar.App` 有 50 个文件一致，`TuneBar.Core` 有 45 个文件一致。计数包含简单接口和配置文件。现有 Git 历史也保留了导入时的内容，因此根目录 [LICENSE](../LICENSE) 继续保留原版权及许可声明。
