using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.App;

public partial class App : System.Windows.Application, IDisposable
{
    private SettingsStore? _settingsStore;
    private TrayService? _trayService;
    private SettingsWindow? _settingsWindow;
    private LyricsWindowHost? _lyricsWindowHost;
    private AppCompositionRoot? _compositionRoot;
    private TaskbarEmbeddingConstraints? _taskbarScaleConstraints;
    private CancellationTokenSource? _activationServerCancellation;
    private int _isDisposed;
    private Stopwatch? _shutdownStopwatch;

    public AppSettings Settings { get; private set; } = new();

    public bool IsExiting { get; private set; }
    public bool UserWantsLyricsVisible { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (!SingleInstanceService.EnsureCurrentInstance())
        {
            Environment.Exit(0);
            return;
        }

        base.OnStartup(e);
        Log.EnsureLogsDirectory();
        Wpf.Ui.Appearance.ApplicationAccentColorManager.ApplySystemAccent();

        // 初始化 SQLite 别名与纯音乐映射库
        TaskbarLyrics.Core.Database.SongSearchMapDbContext.InitializeDatabase();

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var appDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var settingsPath = Path.Combine(appDataRoot, "BarTune", "settings.json");
        var legacySettingsPath = Path.Combine(appDataRoot, "TaskbarLyrics", "settings.json");
        if (!File.Exists(settingsPath) && File.Exists(legacySettingsPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
                File.Copy(legacySettingsPath, settingsPath, overwrite: false);
            }
            catch
            {
            }
        }

        _settingsStore = new SettingsStore(settingsPath);
        Settings = _settingsStore.Load();
        Settings.UseFloatingWindow = false;
        Text.ApplyPreference(Settings.UiLanguage);
        Settings.FontFamily = AppSettings.NormalizeFontFamily(Settings.FontFamily);
        NativeWindowTheme.SetMode(Settings.ToolWindowTheme);
        ApplyStartupForegroundColor(Settings);
        Settings.StartWithWindows = Settings.StartWithWindows || StartupService.IsEnabled();
        StartupService.SetEnabled(Settings.StartWithWindows);

        var startupDisplays = DisplayMonitorService.GetDisplays();
        var startupTargets = LyricsDisplayTargetSelector.Select(
            startupDisplays,
            Settings.LyricsDisplayMode,
            Settings.SelectedDisplayIds);
        var startupConstraints = TaskbarEmbeddingLayoutPolicy.FromDisplays(startupTargets);
        _taskbarScaleConstraints = startupConstraints;
        var migratedPosition = MigrateEmbeddedPosition(Settings, startupTargets);
        if (startupTargets.Count > 0 && NormalizeStartupWindowPresentation(
                Settings,
                startupConstraints,
                out var presentationMessage))
        {
            _settingsStore.Save(Settings);
            Log.Warn(presentationMessage);
        }
        else if (migratedPosition)
        {
            _settingsStore.Save(Settings);
        }

        _compositionRoot = new AppCompositionRoot();
        _lyricsWindowHost = new LyricsWindowHost(
            Settings,
            _compositionRoot,
            () => Dispatcher.BeginInvoke(OpenSettingsWindow),
            ToggleTranslation);

        if (Settings.ShowLyricsOnStartup)
        {
            _lyricsWindowHost.Show();
        }
        UserWantsLyricsVisible = Settings.ShowLyricsOnStartup;

        _trayService = new TrayService(
            ToggleLyricsWindow,
            ToggleTranslation,
            ToggleWordScanning,
            OpenSettingsWindow,
            ExitApplication);
        StartActivationServer();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        ScheduleWorkingSetTrim();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogShutdownStage("OnExit.Begin");
        Dispose();
        base.OnExit(e);
        LogShutdownStage("OnExit.End");
        Log.Diagnostic("SHUTDOWN", $"Stage='Completed' ElapsedMs={_shutdownStopwatch!.ElapsedMilliseconds}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        LogShutdownStage("Dispose.Begin");
        _activationServerCancellation?.Cancel();
        _activationServerCancellation?.Dispose();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _settingsStore?.Save(Settings);
        _lyricsWindowHost?.Dispose();
        _compositionRoot?.Dispose();
        _trayService?.Dispose();
        SingleInstanceService.Release();
        GC.SuppressFinalize(this);
        LogShutdownStage("Dispose.End");
    }

    public bool SaveSettings(AppSettings settings)
    {
        var currentSettings = Settings;
        var nextSettings = settings.Clone();
        nextSettings.UseFloatingWindow = false;
        if (!nextSettings.TaskbarXAnchorPercent.HasValue || !nextSettings.TaskbarYAnchorPercent.HasValue)
        {
            MigrateEmbeddedPosition(nextSettings, LyricsDisplayTargetSelector.Select(
                DisplayMonitorService.GetDisplays(), nextSettings.LyricsDisplayMode, nextSettings.SelectedDisplayIds));
        }

        var uiLanguageChanged = !string.Equals(
            currentSettings.UiLanguage, nextSettings.UiLanguage, StringComparison.Ordinal);
        var changes = AppSettingsChangeSet.Create(currentSettings, nextSettings);
        NativeWindowTheme.SetMode(nextSettings.ToolWindowTheme);
        Settings = nextSettings;
        _taskbarScaleConstraints = GetTaskbarScaleConstraints(nextSettings);
        var saved = _settingsStore?.Save(Settings) ?? false;
        if (uiLanguageChanged)
        {
            ApplyUiLanguageChange();
        }

        if (changes.RequiresLyricsWindowApply)
        {
            _lyricsWindowHost?.ApplySettings(Settings);
            if (_settingsWindow is not null)
            {
                TaskObserver.Observe(
                    _settingsWindow.ApplyExternalSettingsAsync(Settings.Clone()),
                    "settings window state update");
            }
        }

        return saved;
    }

    private void ApplyUiLanguageChange()
    {
        Text.ApplyPreference(Settings.UiLanguage);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _settingsWindow?.ReloadForUiLanguage();
            _lyricsWindowHost?.ApplyUiLanguage();
        }), DispatcherPriority.Background);
    }

    public void PreviewSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _lyricsWindowHost?.PreviewSettings(settings);
    }

    internal static void ApplyStartupForegroundColor(AppSettings settings)
    {
        ForegroundColorPolicy.ApplyStartup(settings, IsSystemUiUsingLightTheme());
    }

    internal static bool NormalizeStartupWindowPresentation(
        AppSettings settings,
        TaskbarEmbeddingConstraints constraints,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.UseFloatingWindow = false;
        var result = TaskbarEmbeddingLayoutPolicy.NormalizeForEmbedding(settings, constraints);
        message = result.Message;
        return result.Changed;
    }

    internal static bool ApplySystemThemeForegroundColor(AppSettings settings)
    {
        return ForegroundColorPolicy.ApplySystemTheme(settings, IsSystemUiUsingLightTheme());
    }

    internal static bool IsApplicationUsingLightTheme()
    {
        return ReadLightThemePreference("AppsUseLightTheme");
    }

    internal static bool IsSystemUiUsingLightTheme()
    {
        return ReadLightThemePreference("SystemUsesLightTheme");
    }

    private static bool ReadLightThemePreference(string valueName)
    {
        const string personalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        using var key = Registry.CurrentUser.OpenSubKey(personalizeKey);
        return key?.GetValue(valueName) is not int value || value != 0;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.Window or UserPreferenceCategory.General)
            QueueTaskbarScaleRefresh();
        if (e.Category is not (UserPreferenceCategory.Color or UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        NativeWindowTheme.RefreshSystemTheme();

        Dispatcher.BeginInvoke(() =>
        {
            if (ApplySystemThemeForegroundColor(Settings))
            {
                _settingsStore?.Save(Settings);
                _lyricsWindowHost?.ApplySettings(Settings);
                if (_settingsWindow is not null)
                {
                    TaskObserver.Observe(
                        _settingsWindow.ApplyExternalSettingsAsync(Settings.Clone()),
                        "settings window state update");
                }
            }
        });
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => QueueTaskbarScaleRefresh();

    private void QueueTaskbarScaleRefresh()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsExiting || Volatile.Read(ref _isDisposed) != 0) return;
            var constraints = GetTaskbarScaleConstraints(Settings);
            var scale = TaskbarEmbeddingLayoutPolicy.ScaleForTaskbarHeightChange(Settings, _taskbarScaleConstraints, constraints);
            _taskbarScaleConstraints = constraints;
            var scaleChanged = Math.Abs(scale - Settings.LyricsLayoutScalePercent) > 0.001;
            if (scaleChanged)
            {
                var adjusted = Settings.Clone();
                adjusted.LyricsLayoutScalePercent = scale;
                if (!SaveSettings(adjusted)) Log.Warn("Taskbar layout scale could not be saved.");
            }
            if (_settingsWindow is not null && !scaleChanged)
            {
                TaskObserver.Observe(_settingsWindow.ApplyExternalSettingsAsync(Settings.Clone()), "taskbar layout bounds update");
            }
        }), DispatcherPriority.ContextIdle);
    }

    private static TaskbarEmbeddingConstraints GetTaskbarScaleConstraints(AppSettings settings) =>
        TaskbarEmbeddingLayoutPolicy.FromDisplays(LyricsDisplayTargetSelector.Select(
            DisplayMonitorService.GetDisplays(), settings.LyricsDisplayMode, settings.SelectedDisplayIds));

    private static bool MigrateEmbeddedPosition(AppSettings settings, IReadOnlyList<DisplayMonitor> targets)
    {
        if (targets.Count == 0 || (settings.TaskbarXAnchorPercent.HasValue && settings.TaskbarYAnchorPercent.HasValue)) return false;
        var display = targets.FirstOrDefault(item => item.IsPrimary) ?? targets[0];
        return EmbeddedTaskbarAnchor.GetEmbeddingBounds(display) is { } bounds &&
            EmbeddedTaskbarPosition.MigrateLegacy(settings, bounds, display.PixelsPerDip);
    }

    private void ToggleLyricsWindow()
    {
        if (_lyricsWindowHost is null)
        {
            return;
        }

        if (_lyricsWindowHost.IsVisible)
        {
            UserWantsLyricsVisible = false;
            _lyricsWindowHost.Hide();
        }
        else
        {
            UserWantsLyricsVisible = true;
            _lyricsWindowHost.Show();
        }
    }

    private void ToggleTranslation()
    {
        if (IsExiting) return;
        var toggled = Settings.Clone();
        toggled.ShowLyricTranslation = !Settings.ShowLyricTranslation;
        SaveSettings(toggled);
    }

    private void ToggleWordScanning()
    {
        if (IsExiting) return;
        var toggled = Settings.Clone();
        toggled.EnableWordScanning = !Settings.EnableWordScanning;
        SaveSettings(toggled);
    }

    public void ShowLyricsWindow()
    {
        if (_lyricsWindowHost is null)
        {
            return;
        }

        UserWantsLyricsVisible = true;
        _lyricsWindowHost.Show();
    }

    public void MarkLyricsHiddenByUser()
    {
        UserWantsLyricsVisible = false;
    }

    public void MarkLyricsVisibleBySystem()
    {
        UserWantsLyricsVisible = true;
    }

    private void OpenSettingsWindow()
    {
        OpenSettingsWindow(pageId: null);
    }

    private void OpenSettingsWindow(string? pageId)
    {
        if (_settingsWindow is { IsVisible: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }

            _settingsWindow.Activate();
            if (!string.IsNullOrWhiteSpace(pageId))
            {
                TaskObserver.Observe(
                    _settingsWindow.NavigateToPageAsync(pageId),
                    "settings navigation");
            }
            return;
        }

        if (_compositionRoot is null)
        {
            return;
        }

        _settingsWindow = new SettingsWindow(
            Settings.Clone(),
            _compositionRoot.ClearLyricCache);
        _settingsWindow.Closed += SettingsWindow_Closed;
        _settingsWindow.Show();
        if (!string.IsNullOrWhiteSpace(pageId))
        {
            TaskObserver.Observe(
                _settingsWindow.NavigateToPageAsync(pageId),
                "settings navigation");
        }
    }

    private void StartActivationServer()
    {
        _activationServerCancellation = new CancellationTokenSource();
        var activationTask = Task.Run(() => SingleInstanceService.ListenForActivationAsync(
            () => Dispatcher.InvokeAsync(OpenSettingsWindow).Task,
            _activationServerCancellation.Token));
        TaskObserver.Observe(activationTask, "single-instance activation listener");
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Closed -= SettingsWindow_Closed;
            _settingsWindow = null;
        }

        ScheduleWorkingSetTrim();
    }

    private static int _trimScheduled;

    internal static void ScheduleWorkingSetTrim()
    {
        if (Interlocked.Exchange(ref _trimScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500).ConfigureAwait(false);
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                using var currentProcess = Process.GetCurrentProcess();
                _ = K32EmptyWorkingSet(currentProcess.Handle);
                _ = SetProcessWorkingSetSize(currentProcess.Handle, new IntPtr(-1), new IntPtr(-1));
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _trimScheduled, 0);
            }
        });
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private void ExitApplication()
    {
        TaskObserver.Observe(ExitApplicationAsync(), "application shutdown");
    }

    private async Task ExitApplicationAsync()
    {
        if (IsExiting)
        {
            return;
        }

        IsExiting = true;
        LogShutdownStage("ExitRequested");
        if (_lyricsWindowHost is not null) await _lyricsWindowHost.CloseAsync();
        Shutdown();
    }

    private void LogShutdownStage(string stage)
    {
        _shutdownStopwatch ??= Stopwatch.StartNew();
        Log.Debug($"[SHUTDOWN] Scope='App' Stage='{stage}' ElapsedMs={_shutdownStopwatch.ElapsedMilliseconds} ThreadId={Environment.CurrentManagedThreadId}");
    }
}
