using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class TaskbarPresentationAvailabilityTests
{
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

            SetTarget(disconnected);
            Assert.Equal(Visibility.Collapsed, surface.Visibility);
            Assert.False(surface.IsHitTestVisible);

            SetTarget(primary);
            PumpUntil(() => surface.IsHitTestVisible);
            Assert.Equal(Visibility.Visible, surface.Visibility);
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
}
