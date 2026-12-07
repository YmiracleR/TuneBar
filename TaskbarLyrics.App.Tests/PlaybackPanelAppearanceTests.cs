using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaskbarLyrics.Core.Models;
using Xunit;

namespace TaskbarLyrics.App.Tests;

public sealed class PlaybackPanelAppearanceTests
{
    [Fact]
    public void JpegWithIncompleteExifDisplaysInThePanelAndTaskbar()
    {
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            var pixelData = Enumerable.Repeat((byte)210, 16 * 16 * 3).ToArray();
            var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgr24, null, pixelData, 16 * 3);
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            var jpeg = stream.ToArray();
            // The APP1 marker contains the EXIF signature and no TIFF metadata.
            byte[] withIncompleteExif = [.. jpeg.AsSpan(0, 2), 0xFF, 0xE1, 0, 8, .. "Exif\0\0"u8, .. jpeg.AsSpan(2)];
            var uri = $"data:image/jpeg;base64,{Convert.ToBase64String(withIncompleteExif)}";

            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            using var taskbar = new NativeTaskbarLyricsView();
            var track = new TrackInfo("id", "Song", "Artist", "Album", "Test", TimeSpan.FromMinutes(3));
            panel.UpdateTrack(track, true, uri, null, false, default);
            taskbar.UpdateCover(new NativeCoverPayload(uri, "♫", null, "id"));

            var panelImage = Assert.IsAssignableFrom<BitmapSource>(panel.CoverBrush.ImageSource);
            var taskbarImage = Assert.IsAssignableFrom<BitmapSource>(
                taskbar.CoverBrushCurrent.ImageSource ?? taskbar.CoverBrushNext.ImageSource);
            Assert.Equal(16, panelImage.PixelWidth);
            Assert.Equal(16, taskbarImage.PixelHeight);
            var rgb = new byte[3];
            var pixels = new FormatConvertedBitmap(panelImage, PixelFormats.Rgb24, null, 0);
            pixels.CopyPixels(new Int32Rect(3, 3, 1, 1), rgb, 3, 0);
            Assert.All(rgb, value => Assert.InRange(value, (byte)205, (byte)215));
            Assert.Equal(Visibility.Collapsed, panel.CoverFallback.Visibility);
            Assert.Equal(Visibility.Visible, panel.PanelVinylSpindle.Visibility);

            const string invalidCover = "data:image/jpeg;base64,AAAA";
            panel.UpdateTrack(track, true, invalidCover, uri, false, default);
            Assert.NotNull(panel.CoverBrush.ImageSource);
            Assert.Equal(Visibility.Collapsed, panel.PanelVinylSpindle.Visibility);
        });
    }

    [Theory]
    [InlineData(0.2, true)]
    [InlineData(0.8, false)]
    public void AudioPopupsFollowTheCardMaterialInDarkAndLightSettings(double brightness, bool whiteText)
    {
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            panel.ConfigureMaterial(brightness, 1, 0);
            var devicePopup = Assert.IsType<Border>(panel.AudioDevicePopup.Child);
            var volumePopup = Assert.IsType<Border>(panel.AppVolumePopup.Child);
            var card = Assert.IsType<SolidColorBrush>(panel.Surface.Background);
            var popup = Assert.IsType<SolidColorBrush>(devicePopup.Background);
            Assert.Same(popup, volumePopup.Background);
            Assert.Same(panel.Surface.BorderBrush, devicePopup.BorderBrush);
            Assert.Same(panel.Surface.BorderBrush, volumePopup.BorderBrush);
            Assert.Equal((byte)255, popup.Color.A);
            if (SystemParameters.HighContrast)
            {
                Assert.Equal(SystemColors.WindowColor, popup.Color);
                return;
            }

            Assert.InRange(Math.Abs(popup.Color.R - card.Color.R), 1, 6);
            Assert.Equal(popup.Color.R, popup.Color.G);
            Assert.Equal(popup.Color.G, popup.Color.B);
            var foreground = Assert.IsType<SolidColorBrush>(panel.TitleText.Foreground);
            Assert.Equal(whiteText ? Colors.White : Colors.Black, foreground.Color);
            var control = Assert.IsType<SolidColorBrush>(panel.AudioDeviceSelectorButton.Background);
            Assert.Equal(foreground.Color.R, control.Color.R);
        });
    }
}
