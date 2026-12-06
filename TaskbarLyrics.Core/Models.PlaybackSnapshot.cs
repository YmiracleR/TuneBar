namespace TaskbarLyrics.Core.Models;

public enum PlaybackLoopMode
{
    Unknown = 0,
    Sequence = 1,
    ListLoop = 2,
    SingleLoop = 3,
    Shuffle = 4
}

public sealed record PlaybackSnapshot(
    bool IsPlaying,
    TimeSpan Position,
    TrackInfo? Track,
    byte[]? CoverImageBytes = null,
    TimeSpan? RawPosition = null,
    TimeSpan? ExtrapolatedPosition = null,
    bool IsCoverLoading = false,
    string SourceAppUserModelId = "",
    bool CanSeek = false,
    PlaybackLoopMode LoopMode = PlaybackLoopMode.Unknown,
    bool CanChangeLoopMode = false);
