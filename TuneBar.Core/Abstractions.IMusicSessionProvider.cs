using TuneBar.Core.Models;

namespace TuneBar.Core.Abstractions;

public interface IMusicSessionProvider
{
    Task<PlaybackSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default);
}
