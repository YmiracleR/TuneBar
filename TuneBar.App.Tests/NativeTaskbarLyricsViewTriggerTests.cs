using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;

namespace TuneBar.App.Tests;

internal readonly record struct ControlPanelTrigger(ControlPanelTriggerArea Area, ControlPanelActivation Activation);

// Drives the native lyrics view through WPF's own hit-testing and routed mouse events so the
// cover and lyrics areas are verified the way real pointer input reaches them.
public sealed class NativeTaskbarLyricsViewTriggerTests
{
    private static readonly TaskbarBounds HorizontalTaskbar = new(0, 1032, 1920, 48);

    private static readonly ControlPanelTrigger CoverClick = new(ControlPanelTriggerArea.Cover, ControlPanelActivation.Click);
    private static readonly ControlPanelTrigger CoverHover = new(ControlPanelTriggerArea.Cover, ControlPanelActivation.Hover);
    private static readonly ControlPanelTrigger LyricsClick = new(ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Click);
    private static readonly ControlPanelTrigger LyricsHover = new(ControlPanelTriggerArea.Lyrics, ControlPanelActivation.Hover);

    [Fact]
    public void RoundedCoverDrawsTheActiveHalfOfThePerimeterAndCanReturnToVinyl() => RunSta(() =>
    {
        var settings = new AppSettings { UseRoundedProgressCover = true, CoverProgressColor = "#12E06E" };
        using var host = new ViewHost(settings);
        var view = host.View;
        var frame = new NativeLyricsFramePayload("Lyrics", "", 0.9, 0, "track",
            false, false, null, "", "", false, false, LyricsPresentationScene.Lyrics, TrackProgress: 0.5);
        view.UpdateLyrics(frame);
        var ring = view.CoverProgressArc;
        var color = Assert.IsType<SolidColorBrush>(ring.Stroke).Color;
        Assert.Equal(Color.FromRgb(0x12, 0xE0, 0x6E), color);
        Assert.Equal(0.5, ring.StrokeDashArray[0] / ring.StrokeDashArray[1], 5);
        Assert.Equal(Visibility.Collapsed, view.VinylSpindleRing.Visibility);

        view.UpdateLayout();
        var size = (int)Math.Ceiling(view.CoverHost.ActualWidth);
        var rendered = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(view.CoverHost);
        byte[] pixel = new byte[4];
        rendered.CopyPixels(new Int32Rect(size - 2, size / 2, 1, 1), pixel, 4, 0);
        Assert.True(pixel[1] > 150 && pixel[1] > pixel[0], "The right edge should show the selected progress color.");
        rendered.CopyPixels(new Int32Rect(1, size / 2, 1, 1), pixel, 4, 0);
        Assert.True(pixel[1] < 150, "The left edge should still show the unfilled track.");

        view.UpdateLyrics(frame with { TrackProgress = 1 });
        Assert.Equal(Visibility.Visible, ring.Visibility);
        Assert.True(ring.StrokeDashArray is null or { Count: 0 });
        view.UpdateLyrics(frame with { TrackProgress = null });
        Assert.Equal(Visibility.Collapsed, ring.Visibility);
        view.UpdateLyrics(frame);

        settings.UseRoundedProgressCover = false;
        view.ApplyStyle(settings, 1, HorizontalTaskbar, Colors.White, Colors.Gray, Colors.Gray);
        Assert.Equal(Visibility.Collapsed, ring.Visibility);
        Assert.Equal(Visibility.Collapsed, view.CoverProgressTrack.Visibility);
        Assert.Equal(view.CoverHost.Width / 2, view.VinylOuterRim.RadiusX);
    });

