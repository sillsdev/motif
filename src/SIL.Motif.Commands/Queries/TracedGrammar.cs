using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>The staged FieldWorks snapshot a word-level PanGloss question is asked of, and what to call it.</summary>
/// <remarks>Disposing it deletes a scratch build of a Proposal's after grammar; the Baseline and a Trial copy are never touched.</remarks>
/// <param name="FwDataPath">The snapshot PanGloss reads: the published Baseline copy, a Trial's copy or a scratch build.</param>
/// <param name="TracedAgainst"><c>baseline</c>, or <c>after Proposal &lt;id&gt;</c>.</param>
/// <param name="TrialJobId">The Trial job whose copy this is, or null for the Baseline and for a scratch build.</param>
/// <param name="BuiltFrom">How a Proposal's after grammar came to be, or null for the Baseline.</param>
/// <param name="LimitTrialJobId">The Proposal's latest Trial, whose recorded work limit a trace runs under even on a scratch build; null for the Baseline or a Proposal with no Trial.</param>
internal sealed record TracedGrammar(string FwDataPath, string TracedAgainst, string? TrialJobId = null,
    string? BuiltFrom = null, string? LimitTrialJobId = null) : IDisposable
{
    private ProposalAfterGrammar? _after;

    /// <summary>What a response says was traced: <see cref="TracedAgainst"/>, with how it was built for a Proposal.</summary>
    internal string Described => BuiltFrom is null ? TracedAgainst : $"{TracedAgainst}, built from {BuiltFrom}";

    /// <summary>What a project with no Motif store gets: nothing is created to say so.</summary>
    internal static CommandOutcome<T> NoBaseline<T>(string fwDataPath) where T : class? =>
        CommandOutcome<T>.Refused(new Refusal(RefusalCodes.WordTraceNoBaseline, FailureReason.Refused,
            BaselineAdvice.Missing("The project has no Baseline yet, so a word cannot be traced.", fwDataPath)));

    /// <summary>
    /// The one route every single-word PanGloss question takes to its grammar: the current published Baseline, or the
    /// after state of a Proposal as <see cref="ProposalAfterGrammar.Resolve(MotifDatabase, ProjectLocator, BaselineRecord?, string, CancellationToken, Action{string}, bool, Review.TrialCandidateDraft)"/>
    /// resolves it. The caller disposes the result.
    /// </summary>
    internal static CommandOutcome<TracedGrammar> Resolve(MotifDatabase database, ProjectLocator project, string? proposalId,
        CancellationToken cancellationToken, Action<string>? notice = null)
    {
        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        if (proposalId is not null)
        {
            var after = ProposalAfterGrammar.Resolve(database, project, baseline, proposalId, cancellationToken, notice);
            if (!after.Succeeded) return CommandOutcome<TracedGrammar>.Refused(after.Refusal!);
            var value = after.Value!;
            var traced = new TracedGrammar(value.FwDataPath, value.TracedAgainst, value.TrialJobId, value.BuiltFrom,
                Trials.LatestFor(database, project, proposalId)?.JobId) { _after = value };
            return CommandOutcome<TracedGrammar>.Success(traced);
        }
        if (baseline is null) return NoBaseline<TracedGrammar>(project.FullFwDataPath);
        return CommandOutcome<TracedGrammar>.Success(new TracedGrammar(baseline.FwDataPath, "baseline"));
    }

    /// <inheritdoc />
    public void Dispose() => _after?.Dispose();
}
