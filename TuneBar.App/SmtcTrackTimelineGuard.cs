using TuneBar.Core.Models;
using TuneBar.Core.Services;

namespace TuneBar.App;

internal readonly record struct SmtcTimelineSample(TimeSpan Position, TimeSpan EndTime, DateTimeOffset UpdatedAt);

// A session publishes metadata and timeline updates independently. Keep the previous
// track's last timeline until there is evidence that the session has switched clocks.
internal sealed class SmtcTrackTimelineGuard
{
    private static readonly TimeSpan ReorderWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PositionTolerance = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NearStart = TimeSpan.FromSeconds(2);

    private string? _sourceId;
    private TrackInfo? _track;
    private SmtcTimelineSample? _accepted;
    private DateTimeOffset? _recentDiscontinuityAt;
    private bool _waiting;

    internal bool TryAccept(string sourceId, TrackInfo track, SmtcTimelineSample sample,
        DateTimeOffset capturedAt, out bool trackChanged)
    {
        if (!string.Equals(_sourceId, sourceId, StringComparison.OrdinalIgnoreCase)) Reset();
        _sourceId = sourceId;

        trackChanged = _track is null || IsDifferentTrack(_track, track);
        _track = track;
        if (_accepted is { } previous)
        {
            var elapsed = sample.UpdatedAt - previous.UpdatedAt;
            var advance = sample.Position - previous.Position;
            var durationChanged = sample.EndTime > TimeSpan.Zero && sample.EndTime != previous.EndTime;
            var discontinuity = elapsed >= TimeSpan.Zero &&
                (durationChanged || advance < -PositionTolerance || advance > elapsed + NearStart);

            if (trackChanged)
            {
                // A timeline reset can arrive before the new title. In that order it
                // has already been accepted, so it does not need to refresh again.
                var alreadyChanged = _recentDiscontinuityAt is { } recent && capturedAt - recent <= ReorderWindow;
                _waiting = _waiting || !alreadyChanged;
                _recentDiscontinuityAt = null;
            }
            else if (!_waiting && discontinuity)
            {
                _recentDiscontinuityAt = capturedAt;
            }

            var refreshedNearStart = elapsed > TimeSpan.Zero && previous.Position <= NearStart && sample.Position <= NearStart;
            if (_waiting && !discontinuity && !refreshedNearStart) return false;
        }

        _waiting = false;
        _accepted = sample;
        return true;
    }

    internal void Reset()
    {
        _sourceId = null;
        _track = null;
        _accepted = null;
        _recentDiscontinuityAt = null;
        _waiting = false;
    }

    private static bool IsDifferentTrack(TrackInfo previous, TrackInfo current) =>
        LyricSyncService.BuildStableTrackIdentity(previous) != LyricSyncService.BuildStableTrackIdentity(current) ||
        (!string.IsNullOrWhiteSpace(previous.SongId) && !string.IsNullOrWhiteSpace(current.SongId) &&
         !string.Equals(previous.SongId, current.SongId, StringComparison.Ordinal));
}