    [Theory]
    [InlineData(ControlPanelTriggerMethod.Click, true, false)]
    [InlineData(ControlPanelTriggerMethod.Click, false, true)]
    [InlineData(ControlPanelTriggerMethod.Click, true, true)]
    [InlineData(ControlPanelTriggerMethod.Hover, true, false)]
    [InlineData(ControlPanelTriggerMethod.Hover, false, true)]
    [InlineData(ControlPanelTriggerMethod.Hover, true, true)]
    public void CoverAndLyricsAreasTriggerByConfiguredMethodAndSelectedAreas(
        ControlPanelTriggerMethod method, bool coverTrigger, bool lyricsTrigger) => RunSta(() =>
    {
        var hover = method == ControlPanelTriggerMethod.Hover;
        using var host = new ViewHost(new AppSettings
        {
            ShowCover = true,
            EnableControlPanel = true,
            ControlPanelTriggerMethod = method,
            ControlPanelTriggerCover = coverTrigger,
            ControlPanelTriggerLyrics = lyricsTrigger
        });

        Assert.Equal(ControlPanelTriggerArea.Cover, host.HitArea(host.View.CoverHost, 0.5, 0.5));
        host.Hover(host.View.CoverHost, 0.5, 0.5);
        AssertTrigger(host, hover && coverTrigger ? CoverHover : null);

        Assert.Equal(ControlPanelTriggerArea.Lyrics, host.HitArea(host.View.CurrentLineBaseText, 0.5, 0.5));
        host.Hover(host.View.CurrentLineBaseText, 0.5, 0.5);
        AssertTrigger(host, hover && lyricsTrigger ? LyricsHover : null);

        // Beside short lyric text the whole lyrics region still counts as the lyrics area,
        // and the hover source spans the full bar height so the panel does not flicker.
        Assert.Equal(ControlPanelTriggerArea.Lyrics, host.HitArea(host.View.LyricsArea, 0.9, 0.5));
        host.Hover(host.View.LyricsArea, 0.9, 0.5);
        AssertTrigger(host, hover && lyricsTrigger ? LyricsHover : null,
            hover && lyricsTrigger ? ViewHost.Bounds(host.View.LyricsArea) : null);

        host.Click(host.View.CurrentLineBaseText, 0.5, 0.5);
        AssertTrigger(host, !hover && lyricsTrigger ? LyricsClick : null);
        host.Click(host.View.LyricsArea, 0.9, 0.5);
        AssertTrigger(host, !hover && lyricsTrigger ? LyricsClick : null,
            !hover && lyricsTrigger ? ViewHost.Bounds(host.View.LyricsArea) : null);
        host.Click(host.View.LyricsArea, -2 / host.View.LyricsArea.ActualWidth, 0.5);
        AssertTrigger(host, null);
        host.Click(host.View.CoverHost, 0.5, 0.5);
        AssertTrigger(host, !hover && coverTrigger ? CoverClick : null);
    });

    [Fact]
    public void LyricsRemainTheOnlyTriggerWhenTheCoverIsHidden() => RunSta(() =>
    {
        using var host = new ViewHost(new AppSettings
        {
            ShowCover = false,
            EnableControlPanel = true,
            ControlPanelTriggerMethod = ControlPanelTriggerMethod.Hover,
            ControlPanelTriggerLyrics = true
        });
        Assert.Equal(Visibility.Collapsed, host.View.CoverHost.Visibility);
        Assert.Equal(ControlPanelTriggerArea.Lyrics, host.HitArea(host.View.LyricsArea, 0.02, 0.5));
        host.Hover(host.View.LyricsArea, 0.02, 0.5);
        AssertTrigger(host, LyricsHover, ViewHost.Bounds(host.View.LyricsArea));
    });

    [Fact]
    public void LyricsHoverAreaSpansTheFullBarHeightInSingleLineMode() => RunSta(() =>
    {
        using var host = new ViewHost(new AppSettings
        {
            SingleLineLyrics = true,
            EnableControlPanel = true,
            ControlPanelTriggerMethod = ControlPanelTriggerMethod.Hover,
            ControlPanelTriggerLyrics = true
        });
        // The single lyric line only covers the middle of the bar; the band above it must still trigger.
        var lineTop = host.View.CurrentLineBaseText.TranslatePoint(new System.Windows.Point(), host.View.LyricsArea).Y;
        const double aboveLine = 0.08;
        Assert.True(aboveLine * host.View.LyricsArea.ActualHeight < lineTop, $"Sample point must sit above the lyric line (top at {lineTop}).");
        Assert.Equal(ControlPanelTriggerArea.Lyrics, host.HitArea(host.View.LyricsArea, 0.9, aboveLine));
        host.Hover(host.View.LyricsArea, 0.9, aboveLine);
        AssertTrigger(host, LyricsHover, ViewHost.Bounds(host.View.LyricsArea));
    });

