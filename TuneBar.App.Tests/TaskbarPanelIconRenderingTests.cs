using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TuneBar.Core.Models;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class TaskbarPanelIconRenderingTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void TaskbarSourceIconIsCenteredWithTheMediaButtons(double scale) =>
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            panel.UpdateTrack(new TrackInfo("alignment", "Run Off", "Liyon", "", "Netease", TimeSpan.FromMinutes(3)),
                false, null, null, false, PlayerSourceBadgeResolver.Resolve("Netease", new AppSettings()));
            panel.Show();
            panel.UpdateLayout();

            var icon = panel.SourceIcon;
            var button = panel.PlayerSourceButton;
            var iconCenter = icon.TranslatePoint(new Point(icon.ActualWidth / 2, icon.ActualHeight / 2), panel);
            var buttonCenter = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), panel);
            var previousCenter = panel.PreviousButton.TranslatePoint(new Point(0, panel.PreviousButton.ActualHeight / 2), panel);
            Assert.InRange(Math.Abs(iconCenter.X - buttonCenter.X) * scale, 0, 1);
            Assert.InRange(Math.Abs(iconCenter.Y - buttonCenter.Y) * scale, 0, 1);
            Assert.InRange(Math.Abs(buttonCenter.Y - previousCenter.Y) * scale, 0, 1);
            Assert.True(buttonCenter.X < previousCenter.X);
        });

    [Theory]
    [InlineData(20)]
    [InlineData(25)]
    [InlineData(30)]
    [InlineData(40)]
    public void TaskbarPanelSmallIconKeepsFilteredDetailsAtDifferentDpi(int physicalPixels)
    {
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            try
            {
                var badge = PlayerSourceBadgeResolver.Resolve("Netease", new AppSettings());
                panel.UpdateTrack(new TrackInfo("icon", "Song", "Artist", "", "Netease", TimeSpan.FromMinutes(3)),
                    false, null, null, false, badge);
                var sourceIcon = (Image)panel.FindName("SourceIcon");
                var source = Assert.IsAssignableFrom<BitmapSource>(sourceIcon.Source);

                // Compare actual output against area-filtered full-resolution artwork. The old
                // linear downscale skips narrow logo features and produces sharply aliased edges.
                var reference = RenderPanelIcon(source, BitmapScalingMode.HighQuality, physicalPixels);
                var aliased = RenderPanelIcon(source, BitmapScalingMode.LowQuality, physicalPixels);
                var actual = RenderPanelIcon(sourceIcon, physicalPixels);
                Assert.True(IconPixelDifference(actual, reference) < IconPixelDifference(aliased, reference) / 2,
                    $"Small icon lost filtered logo details at {physicalPixels}px.");
                Assert.Equal(20, sourceIcon.ActualWidth);
                Assert.Equal(20, sourceIcon.ActualHeight);
                Assert.True(sourceIcon.SnapsToDevicePixels);
                Assert.Contains(ReadIconPixels(actual).Where((_, index) => index % 4 == 3), alpha => alpha is > 0 and < 255);
            }
            finally { panel.Close(); }
        });
    }

    private static RenderTargetBitmap RenderPanelIcon(ImageSource source, BitmapScalingMode mode, int physicalPixels)
    {
        var icon = new Image { Source = source, Width = 20, Height = 20, Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(icon, mode);
        return RenderPanelIcon(icon, physicalPixels);
    }

    private static RenderTargetBitmap RenderPanelIcon(Image icon, int physicalPixels)
    {
        icon.Measure(new Size(20, 20));
        icon.Arrange(new Rect(0, 0, 20, 20));
        var result = new RenderTargetBitmap(physicalPixels, physicalPixels,
            96 * physicalPixels / 20.0, 96 * physicalPixels / 20.0, PixelFormats.Pbgra32);
        result.Render(icon);
        return result;
    }

    private static byte[] ReadIconPixels(BitmapSource image)
    {
        var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        return pixels;
    }

    private static double IconPixelDifference(BitmapSource actual, BitmapSource reference)
    {
        var pixels = ReadIconPixels(actual);
        var expected = ReadIconPixels(reference);
        long difference = 0;
        for (var index = 0; index < pixels.Length; index++) difference += Math.Abs(pixels[index] - expected[index]);
        return (double)difference / pixels.Length;
    }
}
