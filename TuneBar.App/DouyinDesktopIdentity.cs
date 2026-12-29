namespace TuneBar.App;

internal static class DouyinDesktopIdentity
{
    internal const string SourceId = "Douyin";
    internal const string MediaSessionId = "electron.app.douyin";
    internal const string RegisteredAppId = "com.bytedance.douyin.desktop";
    internal const string ProcessName = "douyin";

    internal static string DisplayName => Text.T("UI_Douyin");

    internal static bool Matches(string? identity) => identity?.Trim() is { } value &&
        (value.Equals(MediaSessionId, StringComparison.OrdinalIgnoreCase) ||
         value.Equals(RegisteredAppId, StringComparison.OrdinalIgnoreCase) ||
         value.Equals(ProcessName, StringComparison.OrdinalIgnoreCase) ||
         value.Equals(ProcessName + ".exe", StringComparison.OrdinalIgnoreCase));
}