    [Theory]
    [InlineData(ControlPanelTriggerMethod.Click)]
    [InlineData(ControlPanelTriggerMethod.Hover)]
    public void DisabledPanelIgnoresEveryTrigger(ControlPanelTriggerMethod method) => RunSta(() =>
    {
        using var host = new ViewHost(new AppSettings
        {
            EnableControlPanel = false,
            ControlPanelTriggerMethod = method,
            ControlPanelTriggerLyrics = true
        });
        host.Hover(host.View.CoverHost, 0.5, 0.5);
        host.Hover(host.View.LyricsArea, 0.9, 0.5);
        host.Click(host.View.CoverHost, 0.5, 0.5);
        host.Click(host.View.LyricsArea, 0.9, 0.5);
        AssertTrigger(host, null);
    });

    [Theory]
    [InlineData(CoverPosition.Left, LyricsTextAlignment.Right)]
    [InlineData(CoverPosition.Left, LyricsTextAlignment.Center)]
    [InlineData(CoverPosition.Right, LyricsTextAlignment.Left)]
    public void ChangingTheTaskbarLengthKeepsTheDefaultGapEvenWhenTextIsAlignedAwayFromTheCover(
        CoverPosition coverPosition, LyricsTextAlignment alignment) => RunSta(() =>
    {
        var settings = new AppSettings { CoverPosition = coverPosition, LyricsTextAlignment = alignment };
        using var host = new ViewHost(settings);

        double MeasureGap()
        {
            var cover = host.View.CoverHost.TransformToAncestor(host.View)
                .TransformBounds(new Rect(host.View.CoverHost.RenderSize));
            var line = host.View.CurrentLineBaseText.TransformToAncestor(host.View)
                .TransformBounds(new Rect(host.View.CurrentLineBaseText.RenderSize));
            return coverPosition == CoverPosition.Left ? line.Left - cover.Right : cover.Left - line.Right;
        }

        Assert.InRange(MeasureGap(), 7, 9);
        settings.WindowWidth = 1000;
        host.Window.Width = settings.WindowWidth;
        host.View.ApplyStyle(settings, 1, HorizontalTaskbar, Colors.White, Colors.Gray, Colors.Gray);
        host.Window.UpdateLayout();
        Assert.InRange(MeasureGap(), 7, 9);
        Assert.Equal(1000, host.Window.ActualWidth);
    });

