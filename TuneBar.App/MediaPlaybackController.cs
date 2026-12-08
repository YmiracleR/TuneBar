using TuneBar.Core.Models;

namespace TuneBar.App;

public enum MediaHotkeyAction
{
    TogglePlayPause,
    PreviousTrack,
    NextTrack,
    SeekBackward,
    SeekForward,
    ToggleLyricsVisibility,
    ToggleTranslation,
    ToggleWordScanning
}

internal interface IMediaPlaybackController
{
    Task ExecuteAsync(MediaHotkeyAction action, CancellationToken cancellationToken);
    Task<bool> SeekToAsync(TimeSpan position, CancellationToken cancellationToken);
    Task CycleLoopModeAsync(PlaybackLoopMode currentMode, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal interface IPlayerRecognitionController
{
    void SelectSource(string? source) { }

    void SetRecognitionOrder(IReadOnlyList<string>? order, IReadOnlyCollection<string>? enabledSources = null,
        IReadOnlyCollection<string>? customSources = null);
}
