using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace TuneBar.App;

internal sealed record NativeLyricsFramePayload(
    string CurrentLine,
    string NextLine,
    double LineProgress,
    int CurrentLineIndex,
    string TrackId,
    bool IsPureMusic,
    bool IsPlaying,
    double? WordScanProgress,
    string CurrentTranslation,
    string NextTranslation,
    bool ShowTranslation,
    bool AnimateTransition,
    LyricsPresentationScene Scene,
    double? TrackProgress = null);

internal sealed record NativeCoverPayload(
    string? CoverDataUri,
    string FallbackText,
    string? FallbackIconDataUri,
    string VisualIdentity);

internal partial class NativeTaskbarLyricsView : System.Windows.Controls.UserControl, IDisposable
{
    private static readonly FontFamily SystemSharedFontFamily =
        new("Segoe UI Variable Display, Microsoft YaHei UI, Segoe UI");

    private static readonly DropShadowEffect DarkHaloShadow = CreateFrozenHalo(Colors.Black, blurRadius: 4.5, opacity: 0.88);
    private static readonly DropShadowEffect LightHaloShadow = CreateFrozenHalo(Colors.White, blurRadius: 5.0, opacity: 0.94);

    private readonly Storyboard _vinylStoryboard;
    private readonly DispatcherTimer _backgroundSampleTimer;
    private readonly AdaptiveLyricForeground _adaptiveForeground = new();
    private readonly int[] _samplePixels = new int[SampleGridWidth * SampleGridHeight];

    private const int SampleGridWidth = 16;
    private const int SampleGridHeight = 4;

    private AppSettings _settings = new();
    private LyricsLayoutMetrics? _metrics;
    private Color _primaryColor = Colors.White;
    private Color _secondaryColor = Color.FromArgb(228, 224, 232, 242);
    private Color _translationColor = Color.FromArgb(235, 224, 232, 242);
    private Color _configuredCustomColor = Colors.White;

    private bool _vinylStoryboardStarted;
    private bool _vinylRotating;
    private bool _isPlaying;
    private bool _showCover = true;
    private bool _hasAlbumArtwork;
    private double? _trackProgress;
    private double _coverPerimeter;
    private bool _isHovered;
    private bool _usingNextCoverSlot;
    private bool _adaptiveBackgroundSamplingEnabled;
    private bool? _adaptiveUseDarkText;
    private bool _isShowingTranslation;
    private bool _disposed;
    private int _coverGeneration;
    private string _activeCoverKey = string.Empty;
    private string _lastTrackId = string.Empty;
    private int _lastLineIndex = -1;
    private string _lastPrimaryText = string.Empty;
    private double? _wordScanProgress;
    private Point? _coverMouseDownPoint;
    private readonly RectangleGeometry _regionClip = new();
    private int _regionAnimationVersion;

    public event Action<Rect, ControlPanelTriggerArea, ControlPanelActivation>? ControlPanelTriggered;
    public event Action<MediaHotkeyAction>? PlaybackActionRequested { add { _ = _disposed; } remove { _ = _disposed; } }
    public event Action<int, bool>? RegionVisibilityCompleted;

    public NativeTaskbarLyricsView()
    {
        InitializeComponent();

        _vinylStoryboard = CreateVinylStoryboard();
        _backgroundSampleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _backgroundSampleTimer.Tick += OnBackgroundSampleTick;

        IsVisibleChanged += (_, _) =>
        {
            SyncVinylRotation();
            SyncBackgroundSamplingState(sampleImmediately: true);
        };
        SizeChanged += (_, _) => UpdateWordScanWidth();
        CurrentLineBaseText.SizeChanged += (_, _) => UpdateWordScanWidth();
    }

    public Rect GetCoverScreenBounds() => NativeWindowInteraction.GetScreenBounds(CoverHost);

    public void RefreshLocalizedTooltips()
    {
        if (_disposed) return;
    }

