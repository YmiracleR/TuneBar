using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;

namespace TaskbarLyrics.App.Tests;

public sealed class EmbeddedPanelMaterialSettingsTests
{
    [Fact]
    public void MaterialSettingsUpdateTheNativePanelBackgroundAndBlur() => NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
    {
        using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
        panel.BackdropImage.Source = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);

        panel.ConfigureMaterial(brightness: 0.2, tintOpacity: 0.5, blurAmount: 12);
        Assert.Equal(12, panel.BackdropBlur.Radius);
        if (SystemParameters.HighContrast)
        {
            Assert.Equal(Visibility.Collapsed, panel.Backdrop.Visibility);
            Assert.Equal(SystemColors.WindowBrush, panel.Surface.Background);
            return;
        }

        Assert.Equal(Visibility.Visible, panel.Backdrop.Visibility);
        Assert.Equal(Color.FromArgb(128, 51, 51, 51), Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);

        panel.ConfigureMaterial(brightness: 0.8, tintOpacity: 0.25, blurAmount: 0);
        Assert.Equal(0, panel.BackdropBlur.Radius);
        Assert.Equal(Visibility.Collapsed, panel.Backdrop.Visibility);
        Assert.Equal(Color.FromArgb(64, 204, 204, 204), Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);

        panel.ConfigureMaterial(brightness: 1, tintOpacity: 1, blurAmount: 64);
        Assert.Equal(64, panel.BackdropBlur.Radius);
        Assert.Equal(Visibility.Collapsed, panel.Backdrop.Visibility);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
        Assert.Equal(Colors.Black, Assert.IsType<SolidColorBrush>(panel.Resources["PanelForeground"]).Color);
    });

    [Theory]
    [InlineData(-1, 0, 0, 0)]
    [InlineData(80, 1, 1, 64)]
    [InlineData(0.7, 0.7, 0.7, 0.7)]
    [InlineData(double.NaN, 0.20, 0.65, 24)]
    [InlineData(double.PositiveInfinity, 0.20, 0.65, 24)]
    public void TaskbarMaterialValuesAreBoundedAndCloned(double value, double brightness, double opacity, double blur)
    {
        var settings = new AppSettings { EmbeddedPanelBrightness = value, EmbeddedPanelTintOpacity = value, EmbeddedPanelBlurAmount = value };
        var copy = settings.Clone();
        Assert.Equal(brightness, copy.EmbeddedPanelBrightness);
        Assert.Equal(opacity, copy.EmbeddedPanelTintOpacity);
        Assert.Equal(blur, copy.EmbeddedPanelBlurAmount);
    }

    [Fact]
    public void OldSettingsKeepFloatingMaterialAndTaskbarDefaultsThenRoundTripIndependently()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "taskbar-material-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "settings.json");
            File.WriteAllText(path, "{\"FloatingPanelBrightness\":0.8,\"FloatingPanelTintOpacity\":0.2,\"FloatingPanelBlurAmount\":40}");
            var store = new SettingsStore(path);
            var settings = store.Load();
            Assert.Equal(0.20, settings.EmbeddedPanelBrightness);
            Assert.Equal(0.65, settings.EmbeddedPanelTintOpacity);
            Assert.Equal(24, settings.EmbeddedPanelBlurAmount);
            settings.EmbeddedPanelBrightness = 0.7;
            settings.EmbeddedPanelTintOpacity = 0.3;
            settings.EmbeddedPanelBlurAmount = 36;
            Assert.True(store.Save(settings));
            var loaded = store.Load();
            Assert.Equal(0.7, loaded.EmbeddedPanelBrightness);
            Assert.Equal(0.3, loaded.EmbeddedPanelTintOpacity);
            Assert.Equal(36, loaded.EmbeddedPanelBlurAmount);
            Assert.Equal(0.8, loaded.FloatingPanelBrightness);
            Assert.Equal(0.2, loaded.FloatingPanelTintOpacity);
            Assert.Equal(40, loaded.FloatingPanelBlurAmount);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TaskbarMaterialReappliesWithoutLayoutOrServiceChanges(bool legacyFloatingFlag)
    {
        var current = new AppSettings { UseFloatingWindow = legacyFloatingFlag };
        for (var field = 0; field < 3; field++)
        {
            var next = current.Clone();
            switch (field)
            {
                case 0: next.EmbeddedPanelBrightness = 0.8; break;
                case 1: next.EmbeddedPanelTintOpacity = 0.3; break;
                case 2: next.EmbeddedPanelBlurAmount = 40; break;
            }
            var changes = AppSettingsChangeSet.Create(current, next);
            Assert.True(changes.VisualStyleChanged);
            Assert.True(changes.RequiresLyricsWindowApply);
            Assert.False(changes.LyricsLayoutChanged);
            Assert.False(changes.WindowLayoutChanged);
            Assert.False(changes.LyricSyncServiceChanged);
        }
    }
}
