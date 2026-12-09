using System.Reflection;
using System.Windows;
using System.Windows.Media;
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
                Assert.Null(panel.BackdropImage.Source);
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
                Assert.Equal(48, panel.BackdropBlur.Radius);
                Assert.Equal(20, panel.BackdropClip.RadiusX);
                if (!SystemParameters.HighContrast)
                {
                    Assert.NotNull(panel.BackdropImage.Source);
                    Assert.Equal(Visibility.Visible, panel.Backdrop.Visibility);
                }

                panel.AudioDevicePopup.IsOpen = true;
                panel.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                var popup = Assert.IsAssignableFrom<FrameworkElement>(panel.AudioDevicePopup.Child);
                var popupBounds = NativeWindowInteraction.GetScreenBounds(popup);
                Assert.False(popupBounds.IsEmpty);
                var selectorBounds = NativeWindowInteraction.GetScreenBounds(panel.AudioDeviceSelectorButton);
                var scale = VisualTreeHelper.GetDpi(panel).DpiScaleY;
                Assert.InRange(popupBounds.Bottom, selectorBounds.Top - 8 * scale - 1, selectorBounds.Top - 4 * scale + 1);
                panel.AudioDevicePopup.IsOpen = false;

                var opaque = next.Clone();
                opaque.EmbeddedPanelTintOpacity = 1;
                main.ApplySettings(opaque);
                Assert.Equal(Visibility.Collapsed, panel.Backdrop.Visibility);
                Assert.Null(panel.BackdropImage.Source);
                main.ApplySettings(next);

                panel.HidePanel(immediate: true);
                Assert.Null(panel.BackdropImage.Source);
                ShowPanel();
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
            }
            finally { main.Close(); }
        });
    }
}