    public void ApplyStyle(
        AppSettings settings,
        double pixelsPerDip,
        TaskbarBounds taskbar,
        Color primaryColor,
        Color secondaryColor,
        Color translationColor)
    {
        if (_disposed) return;

        _settings = settings.Clone();
        CoverHost.Cursor = _settings.CanTriggerControlPanel(ControlPanelTriggerArea.Cover, ControlPanelActivation.Click)
            ? System.Windows.Input.Cursors.Hand : null;
        LyricsArea.Cursor = _settings.CanTriggerControlPanel(ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Click)
            ? System.Windows.Input.Cursors.Hand : null;
        _ = secondaryColor;
        _ = translationColor;

        var metrics = LyricsLayoutMetrics.Create(_settings, pixelsPerDip, taskbar);
        _metrics = metrics;
        _showCover = _settings.ShowCover;
        _configuredCustomColor = primaryColor;

        var shouldSampleBackground = ShouldSampleScreenBackground(_settings);
        if (shouldSampleBackground != _adaptiveBackgroundSamplingEnabled)
        {
            _adaptiveBackgroundSamplingEnabled = shouldSampleBackground;
            _adaptiveUseDarkText = null;
            _adaptiveForeground.CancelConfirmation();
        }

        ApplyResolvedTextPalette();

        // Use system shared fonts by default to save ~40MB private CJK OTF memory
        var normalizedFamily = AppSettings.NormalizeFontFamily(_settings.FontFamily);
        var fontFamily = string.IsNullOrWhiteSpace(normalizedFamily) ||
                         string.Equals(normalizedFamily, AppSettings.BundledFontFamily, StringComparison.OrdinalIgnoreCase)
            ? SystemSharedFontFamily
            : new FontFamily(normalizedFamily);
        var fontWeight = ResolveFontWeight(_settings.FontWeight);

        CurrentLineBaseText.FontFamily = fontFamily;
        CurrentLineScanText.FontFamily = fontFamily;
        SecondaryLineText.FontFamily = fontFamily;
        CoverFallbackText.FontFamily = SystemSharedFontFamily;

        CurrentLineBaseText.FontWeight = fontWeight;
        CurrentLineScanText.FontWeight = fontWeight;
        SecondaryLineText.FontWeight = FontWeights.Medium;

        CurrentLineBaseText.FontSize = Math.Max(9.5, metrics.FontSize);
        CurrentLineScanText.FontSize = Math.Max(9.5, metrics.FontSize);
        SecondaryLineText.FontSize = Math.Max(9.0, metrics.FontSize * 0.88);
        CoverFallbackText.FontSize = Math.Max(10, metrics.CoverFallbackFontSize);

        SecondaryLineText.Visibility = _settings.SingleLineLyrics ? Visibility.Collapsed : Visibility.Visible;
        SecondLineRow.Height = _settings.SingleLineLyrics ? new GridLength(0) : GridLength.Auto;

        var horizontalAlign = _settings.LyricsTextAlignment switch
        {
            LyricsTextAlignment.Center => System.Windows.HorizontalAlignment.Center,
            LyricsTextAlignment.Right => System.Windows.HorizontalAlignment.Right,
            _ => System.Windows.HorizontalAlignment.Left
        };
        PrimaryLineContainer.HorizontalAlignment = horizontalAlign;
        SecondaryLineText.HorizontalAlignment = horizontalAlign;
        // Size the two lines together so line alignment does not add space between the text and cover.
        LyricsLayer.HorizontalAlignment = !_settings.ShowCover || _settings.UseFloatingWindow
            ? System.Windows.HorizontalAlignment.Stretch
            : _settings.CoverPosition == CoverPosition.Right
                ? System.Windows.HorizontalAlignment.Right
                : System.Windows.HorizontalAlignment.Left;

        var coverDiameter = Math.Max(16, metrics.CoverSize);
        CoverHost.Width = coverDiameter;
        CoverHost.Height = coverDiameter;
        ApplyCoverShape(coverDiameter, metrics.CoverCornerRadius);
        var spindleSize = Math.Clamp(Math.Round(coverDiameter * 0.21), 5, 10);
        VinylSpindleRing.Width = spindleSize;
        VinylSpindleRing.Height = spindleSize;

        if (!_settings.ShowCover)
        {
            CoverHost.Visibility = Visibility.Collapsed;
            LeftSlotColumn.Width = new GridLength(0);
            LeftGapColumn.Width = new GridLength(0);
            RightGapColumn.Width = new GridLength(0);
            RightSlotColumn.Width = new GridLength(0);
        }
        else if (_settings.CoverPosition == CoverPosition.Right)
        {
            CoverHost.Visibility = Visibility.Visible;
            Grid.SetColumn(CoverHost, 4);
            LeftSlotColumn.Width = new GridLength(0);
            LeftGapColumn.Width = new GridLength(0);
            RightGapColumn.Width = new GridLength(metrics.CoverGap);
            RightSlotColumn.Width = new GridLength(coverDiameter);
        }
        else
        {
            CoverHost.Visibility = Visibility.Visible;
            Grid.SetColumn(CoverHost, 0);
            LeftSlotColumn.Width = new GridLength(coverDiameter);
            LeftGapColumn.Width = new GridLength(metrics.CoverGap);
            RightGapColumn.Width = new GridLength(0);
            RightSlotColumn.Width = new GridLength(0);
        }

        SurfaceBorder.CornerRadius = new CornerRadius(_settings.UseFloatingWindow ? Math.Max(10, metrics.SurfaceRadius) : metrics.SurfaceRadius);
        if (_settings.UseFloatingWindow && _settings.ShowFloatingBackground)
        {
            var tintOpacity = Math.Clamp(_settings.FloatingPanelTintOpacity, 0.25, 0.96);
            var bgAlpha = (byte)Math.Clamp((int)Math.Round(tintOpacity * 255), 72, 245);
            var bright = Math.Clamp(_settings.FloatingPanelBrightness, 0.0, 1.0);
            var level = (byte)Math.Clamp((int)Math.Round(18 + bright * 228), 18, 246);
            SurfaceBorder.Background = CreateFrozenBrush(Color.FromArgb(bgAlpha, level, level, (byte)Math.Min(255, level + 6)));
            SurfaceBorder.BorderThickness = new Thickness(1);
            SurfaceBorder.BorderBrush = CreateFrozenBrush(bright < 0.55
                ? Color.FromArgb(56, 255, 255, 255)
                : Color.FromArgb(46, 15, 23, 42));
        }
        else
        {
            SurfaceBorder.Background = CreateFrozenBrush(Color.FromArgb(1, 0, 0, 0));
            SurfaceBorder.BorderThickness = new Thickness(0);
            SurfaceBorder.BorderBrush = Brushes.Transparent;
        }

        SyncVinylRotation();
        UpdateWordScanWidth();
        SyncBackgroundSamplingState(sampleImmediately: true);
    }

