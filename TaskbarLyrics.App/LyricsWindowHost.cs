using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TaskbarLyrics.Core.Utilities;
using Windows.UI.ViewManagement;

namespace TaskbarLyrics.App;

internal sealed class LyricsWindowHost : IDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly Action _openSettings;
    private readonly Action _toggleTranslation;
    private Dispatcher? _dispatcher;
    private MainWindow? _window;
    private IAppCompositionRoot? _compositionRoot;
    private readonly Dictionary<string, LyricsMirrorWindow> _mirrorWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _previewGate = new();
    private AppSettings? _pendingPreviewSettings;
    private bool _previewScheduled;
    private AppSettings _currentSettings = new();
    private bool _disposed;
    private volatile bool _isVisible;
    private bool _isLyricsContentVisible = true;
    private int _startupAbandoned;
    private UISettings? _uiSettings;
    private DisplayEnvironmentObserver? _displayObserver;
    private bool _recreatingWindow;
    private bool _recreationQueued;

    public LyricsWindowHost(
        AppSettings initialSettings,
        IAppCompositionRoot compositionRoot,
        Action openSettings,
        Action toggleTranslation)
    {
        _openSettings = openSettings;
        _toggleTranslation = toggleTranslation;
        var settings = initialSettings.Clone();
        _thread = new Thread(() => Run(settings, compositionRoot))
        {
            IsBackground = true,
            Name = "BarTune Lyrics UI"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_ready.Task.Wait(StartupTimeout))
        {
            Interlocked.Exchange(ref _startupAbandoned, 1);
            throw new TimeoutException($"Lyrics window initialization exceeded {StartupTimeout.TotalSeconds:0} seconds.");
        }

        _ready.Task.GetAwaiter().GetResult();
    }

    public bool IsVisible => _isVisible;

    public void Show() => InvokeAsync(() =>
    {
        _isVisible = true;
        if (_window is null)
        {
            _displayObserver?.RequestRefresh();
            return;
        }

        ApplySettingsOnWindowThread(_currentSettings);
        _window.ShowFromHost();
        foreach (var mirrorWindow in _mirrorWindows.Values)
        {
            mirrorWindow.ShowFromHost();
        }
        _window.ReplayPresentationState();
        _isVisible = true;
    });

    public void Hide() => InvokeAsync(() =>
    {
        _isVisible = false;
        TaskObserver.Observe(HidePresentedWindowsAsync(), "lyrics window hide");
    });

    private Task HidePresentedWindowsAsync()
    {
        var windows = _mirrorWindows.Values.ToArray();
        var primary = _window?.HideFromHostAsync() ?? Task.CompletedTask;
        return Task.WhenAll(windows.Select(window => window.HideFromHostAsync()).Append(primary));
    }

    public void ApplySettings(AppSettings settings)
    {
        var snapshot = settings.Clone();
        lock (_previewGate)
        {
            _pendingPreviewSettings = null;
        }
        InvokeAsync(() => ApplySettingsOnWindowThread(snapshot));
    }

    public void PreviewSettings(AppSettings settings)
    {
        var snapshot = settings.Clone();
        lock (_previewGate)
        {
            if (_disposed || _dispatcher is null ||
                _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                return;
            }

            _pendingPreviewSettings = snapshot;
            if (_previewScheduled)
            {
                return;
            }

            _previewScheduled = true;
            _dispatcher.BeginInvoke((Action)ApplyPendingPreviewOnWindowThread, DispatcherPriority.Render);
        }
    }

    private void ApplyPendingPreviewOnWindowThread()
    {
        AppSettings? snapshot;
        lock (_previewGate)
        {
            snapshot = _pendingPreviewSettings;
            _pendingPreviewSettings = null;
            _previewScheduled = false;
        }

        if (snapshot is not null)
        {
            ApplySettingsOnWindowThread(snapshot);
        }
    }

    public void ApplyUiLanguage() => InvokeAsync(() =>
    {
        _window?.ReloadForUiLanguage();
        foreach (var mirror in _mirrorWindows.Values)
        {
            mirror.ReloadForUiLanguage();
        }
    });

    public void Close() => TaskObserver.Observe(CloseAsync(), "lyrics window host shutdown");

    public Task CloseAsync()
    {
        lock (_previewGate)
        {
            if (_disposed) return _stopped.Task;
            _disposed = true;
            _pendingPreviewSettings = null;
        }

        if (_dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false } dispatcher)
            TaskObserver.Observe(dispatcher.InvokeAsync(CloseOnWindowThreadAsync).Task.Unwrap(), "lyrics window close");
        return _stopped.Task;
    }

    private async Task CloseOnWindowThreadAsync()
    {
        try
        {
            _displayObserver?.Dispose();
            _displayObserver = null;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            await HidePresentedWindowsAsync();
            CloseMirrorWindows();
            _window?.CloseFromHost();
        }
        finally
        {
            _dispatcher!.BeginInvokeShutdown(DispatcherPriority.Normal);
        }
    }

    public void Dispose()
    {
        Close();
    }

    private void Run(
        AppSettings initialSettings,
        IAppCompositionRoot compositionRoot)
    {
        try
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(_dispatcher));
            _uiSettings = new UISettings();
            _uiSettings.TextScaleFactorChanged += OnTextScaleFactorChanged;
            _compositionRoot = compositionRoot;
            _displayObserver = new DisplayEnvironmentObserver(RefreshDisplayEnvironment);
            _window = CreateAndWireLyricsWindow();
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            ApplySettingsOnWindowThread(initialSettings);

            if (Volatile.Read(ref _startupAbandoned) != 0)
            {
                Close();
            }
            else _ready.TrySetResult();
            Dispatcher.Run();
        }
        catch (Exception exception)
        {
            Log.Error($"Lyrics window initialization failed: {exception}");
            _ready.TrySetException(exception);
            if (_dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false })
            {
                TaskObserver.Observe(CloseOnWindowThreadAsync(), "lyrics window startup cleanup");
                Dispatcher.Run();
            }
        }
        finally
        {
            _displayObserver?.Dispose();
            _displayObserver = null;
            if (_uiSettings is not null) _uiSettings.TextScaleFactorChanged -= OnTextScaleFactorChanged;
            _uiSettings = null;
            _stopped.TrySetResult();
        }
    }

    private MainWindow CreateAndWireLyricsWindow()
    {
        var window = new MainWindow(_compositionRoot!, _openSettings, _toggleTranslation);
        window.StyleRefreshRequested += OnStyleRefreshRequested;
        window.NativeLyricsUpdated += OnNativeLyricsUpdated;
        window.NativeCoverUpdated += OnNativeCoverUpdated;
        window.ShellWindowChanged += OnShellWindowChanged;
        window.LyricsContentVisibilityChanged += OnLyricsContentVisibilityChanged;
        window.RecreateWindowRequested += OnLyricsWindowRecreateRequested;
        window.IsVisibleChanged += OnLyricsWindowIsVisibleChanged;
        window.Closed += OnLyricsWindowClosed;
        _isLyricsContentVisible = window.IsLyricsContentVisible;
        return window;
    }

    private void UnwireLyricsWindow(MainWindow window)
    {
        window.StyleRefreshRequested -= OnStyleRefreshRequested;
        window.NativeLyricsUpdated -= OnNativeLyricsUpdated;
        window.NativeCoverUpdated -= OnNativeCoverUpdated;
        window.ShellWindowChanged -= OnShellWindowChanged;
        window.LyricsContentVisibilityChanged -= OnLyricsContentVisibilityChanged;
        window.RecreateWindowRequested -= OnLyricsWindowRecreateRequested;
        window.IsVisibleChanged -= OnLyricsWindowIsVisibleChanged;
        window.Closed -= OnLyricsWindowClosed;
    }

    private void OnShellWindowChanged(bool destroyed, double now)
    {
        foreach (var mirror in _mirrorWindows.Values)
        {
            mirror.NotifyShellWindowChanged(destroyed, now);
        }
    }

    private void OnLyricsWindowIsVisibleChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_window?.IsVisible == true) _isVisible = true;
        else if (System.Windows.Application.Current is App { UserWantsLyricsVisible: false }) _isVisible = false;
    }

    private void OnLyricsWindowClosed(object? sender, EventArgs e)
    {
        if (_disposed || sender is not MainWindow window || window != _window) return;
        UnwireLyricsWindow(window);
        _window = null;
        Log.Diagnostic("EMBED", "Lyrics window closed unexpectedly; scheduling display recovery.");
        _displayObserver?.RequestRefresh();
    }

    private void OnLyricsWindowRecreateRequested(object? sender, EventArgs e)
    {
        if (_disposed || _recreationQueued || sender != _window || _dispatcher is null) return;
        _displayObserver?.RequestRefresh();
        _recreationQueued = true;
        TaskObserver.Observe(_dispatcher.InvokeAsync(() =>
        {
            _recreationQueued = false;
            RecreateLyricsWindow();
        }, DispatcherPriority.Normal).Task, "lyrics window recreation");
    }

    private void RecreateLyricsWindow()
    {
        if (_disposed || _recreatingWindow)
        {
            return;
        }

        _recreatingWindow = true;
        try
        {
            var oldWindow = _window;
            if (LyricsDisplayDiagnostics.Enabled)
                Log.Diagnostic("DISPLAY_RECOVERY", $"RecreateBegin OldWindow={oldWindow?.DisplayDiagnosticId} UserVisible={_isVisible}");
            _window = null;
            if (oldWindow is not null)
            {
                UnwireLyricsWindow(oldWindow);
                oldWindow.CloseFromHost();
            }
            if (_disposed) return;
            _window = CreateAndWireLyricsWindow();
            ApplySettingsOnWindowThread(_currentSettings);
            if (_isVisible) _window.ShowFromHost();
            _window.RecordDisplayDiagnostics("RecreateCompleted", capture: true);
        }
        finally { _recreatingWindow = false; }
    }

    private void ApplySettingsOnWindowThread(AppSettings settings)
    {
        if (_disposed) return;
        _currentSettings = settings.Clone();
        _currentSettings.UseFloatingWindow = false;
        _currentSettings.NormalizeDisplaySelection();
        if (_window is null)
        {
            return;
        }

        var displays = DisplayMonitorService.GetDisplays();
        var targets = LyricsDisplayTargetSelector.Select(
            displays,
            _currentSettings.LyricsDisplayMode,
            _currentSettings.SelectedDisplayIds);
        if (targets.Count == 0)
        {
            return;
        }

        var sourceDisplay = targets.FirstOrDefault(display => display.IsPrimary) ?? targets[0];
        var sourceDisplayChanged = !string.Equals(
            _window.DisplayMonitor?.Id,
            sourceDisplay.Id,
            StringComparison.OrdinalIgnoreCase);
        _window.SetDisplayMonitor(sourceDisplay);
        _window.ApplySettings(_currentSettings);
        ReconcileMirrorWindows(targets, sourceDisplay.Id);
        if (sourceDisplayChanged || _isVisible)
        {
            _window.ReplayPresentationState();
        }
    }

    private void ReconcileMirrorWindows(IReadOnlyList<DisplayMonitor> targets, string sourceDisplayId)
    {
        var mirrorDisplays = targets
            .Where(display => !string.Equals(display.Id, sourceDisplayId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(display => display.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var staleId in _mirrorWindows.Keys.Where(id => !mirrorDisplays.ContainsKey(id)).ToList())
        {
            var staleWindow = _mirrorWindows[staleId];
            _mirrorWindows.Remove(staleId);
            _window?.CloseControlPanel();
            staleWindow.Close();
        }

        foreach (var display in mirrorDisplays.Values)
        {
            if (_mirrorWindows.TryGetValue(display.Id, out var existingMirror) && existingMirror.NeedsWindowReplacement)
            {
                _mirrorWindows.Remove(display.Id);
                _window?.CloseControlPanel();
                existingMirror.Close();
            }

            if (!_mirrorWindows.TryGetValue(display.Id, out var mirrorWindow))
            {
                mirrorWindow = new LyricsMirrorWindow(
                    display,
                    (owner, bounds, monitor, setExpanded, area, activation) =>
                        _window?.ToggleControlPanelNear(bounds, monitor, setExpanded, owner, area, activation));
                _mirrorWindows.Add(display.Id, mirrorWindow);
                mirrorWindow.RecreateWindowRequested += OnMirrorWindowRecreateRequested;
                mirrorWindow.Closed += OnMirrorWindowClosed;
            }
            else
            {
                mirrorWindow.SetDisplayMonitor(display);
            }

            mirrorWindow.ApplySettings(_currentSettings);
            mirrorWindow.SetContentVisibility(_isLyricsContentVisible);
            if (_isVisible)
            {
                mirrorWindow.ShowFromHost();
            }
        }
    }

    private void OnStyleRefreshRequested()
    {
        foreach (var mirrorWindow in _mirrorWindows.Values)
        {
            mirrorWindow.RefreshStyle();
        }
    }

    private void OnNativeLyricsUpdated(NativeLyricsFramePayload payload)
    {
        foreach (var mirrorWindow in _mirrorWindows.Values)
        {
            mirrorWindow.ApplyNativeLyrics(payload);
        }
    }

    private void OnNativeCoverUpdated(NativeCoverPayload payload)
    {
        foreach (var mirrorWindow in _mirrorWindows.Values)
        {
            mirrorWindow.ApplyNativeCover(payload);
        }
    }

    private void OnLyricsContentVisibilityChanged(
        object? sender,
        LyricsContentVisibilityChangedEventArgs e)
    {
        _isLyricsContentVisible = e.IsVisible;
        foreach (var mirrorWindow in _mirrorWindows.Values)
        {
            mirrorWindow.SetContentVisibility(e.IsVisible);
        }
    }

    private void RefreshDisplayEnvironment()
    {
        if (_disposed || _recreatingWindow || _recreationQueued) return;
        if (_window is null)
        {
            RecreateLyricsWindow();
            return;
        }
        ApplySettingsOnWindowThread(_currentSettings);
        _window?.QueueDisplayLayoutRefresh();
    }

    private void OnMirrorWindowRecreateRequested(object? sender, EventArgs e) => _displayObserver?.RequestRefresh();

    private void OnMirrorWindowClosed(object? sender, EventArgs e)
    {
        if (sender is not LyricsMirrorWindow mirror) return;
        mirror.RecreateWindowRequested -= OnMirrorWindowRecreateRequested;
        mirror.Closed -= OnMirrorWindowClosed;
        var id = _mirrorWindows.FirstOrDefault(pair => pair.Value == mirror).Key;
        if (id is null) return;
        _mirrorWindows.Remove(id);
        if (!_disposed)
        {
            _window?.CloseControlPanel();
            _displayObserver?.RequestRefresh();
        }
    }

    private void OnTextScaleFactorChanged(UISettings sender, object args) => InvokeAsync(() =>
    {
        _window?.QueueDisplayLayoutRefresh();
        foreach (var mirror in _mirrorWindows.Values)
            mirror.ApplySettings(_currentSettings);
    });

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.Window or UserPreferenceCategory.General)
            InvokeAsync(() => _displayObserver?.RequestRefresh());
    }

    private void CloseMirrorWindows()
    {
        if (_window is not null)
        {
            _window.StyleRefreshRequested -= OnStyleRefreshRequested;
            _window.NativeLyricsUpdated -= OnNativeLyricsUpdated;
            _window.NativeCoverUpdated -= OnNativeCoverUpdated;
            _window.LyricsContentVisibilityChanged -= OnLyricsContentVisibilityChanged;
        }

        foreach (var mirrorWindow in _mirrorWindows.Values)
        {
            mirrorWindow.RecreateWindowRequested -= OnMirrorWindowRecreateRequested;
            mirrorWindow.Closed -= OnMirrorWindowClosed;
            mirrorWindow.Close();
        }

        _mirrorWindows.Clear();
    }

    private void InvokeAsync(Action action)
    {
        if (_disposed || _dispatcher is null)
        {
            return;
        }

        _dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }
}
