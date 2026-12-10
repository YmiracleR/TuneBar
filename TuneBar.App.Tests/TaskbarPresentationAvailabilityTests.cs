using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class TaskbarPresentationAvailabilityTests
{
    [Fact]
    public void FullscreenFrameOnlySuppressesLyricsWhenItIsAboveTheTaskbar() => NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
    {
        static Window CreateWindow() => new()
        {
            Left = 80, Top = 80, Width = 320, Height = 200,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };

        var player = CreateWindow();
        var taskbar = CreateWindow();
        try
        {
            player.Show();
            taskbar.Show();
            var playerHandle = new WindowInteropHelper(player).Handle;
            var taskbarHandle = new WindowInteropHelper(taskbar).Handle;
            var bounds = NativeWindowInteraction.GetScreenBounds(player);
            var monitor = new NativeRect((int)bounds.Left, (int)bounds.Top, (int)bounds.Right, (int)bounds.Bottom);
            const uint raiseFlags = TaskbarNativeMethods.SWP_NOMOVE | TaskbarNativeMethods.SWP_NOSIZE | TaskbarNativeMethods.SWP_NOACTIVATE;

            Assert.True(TaskbarNativeMethods.SetWindowPos(taskbarHandle, IntPtr.Zero, 0, 0, 0, 0, raiseFlags));
            Assert.False(EmbeddedTaskbarAnchor.IsFullscreenCoveringTaskbar(playerHandle, taskbarHandle, monitor));

            Assert.True(TaskbarNativeMethods.SetWindowPos(playerHandle, IntPtr.Zero, 0, 0, 0, 0, raiseFlags));
            Assert.True(EmbeddedTaskbarAnchor.IsFullscreenCoveringTaskbar(playerHandle, taskbarHandle, monitor));
            Assert.False(EmbeddedTaskbarAnchor.IsFullscreenCoveringTaskbar(playerHandle, taskbarHandle, monitor with { Bottom = monitor.Bottom + 48 }));
        }
        finally
        {
            taskbar.Close();
            player.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LyricsRequireATaskbarOnTheirTargetDisplay(bool mirror) => NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
    {
        var primary = DisplayMonitorService.GetDisplays().Single(display => display.IsPrimary);
        var disconnectedBounds = new NativeRect(100_000, 100_000, 101_920, 101_080);
        var disconnected = primary with { Bounds = disconnectedBounds, WorkArea = disconnectedBounds };
        var settings = new AppSettings
        {
            UseFloatingWindow = true,
            AutoHideWhenNoPlayback = false,
            TaskbarAvoidanceEnabled = false,
            EnableQQMusic = false,
            EnableNetease = false,
            EnableKugou = false,
            EnableAppleMusic = false,
            EnableSpotify = false,
            EnableSodaMusic = false,
            EnableBrowser = false,
            EnableFoobar2000 = false
        };

        using var composition = new AppCompositionRoot();
        var window = mirror
            ? (Window)new LyricsMirrorWindow(disconnected, (_, _, _, _, _, _) => { })
            : new MainWindow(composition, () => { }, () => { });
        var surface = (FrameworkElement)window.FindName("RootBorder");
        var view = (NativeTaskbarLyricsView)window.FindName("NativeLyricsView");
        var firstFrameSettled = false;
        view.RegionVisibilityCompleted += (_, visible) => firstFrameSettled |= visible;

        void SetTarget(DisplayMonitor display)
        {
            if (window is LyricsMirrorWindow replica)
            {
                replica.SetDisplayMonitor(display);
                replica.ApplySettings(settings);
            }
            else if (window is MainWindow main)
            {
                main.SetDisplayMonitor(display);
                main.ApplySettings(settings);
            }
        }

        try
        {
            SetTarget(disconnected);
            if (window is LyricsMirrorWindow replica)
            {
                replica.ShowFromHost();
                PumpUntil(() => replica.IsLoaded);
                replica.ApplyNativeLyrics(new NativeLyricsFramePayload("Current lyric", "", 0, 0, "track",
                    false, true, null, "", "", false, false, LyricsPresentationScene.Lyrics));
            }
            else
            {
                ((MainWindow)window).ShowFromHost();
                PumpUntil(() => window.IsLoaded);
            }

            PumpUntil(() => firstFrameSettled);
            Assert.Equal(Visibility.Collapsed, surface.Visibility);
            Assert.False(surface.IsHitTestVisible);

            SetTarget(primary);
            PumpUntil(() => surface.IsHitTestVisible);
            Assert.Equal(Visibility.Visible, surface.Visibility);
            AssertTaskbarChild(window, surface);

            SetTarget(disconnected);
            Assert.Equal(Visibility.Collapsed, surface.Visibility);
            Assert.False(surface.IsHitTestVisible);

            SetTarget(primary);
            PumpUntil(() => surface.IsHitTestVisible);
            Assert.Equal(Visibility.Visible, surface.Visibility);
            AssertTaskbarChild(window, surface);
        }
        finally
        {
            window.Close();
        }
    });

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < TimeSpan.FromSeconds(4))
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }

        Assert.True(condition());
    }

    private static void AssertTaskbarChild(Window window, FrameworkElement surface)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(surface));
        Assert.True(source.UsesPerPixelOpacity);
        Assert.NotEqual(new WindowInteropHelper(window).Handle, source.Handle);
        Assert.Equal(FindWindow("Shell_TrayWnd", null), GetAncestor(source.Handle, 1));
        PumpUntil(() => surface.ActualWidth >= 100 && surface.ActualHeight >= 16);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? title);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