    public void UpdateLyrics(NativeLyricsFramePayload frame)
    {
        if (_disposed) return;

        if (_trackProgress != frame.TrackProgress)
        {
            _trackProgress = frame.TrackProgress;
            UpdateCoverProgress();
        }

        var wasPlaying = _isPlaying;
        _isPlaying = frame.IsPlaying;
        if (wasPlaying != _isPlaying)
        {
            SyncVinylRotation();
        }

        var primaryText = string.IsNullOrWhiteSpace(frame.CurrentLine) ? " " : frame.CurrentLine;
        _isShowingTranslation = frame.ShowTranslation && !string.IsNullOrWhiteSpace(frame.CurrentTranslation);
        var secondaryText = _isShowingTranslation
            ? frame.CurrentTranslation
            : frame.NextLine ?? string.Empty;

        SecondaryLineText.Foreground = CreateFrozenBrush(
            _isShowingTranslation
                ? _translationColor
                : _secondaryColor);

        var sameTrack = string.Equals(_lastTrackId, frame.TrackId, StringComparison.Ordinal);
        var lineChanged = !string.Equals(_lastPrimaryText, primaryText, StringComparison.Ordinal) ||
            (sameTrack && frame.CurrentLineIndex >= 0 && frame.CurrentLineIndex != _lastLineIndex);

        _lastTrackId = frame.TrackId;
        _lastLineIndex = frame.CurrentLineIndex;
        _lastPrimaryText = primaryText;

        CurrentLineBaseText.Text = primaryText;
        CurrentLineScanText.Text = primaryText;
        SecondaryLineText.Text = secondaryText;

        if (_settings.EnableWordScanning && frame.WordScanProgress is { } scan)
        {
            _wordScanProgress = Math.Clamp(scan, 0, 1);
            WordScanClipCanvas.Visibility = Visibility.Visible;
            UpdateWordScanWidth();
        }
        else
        {
            _wordScanProgress = null;
            WordScanClipCanvas.Visibility = Visibility.Collapsed;
            CurrentLineBaseText.Foreground = CreateFrozenBrush(_primaryColor);
        }

        if (lineChanged && frame.AnimateTransition && SystemParameters.ClientAreaAnimation)
        {
            var slideOffset = Math.Max(8, (_metrics?.FontSize ?? 13) * 0.68);
            var slideAnim = new DoubleAnimation(slideOffset, 0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var fadeAnim = new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            LyricsRollTransform.BeginAnimation(TranslateTransform.YProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
            LyricsLayer.BeginAnimation(OpacityProperty, fadeAnim, HandoffBehavior.SnapshotAndReplace);
        }
    }

    public void UpdateCover(NativeCoverPayload payload)
    {
        if (_disposed) return;

        var effectiveUri = !string.IsNullOrWhiteSpace(payload.CoverDataUri)
            ? payload.CoverDataUri
            : payload.FallbackIconDataUri;
        var hasAlbumArt = !string.IsNullOrWhiteSpace(payload.CoverDataUri);
        var cacheKey = $"{payload.VisualIdentity}|{hasAlbumArt}|{effectiveUri?.Length ?? 0}|{(effectiveUri is { Length: > 32 } s ? s[^24..] : effectiveUri)}";
        if (string.Equals(_activeCoverKey, cacheKey, StringComparison.Ordinal))
        {
            return;
        }

        _activeCoverKey = cacheKey;
        CoverFallbackText.Text = string.IsNullOrWhiteSpace(payload.FallbackText) ? "♪" : payload.FallbackText;
        var generation = ++_coverGeneration;
        _ = LoadAndCrossfadeCoverAsync(effectiveUri, hasAlbumArt, generation,
            animate: !string.IsNullOrEmpty(payload.VisualIdentity));
    }

    private async Task LoadAndCrossfadeCoverAsync(string? uri, bool hasAlbumArt, int generation, bool animate)
    {
        var image = await PanelImageSource.LoadAsync(uri);
        if (_disposed || generation != _coverGeneration)
        {
            return;
        }

        if (image is null)
        {
            _hasAlbumArtwork = false;
            CoverEllipseCurrent.BeginAnimation(OpacityProperty, null);
            CoverEllipseNext.BeginAnimation(OpacityProperty, null);
            CoverEllipseCurrent.Opacity = 0;
            CoverEllipseNext.Opacity = 0;
            CoverFallbackText.Visibility = Visibility.Visible;
            VinylSpindleRing.Visibility = Visibility.Collapsed;
            return;
        }

        CoverFallbackText.Visibility = Visibility.Collapsed;
        _hasAlbumArtwork = hasAlbumArt;
        VinylSpindleRing.Visibility = hasAlbumArt && !_settings.UseRoundedProgressCover ? Visibility.Visible : Visibility.Collapsed;

        var incomingEllipse = _usingNextCoverSlot ? CoverEllipseCurrent : CoverEllipseNext;
        var outgoingEllipse = _usingNextCoverSlot ? CoverEllipseNext : CoverEllipseCurrent;
        var incomingBrush = _usingNextCoverSlot ? CoverBrushCurrent : CoverBrushNext;
        _usingNextCoverSlot = !_usingNextCoverSlot;

        incomingBrush.ImageSource = image;
        if (animate && SystemParameters.ClientAreaAnimation)
        {
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220));
            var fadeOut = new DoubleAnimation(outgoingEllipse.Opacity, 0, TimeSpan.FromMilliseconds(220));
            incomingEllipse.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
            outgoingEllipse.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            incomingEllipse.BeginAnimation(OpacityProperty, null);
            outgoingEllipse.BeginAnimation(OpacityProperty, null);
            incomingEllipse.Opacity = 1;
            outgoingEllipse.Opacity = 0;
        }
    }

