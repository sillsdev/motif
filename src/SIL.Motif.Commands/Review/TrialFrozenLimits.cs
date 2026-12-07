using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands.Review;

/// <summary>Reads what a finished Trial froze about its own run.</summary>
internal static class TrialFrozenLimits
{
    internal static SIL.Motif.Contract.Assess.ParserWorkLimit? FrozenWorkLimit(SIL.Motif.Host.Store.MotifDatabase database, string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        return job is null ? null : TrialJobInput.Parse(job.InputJson).Limits?.PerWordParserWorkLimit;
    }

    internal static SIL.Motif.Contract.Assess.TrialLimits? FrozenLimits(SIL.Motif.Host.Store.MotifDatabase database, string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        return job is null ? null : TrialJobInput.Parse(job.InputJson).Limits;
    }
}
