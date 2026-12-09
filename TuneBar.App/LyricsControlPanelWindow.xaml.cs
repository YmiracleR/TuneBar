using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TuneBar.Core.Models;
using TuneBar.Core.Services;
using TuneBar.Core.Utilities;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using Color = System.Windows.Media.Color;
using SystemColors = System.Windows.SystemColors;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Image = System.Windows.Controls.Image;
using Button = System.Windows.Controls.Button;
using Drawing = System.Drawing;

namespace TuneBar.App;

public partial class LyricsControlPanelWindow : Window, IDisposable
{
    public static readonly DependencyProperty ShowKeyboardFocusProperty = DependencyProperty.Register(
        nameof(ShowKeyboardFocus), typeof(bool), typeof(LyricsControlPanelWindow), new PropertyMetadata(false));

    public bool ShowKeyboardFocus
    {
        get => (bool)GetValue(ShowKeyboardFocusProperty);
        private set => SetValue(ShowKeyboardFocusProperty, value);
    }

    private readonly Action<MediaHotkeyAction> _execute;
    private readonly Func<TimeSpan, Task<bool>> _seek;
    private readonly Action<string?> _selectPlayerSource;
    private readonly Func<bool> _openPlayer;
    private readonly TimeProvider _timeProvider = TimeProvider.System;
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _volumePopupCloseTimer;
    private readonly Storyboard _vinylStoryboard;
    private bool _vinylStarted;
    private bool _vinylRotating;
    private Window? _hoverSource;
    private Rect _hoverSourceBounds;
    private long? _hoverLeftAt;
    private bool _canDismissOnDeactivate;
    private bool _disposed;
    private bool _seeking;
    private bool _seekThumbDragging;
    private bool _playing;
    private string _trackIdentity = string.Empty;
    private string _seekIdentity = string.Empty;
    private string _currentSourceApp = string.Empty;
    private string _currentSourceAumid = string.Empty;
    private IReadOnlyList<(string Id, PlayerSourceBadge Badge)> _quickSources = [];
    private string? _selectedSource;
    private string? _sourceName;
    private string? _playerOpenError;
    private bool _updatingAppVolumeUi;
    private bool _appVolumeDragging;
    private bool _appVolumeMuted;
    private DateTimeOffset _lastAppVolumeRefreshUtc;
    private TimeSpan _duration;
    private TimeSpan? _pendingSeek;
    private long _pendingSeekStarted;
    private TimeSpan _position;
    private bool _canSeek;
    private DateTimeOffset _lastTimelinePaintUtc;
    private int _showVersion;
    private CancellationTokenSource? _showCancellation;
    private double _tintOpacity = AppSettings.DefaultEmbeddedPanelTintOpacity;
    private double _cornerRadius = AppSettings.DefaultEmbeddedPanelCornerRadius;
    private double _blurAmount = AppSettings.DefaultEmbeddedPanelBlurAmount;
    private Drawing.Rectangle _backdropDisplayBounds;
    private bool _useBlackBackground;

    internal bool IsOpening { get; private set; }
    internal bool IsClosing { get; private set; }
    private bool CanInteract => IsVisible && !IsOpening && !IsClosing && !_disposed;
    internal event EventHandler? Hiding;
    internal event EventHandler? Hidden;

