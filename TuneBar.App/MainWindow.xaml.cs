using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Media = System.Windows.Media;
using System.Windows.Threading;
using TuneBar.Core.Abstractions;
using TuneBar.Core.Models;
using TuneBar.Core.Services;
using TuneBar.Core.Utilities;

namespace TuneBar.App;

public partial class MainWindow : Window, IDisposable
{
    private static readonly TimeSpan ActivePlaybackPollingInterval = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan IdlePlaybackPollingInterval = TimeSpan.FromSeconds(1);

    private readonly IMusicSessionProvider _musicSessionProvider;
    private readonly IMediaPlaybackController _mediaPlaybackController;
    private readonly IPlayerRecognitionController _playerRecognitionController;
    private readonly IAppCompositionRoot _compositionRoot;
    private readonly Action _openSettings;
    private readonly Action _toggleTranslation;
    private readonly DispatcherTimer _timer;
    private LyricAcquisitionKind _previousLyricAcquisition = LyricAcquisitionKind.Unknown;
    private readonly TaskbarPlacementService _taskbarPlacementService = new();
    private readonly EmbeddedTaskbarAnchor _embeddedTaskbarAnchor = new();
    private Media.Color _primaryTextColor = Media.Colors.White;
    private Media.Color _secondaryTextColor = ForegroundColorPolicy.CreateSecondaryColor(Media.Colors.White);
    private Media.Color _translationTextColor = ForegroundColorPolicy.CreateTranslationColor(Media.Colors.White);
    private LyricSyncService _lyricSyncService;
    private string _currentLine = Text.T("UI_TaskbarLyricsStarted");
    private string _nextLine = Text.T("UI_WaitingForLyrics");
    private string _currentTranslation = string.Empty;
    private string _nextTranslation = string.Empty;
    private bool _hasTrackTranslation;
    private double _lastLineProgress;
    private double? _lastWordScanProgress;
    private readonly CoverVisualTransitionState _coverVisualTransition = new();
    private readonly CoverFallbackIconResolver _coverFallbackIconResolver = new();
    private string? _currentCoverDataUri;
    private string _currentCoverFallbackIconDataUri = string.Empty;
    private LyricsControlPanelWindow? _controlPanelWindow;
    private Action<bool>? _setControlPanelOpen;
    private DateTimeOffset _lastControlPanelClosedUtc;
    private bool _isReady;
    private bool _isTimerTickRunning;
    private bool _isCurrentPlaybackPlaying;
    private LyricsPresentationScene _lyricsPresentationScene = LyricsPresentationScene.Message;
    private int _lastCurrentLineIndex = -1;
    private string _lastTrackId = string.Empty;
    private string _lastCoverVisualDiagnosticsKey = string.Empty;
    private AppSettings _currentSettings = new();
    private TrackInfo? _currentTrack;
    private TimeSpan _currentPlaybackPosition;
    private bool _canSeek;
    private string _currentSourceAppUserModelId = string.Empty;
    private string? _selectedQuickSource;
    private int _sourceSelectionVersion;
    private IReadOnlyList<(string Id, PlayerSourceBadge Badge)> _quickSources = [];
    private readonly LyricsContentVisibilityStateMachine _lyricsContentVisibilityState = new();
    private readonly LyricsRegionVisibilityController _regionVisibility;
    private readonly PlaybackSnapshotStabilityGate _playbackSnapshotStabilityGate = new();
    private bool _hasAppliedSettings;
    private bool _isLyricsContentVisible = true;
    private bool _awaitingPlaybackEntryFrame;
    private int _displayLayoutRefreshPending;
    private int _isDisposed;
    private bool _windowRecreationRequested;
    private bool _isClosingFromHost;
    private bool _presentationVisible = true;
    private DisplayMonitor? _displayMonitor;

    internal event Action? StyleRefreshRequested;
    internal event Action<NativeLyricsFramePayload>? NativeLyricsUpdated;
    internal event Action<NativeCoverPayload>? NativeCoverUpdated;
    internal event Action<bool, double>? ShellWindowChanged;
    internal event EventHandler<LyricsContentVisibilityChangedEventArgs>? LyricsContentVisibilityChanged;
    internal event EventHandler? RecreateWindowRequested;

    internal DisplayMonitor? DisplayMonitor => _displayMonitor;

    internal bool IsLyricsContentVisible => _isLyricsContentVisible;
    internal IntPtr LyricsSurfaceHandle => _embeddedTaskbarAnchor.PresentationHandle;

    internal MainWindow(IAppCompositionRoot compositionRoot, Action openSettings, Action toggleTranslation)
    {
        InitializeComponent();
        _displayDiagnostics = new LyricsDisplayDiagnostics(this);
        _embeddedTaskbarAnchor.AttachmentLost += OnEmbeddedAttachmentLost;
        _regionVisibility = new LyricsRegionVisibilityController(Dispatcher,
            (generation, phase) => NativeLyricsView.SetRegionVisibility(
                generation, phase, TaskbarPlacementService.GetTaskbarEdge(_displayMonitor)),
            SetLyricsSurface);
        _embeddedTaskbarAnchor.PositionReadyChanged += OnTaskbarPositionReadyChanged;
        NativeLyricsView.RegionVisibilityCompleted += (generation, visible) => _regionVisibility.Complete(generation, visible);
        NativeLyricsView.ControlPanelTriggered += OnNativeControlPanelTriggered;
        _compositionRoot = compositionRoot;
        _openSettings = openSettings;
        _toggleTranslation = toggleTranslation;
        var musicServices = _compositionRoot.CreateMusicSessionServices();
        _musicSessionProvider = musicServices.SessionProvider;
        _mediaPlaybackController = musicServices.PlaybackController;
        _playerRecognitionController = musicServices.PlayerRecognitionController;
        _lyricSyncService = _compositionRoot.CreateLyricSyncService(new AppSettings());

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = ActivePlaybackPollingInterval
        };

