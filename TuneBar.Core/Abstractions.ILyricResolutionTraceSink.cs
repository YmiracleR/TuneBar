using TuneBar.Core.Models;

namespace TuneBar.Core.Abstractions;

public interface ILyricResolutionTraceSink
{
    void RequestPrepared(LyricResolutionRequestTrace request);

    void CandidateEvaluated(LyricResolutionCandidateTrace candidate);

    void SourceCompleted(LyricResolutionSourceTrace source);

    void SelectionCompleted(LyricResolutionSelectionTrace selection);
}
