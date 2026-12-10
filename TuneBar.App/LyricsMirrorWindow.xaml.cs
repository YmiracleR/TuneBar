using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TuneBar.Core.Utilities;
using Color = System.Windows.Media.Color;

namespace TuneBar.App;

internal partial class LyricsMirrorWindow : Window, IDisposable
{
    private readonly EmbeddedTaskbarAnchor _embeddedTaskbarAnchor = new();
    private readonly Action<Window, Rect, DisplayMonitor, Action<bool>, ControlPanelTriggerArea, ControlPanelActivation> _onCoverClicked;
    private readonly LyricsRegionVisibilityController _regionVisibility;
    private DisplayMonitor _displayMonitor;
    private AppSettings _settings = new();
    private Color _primaryColor = Colors.White;
    private Color _secondaryColor = ForegroundColorPolicy.CreateSecondaryColor(Colors.White);
    private Color _translationColor = ForegroundColorPolicy.CreateTranslationColor(Colors.White);
    private bool _isReady;
    private bool _isDisposed;
    private bool _isContentVisible = true;
    private bool _presentationVisible = true;
    private readonly LyricsDisplayDiagnostics _displayDiagnostics;

    public LyricsMirrorWindow(
        DisplayMonitor displayMonitor,
        Action<Window, Rect, DisplayMonitor, Action<bool>, ControlPanelTriggerArea, ControlPanelActivation> onCoverClicked)
    {
        InitializeComponent();
        _displayDiagnostics = new LyricsDisplayDiagnostics(this);
        _embeddedTaskbarAnchor.AttachmentLost += OnEmbeddedAttachmentLost;
        _regionVisibility = new LyricsRegionVisibilityController(Dispatcher,
            (generation, phase) => NativeLyricsView.SetRegionVisibility(
                generation, phase, TaskbarPlacementService.GetTaskbarEdge(DisplayMonitor)),
            SetLyricsSurface);
        _embeddedTaskbarAnchor.PositionReadyChanged += OnTaskbarPositionReadyChanged;
        NativeLyricsView.RegionVisibilityCompleted += (generation, visible) => _regionVisibility.Complete(generation, visible);
        NativeLyricsView.ControlPanelTriggered += OnNativeControlPanelTriggered;

        _onCoverClicked = onCoverClicked;
        _displayMonitor = displayMonitor;
        Loaded += OnLoaded;
        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += OnIsVisibleChanged;
        Closed += OnClosed;
        RecordDisplayDiagnostics("Created");
    }

    internal bool IsEmbeddedInTaskbar => _embeddedTaskbarAnchor.IsAttached;
    internal bool NeedsWindowReplacement { get; private set; }
    internal event EventHandler? RecreateWindowRequested;
    internal DisplayMonitor DisplayMonitor => _displayMonitor;
    internal IntPtr LyricsSurfaceHandle => _embeddedTaskbarAnchor.PresentationHandle;
    internal bool IsContentVisible => _isContentVisible && _isReady && _regionVisibility.IsInteractive && _embeddedTaskbarAnchor.IsPositionReady;
    internal LyricsRegionVisibilityController RegionVisibility => _regionVisibility;

    internal void NotifyShellWindowChanged(bool destroyed, double now) =>
        _embeddedTaskbarAnchor.NotifyShellWindowChanged(destroyed, now);

    internal void RecordDisplayDiagnostics(string stage, bool capture = false)
    {
        if (!LyricsDisplayDiagnostics.Enabled) return;
        string ReadState() => $"Target='{_displayMonitor.Id}' Bounds={_displayMonitor.Bounds} " +
            $"Disposed={_isDisposed} RecreateRequested={NeedsWindowReplacement} Ready={_isReady} " +
            $"ContentVisible={_isContentVisible} Region={_regionVisibility.Phase} TaskbarAvoidanceEnabled={_settings.TaskbarAvoidanceEnabled}";
        _displayDiagnostics.Record(stage, ReadState());
        if (capture)
        {
            TaskObserver.Observe(_displayDiagnostics.CaptureAsync(stage, () =>
                new LyricsDisplaySnapshot(RootBorder, NativeLyricsView, null, null, ReadState())), "mirror display diagnostic snapshot");
        }
    }

