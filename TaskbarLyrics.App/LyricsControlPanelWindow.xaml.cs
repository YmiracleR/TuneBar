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
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using Color = System.Windows.Media.Color;
using SystemColors = System.Windows.SystemColors;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Drawing = System.Drawing;

namespace TaskbarLyrics.App;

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
    private readonly Action<PlaybackLoopMode> _cycleLoopMode;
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
    private PlaybackLoopMode _loopMode = PlaybackLoopMode.Unknown;
    private bool _canChangeLoopMode;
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
    private double _brightness = AppSettings.DefaultEmbeddedPanelBrightness;
    private double _tintOpacity = AppSettings.DefaultEmbeddedPanelTintOpacity;
    private double _blurAmount = AppSettings.DefaultEmbeddedPanelBlurAmount;
    private Color _backdropColor = Color.FromRgb(128, 128, 128);

    internal bool IsOpening { get; private set; }
    internal bool IsClosing { get; private set; }
    private bool CanInteract => IsVisible && !IsOpening && !IsClosing && !_disposed;
    internal event EventHandler? Hiding;
    internal event EventHandler? Hidden;

    internal LyricsControlPanelWindow(
        Action<MediaHotkeyAction> execute,
        Func<TimeSpan, Task<bool>> seek,
        Action<PlaybackLoopMode>? cycleLoopMode = null)
    {
        InitializeComponent();
        _execute = execute;
        _seek = seek;
        _cycleLoopMode = cycleLoopMode ?? (_ => { });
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
        PaintLoopMode();
    }

    internal void UpdateTrack(TrackInfo? track, bool isPlaying, string? coverDataUri,
        string? fallbackIconDataUri, bool translationEnabled, PlayerSourceBadge sourceBadge)
    {
        _ = translationEnabled;
        if (_disposed) return;
        var identity = track is null ? string.Empty : LyricSyncService.BuildStableTrackIdentity(track);
        if (_trackIdentity != identity) { _trackIdentity = identity; _seeking = false; _pendingSeek = null; }
        var title = track is null ? Text.T("UI_NothingPlaying") : string.IsNullOrEmpty(track.Title) ? Text.T("UI_UnknownSong") : track.Title;
        var artist = track is null ? Text.T("UI_NoMediaIsCurrentlyPlaying") : string.IsNullOrEmpty(track.Artist) ? Text.T("UI_UnknownArtist") : track.Artist;
        if (TitleText.Text != title) { TitleText.Text = title; TitleText.ToolTip = title; }
        if (ArtistText.Text != artist) { ArtistText.Text = artist; ArtistText.ToolTip = artist; }
        SourceText.Text = sourceBadge.DisplayName ?? string.Empty;
        SourceRow.Visibility = SourceText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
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
            TaskObserver.Observe(LoadSourceAsync(_sourceUri), "taskbar panel source icon");
        }
        SourceMark.Background = badge.UsesDefaultIcon ? Brushes.WhiteSmoke : Brushes.Transparent;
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
        }
    }

    internal void UpdateTimeline(TimeSpan position, TimeSpan duration, bool isPlaying, bool canSeek)
    {
        if (_disposed) return;
        _position = position;
        _duration = duration;
        _canSeek = canSeek;
        _playing = isPlaying;
        if (!CanInteract || DateTimeOffset.UtcNow - _lastTimelinePaintUtc < TimeSpan.FromMilliseconds(250)) return;
        PaintTimeline();
        if (!_appVolumeDragging && DateTimeOffset.UtcNow - _lastAppVolumeRefreshUtc >= TimeSpan.FromMilliseconds(750))
        {
            RefreshAppVolume();
        }
    }

    internal void UpdatePlaybackExtras(
        string? sourceApp,
        string? sourceAppUserModelId,
        PlaybackLoopMode loopMode,
        bool canChangeLoopMode)
    {
        if (_disposed) return;
        var sourceChanged = !string.Equals(_currentSourceApp, sourceApp ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_currentSourceAumid, sourceAppUserModelId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        _currentSourceApp = sourceApp ?? string.Empty;
        _currentSourceAumid = sourceAppUserModelId ?? string.Empty;

        if (_loopMode != loopMode || _canChangeLoopMode != canChangeLoopMode)
        {
            _loopMode = loopMode;
            _canChangeLoopMode = canChangeLoopMode;
            PaintLoopMode();
        }

        if (sourceChanged && IsVisible && !_appVolumeDragging)
        {
            RefreshAppVolume();
        }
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

    internal void ConfigureMaterial(double brightness, double tintOpacity, double blurAmount)
    {
        if (_disposed || (_brightness, _tintOpacity, _blurAmount) == (brightness, tintOpacity, blurAmount)) return;
        _brightness = brightness;
        _tintOpacity = tintOpacity;
        _blurAmount = blurAmount;
        ApplyMaterial();
    }

    private void CaptureBackdrop(int x, int y, int width, int height, DisplayMonitor display, double scale)
    {
        BackdropImage.Source = null;
        _backdropColor = Color.FromRgb(128, 128, 128);
        if (SystemParameters.HighContrast || width <= 0 || height <= 0) return;

        // Keep enough pixels around the card for changes to the blur radius while it is open.
        var padding = (int)Math.Ceiling(AppSettings.MaxEmbeddedPanelBlurAmount * scale);
        var bounds = display.Bounds;
        var capture = Drawing.Rectangle.Intersect(
            new Drawing.Rectangle(x - padding, y - padding, width + 2 * padding, height + 2 * padding),
            new Drawing.Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        if (capture.Width <= 0 || capture.Height <= 0) return;

        try
        {
            const Drawing.Imaging.PixelFormat format = Drawing.Imaging.PixelFormat.Format32bppRgb;
            using var bitmap = new Drawing.Bitmap(capture.Width, capture.Height, format);
            using (var graphics = Drawing.Graphics.FromImage(bitmap))
            {
                // SourceCopy omits layered windows, including the panel itself if it is reopening.
                graphics.CopyFromScreen(capture.Location, Drawing.Point.Empty, capture.Size, Drawing.CopyPixelOperation.SourceCopy);
            }

            _backdropColor = SampleBackdropColor(bitmap, x - capture.Left, y - capture.Top, width, height);
            var pixels = bitmap.LockBits(new Drawing.Rectangle(Drawing.Point.Empty, capture.Size), Drawing.Imaging.ImageLockMode.ReadOnly, format);
            try
            {
                var image = new WriteableBitmap(capture.Width, capture.Height, 96, 96, PixelFormats.Bgr32, null);
                image.WritePixels(new Int32Rect(0, 0, capture.Width, capture.Height), pixels.Scan0,
                    pixels.Stride * pixels.Height, pixels.Stride, 0, 0);
                image.Freeze();
                BackdropImage.Source = image;
            }
            finally
            {
                bitmap.UnlockBits(pixels);
            }

            Canvas.SetLeft(BackdropImage, (capture.Left - x) / scale);
            Canvas.SetTop(BackdropImage, (capture.Top - y) / scale);
            BackdropImage.Width = capture.Width / scale;
            BackdropImage.Height = capture.Height / scale;
            BackdropClip.Rect = new Rect(0, 0, width / scale, height / scale);
        }
        catch (ExternalException exception)
        {
            Log.Diagnostic("CONTROL_PANEL", $"Backdrop unavailable: 0x{exception.HResult:X}");
        }
    }

    private static Color SampleBackdropColor(Drawing.Bitmap bitmap, int x, int y, int width, int height)
    {
        int red = 0, green = 0, blue = 0;
        for (var row = 1; row <= 3; row++)
        {
            var sampleY = Math.Clamp(y + row * height / 4, 0, bitmap.Height - 1);
            for (var column = 1; column <= 3; column++)
            {
                var sampleX = Math.Clamp(x + column * width / 4, 0, bitmap.Width - 1);
                var pixel = bitmap.GetPixel(sampleX, sampleY);
                red += pixel.R;
                green += pixel.G;
                blue += pixel.B;
            }
        }

        return Color.FromRgb((byte)(red / 9), (byte)(green / 9), (byte)(blue / 9));
    }

    private void OnHoverTick(object? sender, EventArgs e)
    {
        if (_hoverSource is not { IsVisible: true } source) { HidePanel(immediate: true); return; }
        if (!GetCursorPos(out var cursor)) return;
        var point = new Point(cursor.X, cursor.Y);
        var hoveredRoot = GetAncestor(WindowFromPoint(cursor), 2);
        var sourceRoot = GetAncestor(new WindowInteropHelper(source).Handle, 2);
        var panelRoot = new WindowInteropHelper(this).Handle;
        if (AudioDevicePopup.IsOpen ||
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
            CaptureBackdrop(x, y, width, height, display, scale);
            ApplyMaterial();
            RefreshAudioOutputDevices();
            RefreshAppVolume();
            PaintLoopMode();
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
        AudioDevicePopup.IsOpen = false;
        AppVolumePopup.IsOpen = false;
        NativeWindowInteraction.SetClickThrough(new WindowInteropHelper(this).Handle, true);
        _seeking = false; _seekThumbDragging = false; _pendingSeek = null;
        _appVolumeDragging = false;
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
        IsClosing = false;
        Hidden?.Invoke(this, EventArgs.Empty);
        App.ScheduleWorkingSetTrim();
    }

    private void OnSourceInitialized(object? sender, EventArgs e) => TaskbarPlacementService.ApplyToolWindowStyle(new WindowInteropHelper(this).Handle);
    private void OnDeactivated(object? sender, EventArgs e) { if (_canDismissOnDeactivate) HidePanel(); }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!CanInteract) return;
        ShowKeyboardFocus = true;
        if (e.Key == Key.Escape) { e.Handled = true; HidePanel(); }
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e) => ShowKeyboardFocus = false;
    private void OnThemeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(ApplyMaterial);

    private void ApplyMaterial()
    {
        if (_disposed) return;
        var highContrast = SystemParameters.HighContrast;
        Backdrop.Visibility = !highContrast && BackdropImage.Source is not null && _blurAmount > 0 && _tintOpacity < 1
            ? Visibility.Visible : Visibility.Collapsed;
        BackdropBlur.Radius = _blurAmount;
        if (highContrast)
        {
            Resources["PanelCardBackgroundBrush"] = SystemColors.WindowBrush;
            Resources["AudioPopupBackgroundBrush"] = SystemColors.WindowBrush;
            Resources["PanelCardBorderBrush"] = SystemColors.WindowTextBrush;
            ApplyControlPalette(SystemColors.WindowTextColor);
            Resources["PanelForeground"] = SystemColors.WindowTextBrush;
            Resources["PanelSubtle"] = SystemColors.WindowTextBrush;
            Resources["PanelLine"] = SystemColors.WindowTextBrush;
            Resources["PanelButton"] = SystemColors.HighlightBrush;
            Resources["PanelButtonText"] = SystemColors.HighlightTextBrush;
            return;
        }

        var tint = (byte)Math.Round(255 * _brightness);
        // Keep one alpha step so the layered window still receives input at zero opacity.
        var alpha = (byte)Math.Max(1, Math.Round(255 * _tintOpacity));
        var tintColor = Color.FromRgb(tint, tint, tint);
        var cardColor = MixColors(_backdropColor, tintColor, _tintOpacity);
        var luminance = 0.2126 * cardColor.ScR + 0.7152 * cardColor.ScG + 0.0722 * cardColor.ScB;
        var foreground = luminance >= 0.179 ? Colors.Black : Colors.White;
        var inverse = luminance >= 0.179 ? Colors.White : Colors.Black;
        Resources["PanelCardBackgroundBrush"] = CreateFrozenBrush(Color.FromArgb(alpha, tint, tint, tint));
        Resources["PanelCardBorderBrush"] = CreateFrozenBrush(Color.FromArgb(64, foreground.R, foreground.G, foreground.B));
        Resources["PanelForeground"] = CreateFrozenBrush(foreground);
        Resources["PanelSubtle"] = CreateFrozenBrush(MixColors(foreground, cardColor, 0.16));
        Resources["PanelLine"] = CreateFrozenBrush(Color.FromArgb(88, foreground.R, foreground.G, foreground.B));
        Resources["PanelButton"] = CreateFrozenBrush(foreground);
        Resources["PanelButtonText"] = CreateFrozenBrush(inverse);
        // The popup needs a solid surface even when the main card is translucent.
        Resources["AudioPopupBackgroundBrush"] = CreateFrozenBrush(MixColors(cardColor, inverse, 0.08));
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

    private void OnLoopModeClick(object sender, RoutedEventArgs e)
    {
        if (!CanInteract || !_canChangeLoopMode) return;
        _cycleLoopMode(_loopMode);
    }

    private void PaintLoopMode()
    {
        if (LoopIconList is null) return;

        LoopIconList.Visibility = Visibility.Collapsed;
        LoopIconSingle.Visibility = Visibility.Collapsed;
        LoopIconShuffle.Visibility = Visibility.Collapsed;
        LoopIconSequence.Visibility = Visibility.Collapsed;

        string modeLabel;
        switch (_loopMode)
        {
            case PlaybackLoopMode.SingleLoop:
                LoopIconSingle.Visibility = Visibility.Visible;
                modeLabel = "单曲循环";
                break;
            case PlaybackLoopMode.Shuffle:
                LoopIconShuffle.Visibility = Visibility.Visible;
                modeLabel = "随机播放";
                break;
            case PlaybackLoopMode.ListLoop:
                LoopIconList.Visibility = Visibility.Visible;
                modeLabel = "列表循环";
                break;
            case PlaybackLoopMode.Sequence:
                LoopIconSequence.Visibility = Visibility.Visible;
                modeLabel = "顺序播放";
                break;
            default:
                LoopIconList.Visibility = Visibility.Visible;
                modeLabel = "循环状态未知";
                break;
        }

        LoopModeButton.Cursor = _canChangeLoopMode ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        LoopModeButton.Opacity = _loopMode == PlaybackLoopMode.Unknown && !_canChangeLoopMode ? 0.58 : 1.0;
        LoopModeButton.ToolTip = _canChangeLoopMode
            ? $"{modeLabel}（点击切换）"
            : (_loopMode == PlaybackLoopMode.Unknown
                ? "当前播放器未向 Windows SMTC 上报循环模式（Spotify / Apple Music 等支持）"
                : $"{modeLabel}（当前播放器不支持外部切换）");
    }

    private void OnAppVolumeButtonMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!CanInteract) return;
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
