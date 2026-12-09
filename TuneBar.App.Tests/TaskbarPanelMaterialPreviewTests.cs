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
            var settings = new AppSettings { EmbeddedPanelCornerRadius = 20, EmbeddedPanelTintOpacity = 0.3 };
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
                var before = NativeWindowInteraction.GetScreenBounds(panel);
                var next = settings.Clone();
                next.UseBlackPanelBackground = true;
                main.ApplySettings(next);
                Assert.True(panel.IsVisible);
                Assert.Equal(before, NativeWindowInteraction.GetScreenBounds(panel));
                Assert.Equal(new CornerRadius(20), panel.Surface.CornerRadius);
                var expected = SystemParameters.HighContrast ? SystemColors.WindowColor : Color.FromArgb(76, 0, 0, 0);
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);

                panel.AudioDevicePopup.IsOpen = true;
                panel.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                var popup = Assert.IsAssignableFrom<FrameworkElement>(panel.AudioDevicePopup.Child);
                var popupBounds = NativeWindowInteraction.GetScreenBounds(popup);
                Assert.False(popupBounds.IsEmpty);
                Assert.True(popupBounds.Bottom <= before.Top + 1,
                    $"The translucent menu should open above the card. Panel {before}, menu {popupBounds}.");
                panel.AudioDevicePopup.IsOpen = false;

                panel.HidePanel(immediate: true);
                ShowPanel();
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
            }
            finally { main.Close(); }
        });
    }
}