    [Fact]
    public void RegionRevealsFromTheCoverAndReversesFromItsCurrentOpacity() => RunSta(() =>
    {
        using var host = new ViewHost(new AppSettings { CoverPosition = CoverPosition.Right });
        var view = host.View;
        var completed = new List<(int Generation, bool Visible)>();
        view.RegionVisibilityCompleted += (generation, visible) => completed.Add((generation, visible));
        view.SetRegionVisibility(1, LyricsRegionVisibilityPhase.Preparing, "bottom");
        Assert.Equal(0, view.SurfaceBorder.Opacity);
        view.SetRegionVisibility(1, LyricsRegionVisibilityPhase.Entering, "bottom");

        if (!FloatingPanelAnimation.IsEnabled)
        {
            Assert.Equal([(1, true)], completed);
            Assert.Null(view.SurfaceBorder.Clip);
            return;
        }

        var clip = Assert.IsType<RectangleGeometry>(view.SurfaceBorder.Clip);
        Assert.InRange(clip.Rect.Width, view.CoverHost.ActualWidth, view.CoverHost.ActualWidth + 5);
        Assert.True(clip.Rect.Left > view.SurfaceBorder.ActualWidth / 2);
        Assert.True(view.RegionTranslateTransform.Y > 0);
        PumpUntil(() => completed.Count == 1);
        Assert.Null(view.SurfaceBorder.Clip);

        view.SetRegionVisibility(2, LyricsRegionVisibilityPhase.Exiting, "bottom");
        PumpUntil(() => view.SurfaceBorder.Opacity is > 0 and < 0.95);
        var opacityDuringExit = view.SurfaceBorder.Opacity;
        view.SetRegionVisibility(3, LyricsRegionVisibilityPhase.Preparing, "bottom");
        Assert.InRange(view.SurfaceBorder.Opacity, opacityDuringExit - 0.03, opacityDuringExit + 0.03);
        view.SetRegionVisibility(3, LyricsRegionVisibilityPhase.Entering, "bottom");
        Assert.InRange(view.SurfaceBorder.Opacity, opacityDuringExit - 0.03, opacityDuringExit + 0.03);
        PumpUntil(() => completed.Count == 2);

        Assert.Equal([(1, true), (3, true)], completed);
        Assert.Equal(1, view.SurfaceBorder.Opacity);
        Assert.Null(view.SurfaceBorder.Clip);

        view.SetRegionVisibility(4, LyricsRegionVisibilityPhase.Exiting, "bottom");
        PumpUntil(() => completed.Count == 3);
        Assert.Equal((4, false), completed[^1]);
        Assert.Equal(0, view.SurfaceBorder.Opacity);
    });

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 3000;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (condition() || Environment.TickCount64 >= deadline) frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(condition(), "The native animation did not reach the expected state.");
    }

    private static void AssertTrigger(ViewHost host, ControlPanelTrigger? expected, Rect? expectedBounds = null)
    {
        if (expected is { } trigger)
        {
            var actual = Assert.Single(host.Triggers);
            Assert.Equal(trigger, actual.Trigger);
            if (expectedBounds is { } bounds) Assert.Equal(bounds, actual.Bounds);
        }
        else
        {
            Assert.Empty(host.Triggers);
        }

        host.Triggers.Clear();
    }

    private readonly record struct RaisedTrigger(ControlPanelTrigger Trigger, Rect Bounds);

    private sealed class ViewHost : IDisposable
    {
        public NativeTaskbarLyricsView View { get; } = new();
        public Window Window { get; }
        public List<RaisedTrigger> Triggers { get; } = [];

        public ViewHost(AppSettings settings)
        {
            // Mirrors MainWindow: a layered, non-activating window with the same host padding.
            Window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                Width = 420,
                Height = 44,
                Left = 0,
                Top = 0,
                Content = new Border { Padding = new Thickness(8, 3, 8, 3), Child = View }
            };
            View.ControlPanelTriggered += (bounds, area, activation) => Triggers.Add(new RaisedTrigger(new ControlPanelTrigger(area, activation), bounds));
            Window.Show();
            Pump();
            View.ApplyStyle(settings, 1, HorizontalTaskbar, Colors.White, Colors.Gray, Colors.Gray);
            View.UpdateLyrics(new NativeLyricsFramePayload("Hello lyrics", "Next line", 0, 0, "track",
                false, true, null, "", "", false, false, LyricsPresentationScene.Lyrics));
            Window.UpdateLayout();
            Pump();
        }

        // The trigger area that both the OS and WPF resolve for a point of the host window.
        public ControlPanelTriggerArea? HitArea(FrameworkElement element, double fx, double fy)
        {
            var hit = Hit(element, fx, fy);
            Assert.NotNull(hit);
            var screen = ScreenPoint(element, fx, fy);
            var point = new NativePoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
            Assert.Equal(new WindowInteropHelper(Window).Handle, WindowFromPoint(point));
            for (var current = (DependencyObject?)hit; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (ReferenceEquals(current, View.CoverHost)) return ControlPanelTriggerArea.Cover;
                if (ReferenceEquals(current, View.LyricsArea) || ReferenceEquals(current, View.ContentPane) ||
                    ReferenceEquals(current, View.ShellGrid))
                {
                    return ControlPanelTriggerArea.Lyrics;
                }
            }

            return null;
        }

        public static Rect Bounds(FrameworkElement element) => NativeWindowInteraction.GetScreenBounds(element);

        public void Hover(FrameworkElement element, double fx, double fy)
        {
            var hit = Hit(element, fx, fy);
            Assert.NotNull(hit);
            // WPF raises the direct MouseEnter event on every element of the chain, root first.
            var chain = new List<UIElement>();
            for (var current = (DependencyObject?)hit; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is UIElement ui) chain.Add(ui);
            }

            chain.Reverse();
            foreach (var target in chain)
            {
                target.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            }

            Pump();
        }

        public void Click(FrameworkElement element, double fx, double fy)
        {
            var hit = Hit(element, fx, fy);
            Assert.NotNull(hit);
            hit.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.MouseDownEvent
            });
            hit.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Mouse.MouseUpEvent
            });
            Pump();
        }

        public void Dispose()
        {
            Window.Close();
            Pump();
        }

        private UIElement? Hit(FrameworkElement element, double fx, double fy) =>
            VisualTreeHelper.HitTest(Window, Window.PointFromScreen(ScreenPoint(element, fx, fy)))?.VisualHit as UIElement;

        private static System.Windows.Point ScreenPoint(FrameworkElement element, double fx, double fy) =>
            element.PointToScreen(new System.Windows.Point(element.ActualWidth * fx, element.ActualHeight * fy));

        private static void Pump()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativePoint point);
    }

    internal static void RunSta(Action check)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { check(); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The native view trigger check did not complete.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