    public void SetRegionVisibility(int generation, LyricsRegionVisibilityPhase phase, string edge)
    {
        if (_disposed) return;

        var version = ++_regionAnimationVersion;
        if (phase == LyricsRegionVisibilityPhase.Preparing)
        {
            // Wait for the new frame without jumping back to the fully hidden pose when reversing an exit.
            ApplyRegionPose(version == 1 ? new RegionPose(0, 1, default, null) : ReadRegionPose());
            return;
        }

        if (phase is LyricsRegionVisibilityPhase.Visible or LyricsRegionVisibilityPhase.Hidden)
        {
            ApplyRegionPose(new RegionPose(phase == LyricsRegionVisibilityPhase.Visible ? 1 : 0, 1, default, null));
            return;
        }

        var entering = phase == LyricsRegionVisibilityPhase.Entering;
        var settled = new RegionPose(entering ? 1 : 0, 1, default, null);
        var size = SurfaceBorder.RenderSize;
        if (!FloatingPanelAnimation.IsEnabled || !IsLoaded || !IsVisible || size.Width <= 0 || size.Height <= 0)
        {
            ApplyRegionPose(settled);
            RegionVisibilityCompleted?.Invoke(generation, entering);
            return;
        }

        var bounds = new Rect(size);
        var collapsed = GetCollapsedRegionPose(bounds, edge);
        var current = ReadRegionPose();
        if (entering && current.Opacity <= 0) current = collapsed;
        var target = entering ? settled : collapsed;
        ApplyRegionPose(current with { Clip = current.Clip ?? bounds });

        var duration = TimeSpan.FromMilliseconds(entering ? 250 : 167);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DoubleAnimation Animate(double from, double to) => new(from, to, duration) { EasingFunction = ease };

        _regionClip.BeginAnimation(RectangleGeometry.RectProperty,
            new RectAnimation(current.Clip ?? bounds, target.Clip ?? bounds, duration) { EasingFunction = ease });
        var scale = Animate(current.Scale, target.Scale);
        RegionScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        RegionScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        RegionTranslateTransform.BeginAnimation(TranslateTransform.XProperty, Animate(current.Offset.X, target.Offset.X));
        RegionTranslateTransform.BeginAnimation(TranslateTransform.YProperty, Animate(current.Offset.Y, target.Offset.Y));

        var fade = new DoubleAnimation(current.Opacity, target.Opacity, duration)
        {
            EasingFunction = entering ? ease : new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (_disposed || version != _regionAnimationVersion) return;
            ApplyRegionPose(settled);
            RegionVisibilityCompleted?.Invoke(generation, entering);
        };
        SurfaceBorder.BeginAnimation(OpacityProperty, fade);
    }