        _timer.Tick += OnTimerTick;

        Loaded += OnLoaded;
        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += OnIsVisibleChanged;
        Closing += OnClosing;
        Closed += OnClosed;
        NativeWindowTheme.ThemeChanged += OnCoverThemeChanged;

        if (System.Windows.Application.Current is App app)
        {
            ApplySettings(app.Settings);
        }
        RecordDisplayDiagnostics("Created");
    }

    public void ApplySettings(AppSettings settings)
    {
        var snapshot = settings.Clone();
        snapshot.UseFloatingWindow = false;
        var changes = AppSettingsChangeSet.Create(_currentSettings, snapshot, !_hasAppliedSettings);
        var panelTriggersChanged = _currentSettings.ControlPanelTriggerMethod != snapshot.ControlPanelTriggerMethod ||
            _currentSettings.ControlPanelTriggerCover != snapshot.ControlPanelTriggerCover ||
            _currentSettings.ControlPanelTriggerLyrics != snapshot.ControlPanelTriggerLyrics;
        _currentSettings = snapshot;
        _hasAppliedSettings = true;
        var animateLyricsTransition = true;

        if (!snapshot.GetEnableControlPanel() || panelTriggersChanged || changes.WindowLayoutChanged || changes.LyricsLayoutChanged)
        {
            CloseControlPanel();
        }

        if (changes.PlayerRecognitionChanged)
        {
            _playerRecognitionController.SetRecognitionOrder(
                snapshot.SourceRecognitionOrder,
                _compositionRoot.GetEnabledPlayerSources(snapshot),
                snapshot.CustomPlayerSources.Select(source => source.SourceAppUserModelId).ToArray());
        }

        var enabledSources = _compositionRoot.GetEnabledPlayerSources(snapshot);
        _quickSources = snapshot.GetQuickPlayerSources()
            .Where(source => enabledSources.Contains(source, StringComparer.OrdinalIgnoreCase))
            .Select(source => (source, PlayerSourceBadgeResolver.Resolve(source, snapshot))).ToArray();
        if (_selectedQuickSource is { } selected && !_quickSources.Any(source => source.Id == selected))
            SelectQuickPlayerSource(null);
        _controlPanelWindow?.ConfigurePlayerSources(_quickSources, _selectedQuickSource);

        if (changes.WindowLayoutChanged || changes.LyricsLayoutChanged)
        {
            Width = AppSettings.ClampEffectiveWindowWidth(
                snapshot.GetWindowWidth(),
                GetTargetTaskbarWidth());
        }

        if (changes.LyricsLayoutChanged)
        {
            ApplyHostLayout(CreateLayoutMetrics(snapshot));
        }

        if (changes.VisualStyleChanged)
        {
            ApplyVisualStyle(snapshot);
        }

        if (changes.LyricSyncServiceChanged)
        {
            RebuildLyricSyncService(snapshot);
        }

        if (changes.SearchStatusDisplayChanged &&
            LyricsFallbackPresentationPolicy.ShouldSkipLyricSearch(snapshot))
        {
            _lyricSyncService.Reset();
            _lastCurrentLineIndex = -1;
        }

        if (changes.AutoHideWhenNoPlaybackChanged || changes.IsInitialApplication)
        {
            var visibilityTransition = _lyricsContentVisibilityState.ApplySettings(
                snapshot.AutoHideWhenNoPlayback && _selectedQuickSource is null,
                DateTimeOffset.UtcNow);
            ApplyLyricsContentVisibility(visibilityTransition);
            if (_lyricsContentVisibilityState.IsConfirmedNoPlayback)
            {
                ApplyNoPlaybackPresentation(visibilityTransition);
                animateLyricsTransition = !visibilityTransition.PresentationChanged;
            }
        }

        if (changes.WindowLayoutChanged || changes.LyricsLayoutChanged)
        {
            AnchorToTaskbar();
        }

        if (changes.VisualStyleChanged || changes.SearchStatusDisplayChanged || changes.LyricsLayoutChanged)
        {
            PushStyleToView(snapshot);
        }

        PushCurrentLyricsToView(animateLyricsTransition);
    }

    internal void SetDisplayMonitor(DisplayMonitor displayMonitor)
    {
        if (!RequiresDisplayReposition(_displayMonitor, displayMonitor))
        {
            return;
        }

        CloseControlPanel();
        _displayMonitor = displayMonitor;
        RecordDisplayDiagnostics("DisplayTargetChanged", capture: true);
        if (!_hasAppliedSettings)
        {
            return;
        }

        Width = AppSettings.ClampEffectiveWindowWidth(
            _currentSettings.GetWindowWidth(),
            GetTargetTaskbarWidth());
        ApplyHostLayout(CreateLayoutMetrics(_currentSettings));
        AnchorToTaskbar();
        PushStyleToView(_currentSettings);
    }

    internal static bool RequiresDisplayReposition(DisplayMonitor? current, DisplayMonitor next) =>
        current is null ||
        !string.Equals(current.Id, next.Id, StringComparison.OrdinalIgnoreCase) ||
        current.Bounds != next.Bounds ||
        current.WorkArea != next.WorkArea ||
        current.PixelsPerDip != next.PixelsPerDip;

    internal void ReplayPresentationState()
    {
        PushStyleToView(_currentSettings);
        PushCurrentLyricsToView();
        PushCoverToView();
    }

    private double GetTargetTaskbarWidth()
    {
        if (_displayMonitor is null)
        {
            return SystemParameters.WorkArea.Width;
        }

        return TaskbarEmbeddingLayoutPolicy.FromDisplay(_displayMonitor).MaxWidth;
    }

    private void ApplyVisualStyle(AppSettings settings)
    {
        LyricsControlPanelInputSurface.Apply(LyricsHitSurface, settings, CreateLayoutMetrics(settings));
        try
        {
            var brush = (Media.Brush?)new Media.BrushConverter().ConvertFromString(ForegroundColorPolicy.GetRenderColor(settings));
            _primaryTextColor = brush is Media.SolidColorBrush solid
                ? solid.Color
                : Media.Colors.White;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
        {
            _primaryTextColor = Media.Colors.White;
        }

        _secondaryTextColor = ForegroundColorPolicy.CreateSecondaryColor(_primaryTextColor);
        _translationTextColor = ForegroundColorPolicy.CreateTranslationColor(_primaryTextColor);
        RootBorder.Background = Media.Brushes.Transparent;
        RootBorder.BorderBrush = Media.Brushes.Transparent;
        RootBorder.BorderThickness = new Thickness(0);
        _controlPanelWindow?.ConfigureMaterial(settings.UseBlackPanelBackground, settings.EmbeddedPanelTintOpacity,
            settings.EmbeddedPanelCornerRadius, settings.EmbeddedPanelBlurAmount);
    }

    private void ApplyHostLayout(LyricsLayoutMetrics metrics)
    {
        Height = Math.Min(metrics.DesiredWindowHeight, _displayMonitor?.Height ?? metrics.DesiredWindowHeight);
        RootBorder.Padding = new Thickness(
            metrics.HostHorizontalPadding,
            metrics.HostVerticalPadding,
            metrics.HostHorizontalPadding,
            metrics.HostVerticalPadding);
        LyricsContentRoot.MinHeight = metrics.MinimumContentHeight;
        CoverHitSurface.Width = metrics.CoverSize;
        CoverHitSurface.Height = metrics.CoverSize;
        var coverOnRight = _currentSettings.CoverPosition == CoverPosition.Right;
        CoverHitSurface.VerticalAlignment = metrics.IsVertical
            ? coverOnRight ? VerticalAlignment.Bottom : VerticalAlignment.Top : VerticalAlignment.Center;
        CoverHitSurface.HorizontalAlignment = metrics.IsVertical ? System.Windows.HorizontalAlignment.Center : coverOnRight
            ? System.Windows.HorizontalAlignment.Right
            : System.Windows.HorizontalAlignment.Left;
        CoverHitSurface.Margin = metrics.IsVertical ? new Thickness(0) : coverOnRight
            ? new Thickness(0, 0, metrics.LayoutHorizontalPadding, 0)
            : new Thickness(metrics.LayoutHorizontalPadding, 0, 0, 0);
        CoverHitSurface.Visibility = _currentSettings.ShowCover ? Visibility.Visible : Visibility.Collapsed;
        LyricsControlPanelInputSurface.Apply(LyricsHitSurface, _currentSettings, metrics);
        LyricsWebHost.Margin = new Thickness(0, 0, 0, -metrics.ViewportDescenderBuffer);
    }

    private void RebuildLyricSyncService(AppSettings settings)
    {
        var nextService = _compositionRoot.CreateLyricSyncService(settings);
        var currentService = _lyricSyncService;
        _lyricSyncService = nextService;
        currentService.Dispose();
    }

    internal Task ExecuteMediaHotkeyAsync(MediaHotkeyAction action, CancellationToken cancellationToken)
    {
        return _mediaPlaybackController.ExecuteAsync(action, cancellationToken);
    }

    internal void ToggleControlPanelNear(Rect triggerBoundsPx, DisplayMonitor targetDisplay, Action<bool> setExpanded, Window? source = null,
        ControlPanelTriggerArea area = ControlPanelTriggerArea.Cover, ControlPanelActivation activation = ControlPanelActivation.Click)
    {
        if ((source is not LyricsMirrorWindow && !_embeddedTaskbarAnchor.IsPositionReady) ||
            !_regionVisibility.IsInteractive || !_currentSettings.CanTriggerControlPanel(area, activation)) return;
        var hover = activation == ControlPanelActivation.Hover;
        if (!hover && _controlPanelWindow is { IsClosing: true }) return;
        if (_controlPanelWindow is { IsClosing: false } currentPanel && (currentPanel.IsVisible || currentPanel.IsOpening))
        {
            if (hover)
            {
                if (_setControlPanelOpen != setExpanded) _setControlPanelOpen?.Invoke(false);
                _setControlPanelOpen = setExpanded;
                _controlPanelWindow.TrackHoverSource(source ?? this, triggerBoundsPx);
                setExpanded(true);
            }
            else CloseControlPanel(animate: true);
            return;
        }

        if (!IsVisible || !_isLyricsContentVisible ||
            DateTimeOffset.UtcNow - _lastControlPanelClosedUtc < TimeSpan.FromMilliseconds(200))
        {
            return;
        }

        var panel = _controlPanelWindow ??= CreateControlPanelWindow();
        _setControlPanelOpen?.Invoke(false);
        _setControlPanelOpen = setExpanded;
        if (hover) panel.TrackHoverSource(source ?? this, triggerBoundsPx);
        panel.Topmost = true;
        panel.ConfigurePlayerSources(_quickSources, _selectedQuickSource);
        UpdatePlaybackPanel(panel);
        var anchorBoundsPx = GetControlPanelAnchor(source ?? this, triggerBoundsPx);
        TaskObserver.Observe(panel.ShowNearAsync(anchorBoundsPx, targetDisplay, _currentSettings.CoverPosition, activate: !hover), "lyrics control panel show");
        setExpanded(true);
    }

    internal Rect GetControlPanelAnchor(Window source, Rect triggerBoundsPx)
    {
        var coverBoundsPx = source is LyricsMirrorWindow mirror
            ? mirror.GetCoverBounds()
            : NativeLyricsView.GetCoverScreenBounds();
        if (coverBoundsPx.IsEmpty)
        {
            coverBoundsPx = NativeWindowInteraction.GetScreenBounds(CoverHitSurface);
        }
        return coverBoundsPx.IsEmpty ? triggerBoundsPx : coverBoundsPx;
    }

    internal void CloseControlPanel(bool animate = false)
    {
        _controlPanelWindow?.HidePanel(immediate: !animate);
    }

    private LyricsControlPanelWindow CreateControlPanelWindow()
    {
        var panel = new LyricsControlPanelWindow(
            action => TaskObserver.Observe(ExecuteMediaHotkeyAsync(action, CancellationToken.None), $"lyrics control panel {action}"),
            position => _mediaPlaybackController.SeekToAsync(position, CancellationToken.None),
            SelectQuickPlayerSource,
            OpenCurrentPlayer);
        panel.Hiding += OnControlPanelHiding;
        panel.Hidden += OnControlPanelHidden;
        panel.ConfigureMaterial(_currentSettings.UseBlackPanelBackground, _currentSettings.EmbeddedPanelTintOpacity,
            _currentSettings.EmbeddedPanelCornerRadius, _currentSettings.EmbeddedPanelBlurAmount);
        return panel;
    }

    private void UpdatePlaybackPanel(LyricsControlPanelWindow panel)
    {
        var badge = ResolvePlaybackSourceBadge();
        panel.UpdateTrack(_currentTrack, _isCurrentPlaybackPlaying, _currentTrack is null ? null : _currentCoverDataUri,
            _currentTrack is null ? badge.IconDataUri : _currentCoverFallbackIconDataUri, _currentSettings.ShowLyricTranslation, badge);
        panel.UpdatePlaybackSource(_currentTrack?.SourceApp, _currentSourceAppUserModelId);
        panel.UpdateTimeline(_currentPlaybackPosition, _currentTrack?.Duration ?? TimeSpan.Zero, _isCurrentPlaybackPlaying, _canSeek);
    }

    private PlayerSourceBadge ResolvePlaybackSourceBadge() =>
        PlayerSourceBadgeResolver.Resolve(_selectedQuickSource ?? _currentTrack?.SourceApp, _currentSettings);

    private void SelectQuickPlayerSource(string? source)
    {
        if (source == _selectedQuickSource || source is not null && !_quickSources.Any(option => option.Id == source)) return;
        _selectedQuickSource = source;
        _playerRecognitionController.SelectSource(source);
        _sourceSelectionVersion++;
        _playbackSnapshotStabilityGate.Reset();
        _currentTrack = null;
        _currentPlaybackPosition = TimeSpan.Zero;
        _canSeek = false;
        _currentSourceAppUserModelId = string.Empty;
        var visibility = _lyricsContentVisibilityState.ApplySettings(
            _currentSettings.AutoHideWhenNoPlayback && source is null, DateTimeOffset.UtcNow);
        ApplyLyricsContentVisibility(visibility);
        ApplyNoPlaybackPresentation(visibility);
        UpdateCover(new PlaybackSnapshot(false, TimeSpan.Zero, null));
        PushCurrentLyricsToView(animateTransition: false, isPlaybackFrame: true);
        if (_controlPanelWindow is { } panel)
        {
            panel.ConfigurePlayerSources(_quickSources, source);
            UpdatePlaybackPanel(panel);
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnTimerTick(this, EventArgs.Empty)));
    }

    private bool OpenCurrentPlayer()
    {
        var source = _selectedQuickSource ?? _currentTrack?.SourceApp;
        if (string.IsNullOrWhiteSpace(source)) return false;
        try
        {
            return PlayerWindowLauncher.TryOpen(source, _currentSourceAppUserModelId,
                PlayerSourceBadgeResolver.Resolve(source, _currentSettings).DisplayName);
        }
        catch (Exception exception)
        {
            Log.Diagnostic("CONTROL_PANEL", $"Unable to open player: {exception.GetType().Name} 0x{exception.HResult:X8}");
            return false;
        }
    }

    private void OnControlPanelHiding(object? sender, EventArgs e)
    {
        _setControlPanelOpen?.Invoke(false);
        _setControlPanelOpen = null;
    }

    private void OnControlPanelHidden(object? sender, EventArgs e)
    {
        OnControlPanelHiding(sender, e);
        _lastControlPanelClosedUtc = DateTimeOffset.UtcNow;
    }

    private void SetPrimaryControlPanelOpen(bool open)
    {
        NativeLyricsView.SetControlPanelOpen(open);
    }

    private void OnNativeControlPanelTriggered(Rect boundsPx, ControlPanelTriggerArea area, ControlPanelActivation activation)
    {
        if (_displayMonitor is null)
        {
            return;
        }

        Log.Diagnostic("CONTROL_PANEL", $"Primary {area}/{activation} trigger received by NativeTaskbarLyricsView");
        ToggleControlPanelNear(boundsPx, _displayMonitor, SetPrimaryControlPanelOpen, this, area, activation);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Volatile.Read(ref _isDisposed) != 0) return;
        AnchorToTaskbar();
        _isReady = true;
        _regionVisibility.OnDocumentReady();
        PushStyleToView(_currentSettings);
        PushCoverToView();
        PushCurrentLyricsToView();
        _timer.Start();
        RecordDisplayDiagnostics("DocumentReady", capture: false);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            TaskbarPlacementService.ApplyToolWindowStyle(source.Handle);
            RegisterShellHook(source.Handle);
            AnchorToTaskbar();
        }
        RecordDisplayDiagnostics("SourceInitialized");
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        RecordDisplayDiagnostics("VisibilityChanged", capture: true);

        if (IsVisible)
        {
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }
            AnchorToTaskbar();
        }
        else
        {
            _embeddedTaskbarAnchor.OnWindowHidden();
            CloseControlPanel();
            if (_timer.IsEnabled)
            {
                _timer.Stop();
            }
        }
    }

    internal void ShowFromHost()
    {
        _presentationVisible = true;
        _regionVisibility.SetVisible(_isLyricsContentVisible);
        if (!IsVisible) Show();
    }

    internal async Task HideFromHostAsync()
    {
        _presentationVisible = false;
        await _regionVisibility.HideAsync();
        if (Volatile.Read(ref _isDisposed) == 0 && !_presentationVisible &&
            _regionVisibility.Phase == LyricsRegionVisibilityPhase.Hidden && IsVisible)
        {
            Hide();
        }
    }

    internal void CloseFromHost()
    {
        _isClosingFromHost = true;
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_isClosingFromHost &&
            System.Windows.Application.Current is App app &&
            !app.IsExiting)
        {
            e.Cancel = true;
            app.MarkLyricsHiddenByUser();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        RecordDisplayDiagnostics("Dispose");
        _displayDiagnostics.Dispose();
        _regionVisibility.Dispose();

        if (_controlPanelWindow is not null)
        {
            _controlPanelWindow.Hidden -= OnControlPanelHidden;
            _controlPanelWindow.Close();
            _controlPanelWindow = null;
        }

        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        NativeWindowTheme.ThemeChanged -= OnCoverThemeChanged;
        Loaded -= OnLoaded;
        SourceInitialized -= OnSourceInitialized;
        Closing -= OnClosing;
        Closed -= OnClosed;
        IsVisibleChanged -= OnIsVisibleChanged;

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            UnregisterShellHook(source.Handle);
            source.RemoveHook(WndProc);
        }

        _isReady = false;
        NativeLyricsView.Dispose();
        _lyricSyncService.Dispose();
        _embeddedTaskbarAnchor.AttachmentLost -= OnEmbeddedAttachmentLost;
        _embeddedTaskbarAnchor.PositionReadyChanged -= OnTaskbarPositionReadyChanged;
        _embeddedTaskbarAnchor.Dispose();
        (_musicSessionProvider as IDisposable)?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnCoverThemeChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _isDisposed) == 0) PushStyleToView(_currentSettings);
        });
    }

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        if (_isTimerTickRunning || Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        _isTimerTickRunning = true;
        try
        {
            EnsureVisibleIfExpected();

            var sourceVersion = _sourceSelectionVersion;
            var snapshot = await _musicSessionProvider.GetCurrentAsync();
            if (Volatile.Read(ref _isDisposed) != 0 || sourceVersion != _sourceSelectionVersion) return;
            var inputKind = PlaybackInputPolicy.Classify(snapshot);
            var gateDecision = _playbackSnapshotStabilityGate.Observe(
                snapshot,
                inputKind,
                DateTimeOffset.UtcNow);

            if (gateDecision.Action == PlaybackSnapshotGateAction.Hold)
            {
                return;
            }

            snapshot = gateDecision.Snapshot;
            inputKind = PlaybackInputPolicy.Classify(snapshot);
            _timer.Interval = inputKind == PlaybackInputKind.ValidTrack
                ? ActivePlaybackPollingInterval
                : IdlePlaybackPollingInterval;
            _currentTrack = inputKind == PlaybackInputKind.ValidTrack
                ? snapshot.Track
                : null;
            _currentPlaybackPosition = snapshot.Position;
            _canSeek = snapshot.CanSeek;
            _currentSourceAppUserModelId = snapshot.SourceAppUserModelId;
            var visibilityTransition = _lyricsContentVisibilityState.ObservePlaybackInput(
                inputKind,
                DateTimeOffset.UtcNow);
            ApplyLyricsContentVisibility(visibilityTransition, awaitPlaybackFrame: inputKind == PlaybackInputKind.ValidTrack);

            if (inputKind == PlaybackInputKind.NoPlayback)
            {
                _isCurrentPlaybackPlaying = false;

                var noPlaybackSnapshot = snapshot with
                {
                    Track = null,
                    CoverImageBytes = null,
                    IsCoverLoading = false
                };
                await _lyricSyncService.GetDisplayFrameAsync(noPlaybackSnapshot);
                if (sourceVersion != _sourceSelectionVersion) return;
                UpdateCover(noPlaybackSnapshot);
                if (visibilityTransition.PresentationChanged)
                {
                    ApplyNoPlaybackPresentation(visibilityTransition);
                    PushCurrentLyricsToView(animateTransition: false, isPlaybackFrame: true);
                }

                return;
            }

            UpdateCover(snapshot);

            var fallbackRules = _currentSettings.GetLyricsFallback();
            var skipLyricSearch = LyricsFallbackPresentationPolicy.ShouldSkipLyricSearch(_currentSettings);
            if (skipLyricSearch && _lyricSyncService.CurrentLyricAcquisition != LyricAcquisitionKind.Unknown)
            {
                _lyricSyncService.Reset();
            }
            var frame = skipLyricSearch
                ? new LyricDisplayFrame(string.Empty, string.Empty, snapshot.Track?.Title ?? string.Empty, 0, -1)
                : await _lyricSyncService.GetDisplayFrameAsync(snapshot);
            if (sourceVersion != _sourceSelectionVersion) return;
            if (_musicSessionProvider is SmtcMusicSessionProvider playbackStateProvider)
            {
                snapshot = playbackStateProvider.RefreshPlaybackState(snapshot);
                if (skipLyricSearch)
                {
                    playbackStateProvider.SetCurrentLyricSource(null);
                    playbackStateProvider.SetCurrentLyricOffsets(0, 0);
                }
                else
                {
                    playbackStateProvider.SetCurrentLyricSource(_lyricSyncService.CurrentLyricSourceApp);
                    var playerOffset = _currentSettings.GetPlayerLyricOffsetMilliseconds(snapshot.Track?.SourceApp);
                    playbackStateProvider.SetCurrentLyricOffsets(playerOffset, 0);
                }
            }

            var current = string.IsNullOrWhiteSpace(frame.CurrentLine)
                ? Text.T("UI_WaitingForPlayback_25")
                : frame.CurrentLine;

            if (IsLyricsNotFoundFrame(frame)) current = Text.T("Lyrics_NotFound");
            var next = frame.NextLine;
            var currentAcquisition = _lyricSyncService.CurrentLyricAcquisition;
            if (_previousLyricAcquisition == LyricAcquisitionKind.Searching &&
                currentAcquisition != LyricAcquisitionKind.Searching)
            {
                App.ScheduleWorkingSetTrim();
            }
            _previousLyricAcquisition = currentAcquisition;

            var searching = !skipLyricSearch && currentAcquisition == LyricAcquisitionKind.Searching;
            var fallback = skipLyricSearch ? fallbackRules.TextMode
                : searching ? fallbackRules.Searching
                : frame.IsPureMusic ? fallbackRules.Instrumental
                : IsLyricsNotFoundFrame(frame) ? fallbackRules.NotFound : null;
            _lastCurrentLineIndex = fallback is null ? frame.CurrentLineIndex : -1;
            _lastTrackId = snapshot.Track is null
                ? string.Empty
                : LyricSyncService.BuildStableTrackIdentity(snapshot.Track);

            _isCurrentPlaybackPlaying = snapshot.IsPlaying;
            _currentPlaybackPosition = snapshot.Position;
            _canSeek = snapshot.CanSeek;
            _currentSourceAppUserModelId = snapshot.SourceAppUserModelId;
            _lyricsPresentationScene = ResolveLyricsPresentationScene(frame);
            if (fallback is not null)
            {
                var message = skipLyricSearch ? string.Empty
                    : searching ? Text.T("UI_SearchingForLyrics")
                    : frame.IsPureMusic ? Text.T("UI_Instrumental") : Text.T("Lyrics_NotFound");
                var presentation = LyricsFallbackPresentationPolicy.Create(fallback, _currentTrack, message);
                current = presentation.Current;
                next = presentation.Next;
                if (searching && _currentSettings.LyricsFallback is null)
                {
                    var legacy = LyricsSearchingPresentationPolicy.Create(_currentTrack);
                    current = legacy.Current;
                    next = legacy.Next;
                }
            }

            var wordScanProgress = fallback is null && _currentSettings.EnableWordScanning
                ? frame.WordScanProgress
                : null;
            UpdateLyricLines(
                current,
                next,
                fallback is null ? frame.CurrentTranslation : null,
                fallback is null ? frame.NextTranslation : null,
                fallback is null && frame.HasTrackTranslation,
                frame.LineProgress,
                wordScanProgress);
            PushCurrentLyricsToView(isPlaybackFrame: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Lyrics timer tick failed: {ex}");
            _currentLine = Text.Format("Lyrics_ServiceError", ex.Message);
            _nextLine = string.Empty;
            _currentTranslation = string.Empty;
            _nextTranslation = string.Empty;
            _hasTrackTranslation = false;
            _lastLineProgress = 0;
            _lastWordScanProgress = null;
            _isCurrentPlaybackPlaying = false;
            _lyricsPresentationScene = LyricsPresentationScene.Message;
            PushCurrentLyricsToView(isPlaybackFrame: true);
            Debug.WriteLine(ex);
        }
        finally
        {
            if (_controlPanelWindow is { } panel) UpdatePlaybackPanel(panel);
            _isTimerTickRunning = false;
        }
    }

    private static bool IsLyricsNotFoundFrame(LyricDisplayFrame frame)
    {
        return frame.CurrentLineIndex < 0 &&
            string.Equals(frame.CurrentLine, LyricSyncService.NoLyricsText, StringComparison.Ordinal);
    }

    private LyricsPresentationScene ResolveLyricsPresentationScene(LyricDisplayFrame frame)
    {
        if (LyricsFallbackPresentationPolicy.ShouldSkipLyricSearch(_currentSettings))
        {
            return LyricsPresentationScene.Message;
        }

        if (_lyricSyncService.CurrentLyricAcquisition == LyricAcquisitionKind.Searching)
        {
            return LyricsPresentationScene.Searching;
        }

        return !frame.IsPureMusic && frame.CurrentLineIndex >= 0
            ? LyricsPresentationScene.Lyrics
            : LyricsPresentationScene.Message;
    }

    private void UpdateLyricLines(
        string current,
        string next,
        string? currentTranslation,
        string? nextTranslation,
        bool hasTrackTranslation,
        double lineProgress,
        double? wordScanProgress)
    {
        _currentLine = current;
        _nextLine = next;
        _currentTranslation = currentTranslation ?? string.Empty;
        _nextTranslation = nextTranslation ?? string.Empty;
        _hasTrackTranslation = hasTrackTranslation;
        _lastLineProgress = lineProgress;
        _lastWordScanProgress = wordScanProgress;
    }

    private void UpdateCover(PlaybackSnapshot snapshot)
    {
        var coverIdentity = CoverIdentity.FromTrack(snapshot.Track);
        var idleIcon = snapshot.Track is null ? ResolvePlaybackSourceBadge().IconDataUri ?? string.Empty : null;
        var isSameRequestedTrack = !_coverVisualTransition.Begin(coverIdentity);
        var isCurrentTrackVisual = _coverVisualTransition.IsVisualFor(coverIdentity);
        var hasArtwork = snapshot.CoverImageBytes is { Length: > 0 };
        if (hasArtwork && !_coverVisualTransition.AcceptArtwork(coverIdentity, snapshot.CoverImageBytes!)) return;
        if (!hasArtwork && isSameRequestedTrack && isCurrentTrackVisual &&
            (idleIcon is null || idleIcon == _currentCoverFallbackIconDataUri))
        {
            return;
        }

        if (snapshot.CoverImageBytes is { Length: > 0 } bytes)
        {
            _currentCoverDataUri = BuildCoverDataUri(bytes);
            _currentCoverFallbackIconDataUri = string.Empty;
            LogCoverVisualState(coverIdentity, "Artwork", bytes.Length, DetectImageMimeType(bytes));
            PushCoverToView();
            return;
        }

        if (snapshot.IsCoverLoading &&
            _currentCoverDataUri != null &&
            _coverVisualTransition.ShouldRetainPreviousVisual())
        {
            return;
        }

        if (snapshot.Track is not null && _coverVisualTransition.ShouldDebounceFallback())
        {
            return;
        }

        _currentCoverDataUri = null;
        _currentCoverFallbackIconDataUri = idleIcon ??
            _coverFallbackIconResolver.Resolve(snapshot.SourceAppUserModelId, snapshot.Track?.SourceApp);
        _coverVisualTransition.MarkVisual(coverIdentity);
        LogCoverVisualState(coverIdentity, "Fallback", 0, string.Empty);
        PushCoverToView();
    }

    private void LogCoverVisualState(string? trackId, string visualSource, int byteLength, string mime)
    {
        var hash = _coverVisualTransition.ArtworkHash;
        var diagnosticsKey = $"{trackId}|{visualSource}|{byteLength}|{mime}|{hash}";
        if (string.Equals(diagnosticsKey, _lastCoverVisualDiagnosticsKey, StringComparison.Ordinal))
        {
            return;
        }

        _lastCoverVisualDiagnosticsKey = diagnosticsKey;
        var track = _currentTrack;
        Log.Diagnostic(
            "COVER-UI",
            $"VisualChanged Track='{ToDiagnosticLogValue(trackId)}' Source='{ToDiagnosticLogValue(track?.SourceApp)}' " +
            $"Title='{ToDiagnosticLogValue(track?.Title)}' Visual='{visualSource}' Bytes={byteLength} " +
            $"Mime='{ToDiagnosticLogValue(mime)}' Hash='{hash}'");
    }

    private static string ToDiagnosticLogValue(string? value)
    {
        var normalized = (value ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return normalized.Length <= 240 ? normalized : normalized[..240];
    }

    private void PushCurrentLyricsToView(bool animateTransition = true, bool isPlaybackFrame = false)
    {
        if (!_isReady || (_awaitingPlaybackEntryFrame && !isPlaybackFrame))
        {
            return;
        }

        var payload = new NativeLyricsFramePayload(
            _currentLine,
            _nextLine,
            _lastLineProgress,
            _lastCurrentLineIndex,
            _lastTrackId,
            false,
            _isCurrentPlaybackPlaying,
            _lastWordScanProgress,
            _currentTranslation,
            _nextTranslation,
            _currentSettings.ShowLyricTranslation && _hasTrackTranslation,
            animateTransition && _regionVisibility.IsInteractive,
            _lyricsPresentationScene,
            _currentTrack is { Duration.Ticks: > 0 } track
                ? Math.Clamp((double)_currentPlaybackPosition.Ticks / track.Duration.Ticks, 0, 1)
                : null);
        NativeLyricsView.UpdateLyrics(payload);
        NativeLyricsUpdated?.Invoke(payload);
        _awaitingPlaybackEntryFrame = false;
        _regionVisibility.OnFrameDispatched();
    }

    private void PushCoverToView()
    {
        if (!_isReady)
        {
            return;
        }

        var payload = new NativeCoverPayload(
            _currentCoverDataUri,
            "♪",
            _currentCoverFallbackIconDataUri,
            _coverVisualTransition.VisualIdentity);
        NativeLyricsView.UpdateCover(payload);
        NativeCoverUpdated?.Invoke(payload);
    }

    private void PushStyleToView(AppSettings settings)
    {
        if (!_isReady)
        {
            return;
        }

        NativeLyricsView.ApplyStyle(
            settings,
            GetTargetPixelsPerDip(),
            GetTargetTaskbarBounds(),
            _primaryTextColor,
            _secondaryTextColor,
            _translationTextColor);
        StyleRefreshRequested?.Invoke();
    }

    private static string BuildCoverDataUri(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        var mime = DetectImageMimeType(bytes);
        var base64 = Convert.ToBase64String(bytes);
        return $"data:{mime};base64,{base64}";
    }

    private static string DetectImageMimeType(byte[] bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return "image/png";
        }

        if (bytes.Length >= 3 &&
            bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 6 &&
            bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 &&
            bytes[3] == 0x38 && (bytes[4] == 0x37 || bytes[4] == 0x39) && bytes[5] == 0x61)
        {
            return "image/gif";
        }

        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
        {
            return "image/webp";
        }

        if (bytes.Length >= 12 &&
            bytes[4] == 0x66 && bytes[5] == 0x74 && bytes[6] == 0x79 && bytes[7] == 0x70)
        {
            return "image/avif";
        }

        return "image/jpeg";
    }

    internal void ReloadForUiLanguage()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        CloseControlPanel(animate: false);
        NativeLyricsView.RefreshLocalizedTooltips();
        PushCurrentLyricsToView(animateTransition: false);
    }

    private void AnchorToTaskbar()
    {
        if (_windowRecreationRequested || Volatile.Read(ref _isDisposed) != 0) return;
        if (_embeddedTaskbarAnchor.IsAttachedToDifferentTarget(_displayMonitor) ||
            _embeddedTaskbarAnchor.Attach(this, _currentSettings, _displayMonitor) == EmbeddedTaskbarAttachResult.WindowReplacementRequired)
        {
            DetachAndRequestRecreation();
        }
    }

    private void OnTaskbarPositionReadyChanged(object? sender, EventArgs e) =>
        SetLyricsSurface(_regionVisibility.IsSurfaceVisible, _regionVisibility.IsInteractive);

    private void SetLyricsSurface(bool visible, bool interactive)
    {
        visible &= _embeddedTaskbarAnchor.IsPositionReady;
        interactive &= visible;
        RootBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        RootBorder.IsHitTestVisible = interactive;
        CoverHitSurface.Opacity = LyricsHitSurface.Opacity = interactive ? 1 : 0;
        if (visible) RootBorder.UpdateLayout();
        if (!interactive) CloseControlPanel();
    }

    private void DetachAndRequestRecreation()
    {
        if (_windowRecreationRequested || Volatile.Read(ref _isDisposed) != 0) return;
        _windowRecreationRequested = true;
        RecordDisplayDiagnostics("RecreationRequested");
        Hide();
        _embeddedTaskbarAnchor.Detach(keepHidden: true);
        Log.Diagnostic("EMBED", "Established embedding left; requesting lyrics window recreation.");
        RecreateWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnEmbeddedAttachmentLost(object? sender, EventArgs e) => DetachAndRequestRecreation();

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        QueueDisplayLayoutRefresh();
    }

    internal void QueueDisplayLayoutRefresh()
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _displayLayoutRefreshPending, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(ApplyDisplayLayoutRefresh), DispatcherPriority.ContextIdle);
    }

    private void ApplyDisplayLayoutRefresh()
    {
        Interlocked.Exchange(ref _displayLayoutRefreshPending, 0);
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        ApplyHostLayout(CreateLayoutMetrics(_currentSettings));
        AnchorToTaskbar();
        PushStyleToView(_currentSettings);
    }

    private LyricsLayoutMetrics CreateLayoutMetrics(AppSettings settings)
    {
        return LyricsLayoutMetrics.Create(settings, GetTargetPixelsPerDip(), GetTargetTaskbarBounds());
    }

    private TaskbarBounds GetTargetTaskbarBounds() =>
        TaskbarPlacementService.GetTaskbarBounds(_displayMonitor, GetTargetPixelsPerDip());

    private double GetTargetPixelsPerDip() =>
        _displayMonitor?.PixelsPerDip ?? TaskbarPlacementService.GetPixelsPerDip(this);

    private uint _shellHookMessage;
    private bool _shellHookRegistered;

    private void RegisterShellHook(IntPtr hwnd)
    {
        if (_shellHookRegistered || hwnd == IntPtr.Zero) return;
        _shellHookMessage = TaskbarNativeMethods.RegisterWindowMessage("SHELLHOOK");
        if (_shellHookMessage != 0 && RegisterShellHookWindow(hwnd))
        {
            _shellHookRegistered = true;
        }
    }

    private void UnregisterShellHook(IntPtr hwnd)
    {
        if (!_shellHookRegistered || hwnd == IntPtr.Zero) return;
        _ = DeregisterShellHookWindow(hwnd);
        _shellHookRegistered = false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterShellHookWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeregisterShellHookWindow(IntPtr hwnd);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_shellHookRegistered && (uint)msg == _shellHookMessage && lParam != hwnd)
        {
            var shellCode = (int)(wParam.ToInt64() & 0x7FFF);
            if (shellCode is 1 /* HSHELL_WINDOWCREATED */ or 2 /* HSHELL_WINDOWDESTROYED */)
            {
                var now = EmbeddedTaskbarAnchor.AnimationClockMilliseconds;
                var destroyed = shellCode == 2;
                _embeddedTaskbarAnchor.NotifyShellWindowChanged(destroyed, now);
                ShellWindowChanged?.Invoke(destroyed, now);
            }
        }

        if (_taskbarPlacementService.RequiresReattach(msg))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (Volatile.Read(ref _isDisposed) != 0)
                {
                    return;
                }

                if (TaskbarPlacementService.IsShowWindowMessage(msg))
                {
                    EnsureVisibleIfExpected();
                }
                else
                {
                    _embeddedTaskbarAnchor.InvalidateTaskbarTarget();
                }

                AnchorToTaskbar();
            }));
        }

        return IntPtr.Zero;
    }

    private void EnsureVisibleIfExpected()
    {
        if (_windowRecreationRequested || Volatile.Read(ref _isDisposed) != 0) return;
        if (System.Windows.Application.Current is not App app)
        {
            return;
        }

        if (app.IsExiting || !app.UserWantsLyricsVisible)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        AnchorToTaskbar();
    }

    private void ApplyLyricsContentVisibility(LyricsContentVisibilityTransition transition, bool awaitPlaybackFrame = false)
    {
        if (_isLyricsContentVisible == transition.IsVisible)
        {
            return;
        }

        _isLyricsContentVisible = transition.IsVisible;
        _awaitingPlaybackEntryFrame = transition.IsVisible && awaitPlaybackFrame;
        _regionVisibility.SetVisible(_presentationVisible && transition.IsVisible);
        LyricsContentVisibilityChanged?.Invoke(
            this,
            new LyricsContentVisibilityChangedEventArgs(transition.IsVisible));
    }

    private void ApplyNoPlaybackPresentation(LyricsContentVisibilityTransition transition)
    {
        _currentLine = transition.CountdownSecondsRemaining is int seconds
            ? Text.Format("Lyrics_HideCountdown", seconds)
            : Text.T("UI_NothingPlaying");
        _nextLine = string.Empty;
        _currentTranslation = string.Empty;
        _nextTranslation = string.Empty;
        _hasTrackTranslation = false;
        _lastLineProgress = 0;
        _lastWordScanProgress = null;
        _lastCurrentLineIndex = -1;
        _lastTrackId = string.Empty;
        _isCurrentPlaybackPlaying = false;
        _lyricsPresentationScene = LyricsPresentationScene.NoPlayback;

        if (_musicSessionProvider is SmtcMusicSessionProvider smtcProvider)
        {
            smtcProvider.SetCurrentLyricSource(null);
            smtcProvider.SetCurrentLyricOffsets(0, 0);
        }
    }
}

internal sealed class LyricsContentVisibilityChangedEventArgs(bool isVisible) : EventArgs
{
    public bool IsVisible { get; } = isVisible;
}
