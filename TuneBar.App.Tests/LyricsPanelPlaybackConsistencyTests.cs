using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TuneBar.Core.Abstractions;
using TuneBar.Core.Models;
using TuneBar.Core.Services;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class LyricsPanelPlaybackConsistencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExitingAPlayerReplacesItsTrackAndArtworkWithThePanelsIdleState(bool manualSource) =>
        NativeTaskbarLyricsViewTriggerTests.RunSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var track = new TrackInfo("before-exit", "退出前歌曲", "歌手", "", "QQMusic", TimeSpan.FromMinutes(3));
            using var composition = new PlaybackComposition(new PlaybackSnapshot(true, TimeSpan.FromSeconds(45), track,
                CoverImageBytes: CreateArtwork(), CanSeek: true));
            using var window = new MainWindow(composition, () => { }, () => { });
            var display = DisplayMonitorService.GetDisplays().Single(display => display.IsPrimary);
            NativeLyricsFramePayload? lyrics = null;
            NativeCoverPayload? cover = null;
            window.NativeLyricsUpdated += frame => lyrics = frame;
            window.NativeCoverUpdated += payload => cover = payload;
            window.SetDisplayMonitor(display);
            var settings = new AppSettings
            {
                AutoHideWhenNoPlayback = manualSource,
                TaskbarAvoidanceEnabled = false,
                LyricsFallback = new LyricsFallbackSettings { PrimaryMode = "Text" }
            };
            window.ApplySettings(settings);
            if (manualSource)
            {
                typeof(MainWindow).GetMethod("SelectQuickPlayerSource", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, ["QQMusic"]);
            }

            try
            {
                window.ShowFromHost();
                PumpUntil(() => window.RootBorder.IsHitTestVisible && lyrics?.CurrentLine == track.Title && cover?.CoverDataUri is not null);

                var anchor = window.NativeLyricsView.GetCoverScreenBounds();
                window.ToggleControlPanelNear(anchor, display, _ => { });
                var panel = Assert.IsType<LyricsControlPanelWindow>(typeof(MainWindow)
                    .GetField("_controlPanelWindow", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window));
                var opening = panel.ShowNearAsync(anchor, display, settings.CoverPosition, activate: false);
                PumpUntil(() => opening.IsCompleted);
                opening.GetAwaiter().GetResult();
                PumpUntil(() => panel.IsVisible && !panel.IsOpening && panel.TitleText.Text == track.Title);
                Assert.Equal("0:45", panel.ElapsedText.Text);
                Assert.Equal(0.25, lyrics?.TrackProgress);
                Assert.Equal(Visibility.Visible, window.NativeLyricsView.VinylSpindleRing.Visibility);

                composition.Snapshot = new PlaybackSnapshot(false, TimeSpan.Zero, null);
                PumpUntil(() => panel.TitleText.Text == Text.T("UI_NothingPlaying"));

                Assert.Equal(panel.TitleText.Text, lyrics?.CurrentLine);
                Assert.Equal(LyricsPresentationScene.NoPlayback, lyrics?.Scene);
                Assert.Equal(string.Empty, lyrics?.NextLine);
                Assert.Equal(string.Empty, lyrics?.TrackId);
                Assert.False(lyrics?.IsPlaying);
                Assert.Null(lyrics?.TrackProgress);
                Assert.NotNull(cover);
                Assert.Null(cover.CoverDataUri);
                Assert.Equal(manualSource ? PlayerSourceBadgeResolver.Resolve("QQMusic", settings).IconDataUri : string.Empty,
                    cover.FallbackIconDataUri);
                Assert.Equal(Visibility.Collapsed, window.NativeLyricsView.VinylSpindleRing.Visibility);
                Assert.Equal("0:00", panel.ElapsedText.Text);

                composition.Snapshot = new PlaybackSnapshot(false, TimeSpan.FromSeconds(46), track,
                    CoverImageBytes: CreateArtwork(), CanSeek: true);
                PumpUntil(() => panel.TitleText.Text == track.Title && lyrics?.CurrentLine == track.Title);
                Assert.Equal("0:46", panel.ElapsedText.Text);
                Assert.Equal(46.0 / 180, lyrics?.TrackProgress);
                Assert.NotNull(cover?.CoverDataUri);
            }
            finally
            {
                window.Close();
            }
        });

    private static byte[] CreateArtwork()
    {
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 60, 100, 210, 255 }, 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        Assert.True(condition());
    }

    private sealed class PlaybackComposition(PlaybackSnapshot initial) : IAppCompositionRoot, IMusicSessionProvider,
        IMediaPlaybackController, IPlayerRecognitionController, ILyricResolutionCoordinator
    {
        public PlaybackSnapshot Snapshot { get; set; } = initial;

        public MusicSessionServices CreateMusicSessionServices() => new(this, this, this);
        public LyricSyncService CreateLyricSyncService(AppSettings settings) => new(this);
        public Task<ResolvedLyrics?> ResolveAsync(TrackInfo track, CancellationToken cancellationToken) =>
            Task.FromResult<ResolvedLyrics?>(null);
        public void ClearLyricCache() { }
        public IReadOnlyCollection<string> GetEnabledPlayerSources(AppSettings settings) => ["QQMusic"];
        public Task<PlaybackSnapshot> GetCurrentAsync(CancellationToken cancellationToken) => Task.FromResult(Snapshot);
        public Task ExecuteAsync(MediaHotkeyAction action, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> SeekToAsync(TimeSpan position, CancellationToken cancellationToken) => Task.FromResult(false);
        public void SetRecognitionOrder(IReadOnlyList<string>? order, IReadOnlyCollection<string>? enabledSources,
            IReadOnlyCollection<string>? customSources) { }
        public void Dispose() { }
    }
}