    internal LyricsControlPanelWindow(
        Action<MediaHotkeyAction> execute,
        Func<TimeSpan, Task<bool>> seek,
        Action<string?>? selectPlayerSource = null,
        Func<bool>? openPlayer = null)
    {
        InitializeComponent();
        _execute = execute;
        _seek = seek;
        _selectPlayerSource = selectPlayerSource ?? (_ => { });
        _openPlayer = openPlayer ?? (() => false);
        FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");
        _hoverTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        _hoverTimer.Tick += OnHoverTick;
        _volumePopupCloseTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(180) };
        _volumePopupCloseTimer.Tick += OnVolumePopupCloseTick;
        _vinylStoryboard = CreatePanelVinylStoryboard();
        IsVisibleChanged += (_, _) => SyncPanelVinylRotation();
        SourceInitialized += OnSourceInitialized;
        Deactivated += OnDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseDown += OnPreviewMouseDown;
        NativeWindowTheme.ThemeChanged += OnThemeChanged;
        SeekSlider.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnSeekStarted), true);
        SeekSlider.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnSeekFinished), true);
        SeekSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnSeekThumbDragStarted), true);
        SeekSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSeekThumbDragCompleted), true);
        AppVolumeSlider.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnAppVolumeDragStarted), true);
        AppVolumeSlider.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnAppVolumeDragFinished), true);
        AppVolumeSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnAppVolumeThumbDragStarted), true);
        AppVolumeSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnAppVolumeThumbDragCompleted), true);
        ApplyMaterial();
    }

    internal void UpdateTrack(TrackInfo? track, bool isPlaying, string? coverDataUri,
        string? fallbackIconDataUri, bool translationEnabled, PlayerSourceBadge sourceBadge)
    {
        _ = translationEnabled;
        if (_disposed) return;
        var identity = track is null ? string.Empty : LyricSyncService.BuildStableTrackIdentity(track);
        if (_trackIdentity != identity)
        {
            _trackIdentity = identity;
            _seeking = false;
            _seekThumbDragging = false;
            _pendingSeek = null;
            _lastTimelinePaintUtc = DateTimeOffset.MinValue;
            _playerOpenError = null;
        }
        if (_sourceName != sourceBadge.DisplayName || PlayerSourceButton.ToolTip is null)
        {
            _playerOpenError = null;
            _sourceName = sourceBadge.DisplayName;
            CoverOpenButton.IsEnabled = !string.IsNullOrWhiteSpace(_sourceName);
            var openLabel = CoverOpenButton.IsEnabled ? Text.Format("UI_OpenPlayer", _sourceName!) : string.Empty;
            CoverOpenButton.ToolTip = CoverOpenButton.IsEnabled ? openLabel : null;
            AutomationProperties.SetName(CoverOpenButton, openLabel);
            var selectLabel = Text.T("UI_SelectPlayerSource");
            PlayerSourceButton.ToolTip = CoverOpenButton.IsEnabled ? $"{selectLabel} · {_sourceName}" : selectLabel;
        }
        var title = track is null ? Text.T("UI_NothingPlaying") : string.IsNullOrEmpty(track.Title) ? Text.T("UI_UnknownSong") : track.Title;
        var artist = track is null ? Text.T("UI_NoMediaIsCurrentlyPlaying") : string.IsNullOrEmpty(track.Artist) ? Text.T("UI_UnknownArtist") : track.Artist;
        if (TitleText.Text != title) { TitleText.Text = title; TitleText.ToolTip = title; }
        artist = _playerOpenError ?? artist;
        if (ArtistText.Text != artist) { ArtistText.Text = artist; ArtistText.ToolTip = artist; }
        PreviousButton.IsEnabled = PlayButton.IsEnabled = NextButton.IsEnabled = track is not null;
        UpdateArtwork(coverDataUri, fallbackIconDataUri, sourceBadge);
        PaintPlayback(isPlaying);
    }

    private string? _coverUri;
    private string? _fallbackCoverUri;
    private string? _sourceUri;

    private void UpdateArtwork(string? cover, string? fallback, PlayerSourceBadge badge)
    {
        var uri = string.IsNullOrEmpty(cover) ? fallback : cover;
        if (_coverUri != uri || _fallbackCoverUri != fallback)
        {
            _coverUri = uri;
            _fallbackCoverUri = fallback;
            TaskObserver.Observe(LoadCoverAsync(uri, fallback), "taskbar panel artwork");
        }
        if (_sourceUri != badge.IconDataUri)
        {
            _sourceUri = badge.IconDataUri;
            SourceIcon.Source = null;
            SourceFallback.Visibility = Visibility.Visible;
            TaskObserver.Observe(LoadSourceAsync(_sourceUri), "taskbar panel source icon");
        }
    }

    private async Task LoadCoverAsync(string? uri, string? fallback)
    {
        var image = await PanelImageSource.LoadAsync(uri);
        var hasAlbumCover = image is not null && uri != fallback;
        if (image is null && uri != fallback) image = await PanelImageSource.LoadAsync(fallback);
        if (!_disposed && _coverUri == uri && _fallbackCoverUri == fallback)
        {
            CoverBrush.ImageSource = image;
            CoverFallback.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
            PanelVinylSpindle.Visibility = image is not null && hasAlbumCover ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task LoadSourceAsync(string? uri)
    {
        var image = await PanelImageSource.LoadAsync(uri);
        if (!_disposed && _sourceUri == uri)
        {
            SourceIcon.Source = image;
            SourceFallback.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
            SourceFallback.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal void UpdateTimeline(TimeSpan position, TimeSpan duration, bool isPlaying, bool canSeek)
    {
        if (_disposed) return;
        var durationChanged = _duration != duration;
        _position = position;
        _duration = duration;
        _canSeek = canSeek;
        _playing = isPlaying;
        if (!CanInteract || (!durationChanged && DateTimeOffset.UtcNow - _lastTimelinePaintUtc < TimeSpan.FromMilliseconds(250))) return;
        PaintTimeline();
        if (!_appVolumeDragging && DateTimeOffset.UtcNow - _lastAppVolumeRefreshUtc >= TimeSpan.FromMilliseconds(750))
        {
            RefreshAppVolume();
        }
    }

    internal void UpdatePlaybackSource(string? sourceApp, string? sourceAppUserModelId)
    {
        if (_disposed) return;
        var sourceChanged = !string.Equals(_currentSourceApp, sourceApp ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_currentSourceAumid, sourceAppUserModelId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        _currentSourceApp = sourceApp ?? string.Empty;
        _currentSourceAumid = sourceAppUserModelId ?? string.Empty;

        if (sourceChanged && IsVisible && !_appVolumeDragging)
        {
            RefreshAppVolume();
        }
    }

    internal void ConfigurePlayerSources(IReadOnlyList<(string Id, PlayerSourceBadge Badge)> sources, string? selected)
    {
        _quickSources = sources;
        _selectedSource = selected;
        if (PlayerSourcePopup.IsOpen) PopulatePlayerSourceMenu();
    }

    private void PopulatePlayerSourceMenu()
    {
        PlayerSourceItems.Children.Clear();
        AddPlayerSourceOption(null, new PlayerSourceBadge(Text.T("UI_AutomaticPlayerSource"), string.Empty, false));
        foreach (var (id, badge) in _quickSources) AddPlayerSourceOption(id, badge);
    }

    private void AddPlayerSourceOption(string? id, PlayerSourceBadge badge)
    {
        var selected = string.Equals(_selectedSource, id, StringComparison.OrdinalIgnoreCase);
        var row = new DockPanel();
        var check = new TextBlock { Text = selected ? "✓" : string.Empty, Width = 18, TextAlignment = TextAlignment.Center };
        DockPanel.SetDock(check, Dock.Right);
        row.Children.Add(check);
        if (!string.IsNullOrEmpty(badge.IconDataUri))
        {
            var icon = new Image { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) };
            row.Children.Add(icon);
            TaskObserver.Observe(LoadPlayerOptionIconAsync(icon, badge.IconDataUri), "playback source icon");
        }
        row.Children.Add(new TextBlock { Text = badge.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis });
        var button = new Button { Content = row, Tag = selected ? "Selected" : null };
        button.Style = (Style)FindResource("AudioDeviceOptionButtonStyle");
        button.SetResourceReference(ForegroundProperty, "PanelForeground");
        AutomationProperties.SetName(button, badge.DisplayName);
        button.Click += (_, _) =>
        {
            PlayerSourcePopup.IsOpen = false;
            _selectPlayerSource(id);
            if (CanInteract) PlayerSourceButton.Focus();
        };
        PlayerSourceItems.Children.Add(button);
    }

    private static async Task LoadPlayerOptionIconAsync(Image icon, string imageUri) =>
        icon.Source = await PanelImageSource.LoadAsync(imageUri);

    private void OnPlayerSourceClick(object sender, RoutedEventArgs e)
    {
        if (!CanInteract) return;
        if (PlayerSourcePopup.IsOpen) { PlayerSourcePopup.IsOpen = false; return; }
        _volumePopupCloseTimer.Stop();
        AudioDevicePopup.IsOpen = false;
        AppVolumePopup.IsOpen = false;
        PopulatePlayerSourceMenu();
        PlayerSourcePopup.IsOpen = true;
        if (ShowKeyboardFocus) (PlayerSourceItems.Children.OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "Selected"))
            ?? PlayerSourceItems.Children[0] as Button)?.Focus();
    }

    private void OnPlayerSourceMenuKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        PlayerSourcePopup.IsOpen = false;
        PlayerSourceButton.Focus();
        e.Handled = true;
    }

    private void OnOpenPlayerClick(object sender, RoutedEventArgs e)
    {
        if (!CanInteract || string.IsNullOrWhiteSpace(_sourceName)) return;
        PlayerSourcePopup.IsOpen = false;
        if (_openPlayer())
        {
            HidePanel(immediate: true);
            return;
        }
        _playerOpenError = Text.Format("UI_PlayerOpenFailed", _sourceName);
        ArtistText.Text = _playerOpenError;
        ArtistText.ToolTip = _playerOpenError;
    }

    private void PaintTimeline()
    {
        _lastTimelinePaintUtc = DateTimeOffset.UtcNow;
        PaintPlayback(_playing);
        SeekSlider.IsEnabled = PreviousButton.IsEnabled && _canSeek && _duration > TimeSpan.Zero;
        SeekSlider.ToolTip = _canSeek
            ? "点击或拖动调整播放进度"
            : "当前播放器（如 QQ 音乐桌面端）未向 Windows SMTC 开放进度跳转接口；Spotify / Apple Music / 浏览器等支持拖动";
        if (!SeekSlider.IsEnabled) { _seeking = false; _seekThumbDragging = false; _pendingSeek = null; }
        if (!_seeking && CanApplyTimeline(_position)) SeekSlider.Value = _duration > TimeSpan.Zero
            ? Math.Clamp(_position.TotalMilliseconds / _duration.TotalMilliseconds * 1000, 0, 1000) : 0;
        PaintTime();
    }

    private void PaintPlayback(bool playing)
    {
        _playing = playing;
        PlayGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        PauseGlyph.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(PlayButton, playing ? Text.T("UI_Pause") : Text.T("UI_Play"));
        SyncPanelVinylRotation();
    }

    private void SyncPanelVinylRotation()
    {
        if (_disposed) return;
        var shouldRotate = _playing && IsVisible;
        if (shouldRotate)
        {
            if (!_vinylStarted)
            {
                _vinylStoryboard.Begin(this, isControllable: true);
                _vinylStarted = true;
                _vinylRotating = true;
            }
            else if (!_vinylRotating)
            {
                _vinylStoryboard.Resume(this);
                _vinylRotating = true;
            }
        }
        else if (_vinylStarted && _vinylRotating)
        {
            _vinylStoryboard.Pause(this);
            _vinylRotating = false;
        }
    }

    private static Storyboard CreatePanelVinylStoryboard()
    {
        var storyboard = new Storyboard();
        Timeline.SetDesiredFrameRate(storyboard, 30);
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(14))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTargetName(anim, "PanelCoverRotate");
        Storyboard.SetTargetProperty(anim, new PropertyPath(RotateTransform.AngleProperty));
        storyboard.Children.Add(anim);
        return storyboard;
    }

    internal void TrackHoverSource(Window source, Rect boundsPx)
    {
        _canDismissOnDeactivate = false;
        _hoverSource = source;
        _hoverSourceBounds = boundsPx;
        _hoverLeftAt = null;
        _hoverTimer.Start();
    }

    internal void ConfigureMaterial(bool useBlackBackground, double tintOpacity, double cornerRadius, double blurAmount)
    {
        if (_disposed || (_useBlackBackground, _tintOpacity, _cornerRadius, _blurAmount) ==
            (useBlackBackground, tintOpacity, cornerRadius, blurAmount)) return;
        _useBlackBackground = useBlackBackground;
        _tintOpacity = tintOpacity;
        _cornerRadius = cornerRadius;
        _blurAmount = blurAmount;
        ApplyMaterial();
    }

    private void UpdateBackdrop()
    {
        BackdropBlur.Radius = _blurAmount;
        BackdropClip.RadiusX = BackdropClip.RadiusY = _cornerRadius;
        if (SystemParameters.HighContrast || _tintOpacity >= 1 || _blurAmount <= 0 || IsClosing)
        {
            Backdrop.Visibility = Visibility.Collapsed;
            BackdropImage.Source = null;
            return;
        }

        if (BackdropImage.Source is null && !_backdropDisplayBounds.IsEmpty)
            CaptureBackdrop();
        Backdrop.Visibility = BackdropImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CaptureBackdrop()
    {
        var card = NativeWindowInteraction.GetScreenBounds(this);
        if (card.IsEmpty) return;

        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var padding = (int)Math.Ceiling(AppSettings.MaxEmbeddedPanelBlurAmount * scale);
        var area = new Drawing.Rectangle((int)card.X, (int)card.Y, (int)Math.Round(card.Width), (int)Math.Round(card.Height));
        area.Inflate(padding, padding);
        var capture = Drawing.Rectangle.Intersect(area, _backdropDisplayBounds);
        if (capture.Width <= 0 || capture.Height <= 0) return;

        try
        {
            const Drawing.Imaging.PixelFormat format = Drawing.Imaging.PixelFormat.Format32bppRgb;
            using var bitmap = new Drawing.Bitmap(capture.Width, capture.Height, format);
            using (var graphics = Drawing.Graphics.FromImage(bitmap))
            {
                // SourceCopy skips layered windows, including this card during a live preview.
                graphics.CopyFromScreen(capture.Location, Drawing.Point.Empty, capture.Size, Drawing.CopyPixelOperation.SourceCopy);
            }

            var image = new WriteableBitmap(capture.Width, capture.Height, 96, 96, PixelFormats.Bgr32, null);
            var pixels = bitmap.LockBits(new Drawing.Rectangle(Drawing.Point.Empty, capture.Size), Drawing.Imaging.ImageLockMode.ReadOnly, format);
            try
            {
                image.WritePixels(new Int32Rect(0, 0, capture.Width, capture.Height), pixels.Scan0,
                    pixels.Stride * pixels.Height, pixels.Stride, 0, 0);
            }
            finally { bitmap.UnlockBits(pixels); }

            image.Freeze();
            Canvas.SetLeft(BackdropImage, (capture.Left - card.Left) / scale);
            Canvas.SetTop(BackdropImage, (capture.Top - card.Top) / scale);
            BackdropImage.Width = capture.Width / scale;
            BackdropImage.Height = capture.Height / scale;
            BackdropClip.Rect = new Rect(0, 0, ActualWidth, ActualHeight);
            BackdropImage.Source = image;
        }
        catch (ExternalException exception)
        {
            Log.Diagnostic("CONTROL_PANEL", $"Backdrop unavailable: 0x{exception.HResult:X}");
        }
    }

    private void OnHoverTick(object? sender, EventArgs e)
    {
        if (_hoverSource is not { IsVisible: true } source) { HidePanel(immediate: true); return; }
        if (!GetCursorPos(out var cursor)) return;
        var point = new Point(cursor.X, cursor.Y);
        var hoveredRoot = GetAncestor(WindowFromPoint(cursor), 2);
        var sourceRoot = GetAncestor(new WindowInteropHelper(source).Handle, 2);
        var panelRoot = new WindowInteropHelper(this).Handle;
        if (PlayerSourcePopup.IsOpen || AudioDevicePopup.IsOpen ||
            AppVolumePopup.IsOpen ||
            _seeking ||
            _appVolumeDragging ||
            hoveredRoot == sourceRoot && _hoverSourceBounds.Contains(point) ||
            hoveredRoot == panelRoot && NativeWindowInteraction.GetScreenBounds(this).Contains(point) ||
            IsActive && Mouse.LeftButton == MouseButtonState.Pressed)
        { _hoverLeftAt = null; return; }
        _hoverLeftAt ??= Environment.TickCount64;
        if (Environment.TickCount64 - _hoverLeftAt >= 200) HidePanel();
    }

    internal async Task ShowNearAsync(Rect anchor, DisplayMonitor display, CoverPosition coverPosition, bool activate = true)
    {
        if (_disposed) return;
        var version = ++_showVersion;
        _showCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _showCancellation = cancellation;
        IsOpening = true;
        IsClosing = false;
        _canDismissOnDeactivate = false;
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (_disposed || version != _showVersion) return;
            var work = display.WorkArea;
            var area = new Rect(work.Left, work.Top, work.Width, work.Height);
            var scale = display.PixelsPerDip;
            var approximate = LyricsControlPanelPlacement.Place(anchor, area, new Size(Width * scale, Height * scale), scale, coverPosition);
            Left = approximate.X / scale;
            Top = approximate.Y / scale;
            Show();
            var hwnd = new WindowInteropHelper(this).Handle;
            scale = TaskbarNativeMethods.GetDpiForWindow(hwnd) / 96.0;
            if (scale <= 0) scale = display.PixelsPerDip;
            var size = new Size(ActualWidth * scale, ActualHeight * scale);
            var position = LyricsControlPanelPlacement.Place(anchor, area, size, scale, coverPosition);
            var x = (int)Math.Round(position.X);
            var y = (int)Math.Round(position.Y);
            var width = (int)Math.Round(size.Width);
            var height = (int)Math.Round(size.Height);
            TaskbarNativeMethods.SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, x, y, width, height, TaskbarNativeMethods.SWP_NOACTIVATE);
            var monitor = display.Bounds;
            _backdropDisplayBounds = new Drawing.Rectangle(monitor.Left, monitor.Top, monitor.Width, monitor.Height);
            BackdropImage.Source = null;
            UpdateBackdrop();
            RefreshAudioOutputDevices();
            RefreshAppVolume();
            NativeWindowInteraction.SetClickThrough(hwnd, false);
            VisualRoot.IsHitTestVisible = true;
            PaintTimeline();
            FadeTo(1);
            _canDismissOnDeactivate = activate;
            if (activate) Activate();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch { if (version == _showVersion) HidePanel(immediate: true); throw; }
        finally
        {
            if (ReferenceEquals(_showCancellation, cancellation)) _showCancellation = null;
            if (version == _showVersion) IsOpening = false;
        }
    }

    internal void HidePanel(bool immediate = false)
    {
        _hoverTimer.Stop(); _hoverSource = null; _hoverLeftAt = null;
        if (IsClosing && !immediate) return;
        ++_showVersion;
        _showCancellation?.Cancel();
        var opening = IsOpening;
        IsOpening = false;
        _canDismissOnDeactivate = false;
        if (!IsVisible) { if (opening) Hidden?.Invoke(this, EventArgs.Empty); return; }
        IsClosing = true;
        Hiding?.Invoke(this, EventArgs.Empty);
        VisualRoot.IsHitTestVisible = false;
        _volumePopupCloseTimer.Stop();
        PlayerSourcePopup.IsOpen = false;
        AudioDevicePopup.IsOpen = false;
        AppVolumePopup.IsOpen = false;
        NativeWindowInteraction.SetClickThrough(new WindowInteropHelper(this).Handle, true);
        _seeking = false; _seekThumbDragging = false; _pendingSeek = null;
        _appVolumeDragging = false;
        _playerOpenError = null;
        if (SeekSlider.IsMouseCaptureWithin) Mouse.Capture(null);
        if (AppVolumeSlider.IsMouseCaptureWithin) Mouse.Capture(null);
        if (IsKeyboardFocusWithin) Keyboard.ClearFocus();
        ShowKeyboardFocus = false;
        if (immediate) { FinishHide(); return; }
        FadeTo(0, FinishHide);
    }

    private void FadeTo(double opacity, Action? completed = null)
    {
        var version = _showVersion;
        FloatingPanelAnimation.Fade(VisualRoot, opacity > 0, immediate: false, () =>
        {
            if (!_disposed && version == _showVersion) completed?.Invoke();
        }, preserveDuration: true);
    }

    private void FinishHide()
    {
        FloatingPanelAnimation.Fade(VisualRoot, visible: false, immediate: true);
        if (!IsVisible) return;
        Hide();
        BackdropImage.Source = null;
        Backdrop.Visibility = Visibility.Collapsed;
        _backdropDisplayBounds = Drawing.Rectangle.Empty;
        IsClosing = false;
        Hidden?.Invoke(this, EventArgs.Empty);
        App.ScheduleWorkingSetTrim();
    }

    private void OnSourceInitialized(object? sender, EventArgs e) => TaskbarPlacementService.ApplyToolWindowStyle(new WindowInteropHelper(this).Handle);
    private void OnDeactivated(object? sender, EventArgs e) { if (_canDismissOnDeactivate && !PlayerSourcePopup.IsOpen) HidePanel(); }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!CanInteract) return;
        ShowKeyboardFocus = true;
        if (e.Key != Key.Escape) return;
        if (PlayerSourcePopup.IsOpen) OnPlayerSourceMenuKeyDown(sender, e);
        else { e.Handled = true; HidePanel(); }
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e) => ShowKeyboardFocus = false;
    private void OnThemeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(ApplyMaterial);

    private void ApplyMaterial()
    {
        if (_disposed) return;
        var highContrast = SystemParameters.HighContrast;
        Surface.CornerRadius = new CornerRadius(_cornerRadius);
        UpdateBackdrop();
        if (highContrast)
        {
            Resources["PanelCardBackgroundBrush"] = SystemColors.WindowBrush;
            Resources["PanelCardBorderBrush"] = SystemColors.WindowTextBrush;
            ApplyControlPalette(SystemColors.WindowTextColor);
            Resources["PanelForeground"] = SystemColors.WindowTextBrush;
            Resources["PanelSubtle"] = SystemColors.WindowTextBrush;
            Resources["PanelLine"] = SystemColors.WindowTextBrush;
            Resources["PanelButton"] = SystemColors.HighlightBrush;
            Resources["PanelButtonText"] = SystemColors.HighlightTextBrush;
            return;
        }

        var tint = _useBlackBackground ? Colors.Black : Colors.White;
        var foreground = _useBlackBackground ? Colors.White : Colors.Black;
        var alpha = (byte)Math.Round(255 * _tintOpacity);
        Resources["PanelCardBackgroundBrush"] = CreateFrozenBrush(Color.FromArgb(alpha, tint.R, tint.G, tint.B));
        Resources["PanelCardBorderBrush"] = CreateFrozenBrush(Color.FromArgb(64, foreground.R, foreground.G, foreground.B));
        Resources["PanelForeground"] = CreateFrozenBrush(foreground);
        Resources["PanelSubtle"] = CreateFrozenBrush(MixColors(foreground, tint, 0.16));
        Resources["PanelLine"] = CreateFrozenBrush(Color.FromArgb(88, foreground.R, foreground.G, foreground.B));
        Resources["PanelButton"] = CreateFrozenBrush(foreground);
        Resources["PanelButtonText"] = CreateFrozenBrush(tint);
        ApplyControlPalette(foreground);
    }

    private void ApplyControlPalette(Color foreground)
    {
        Resources["AudioControlBackgroundBrush"] = CreateFrozenBrush(Color.FromArgb(18, foreground.R, foreground.G, foreground.B));
        Resources["AudioControlBorderBrush"] = CreateFrozenBrush(Color.FromArgb(34, foreground.R, foreground.G, foreground.B));
        Resources["AudioRowHoverBrush"] = CreateFrozenBrush(Color.FromArgb(42, foreground.R, foreground.G, foreground.B));
        Resources["AudioRowSelectedBrush"] = CreateFrozenBrush(Color.FromArgb(32, foreground.R, foreground.G, foreground.B));
    }

    private static Color MixColors(Color first, Color second, double weight) => Color.FromRgb(
        (byte)Math.Round(first.R + (second.R - first.R) * weight),
        (byte)Math.Round(first.G + (second.G - first.G) * weight),
        (byte)Math.Round(first.B + (second.B - first.B) * weight));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void OnAudioDeviceSelectorClick(object sender, RoutedEventArgs e)
    {
        if (!CanInteract) return;
        PlayerSourcePopup.IsOpen = false;
        if (AudioDevicePopup.IsOpen)
        {
            AudioDevicePopup.IsOpen = false;
            return;
        }

        _volumePopupCloseTimer.Stop();
        AppVolumePopup.IsOpen = false;
        RefreshAudioOutputDevices();
        AudioDevicePopup.IsOpen = true;
    }

    private void RefreshAudioOutputDevices()
    {
        if (_disposed) return;
        var devices = AudioOutputDeviceService.GetActiveOutputDevices();
        var defaultDevice = devices.FirstOrDefault(d => d.IsDefault) ?? (devices.Count > 0 ? devices[0] : null);
        CurrentAudioDeviceText.Text = defaultDevice?.FriendlyName ?? Text.T("UI_NoAudioOutputDevices");
        CurrentAudioDeviceText.ToolTip = CurrentAudioDeviceText.Text;
        var isHeadphone = defaultDevice?.IsHeadphone == true;
        OutputIconHeadphone.Visibility = isHeadphone ? Visibility.Visible : Visibility.Collapsed;
        OutputIconSpeaker.Visibility = isHeadphone ? Visibility.Collapsed : Visibility.Visible;

        AudioDeviceItemsPanel.Children.Clear();
        if (devices.Count == 0)
        {
            var emptyMessage = new TextBlock
            {
                Text = Text.T("UI_NoAudioOutputDevices"),
                Margin = new Thickness(10, 6, 10, 6),
                FontSize = 12
            };
            emptyMessage.SetResourceReference(TextBlock.ForegroundProperty, "PanelSubtle");
            AudioDeviceItemsPanel.Children.Add(emptyMessage);
            return;
        }

        var itemStyle = (Style)Resources["AudioDeviceOptionButtonStyle"];

        foreach (var device in devices)
        {
            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = device.FriendlyName,
                FontSize = 12.5,
                FontWeight = device.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            nameBlock.SetResourceReference(TextBlock.ForegroundProperty, device.IsDefault ? "PanelForeground" : "PanelSubtle");
            rowGrid.Children.Add(nameBlock);

            if (device.IsDefault)
            {
                var checkBlock = new TextBlock
                {
                    Text = "✓",
                    Margin = new Thickness(10, 0, 0, 0),
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                checkBlock.SetResourceReference(TextBlock.ForegroundProperty, "PanelForeground");
                Grid.SetColumn(checkBlock, 1);
                rowGrid.Children.Add(checkBlock);
            }

            var itemBtn = new System.Windows.Controls.Button
            {
                Style = itemStyle,
                Tag = device.IsDefault ? "Selected" : null,
                Content = rowGrid,
                ToolTip = device.FriendlyName
            };

            var capturedDevice = device;
            itemBtn.Click += (_, _) =>
            {
                AudioDevicePopup.IsOpen = false;
                if (!capturedDevice.IsDefault && AudioOutputDeviceService.SetDefaultOutputDevice(capturedDevice.Id))
                {
                    RefreshAudioOutputDevices();
                    RefreshAppVolume();
                }
            };
            AudioDeviceItemsPanel.Children.Add(itemBtn);
        }
    }

    private void OnPrevious(object sender, RoutedEventArgs e) { if (CanInteract && PreviousButton.IsEnabled) _execute(MediaHotkeyAction.PreviousTrack); }
    private void OnPlay(object sender, RoutedEventArgs e) { if (CanInteract && PlayButton.IsEnabled) _execute(MediaHotkeyAction.TogglePlayPause); }
    private void OnNext(object sender, RoutedEventArgs e) { if (CanInteract && NextButton.IsEnabled) _execute(MediaHotkeyAction.NextTrack); }

    private void OnAppVolumeButtonMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!CanInteract) return;
        PlayerSourcePopup.IsOpen = false;
        _volumePopupCloseTimer.Stop();
        AudioDevicePopup.IsOpen = false;
        RefreshAppVolume();
        AppVolumePopup.IsOpen = true;
    }

    private void OnAppVolumeButtonMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_appVolumeDragging)
        {
            _volumePopupCloseTimer.Stop();
            _volumePopupCloseTimer.Start();
        }
    }

    private void OnAppVolumePopupMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _volumePopupCloseTimer.Stop();
    }

    private void OnAppVolumePopupMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_appVolumeDragging)
        {
            _volumePopupCloseTimer.Stop();
            _volumePopupCloseTimer.Start();
        }
    }

    private void OnVolumePopupCloseTick(object? sender, EventArgs e)
    {
        _volumePopupCloseTimer.Stop();
        if (_appVolumeDragging) return;
        if (!AppVolumeMuteButton.IsMouseOver && AppVolumePopup.Child is not { IsMouseOver: true })
        {
            AppVolumePopup.IsOpen = false;
        }
    }

    private void RefreshAppVolume()
    {
        if (_disposed) return;
        _lastAppVolumeRefreshUtc = DateTimeOffset.UtcNow;
        var state = AppAudioVolumeService.TryGetAppVolume(_currentSourceApp, _currentSourceAumid);
        _updatingAppVolumeUi = true;
        try
        {
            if (!state.Available)
            {
                AppVolumeSlider.IsEnabled = false;
                AppVolumeMuteButton.IsEnabled = false;
                AppVolumeSlider.Value = 0;
                AppVolumePercentText.Text = "--";
                _appVolumeMuted = false;
                PaintAppVolumeIcon(0, muted: false);
                AppVolumeMuteButton.ToolTip = "当前应用音频会话未激活";
                return;
            }

            var percent = Math.Clamp((int)Math.Round(state.Volume * 100f), 0, 100);
            _appVolumeMuted = state.IsMuted;
            AppVolumeSlider.IsEnabled = true;
            AppVolumeMuteButton.IsEnabled = true;
            AppVolumeSlider.Value = percent;
            AppVolumePercentText.Text = state.IsMuted ? "静音" : $"{percent}%";
            PaintAppVolumeIcon(percent, state.IsMuted);
            AppVolumeMuteButton.ToolTip = state.IsMuted
                ? "当前应用已静音（滚轮调节，点击恢复）"
                : $"当前应用音量：{percent}%（滚轮上下调节，点击静音）";
        }
        finally
        {
            _updatingAppVolumeUi = false;
        }
    }

    private void PaintAppVolumeIcon(int percent, bool muted)
    {
        var isSilent = muted || percent <= 0;
        AppVolumeMuteX.Visibility = isSilent ? Visibility.Visible : Visibility.Collapsed;
        AppVolumeWaveLow.Visibility = !isSilent && percent > 0 ? Visibility.Visible : Visibility.Collapsed;
        AppVolumeWaveHigh.Visibility = !isSilent && percent >= 50 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAppVolumeDragStarted(object sender, MouseButtonEventArgs e)
    {
        if (!CanInteract || !AppVolumeSlider.IsEnabled) return;
        _appVolumeDragging = true;
        _volumePopupCloseTimer.Stop();
    }

    private void OnAppVolumeDragFinished(object sender, MouseButtonEventArgs e)
    {
        _appVolumeDragging = false;
        _lastAppVolumeRefreshUtc = DateTimeOffset.UtcNow;
    }

    private void OnAppVolumeThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (!CanInteract || !AppVolumeSlider.IsEnabled) return;
        _appVolumeDragging = true;
        _volumePopupCloseTimer.Stop();
    }

    private void OnAppVolumeThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _appVolumeDragging = false;
        _lastAppVolumeRefreshUtc = DateTimeOffset.UtcNow;
    }

    private void OnAppVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingAppVolumeUi || !CanInteract || !AppVolumeSlider.IsEnabled) return;
        var percent = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        if (AppAudioVolumeService.TrySetAppVolume(_currentSourceApp, _currentSourceAumid, percent / 100f))
        {
            if (percent > 0) _appVolumeMuted = false;
            AppVolumePercentText.Text = _appVolumeMuted ? "静音" : $"{percent}%";
            PaintAppVolumeIcon(percent, _appVolumeMuted);
            AppVolumeMuteButton.ToolTip = _appVolumeMuted
                ? "当前应用已静音（滚轮调节，点击恢复）"
                : $"当前应用音量：{percent}%（滚轮上下调节，点击静音）";
            _lastAppVolumeRefreshUtc = DateTimeOffset.UtcNow;
        }
    }

    private void OnAppVolumeMuteClick(object sender, RoutedEventArgs e)
    {
        if (!CanInteract || !AppVolumeMuteButton.IsEnabled) return;
        var nextMuted = !_appVolumeMuted;
        if (AppAudioVolumeService.TrySetAppMute(_currentSourceApp, _currentSourceAumid, nextMuted))
        {
            _appVolumeMuted = nextMuted;
            var percent = Math.Clamp((int)Math.Round(AppVolumeSlider.Value), 0, 100);
            AppVolumePercentText.Text = nextMuted ? "静音" : $"{percent}%";
            PaintAppVolumeIcon(percent, nextMuted);
            AppVolumeMuteButton.ToolTip = nextMuted
                ? "当前应用已静音（滚轮调节，点击恢复）"
                : $"当前应用音量：{percent}%（滚轮上下调节，点击静音）";
            _lastAppVolumeRefreshUtc = DateTimeOffset.UtcNow;
        }
    }

    private void OnAppVolumeMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!CanInteract) return;
        PlayerSourcePopup.IsOpen = false;
        if (!AppVolumeSlider.IsEnabled)
        {
            RefreshAppVolume();
        }
        if (!AppVolumeSlider.IsEnabled) return;

        _volumePopupCloseTimer.Stop();
        AudioDevicePopup.IsOpen = false;
        if (!AppVolumePopup.IsOpen)
        {
            AppVolumePopup.IsOpen = true;
        }

        var step = e.Delta > 0 ? 4 : -4;
        AppVolumeSlider.Value = Math.Clamp(Math.Round(AppVolumeSlider.Value + step), 0, 100);
        e.Handled = true;
    }

    private void OnSeekStarted(object sender, MouseButtonEventArgs e)
    {
        if (!CanInteract || !SeekSlider.IsEnabled) return;
        _seeking = true;
        _seekIdentity = _trackIdentity;
    }

    private void OnSeekFinished(object sender, MouseButtonEventArgs e)
    {
        // If dragging the thumb, wait for Thumb.DragCompletedEvent so final thumb value is committed cleanly once.
        if (_seekThumbDragging) return;
        CommitSeek();
    }

    private void OnSeekThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (!CanInteract || !SeekSlider.IsEnabled) return;
        _seeking = true;
        _seekThumbDragging = true;
        _seekIdentity = _trackIdentity;
    }

    private void OnSeekThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _seekThumbDragging = false;
        CommitSeek();
    }

    private void OnSeekKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (IsSeekKey(e.Key))
        { _seeking = true; _seekIdentity = _trackIdentity; }
    }

    private void OnSeekKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_seeking && IsSeekKey(e.Key)) CommitSeek();
    }

    private static bool IsSeekKey(Key key) => key is Key.Left or Key.Right or Key.Up or Key.Down
        or Key.Home or Key.End or Key.PageUp or Key.PageDown;

    private void CommitSeek()
    {
        if (CanInteract && _seeking && SeekSlider.IsEnabled && _seekIdentity == _trackIdentity)
        {
            var target = SliderPosition;
            _pendingSeek = target;
            _pendingSeekStarted = _timeProvider.GetTimestamp();
            TaskObserver.Observe(CommitSeekAsync(target, _trackIdentity), "lyrics control panel seek commit");
        }
        _seeking = false;
    }

    private async Task CommitSeekAsync(TimeSpan target, string identity)
    {
        var succeeded = await _seek(target);
        if (!succeeded && !_disposed && _trackIdentity == identity && !_seeking)
        {
            _pendingSeek = null;
            PaintTimeline();
        }
    }

    private bool CanApplyTimeline(TimeSpan position)
    {
        if (_pendingSeek is not { } target) return true;
        var elapsed = _timeProvider.GetElapsedTime(_pendingSeekStarted);
        var expected = Math.Min(_duration.TotalSeconds, target.TotalSeconds + (_playing ? elapsed.TotalSeconds : 0));
        if (elapsed < TimeSpan.FromSeconds(2) && Math.Abs(position.TotalSeconds - expected) > 0.5)
            return false;
        _pendingSeek = null;
        return true;
    }

    private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => PaintTime();
    private TimeSpan SliderPosition => TimeSpan.FromMilliseconds(Math.Round(SeekSlider.Value / 1000 * _duration.TotalMilliseconds));

    private void PaintTime()
    {
        if (ElapsedText is null) return;
        var position = SliderPosition;
        ElapsedText.Text = FormatTime(position);
        DurationText.Text = FormatTime(_duration);
        AutomationProperties.SetHelpText(SeekSlider, $"{ElapsedText.Text} / {DurationText.Text}");
    }

    private static string FormatTime(TimeSpan value) => value.ToString(value.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", System.Globalization.CultureInfo.InvariantCulture);

    public void Dispose()
    {
        if (_disposed) return;
        Close();
        GC.SuppressFinalize(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _disposed = true; ++_showVersion;
        _showCancellation?.Cancel();
        _hoverTimer.Stop();
        _hoverTimer.Tick -= OnHoverTick;
        _volumePopupCloseTimer.Stop();
        _volumePopupCloseTimer.Tick -= OnVolumePopupCloseTick;
        PlayerSourcePopup.IsOpen = false;
        AudioDevicePopup.IsOpen = false;
        AppVolumePopup.IsOpen = false;
        BackdropImage.Source = null;
        if (_vinylStarted) { _vinylStoryboard.Stop(this); _vinylStarted = false; _vinylRotating = false; }
        FloatingPanelAnimation.Fade(VisualRoot, visible: false, immediate: true);
        SourceInitialized -= OnSourceInitialized; Deactivated -= OnDeactivated;
        PreviewKeyDown -= OnPreviewKeyDown; PreviewMouseDown -= OnPreviewMouseDown;
        NativeWindowTheme.ThemeChanged -= OnThemeChanged;
        SeekSlider.RemoveHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnSeekStarted));
        SeekSlider.RemoveHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnSeekFinished));
        SeekSlider.RemoveHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnSeekThumbDragStarted));
        SeekSlider.RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSeekThumbDragCompleted));
        AppVolumeSlider.RemoveHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnAppVolumeDragStarted));
        AppVolumeSlider.RemoveHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnAppVolumeDragFinished));
        AppVolumeSlider.RemoveHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnAppVolumeThumbDragStarted));
        AppVolumeSlider.RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnAppVolumeThumbDragCompleted));
        _hoverSource = null;
        base.OnClosed(e);
    }

    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out TaskbarNativeMethods.NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(TaskbarNativeMethods.NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