    private RegionPose GetCollapsedRegionPose(Rect bounds, string edge)
    {
        var vertical = edge is "left" or "right";
        var length = vertical ? bounds.Height : bounds.Width;
        var crossSize = vertical ? bounds.Width : bounds.Height;
        var coverVisible = CoverHost.IsVisible && CoverHost.ActualWidth > 0 && CoverHost.ActualHeight > 0;
        var buttonLength = Math.Min(length, coverVisible
            ? (vertical ? CoverHost.ActualHeight : CoverHost.ActualWidth) + 4
            : crossSize);
        var anchor = vertical ? new Point(crossSize / 2, buttonLength / 2) : new Point(buttonLength / 2, crossSize / 2);
        if (coverVisible)
        {
            anchor = CoverHost.TranslatePoint(new Point(CoverHost.ActualWidth / 2, CoverHost.ActualHeight / 2), SurfaceBorder);
        }

        SurfaceBorder.RenderTransformOrigin = new Point(
            Math.Clamp(anchor.X / bounds.Width, 0, 1), Math.Clamp(anchor.Y / bounds.Height, 0, 1));
        var start = Math.Clamp((vertical ? anchor.Y : anchor.X) - buttonLength / 2, 0, length - buttonLength);
        var clip = vertical
            ? new Rect(0, start, crossSize, buttonLength)
            : new Rect(start, 0, buttonLength, crossSize);
        var offset = Math.Clamp(crossSize * 0.18, 4, 10);
        var translation = edge switch
        {
            "top" => new Vector(0, -offset),
            "left" => new Vector(-offset, 0),
            "right" => new Vector(offset, 0),
            _ => new Vector(0, offset)
        };
        return new RegionPose(0, 0.86, translation, clip);
    }

    private RegionPose ReadRegionPose() => new(SurfaceBorder.Opacity, RegionScaleTransform.ScaleX,
        new Vector(RegionTranslateTransform.X, RegionTranslateTransform.Y),
        SurfaceBorder.Clip is null ? null : _regionClip.Rect);

    private void ApplyRegionPose(RegionPose pose)
    {
        SurfaceBorder.BeginAnimation(OpacityProperty, null);
        RegionScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        RegionScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RegionTranslateTransform.BeginAnimation(TranslateTransform.XProperty, null);
        RegionTranslateTransform.BeginAnimation(TranslateTransform.YProperty, null);
        _regionClip.BeginAnimation(RectangleGeometry.RectProperty, null);
        SurfaceBorder.Opacity = pose.Opacity;
        RegionScaleTransform.ScaleX = RegionScaleTransform.ScaleY = pose.Scale;
        RegionTranslateTransform.X = pose.Offset.X;
        RegionTranslateTransform.Y = pose.Offset.Y;
        if (pose.Clip is { } clip)
        {
            _regionClip.Rect = clip;
            SurfaceBorder.Clip = _regionClip;
        }
        else SurfaceBorder.Clip = null;
    }

    private readonly record struct RegionPose(double Opacity, double Scale, Vector Offset, Rect? Clip);