    private void OnEmbeddedAttachmentLost(object? sender, EventArgs e)
    {
        if (_isDisposed || NeedsWindowReplacement) return;
        NeedsWindowReplacement = true;
        RecordDisplayDiagnostics("RecreationRequested");
        Hide();
        _embeddedTaskbarAnchor.Detach(keepHidden: true);
        RecreateWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    public void SetDisplayMonitor(DisplayMonitor displayMonitor)
    {
        _displayMonitor = displayMonitor;
    }

    public void ApplySettings(AppSettings settings)
    {
        if (_isDisposed || NeedsWindowReplacement) return;
        _settings = settings.Clone();
        _settings.UseFloatingWindow = false;

        try
        {
            var brush = (System.Windows.Media.Brush?)new BrushConverter().ConvertFromString(ForegroundColorPolicy.GetRenderColor(_settings));
            _primaryColor = brush is SolidColorBrush solid ? solid.Color : Colors.White;
        }
        catch
        {
            _primaryColor = Colors.White;
        }
        _secondaryColor = ForegroundColorPolicy.CreateSecondaryColor(_primaryColor);
        _translationColor = ForegroundColorPolicy.CreateTranslationColor(_primaryColor);

        var display = DisplayMonitor;
        var pixelsPerDip = display.PixelsPerDip;
        var taskbar = TaskbarPlacementService.GetTaskbarBounds(_displayMonitor, pixelsPerDip);
        var metrics = LyricsLayoutMetrics.Create(_settings, pixelsPerDip, taskbar);
        var width = AppSettings.ClampEffectiveWindowWidth(
            _settings.GetWindowWidth(),
            TaskbarEmbeddingLayoutPolicy.FromDisplay(_displayMonitor).MaxWidth);
        Width = width;
        Height = metrics.DesiredWindowHeight;

        RootBorder.Padding = new Thickness(
            metrics.HostHorizontalPadding,
            metrics.HostVerticalPadding,
            metrics.HostHorizontalPadding,
            metrics.HostVerticalPadding);
        LyricsContentRoot.MinHeight = metrics.MinimumContentHeight;
        CoverHitSurface.Width = metrics.CoverSize;
        CoverHitSurface.Height = metrics.CoverSize;
        var coverOnRight = _settings.CoverPosition == CoverPosition.Right;
        CoverHitSurface.VerticalAlignment = metrics.IsVertical
            ? coverOnRight ? VerticalAlignment.Bottom : VerticalAlignment.Top : VerticalAlignment.Center;
        CoverHitSurface.HorizontalAlignment = metrics.IsVertical ? System.Windows.HorizontalAlignment.Center : coverOnRight
            ? System.Windows.HorizontalAlignment.Right
            : System.Windows.HorizontalAlignment.Left;
        CoverHitSurface.Margin = metrics.IsVertical ? new Thickness(0) : coverOnRight
            ? new Thickness(0, 0, metrics.LayoutHorizontalPadding, 0)
            : new Thickness(metrics.LayoutHorizontalPadding, 0, 0, 0);
        CoverHitSurface.Visibility = _settings.ShowCover ? Visibility.Visible : Visibility.Collapsed;
        LyricsControlPanelInputSurface.Apply(LyricsHitSurface, _settings, metrics);
        NativeLyricsView.Margin = new Thickness(0, 0, 0, -metrics.ViewportDescenderBuffer);
        NativeLyricsView.ApplyStyle(_settings, pixelsPerDip, taskbar, _primaryColor, _secondaryColor, _translationColor);

        AnchorToTaskbar();
    }

    private void AnchorToTaskbar()
    {
        if (_isDisposed || NeedsWindowReplacement) return;
        if (_embeddedTaskbarAnchor.IsAttachedToDifferentTarget(_displayMonitor) ||
            _embeddedTaskbarAnchor.Attach(this, _settings, _displayMonitor) == EmbeddedTaskbarAttachResult.WindowReplacementRequired)
        {
            OnEmbeddedAttachmentLost(this, EventArgs.Empty);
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
    }

    public void SetContentVisibility(bool isVisible)
    {
        if (_isContentVisible == isVisible)
        {
            return;
        }

        _isContentVisible = isVisible;
        _regionVisibility.SetVisible(_presentationVisible && isVisible);
    }

    internal void ShowFromHost()
    {
        _presentationVisible = true;
        _regionVisibility.SetVisible(_isContentVisible);
        if (!IsVisible) Show();
    }

    internal async Task HideFromHostAsync()
    {
        _presentationVisible = false;
        await _regionVisibility.HideAsync();
        if (!_isDisposed && !_presentationVisible && _regionVisibility.Phase == LyricsRegionVisibilityPhase.Hidden && IsVisible)
        {
            Hide();
        }
    }

    internal Rect GetCoverBounds()
    {
        var bounds = NativeLyricsView.GetCoverScreenBounds();
        return bounds.IsEmpty ? NativeWindowInteraction.GetScreenBounds(CoverHitSurface) : bounds;
    }

    public void RefreshStyle()
    {
        if (_isDisposed) return;
        var pixelsPerDip = DisplayMonitor.PixelsPerDip;
        var taskbar = TaskbarPlacementService.GetTaskbarBounds(_displayMonitor, pixelsPerDip);
        NativeLyricsView.ApplyStyle(_settings, pixelsPerDip, taskbar, _primaryColor, _secondaryColor, _translationColor);
    }

    public void ApplyNativeLyrics(NativeLyricsFramePayload payload)
    {
        if (_isDisposed) return;
        NativeLyricsView.UpdateLyrics(payload);
        _regionVisibility.OnFrameDispatched();
    }

    public void ApplyNativeCover(NativeCoverPayload payload)
    {
        if (_isDisposed) return;
        NativeLyricsView.UpdateCover(payload);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplySettings(_settings);
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        RecordDisplayDiagnostics("Dispose");
        _displayDiagnostics.Dispose();
        _regionVisibility.Dispose();
        Loaded -= OnLoaded;
        SourceInitialized -= OnSourceInitialized;
        IsVisibleChanged -= OnIsVisibleChanged;
        Closed -= OnClosed;
        NativeLyricsView.Dispose();
        _embeddedTaskbarAnchor.AttachmentLost -= OnEmbeddedAttachmentLost;
        _embeddedTaskbarAnchor.PositionReadyChanged -= OnTaskbarPositionReadyChanged;
        _embeddedTaskbarAnchor.Dispose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _isReady) return;
        _isReady = true;
        _regionVisibility.OnDocumentReady();
        RecordDisplayDiagnostics("DocumentReady", capture: false);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            TaskbarPlacementService.ApplyToolWindowStyle(source.Handle);
        }

        ApplySettings(_settings);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) AnchorToTaskbar();
        else _embeddedTaskbarAnchor.OnWindowHidden();
        RecordDisplayDiagnostics("VisibilityChanged", capture: true);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Dispose();
    }

    internal void SetControlPanelOpen(bool open)
    {
        if (!_isDisposed)
        {
            NativeLyricsView.SetControlPanelOpen(open);
        }
    }

    private void OnNativeControlPanelTriggered(Rect boundsPx, ControlPanelTriggerArea area, ControlPanelActivation activation)
    {
        if (_isDisposed || !IsContentVisible ||
            !_settings.GetEnableControlPanel() ||
            !_settings.CanTriggerControlPanel(area, activation))
        {
            return;
        }

        Log.Diagnostic("CONTROL_PANEL", $"Mirror {area}/{activation} trigger received by NativeTaskbarLyricsView");
        _onCoverClicked(this, boundsPx, DisplayMonitor, SetControlPanelOpen, area, activation);
    }

    internal void ReloadForUiLanguage()
    {
        if (!_isDisposed)
        {
            NativeLyricsView.RefreshLocalizedTooltips();
        }
    }
}
