using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Worker.Jobs;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The candidate a command is building in the folder of a Trial not yet queued. Disposing it removes the folder, unless it
/// was handed over; a command that dies first leaves it to the sweep of unknown Trial folders.
/// </summary>
internal sealed class TrialCandidateDraft : IDisposable
{
    private readonly string _jobId = CanonicalId.Mint("job/").Value;
    private (BaselineToken Baseline, string Intent, IReadOnlyList<string> Prerequisites, string ProjectFile, DryRunModel DryRun)? _built;
    private bool _handedOver;

    internal string Root => TrialScratchPath.ForJob(_jobId);

    internal void Built(BaselineToken baseline, string intentDigest, IReadOnlyList<string> prerequisites, string projectFile,
        DryRunModel dryRun) => _built = (baseline, intentDigest, prerequisites, projectFile, dryRun);

    /// <summary>Records what was built for the runner to check; returns the job id to queue under, or null when nothing was.</summary>
    internal string? HandOver(string? parserPath)
    {
        if (_built is not { } built) return null;
        try
        {
            TrialCandidate.Write(Root, built.Baseline, built.Intent, built.Prerequisites, TrialBuildCheck.Running(parserPath),
                built.ProjectFile, built.DryRun);
        }
        // The runner builds its own, as it does when nothing is handed over.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        _handedOver = true;
        return _jobId;
    }

    public void Dispose()
    {
        if (!_handedOver) TrialScratchRetention.TryDelete(Root);
    }
}