    private void ApplyCoverShape(double size, double cornerRadius)
    {
        var rounded = _settings.UseRoundedProgressCover;
        var outerRadius = rounded ? Math.Clamp(cornerRadius, 0, size / 2) : size / 2;
        var innerRadius = Math.Max(0, outerRadius - 1.5);
        VinylOuterRim.RadiusX = VinylOuterRim.RadiusY = outerRadius;
        CoverHoverOverlay.RadiusX = CoverHoverOverlay.RadiusY = outerRadius;
        FallbackDiscBackground.RadiusX = FallbackDiscBackground.RadiusY = innerRadius;
        CoverEllipseCurrent.RadiusX = CoverEllipseCurrent.RadiusY = innerRadius;
        CoverEllipseNext.RadiusX = CoverEllipseNext.RadiusY = innerRadius;
        VinylSpindleRing.Visibility = !rounded && _hasAlbumArtwork ? Visibility.Visible : Visibility.Collapsed;
        CoverProgressTrack.Visibility = rounded ? Visibility.Visible : Visibility.Collapsed;
        if (rounded)
        {
            var stroke = Math.Clamp(size * 0.07, 1.5, 4);
            var low = stroke / 2;
            var high = size - low;
            var radius = Math.Max(0, outerRadius - low);
            _coverPerimeter = 4 * (high - low - 2 * radius) + 2 * Math.PI * radius;
            var path = new StreamGeometry();
            using (var drawing = path.Open())
            {
                void Corner(Point point)
                {
                    if (radius > 0) drawing.ArcTo(point, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                    else drawing.LineTo(point, true, false);
                }

                drawing.BeginFigure(new Point(size / 2, low), false, true);
                drawing.LineTo(new Point(high - radius, low), true, false);
                Corner(new Point(high, low + radius));
                drawing.LineTo(new Point(high, high - radius), true, false);
                Corner(new Point(high - radius, high));
                drawing.LineTo(new Point(low + radius, high), true, false);
                Corner(new Point(low, high - radius));
                drawing.LineTo(new Point(low, low + radius), true, false);
                Corner(new Point(low + radius, low));
            }
            path.Freeze();
            CoverProgressTrack.Data = CoverProgressArc.Data = path;
            CoverProgressTrack.StrokeThickness = CoverProgressArc.StrokeThickness = stroke;
            var color = (Color)System.Windows.Media.ColorConverter.ConvertFromString(_settings.CoverProgressColor);
            CoverProgressArc.Stroke = CreateFrozenBrush(color);
        }
        UpdateCoverProgress();
    }

    private void UpdateCoverProgress()
    {
        if (!_settings.UseRoundedProgressCover || _trackProgress is not > 0)
        {
            CoverProgressArc.Visibility = Visibility.Collapsed;
            return;
        }

        var length = _coverPerimeter / CoverProgressArc.StrokeThickness;
        CoverProgressArc.StrokeDashArray = _trackProgress >= 1 ? null : new DoubleCollection { _trackProgress.Value * length, length };
        CoverProgressArc.Visibility = Visibility.Visible;
    }

    public void SetControlPanelOpen(bool open)
    {
        if (_disposed) return;
        CoverHoverOverlay.Opacity = open ? 1 : (_isHovered ? 0.65 : 0);
    }

    private void SyncVinylRotation()
    {
        if (_disposed) return;
        if (_settings.UseRoundedProgressCover)
        {
            if (_vinylStoryboardStarted) _vinylStoryboard.Remove(this);
            _vinylStoryboardStarted = _vinylRotating = false;
            return;
        }
        var shouldRotate = _isPlaying && IsVisible && _showCover;
        if (shouldRotate)
        {
            if (!_vinylStoryboardStarted)
            {
                _vinylStoryboard.Begin(this, isControllable: true);
                _vinylStoryboardStarted = true;
                _vinylRotating = true;
            }
            else if (!_vinylRotating)
            {
                _vinylStoryboard.Resume(this);
                _vinylRotating = true;
            }
        }
        else if (_vinylStoryboardStarted && _vinylRotating)
        {
            _vinylStoryboard.Pause(this);
            _vinylRotating = false;
        }
    }

    private static Storyboard CreateVinylStoryboard()
    {
        var storyboard = new Storyboard();
        Timeline.SetDesiredFrameRate(storyboard, 30);
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = TimeSpan.FromSeconds(14),
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTargetName(animation, nameof(VinylRotateTransform));
        Storyboard.SetTargetProperty(animation, new PropertyPath(RotateTransform.AngleProperty));
        storyboard.Children.Add(animation);
        return storyboard;
    }

    private void UpdateWordScanWidth()
    {
        if (_wordScanProgress is not { } progress || WordScanClipCanvas.Visibility != Visibility.Visible)
        {
            return;
        }

        var fullWidth = CurrentLineBaseText.ActualWidth;
        if (fullWidth <= 0)
        {
            return;
        }

        WordScanClipCanvas.Width = Math.Clamp(fullWidth * progress, 0, fullWidth);
        WordScanClipCanvas.Height = Math.Max(14, CurrentLineBaseText.ActualHeight);
        var unScannedColor = Color.FromArgb(175, _primaryColor.R, _primaryColor.G, _primaryColor.B);
        CurrentLineBaseText.Foreground = CreateFrozenBrush(unScannedColor);
        CurrentLineScanText.Foreground = CreateFrozenBrush(_primaryColor);
    }

    private void OnShellMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        SetHoverState(true);
    }

