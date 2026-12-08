using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using TuneBar.Core.Utilities;

namespace TuneBar.App;

internal static class PlayerWindowLauncher
{
    private static readonly Dictionary<string, (string[] Processes, string[] Names)> Players = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QQMusic"] = (["QQMusic"], ["QQ音乐", "QQ 音乐"]),
        ["Netease"] = (["cloudmusic", "NeteaseCloudMusic"], ["网易云音乐", "網易雲音樂", "NetEase Cloud Music"]),
        ["Kugou"] = (["KuGou", "KuGouMusic"], ["酷狗音乐", "酷狗音樂", "KuGou Music"]),
        ["Spotify"] = (["Spotify"], ["Spotify"]),
        ["AppleMusic"] = (["AppleMusic"], ["Apple Music", "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App"]),
        ["SodaMusic"] = (["SodaMusic"], ["汽水音乐", "汽水音樂", "Soda Music"]),
        ["Foobar2000"] = (["foobar2000"], ["foobar2000"])
    };

    internal static bool TryOpen(string source, string? sessionId, string displayName)
    {
        Players.TryGetValue(source, out var known);
        var processNames = (known.Processes ?? [])
            .Concat(new[] { sessionId, source }.Select(ProcessExecutablePathResolver.GetProcessNameCandidate).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string? runningPath = null;
        var foundWindow = false;
        using var currentProcess = Process.GetCurrentProcess();
        var currentSession = currentProcess.SessionId;
        foreach (var name in processNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != currentSession) continue;
                        if (process.MainWindowHandle is { } window && window != IntPtr.Zero)
                        {
                            foundWindow = true;
                            if (IsIconic(window)) _ = ShowWindowAsync(window, 9 /* SW_RESTORE */);
                            if (SetForegroundWindow(window)) return true;
                        }
                        runningPath ??= ProcessExecutablePathResolver.TryResolveByProcessId(process.Id);
                    }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                }
            }
        }

        var catalog = AppsFolderCatalog.Load();
        var registered = new[] { sessionId, source, displayName }.Concat(known.Names ?? [])
            .Select(catalog.TryResolveUserModelId).OfType<string>().FirstOrDefault();
        if (registered is not null)
        {
            // Desktop shortcuts can use the executable path as the AppsFolder identifier.
            if (IsExecutable(registered))
            {
                if (!foundWindow && TryStart(registered, Path.GetDirectoryName(registered))) return true;
            }
            else if (TryStart(PlayerIconResolver.ToShellItemPath(registered))) return true;
        }
        if (foundWindow) return false;

        var executable = runningPath ?? processNames.Select(ReadRegisteredExecutable).OfType<string>().FirstOrDefault();
        return IsExecutable(executable) && TryStart(executable!, Path.GetDirectoryName(executable));
    }

    private static string? ReadRegisteredExecutable(string processName)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{processName}.exe");
            if (key?.GetValue(null) is string path && IsExecutable(path.Trim('"'))) return path.Trim('"');
        }
        return null;
    }

    private static bool IsExecutable(string? path) => path is not null && Path.IsPathFullyQualified(path) &&
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    private static bool TryStart(string target, string? directory = null)
    {
        try
        {
            using var launched = Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true,
                WorkingDirectory = directory ?? string.Empty
            });
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            Log.Diagnostic("CONTROL_PANEL", $"Player launch failed: {exception.GetType().Name} 0x{exception.HResult:X8}");
            return false;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
