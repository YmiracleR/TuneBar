using Microsoft.Win32;

namespace TuneBar.App;

internal static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "TuneBar";
    private static readonly string[] LegacyAppNames = ["BarTune", "TaskbarLyrics"];

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key is not null && (HasStartupEntry(key, AppName) ||
            LegacyAppNames.Any(name => HasStartupEntry(key, name)));
    }

    private static bool HasStartupEntry(RegistryKey key, string name) =>
        key.GetValue(name) is string value && value.Contains($"{name}.exe", StringComparison.OrdinalIgnoreCase);

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (key is null)
        {
            return;
        }

        if (enabled)
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return;
            key.SetValue(AppName, $"\"{exePath}\"");
        }
        else
        {
            key.DeleteValue(AppName, throwOnMissingValue: false);
        }

        foreach (var name in LegacyAppNames)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
    }
}