    private void OnShellMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!IsCursorOverElement(ShellGrid))
        {
            SetHoverState(false);
        }
    }

    private void SetHoverState(bool hovered)
    {
        if (_disposed || _isHovered == hovered)
        {
            return;
        }

        _isHovered = hovered;
        CoverHoverOverlay.Opacity = hovered ? 0.65 : 0;
    }

    private void OnCoverMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_settings.UseFloatingWindow &&
            _settings.CanTriggerControlPanel(ControlPanelTriggerArea.Cover, ControlPanelActivation.Hover))
        {
            var bounds = GetCoverScreenBounds();
            if (!bounds.IsEmpty)
            {
                ControlPanelTriggered?.Invoke(bounds, ControlPanelTriggerArea.Cover, ControlPanelActivation.Hover);
            }
        }
    }

    private void OnLyricsAreaMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_settings.UseFloatingWindow ||
            !_settings.CanTriggerControlPanel(ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Hover))
        {
            return;
        }

        var bounds = NativeWindowInteraction.GetScreenBounds(LyricsArea);
        if (!bounds.IsEmpty)
        {
            ControlPanelTriggered?.Invoke(bounds, ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Hover);
        }
    }

    private void OnCoverMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _coverMouseDownPoint = e.GetPosition(this);
        e.Handled = true;
    }

    private void OnCoverMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_settings.CanTriggerControlPanel(ControlPanelTriggerArea.Cover, ControlPanelActivation.Click))
        {
            return;
        }

        if (_coverMouseDownPoint is { } downPoint)
        {
            var current = e.GetPosition(this);
            _coverMouseDownPoint = null;
            if ((current - downPoint).Length > 6)
            {
                return;
            }
        }

        var bounds = GetCoverScreenBounds();
        if (!bounds.IsEmpty)
        {
            ControlPanelTriggered?.Invoke(bounds, ControlPanelTriggerArea.Cover, ControlPanelActivation.Click);
        }
    }

    private void OnLyricsAreaMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || _settings.UseFloatingWindow)
        {
            return;
        }

        if (_settings.CanTriggerControlPanel(ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Click))
        {
            var bounds = NativeWindowInteraction.GetScreenBounds(LyricsArea);
            if (!bounds.IsEmpty)
            {
                ControlPanelTriggered?.Invoke(bounds, ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Click);
            }
        }
    }

    private static bool IsCursorOverElement(FrameworkElement element)
    {
        if (!element.IsVisible || PresentationSource.FromVisual(element) is null)
        {
            return false;
        }

        if (!GetCursorPos(out var pt))
        {
            return false;
        }

        var bounds = NativeWindowInteraction.GetScreenBounds(element);
        return !bounds.IsEmpty && bounds.Contains(new Point(pt.X, pt.Y));
    }

    private static FontWeight ResolveFontWeight(string? weight)
    {
        if (int.TryParse(weight, out var numeric))
        {
            return numeric switch
            {
                <= 350 => FontWeights.Light,
                <= 450 => FontWeights.Normal,
                <= 550 => FontWeights.Medium,
                <= 650 => FontWeights.SemiBold,
                _ => FontWeights.Bold
            };
        }

        return (weight ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "light" or "thin" => FontWeights.Light,
            "normal" or "regular" => FontWeights.Normal,
            "medium" => FontWeights.Medium,
            "bold" => FontWeights.Bold,
            _ => FontWeights.SemiBold
        };
    }

    private static bool IsLightColor(Color c) =>
        (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) >= 145;

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect CreateFrozenHalo(Color color, double blurRadius, double opacity)
    {
        var shadow = new DropShadowEffect
        {
            Color = color,
            BlurRadius = blurRadius,
            ShadowDepth = 0,
            Direction = 0,
            Opacity = opacity,
            RenderingBias = RenderingBias.Performance
        };
        shadow.Freeze();
        return shadow;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _backgroundSampleTimer.Stop();
        _backgroundSampleTimer.Tick -= OnBackgroundSampleTick;
        if (_vinylStoryboardStarted)
        {
            _vinylStoryboard.Stop(this);
            _vinylStoryboardStarted = false;
            _vinylRotating = false;
        }
    }

    private static bool ShouldSampleScreenBackground(AppSettings settings)
    {
        if (SystemParameters.HighContrast)
        {
            return false;
        }

        if (settings.UseFloatingWindow)
        {
            return !settings.ShowFloatingBackground &&
                   settings.ForegroundColorMode is ForegroundColorMode.System or ForegroundColorMode.Background;
        }

        return settings.ForegroundColorMode == ForegroundColorMode.Background;
    }

    private bool ResolveUseLightText()
    {
        if (_settings.ForegroundColorMode == ForegroundColorMode.Dark) return false;
        if (_settings.ForegroundColorMode == ForegroundColorMode.Light) return true;
        if (_settings.ForegroundColorMode == ForegroundColorMode.Custom) return IsLightColor(_configuredCustomColor);

        if (_settings.UseFloatingWindow && _settings.ShowFloatingBackground)
        {
            return _settings.FloatingPanelBrightness < 0.55;
        }

        if (_adaptiveBackgroundSamplingEnabled && _adaptiveUseDarkText is { } darkText)
        {
            return !darkText;
        }

        return !App.IsSystemUiUsingLightTheme();
    }

    private void ApplyResolvedTextPalette()
    {
        var useLightText = ResolveUseLightText();
        if (_settings.ForegroundColorMode == ForegroundColorMode.Custom)
        {
            _primaryColor = Color.FromArgb(255, _configuredCustomColor.R, _configuredCustomColor.G, _configuredCustomColor.B);
            _secondaryColor = Color.FromArgb(222, _configuredCustomColor.R, _configuredCustomColor.G, _configuredCustomColor.B);
            _translationColor = Color.FromArgb(232, _configuredCustomColor.R, _configuredCustomColor.G, _configuredCustomColor.B);
        }
        else if (useLightText)
        {
            _primaryColor = Colors.White;
            _secondaryColor = Color.FromArgb(230, 226, 232, 240);
            _translationColor = Color.FromArgb(238, 226, 232, 240);
        }
        else
        {
            _primaryColor = Color.FromRgb(15, 23, 42);
            _secondaryColor = Color.FromArgb(232, 51, 65, 85);
            _translationColor = Color.FromArgb(240, 30, 41, 59);
        }

        var primaryBrush = CreateFrozenBrush(_primaryColor);
        if (_settings.EnableWordScanning && _wordScanProgress.HasValue)
        {
            var unScannedColor = Color.FromArgb(175, _primaryColor.R, _primaryColor.G, _primaryColor.B);
            CurrentLineBaseText.Foreground = CreateFrozenBrush(unScannedColor);
            CurrentLineScanText.Foreground = primaryBrush;
        }
        else
        {
            CurrentLineBaseText.Foreground = primaryBrush;
            CurrentLineScanText.Foreground = primaryBrush;
        }

        SecondaryLineText.Foreground = CreateFrozenBrush(_isShowingTranslation ? _translationColor : _secondaryColor);

        var halo = _settings.ShowTextShadow
            ? (IsLightColor(_primaryColor) ? DarkHaloShadow : LightHaloShadow)
            : null;
        CurrentLineBaseText.Effect = halo;
        CurrentLineScanText.Effect = halo;
        SecondaryLineText.Effect = halo;
    }

    private void SyncBackgroundSamplingState(bool sampleImmediately)
    {
        if (_disposed || !_adaptiveBackgroundSamplingEnabled || !IsVisible)
        {
            _backgroundSampleTimer.Stop();
            return;
        }

        if (!_backgroundSampleTimer.IsEnabled)
        {
            _backgroundSampleTimer.Start();
        }

        if (sampleImmediately)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(SampleUnderlyingBackground));
        }
    }

    private void OnBackgroundSampleTick(object? sender, EventArgs e)
    {
        SampleUnderlyingBackground();
    }

    private void SampleUnderlyingBackground()
    {
        if (_disposed || !_adaptiveBackgroundSamplingEnabled || !IsVisible ||
            PresentationSource.FromVisual(ContentPane) is null)
        {
            return;
        }

        var rect = NativeWindowInteraction.GetScreenBounds(ContentPane);
        if (rect.IsEmpty || rect.Width < 8 || rect.Height < 4)
        {
            return;
        }

        var virtualScreen = System.Windows.Forms.SystemInformation.VirtualScreen;
        var left = Math.Max(virtualScreen.Left, (int)Math.Floor(rect.Left));
        var top = Math.Max(virtualScreen.Top, (int)Math.Floor(rect.Top));
        var right = Math.Min(virtualScreen.Right, (int)Math.Ceiling(rect.Right));
        var bottom = Math.Min(virtualScreen.Bottom, (int)Math.Ceiling(rect.Bottom));
        var width = right - left;
        var height = bottom - top;
        if (width < 4 || height < 4)
        {
            return;
        }

        var contrast = TrySampleContrast(left, top, width, height);
        var useDarkText = _adaptiveForeground.Observe(
            contrast,
            Environment.TickCount64,
            App.IsSystemUiUsingLightTheme());

        if (_adaptiveUseDarkText != useDarkText)
        {
            _adaptiveUseDarkText = useDarkText;
            ApplyResolvedTextPalette();
        }
    }

    private LyricBackgroundContrast? TrySampleContrast(int x, int y, int width, int height)
    {
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;

        var memDc = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var oldObj = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = SampleGridWidth,
                biHeight = -SampleGridHeight,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;

            oldObj = SelectObject(memDc, dib);
            _ = SetStretchBltMode(memDc, 4 /* HALFTONE */);
            _ = SetBrushOrgEx(memDc, 0, 0, IntPtr.Zero);

            // SRCCOPY (0x00CC0020) without CAPTUREBLT excludes WS_EX_LAYERED windows (including this floating lyrics window),
            // so we sample the real desktop/application pixels directly underneath the text.
            if (!StretchBlt(memDc, 0, 0, SampleGridWidth, SampleGridHeight, screenDc, x, y, width, height, 0x00CC0020))
            {
                return null;
            }

            Marshal.Copy(bits, _samplePixels, 0, _samplePixels.Length);

            double darkSum = 0;
            double lightSum = 0;
            for (var i = 0; i < _samplePixels.Length; i++)
            {
                var bgra = _samplePixels[i];
                var r = (bgra >> 16) & 0xFF;
                var g = (bgra >> 8) & 0xFF;
                var b = bgra & 0xFF;
                var measured = AdaptiveLyricForeground.Measure(System.Drawing.Color.FromArgb(255, r, g, b));
                darkSum += measured.Dark;
                lightSum += measured.Light;
            }

            return new LyricBackgroundContrast(
                darkSum / _samplePixels.Length,
                lightSum / _samplePixels.Length);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) _ = SelectObject(memDc, oldObj);
            if (dib != IntPtr.Zero) _ = DeleteObject(dib);
            if (memDc != IntPtr.Zero) _ = DeleteDC(memDc);
            _ = ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfoHeader pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int wDest,
        int hDest,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        int wSrc,
        int hSrc,
        uint rop);
}
