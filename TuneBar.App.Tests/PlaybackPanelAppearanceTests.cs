using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TuneBar.Core.Models;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class PlaybackPanelAppearanceTests
{
    [Fact]
    public void PlayerMenuSelectsConfiguredSourceAndCoverOpensItWithoutATrack() =>
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            string? selected = null;
            var opened = false;
            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false),
                source => selected = source, () => opened = true);
            var settings = new AppSettings();
            string[] sourceIds = ["QQMusic", "Netease", "Spotify"];
            var sources = sourceIds.Select(source => (source, PlayerSourceBadgeResolver.Resolve(source, settings))).ToArray();
            panel.Show();
            panel.ConfigurePlayerSources(sources, null);
            panel.PlayerSourceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(panel.PlayerSourcePopup.IsOpen);
            Assert.Equal(4, panel.PlayerSourceItems.Children.Count);
            var option = Assert.IsType<Button>(panel.PlayerSourceItems.Children[2]);
            option.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("Netease", selected);
            Assert.False(panel.PlayerSourcePopup.IsOpen);

            panel.UpdateTrack(null, false, null, null, false, sources[1].Item2);
            Assert.True(panel.CoverOpenButton.IsEnabled);
            Assert.NotNull(panel.SourceIcon.Source);
            panel.CoverOpenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(opened);
            Assert.False(panel.IsVisible);
        });

    [Fact]
    public void TrackChangeRepaintsImmediatelyAndEnablesSeekingWhenTheTimelineArrives() =>
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            var previous = new TrackInfo("previous", "Previous", "Artist", "", "Test", TimeSpan.FromSeconds(298));
            var next = previous with { Id = "next", Title = "Next", Duration = TimeSpan.Zero };
            panel.Show();
            panel.UpdateTrack(previous, true, null, null, false, default);
            panel.UpdateTimeline(TimeSpan.FromSeconds(146), previous.Duration, true, true);
            Assert.Equal("2:26", panel.ElapsedText.Text);
            Assert.Equal("4:58", panel.DurationText.Text);

            panel.UpdateTrack(next, true, null, null, false, default);
            panel.UpdateTimeline(TimeSpan.Zero, TimeSpan.Zero, true, false);
            Assert.Equal("0:00", panel.ElapsedText.Text);
            Assert.Equal("0:00", panel.DurationText.Text);
            Assert.False(panel.SeekSlider.IsEnabled);

            panel.UpdateTimeline(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(305), true, true);
            Assert.Equal("0:02", panel.ElapsedText.Text);
            Assert.Equal("5:05", panel.DurationText.Text);
            Assert.True(panel.SeekSlider.IsEnabled);

            var sameLength = next with { Id = "third", Title = "Third", Duration = TimeSpan.FromSeconds(305) };
            panel.UpdateTrack(sameLength, true, null, null, false, default);
            panel.UpdateTimeline(TimeSpan.FromSeconds(1), sameLength.Duration, true, true);
            Assert.Equal("0:01", panel.ElapsedText.Text);
        });

    [Theory]
    [InlineData(50_200, "0:50")]
    [InlineData(50_690, "0:51")]
    [InlineData(59_800, "1:00")]
    public void FractionalDurationRoundsForDisplayWithoutChangingSeekProgress(int durationMilliseconds, string durationLabel) =>
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            var duration = TimeSpan.FromMilliseconds(durationMilliseconds);
            var position = TimeSpan.FromMilliseconds(29_750);
            var track = new TrackInfo("media", "Media title", "", "", "Test", duration);
            panel.Show();
            panel.UpdateTrack(track, true, null, null, false, default);
            panel.UpdateTimeline(position, duration, true, true);

            Assert.Equal("0:29", panel.ElapsedText.Text);
            Assert.Equal(durationLabel, panel.DurationText.Text);
            Assert.Equal(position.TotalMilliseconds / durationMilliseconds * panel.SeekSlider.Maximum, panel.SeekSlider.Value, 6);

            panel.SeekSlider.Value = panel.SeekSlider.Maximum;
            Assert.Equal(durationLabel, panel.ElapsedText.Text);
        });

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
    [InlineData(false, 0.40)]
    [InlineData(true, 0.65)]
    [InlineData(true, 1)]
    public void PopupsShareTheCardsColorAndOpacity(bool black, double opacity)
    {
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            using var panel = new LyricsControlPanelWindow(_ => { }, _ => Task.FromResult(false));
            panel.ConfigureMaterial(black, opacity, 12, blurAmount: 0);
            var devicePopup = panel.AudioDeviceSurface;
            var volumePopup = panel.AppVolumeSurface;
            var sourcePopup = Assert.IsType<Border>(panel.PlayerSourcePopup.Child);
            var card = Assert.IsType<SolidColorBrush>(panel.Surface.Background);
            Assert.Same(card, devicePopup.Background);
            Assert.Same(card, volumePopup.Background);
            Assert.Same(card, sourcePopup.Background);
            Assert.Same(panel.AudioDeviceSelectorButton, panel.AudioDevicePopup.PlacementTarget);
            Assert.Same(panel.Surface.BorderBrush, devicePopup.BorderBrush);
            Assert.Same(panel.Surface.BorderBrush, volumePopup.BorderBrush);
            if (SystemParameters.HighContrast)
            {
                Assert.Equal(SystemColors.WindowColor, card.Color);
                return;
            }

            Assert.Equal((byte)Math.Round(255 * opacity), card.Color.A);
            var foreground = Assert.IsType<SolidColorBrush>(panel.TitleText.Foreground);
            Assert.Equal(black ? Colors.White : Colors.Black, foreground.Color);
            var control = Assert.IsType<SolidColorBrush>(panel.AudioDeviceSelectorButton.Background);
            Assert.Equal(foreground.Color.R, control.Color.R);
        });
    }
}
