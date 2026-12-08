using TuneBar.Core.Models;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class SmtcTrackTimelineGuardTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;
    private static readonly TrackInfo Previous = new("previous", "上一首", "歌手", "", "QQMusic", TimeSpan.FromSeconds(298));
    private static readonly TrackInfo Next = new("next", "都怪我", "胡66", "另一个我", "QQMusic", TimeSpan.FromSeconds(305));

    [Fact]
    public void NewMetadataWaitsThroughOldTimelineUntilTheNewDurationAndPositionArrive()
    {
        var guard = new SmtcTrackTimelineGuard();
        var previous = Sample(146, 298, 0);
        Assert.True(guard.TryAccept("QQMusic", Previous, previous, Epoch, out _));

        Assert.False(guard.TryAccept("QQMusic", Next, previous, Epoch.AddMilliseconds(100), out var changed));
        Assert.True(changed);
        Assert.False(guard.TryAccept("QQMusic", Next, Sample(147, 298, 1), Epoch.AddSeconds(1), out changed));
        Assert.False(changed);
        Assert.False(guard.TryAccept("QQMusic", Next, previous, Epoch.AddSeconds(2), out _));

        var current = Sample(2, 305, 3);
        Assert.True(guard.TryAccept("QQMusic", Next, current, Epoch.AddSeconds(3), out _));
        Assert.True(guard.TryAccept("QQMusic", Next, current, Epoch.AddSeconds(4), out _));
    }

    [Fact]
    public void APositionResetAlsoConfirmsSongsWithTheSameDuration()
    {
        var guard = new SmtcTrackTimelineGuard();
        var previous = Sample(146, 298, 0);
        Assert.True(guard.TryAccept("QQMusic", Previous, previous, Epoch, out _));
        Assert.False(guard.TryAccept("QQMusic", Next, previous, Epoch.AddMilliseconds(200), out _));
        Assert.True(guard.TryAccept("QQMusic", Next, Sample(1, 298, 1), Epoch.AddSeconds(1), out _));
    }

    [Fact]
    public void TheNewTimelineCanArriveBeforeItsMetadata()
    {
        var guard = new SmtcTrackTimelineGuard();
        Assert.True(guard.TryAccept("QQMusic", Previous, Sample(146, 298, 0), Epoch, out _));

        var current = Sample(0, 305, 1);
        Assert.True(guard.TryAccept("QQMusic", Previous, current, Epoch.AddSeconds(1), out _));
        Assert.True(guard.TryAccept("QQMusic", Next, current, Epoch.AddSeconds(1.2), out var changed));
        Assert.True(changed);
    }

    [Fact]
    public void RapidTrackChangesDoNotReassociateTheStaleTimeline()
    {
        var guard = new SmtcTrackTimelineGuard();
        var previous = Sample(146, 298, 0);
        var third = Next with { Id = "third", Title = "Third" };
        Assert.True(guard.TryAccept("QQMusic", Previous, previous, Epoch, out _));
        Assert.False(guard.TryAccept("QQMusic", Next, previous, Epoch.AddMilliseconds(100), out _));
        Assert.False(guard.TryAccept("QQMusic", third, previous, Epoch.AddMilliseconds(200), out _));
        Assert.True(guard.TryAccept("QQMusic", third, Sample(1, 300, 1), Epoch.AddSeconds(1), out _));
    }

    [Fact]
    public void SongIdEnrichmentAndTrackSeeksKeepTheCurrentTimeline()
    {
        var guard = new SmtcTrackTimelineGuard();
        var previous = Sample(146, 298, 0);
        Assert.True(guard.TryAccept("QQMusic", Previous, previous, Epoch, out _));
        var enriched = Previous with { SongId = "qq-id" };
        Assert.True(guard.TryAccept("QQMusic", enriched, previous, Epoch.AddMilliseconds(100), out var changed));
        Assert.False(changed);
        Assert.True(guard.TryAccept("QQMusic", enriched, Sample(40, 298, 1), Epoch.AddSeconds(1), out changed));
        Assert.False(changed);
    }

    [Fact]
    public void SwitchingPlayersDoesNotRequireAnUpdateFromThePreviousPlayersClock()
    {
        var guard = new SmtcTrackTimelineGuard();
        Assert.True(guard.TryAccept("QQMusic", Previous, Sample(146, 298, 1), Epoch.AddSeconds(1), out _));
        Assert.True(guard.TryAccept("Spotify", Next with { SourceApp = "Spotify" }, Sample(146, 298, 0),
            Epoch.AddSeconds(2), out var changed));
        Assert.True(changed);
    }

    private static SmtcTimelineSample Sample(int position, int duration, int timestamp) =>
        new(TimeSpan.FromSeconds(position), TimeSpan.FromSeconds(duration), Epoch.AddSeconds(timestamp));
}
