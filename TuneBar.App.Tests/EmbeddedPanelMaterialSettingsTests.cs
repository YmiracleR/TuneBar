using System.IO;
using System.Windows;
using System.Windows.Media;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class EmbeddedPanelMaterialSettingsTests
{
    [Fact]
    public void MaterialSettingsSwitchTheNativePanelColorIndependentlyOfOpacityAndCorners() => NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
    {
        using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
        panel.ConfigureMaterial(useBlackBackground: false, tintOpacity: 0.5, cornerRadius: 16, blurAmount: 24);
        Assert.Equal(new CornerRadius(16), panel.Surface.CornerRadius);
        if (SystemParameters.HighContrast)
        {
            Assert.Equal(SystemColors.WindowBrush, panel.Surface.Background);
            return;
        }

        Assert.Equal(Color.FromArgb(128, 255, 255, 255), Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
        Assert.Equal(Colors.Black, Assert.IsType<SolidColorBrush>(panel.TitleText.Foreground).Color);
        panel.ConfigureMaterial(useBlackBackground: true, tintOpacity: 0.5, cornerRadius: 16, blurAmount: 24);
        Assert.Equal(new CornerRadius(16), panel.Surface.CornerRadius);
        Assert.Equal(Color.FromArgb(128, 0, 0, 0), Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(panel.TitleText.Foreground).Color);
        panel.ConfigureMaterial(useBlackBackground: true, tintOpacity: 1, cornerRadius: 0, blurAmount: 24);
        Assert.Equal(Colors.Black, Assert.IsType<SolidColorBrush>(panel.Surface.Background).Color);
        Assert.Equal(new CornerRadius(0), panel.Surface.CornerRadius);
    });

    [Theory]
    [InlineData(-1, 0, 0.1, 0)]
    [InlineData(80, 32, 1, 64)]
    [InlineData(0.7, 0.7, 0.7, 0.7)]
    [InlineData(double.NaN, 12, 0.65, 24)]
    [InlineData(double.PositiveInfinity, 12, 0.65, 24)]
    public void TaskbarMaterialValuesAreBoundedAndCloned(double value, double corner, double opacity, double blur)
    {
        var settings = new AppSettings
        {
            EmbeddedPanelCornerRadius = value,
            EmbeddedPanelTintOpacity = value,
            EmbeddedPanelBlurAmount = value,
            UseBlackPanelBackground = true
        };
        var copy = settings.Clone();
        Assert.Equal(corner, copy.EmbeddedPanelCornerRadius);
        Assert.Equal(opacity, copy.EmbeddedPanelTintOpacity);
        Assert.Equal(blur, copy.EmbeddedPanelBlurAmount);
        Assert.True(copy.UseBlackPanelBackground);
    }

    [Fact]
    public void ExistingMaterialKeepsOpacityAndCornersAndDefaultsToWhite()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "taskbar-material-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "settings.json");
            File.WriteAllText(path, """{"EmbeddedPanelTintOpacity":0.4,"EmbeddedPanelCornerRadius":18,"EmbeddedPanelBlurAmount":48}""");
            var store = new SettingsStore(path);
            var settings = store.Load();
            Assert.Equal(18, settings.EmbeddedPanelCornerRadius);
            Assert.Equal(0.4, settings.EmbeddedPanelTintOpacity);
            Assert.Equal(48, settings.EmbeddedPanelBlurAmount);
            Assert.False(settings.UseBlackPanelBackground);
            Assert.False(settings.UseRoundedProgressCover);
            Assert.Equal(AppSettings.DefaultCoverProgressColor, settings.CoverProgressColor);
            settings.UseBlackPanelBackground = true;
            settings.UseRoundedProgressCover = true;
            settings.CoverProgressColor = "#7934fe";
            Assert.True(store.Save(settings));
            var loaded = store.Load();
            Assert.Equal(18, loaded.EmbeddedPanelCornerRadius);
            Assert.Equal(0.4, loaded.EmbeddedPanelTintOpacity);
            Assert.Equal(48, loaded.EmbeddedPanelBlurAmount);
            Assert.True(loaded.UseBlackPanelBackground);
            Assert.True(loaded.UseRoundedProgressCover);
            Assert.Equal("#7934FE", loaded.CoverProgressColor);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TaskbarMaterialReappliesWithoutLayoutOrServiceChanges(bool legacyFloatingFlag)
    {
        var current = new AppSettings { UseFloatingWindow = legacyFloatingFlag };
        for (var field = 0; field < 4; field++)
        {
            var next = current.Clone();
            switch (field)
            {
                case 0: next.EmbeddedPanelCornerRadius = 18; break;
                case 1: next.EmbeddedPanelTintOpacity = 0.3; break;
                case 2: next.UseBlackPanelBackground = true; break;
                case 3: next.EmbeddedPanelBlurAmount = 48; break;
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
