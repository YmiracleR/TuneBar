using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class TaskbarPanelMaterialPreviewTests
{
    [Fact]
    public void TaskbarMaterialUsesSavedSettingsAndPreviewsWithoutClosingOrMovingPanel()
    {
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var composition = new AppCompositionRoot();
            using var main = new MainWindow(composition, () => { }, () => { });
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var settings = new AppSettings { EmbeddedPanelCornerRadius = 20, EmbeddedPanelTintOpacity = 0.3, EmbeddedPanelBlurAmount = 0 };
            main.ApplySettings(settings);
            var panel = (LyricsControlPanelWindow)typeof(MainWindow).GetMethod("CreateControlPanelWindow", flags)!.Invoke(main, null)!;
            typeof(MainWindow).GetField("_controlPanelWindow", flags)!.SetValue(main, panel);

            var display = DisplayMonitorService.GetDisplays().First(display => display.IsPrimary);
            var anchor = new Rect(display.WorkArea.Left + 50, display.WorkArea.Bottom - 24, 20, 20);

            void ShowPanel()
            {
                var opening = panel.ShowNearAsync(anchor, display, CoverPosition.Left, activate: false);
                if (!opening.IsCompleted)
                {
                    var frame = new DispatcherFrame();
                    opening.GetAwaiter().OnCompleted(() => frame.Continue = false);
                    Dispatcher.PushFrame(frame);
                }
                opening.GetAwaiter().GetResult();
            }

            try
            {
                ShowPanel();
                Assert.Equal(new CornerRadius(20), panel.Surface.CornerRadius);
                Assert.Null(panel.Backdrop.Source);
                var before = NativeWindowInteraction.GetScreenBounds(panel);
                var next = settings.Clone();
                next.UseBlackPanelBackground = true;
                next.EmbeddedPanelBlurAmount = 48;
                main.ApplySettings(next);
                Assert.True(panel.IsVisible);
                Assert.Equal(before, NativeWindowInteraction.GetScreenBounds(panel));
                Assert.Equal(new CornerRadius(20), panel.Surface.CornerRadius);
                var expected = SystemParameters.HighContrast ? SystemColors.WindowColor : Color.FromArgb(76, 0, 0, 0);
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
                Assert.Equal(SystemParameters.HighContrast ? 0 : 48, panel.Backdrop.BlurRadius);
                Assert.Equal(20, panel.Backdrop.CornerRadius);
                if (!SystemParameters.HighContrast)
                {
                    Assert.NotNull(panel.Backdrop.Source);
                    Assert.Equal(Visibility.Visible, panel.Backdrop.Visibility);
                }

                var selector = panel.AudioDeviceSelectorButton.TranslatePoint(new Point(0, 0), panel.VisualRoot);
                var marker = new Border
                {
                    Background = Brushes.Magenta,
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(selector.X + 10, selector.Y - 24, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false
                };
                panel.VisualRoot.BeginAnimation(UIElement.OpacityProperty, null);
                panel.VisualRoot.Opacity = 1;
                panel.VisualRoot.Children.Add(marker);
                panel.VisualRoot.UpdateLayout();
                panel.AudioDevicePopup.IsOpen = true;
                panel.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                var popup = Assert.IsAssignableFrom<FrameworkElement>(panel.AudioDevicePopup.Child);
                var popupBounds = NativeWindowInteraction.GetScreenBounds(popup);
                Assert.False(popupBounds.IsEmpty);
                var selectorBounds = NativeWindowInteraction.GetScreenBounds(panel.AudioDeviceSelectorButton);
                var scale = VisualTreeHelper.GetDpi(panel).DpiScaleY;
                Assert.InRange(popupBounds.Bottom, selectorBounds.Top - 8 * scale - 1, selectorBounds.Top - 4 * scale + 1);
                CheckPopupMaterial(panel.AudioDeviceBackdrop);
                if (!SystemParameters.HighContrast)
                    AssertContainsMarker(panel.AudioDeviceBackdrop, popupBounds, NativeWindowInteraction.GetScreenBounds(marker), scale);
                panel.AudioDevicePopup.IsOpen = false;
                panel.VisualRoot.Children.Remove(marker);
                WaitForBackdropToClear(panel.AudioDeviceBackdrop);

                panel.AppVolumePopup.IsOpen = true;
                panel.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                CheckPopupMaterial(panel.AppVolumeBackdrop);
                var volumeBackdrop = panel.AppVolumeBackdrop.Source;
                var lessBlur = next.Clone();
                lessBlur.EmbeddedPanelBlurAmount = 12;
                main.ApplySettings(lessBlur);
                Assert.Equal(SystemParameters.HighContrast ? 0 : 12, panel.AppVolumeBackdrop.BlurRadius);
                Assert.Same(volumeBackdrop, panel.AppVolumeBackdrop.Source);

                var opaque = next.Clone();
                opaque.EmbeddedPanelTintOpacity = 1;
                main.ApplySettings(opaque);
                Assert.Equal(Visibility.Collapsed, panel.Backdrop.Visibility);
                Assert.Null(panel.Backdrop.Source);
                Assert.Equal(Visibility.Collapsed, panel.AppVolumeBackdrop.Visibility);
                Assert.Null(panel.AppVolumeBackdrop.Source);
                main.ApplySettings(next);
                CheckPopupMaterial(panel.AppVolumeBackdrop);

                panel.HidePanel(immediate: true);
                Assert.Null(panel.Backdrop.Source);
                WaitForBackdropToClear(panel.AppVolumeBackdrop);
                ShowPanel();
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
            }
            finally { main.Close(); }
        });
    }

    private static void CheckPopupMaterial(PlaybackBackdrop backdrop)
    {
        if (SystemParameters.HighContrast)
        {
            Assert.Null(backdrop.Source);
            return;
        }

        Assert.Equal(48, backdrop.BlurRadius);
        Assert.Equal(Visibility.Visible, backdrop.Visibility);
        // The composited bitmap includes the card underneath. A desktop-only capture uses Bgr32.
        Assert.Equal(PixelFormats.Pbgra32, Assert.IsAssignableFrom<BitmapSource>(backdrop.Source).Format);
    }

    private static void AssertContainsMarker(PlaybackBackdrop backdrop, Rect popup, Rect marker, double scale)
    {
        var image = Assert.IsType<Image>(backdrop.Children[0]);
        var bitmap = Assert.IsAssignableFrom<BitmapSource>(image.Source);
        var x = (int)Math.Round(marker.Left + marker.Width / 2 - popup.Left - Canvas.GetLeft(image) * scale);
        var y = (int)Math.Round(marker.Top + marker.Height / 2 - popup.Top - Canvas.GetTop(image) * scale);
        byte[] bgra = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), bgra, 4, 0);
        Assert.Equal(new byte[] { 255, 0, 255, 255 }, bgra);
    }

    private static void WaitForBackdropToClear(PlaybackBackdrop backdrop)
    {
        // WPF keeps the popup window alive until its closing fade finishes.
        if (backdrop.Source is null) return;
        var frame = new DispatcherFrame();
        var elapsed = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => frame.Continue = backdrop.Source is not null && elapsed.Elapsed < TimeSpan.FromSeconds(2);
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.Null(backdrop.Source);
    }
}
