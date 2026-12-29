using SIL.Motif.Runner.Snapshotting;
using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;
using ContractIntentDigest = SIL.Motif.Contract.Canonicalization.IntentDigest;

namespace SIL.Motif.Runner.DryRun;

/// <summary>
/// Stage C's Run: applies each operation to a <see cref="DryRunScratch"/> — a throwaway copy of the
/// project — snapshotting the target before and after, diffing the two into expected effects, and
/// binding an anchor a later Apply must match. See ADR 0017 decision 3 (read-back inside the open
/// task sees true, synchronously-applied engine state).
/// </summary>
/// <remarks>
/// <para>
/// Dispatch is by <see cref="OperationHandlerRegistry"/> lookup, one <see cref="IOperationHandler"/>
/// per registered kind — a registry rather than a switch, since the generated catalog registers many
/// kinds over time. It shares the
/// whole resolve/snapshot/lower/snapshot sequence with <see cref="SIL.Motif.Runner.Apply.ProposalApplier"/>
/// (Stage D) via those same handlers.
/// </para>
/// <para>
/// <b>The one difference from Stage D, and it is the point:</b> Apply mutates the live project inside an
/// undoable unit of work it commits; Run mutates a copy inside a non-undoable one and <b>never reverts
/// it</b>. The copy is discarded instead (<see cref="DryRunScratch.Dispose"/>). That is why this method
/// no longer classifies operations by whether they might leave a derived cache stale: staleness came
/// from <c>UndoStack.Rollback</c> skipping forward-only setter hooks, and there is no rollback here to
/// skip them (ADR 0017).
/// </para>
/// <para>
/// <b>The scratch reads the project as it was last saved</b>, so the host must save before calling this
/// or the anchor will describe a baseline the live cache has already moved past — reported at Apply as
/// drift that did not really happen. See ADR 0017, "Save first, and recovery is reload".
/// </para>
/// </remarks>
public static class ProposalDryRunner
{
    /// <summary>The most target ids the Baseline note names; the note's count says how many there are.</summary>
    private const int BaselineNoteIdLimit = 5;

    public static DryRunModel Run(DryRunScratch scratch, Proposal proposal, BaselineParseUse? baselineParse = null)
    {
        return Run(scratch, PrerequisiteExecutionPlan.Create(
            proposal, Array.Empty<Proposal>(), Array.Empty<Guid>()), baselineParse);
    }

    /// <summary>
    /// Applies <paramref name="plan"/>'s validated prerequisites to the scratch, then evaluates its
    /// requested Proposal against the prepared state. Prerequisite effects prepare
    /// the baseline only; the returned Dry Run describes the requested Proposal alone. <paramref name="baselineParse"/> is the
    /// Baseline's own parse for the checks that read it; null skips them, and a <see cref="BaselineParseUse.None"/> makes them say why they could not run.
    /// A cancelled token stops between operations and leaves the scratch half-applied, so the caller must discard it.
    /// </summary>
    public static DryRunModel Run(DryRunScratch scratch, PrerequisiteExecutionPlan plan, BaselineParseUse? baselineParse = null,
        CancellationToken cancellationToken = default)
    {
        if (scratch is null) throw new ArgumentNullException(nameof(scratch));
        if (plan is null) throw new ArgumentNullException(nameof(plan));

        // A Dry Run measures the grammar operations; an Answer is checked when Apply runs.
        var proposal = AnswerOperations.WithoutAnswers(plan.Requested);
        var operationOrder = ProposalExecutionPass.Prepare(proposal);

        var cache = scratch.ConsumeForOneRun();

        var intentDigest = ContractIntentDigest.Compute(proposal);
        List<ExpectedEffect> effects;
        List<CanonicalId> touchedTargets;

        var actionHandler = cache.ServiceLocator.GetInstance<IActionHandler>();
        string footprintDigest;

        // Non-undoable; RollBack cleared before the first mutation, not after: rollback would leave the cache stale.
        using (var unitOfWork = new NonUndoableUnitOfWorkHelper(actionHandler))
        {
            unitOfWork.RollBack = false;

            using (var prerequisites = DeferredWrites.Begin(cache))
            {
                foreach (var prerequisite in plan.Prerequisites)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var prerequisiteTargets = new List<CanonicalId>();
                    foreach (var operation in OperationExecutionOrder.Sort(prerequisite.Operations))
                    {
                        var handler = OperationHandlerRegistry.Resolve(operation.Kind, "prerequisite Dry Run preparation");
                        _ = OperationEffectCapture.Apply(handler, cache, operation, prerequisiteTargets);
                    }
                }
                prerequisites.Complete();
            }

            footprintDigest = FootprintProbe.ComputeCurrentFootprintDigest(cache, proposal);

            var result = ProposalExecutionPass.Execute(
                cache, proposal, operationOrder, "Stage C dryRun", baselineParse,
                appendUnlistedRemovals: true, trackAnswers: false, cancellationToken: cancellationToken);
            effects = result.Effects;
            touchedTargets = result.TouchedTargets;
        }

        var effectDigest = ExpectedEffectSetDigest.Compute(effects);
        var baselineNote = touchedTargets.Count == 0
            ? $"Empty footprint: no operations resolved a target. Scratch: {scratch.Provenance}."
            : "Footprint-scoped baseline read back from LibLCM on a single-use scratch copy " +
              $"({scratch.Provenance}; {touchedTargets.Count} target object(s): " +
              string.Join(", ", touchedTargets.Take(BaselineNoteIdLimit).Select(t => t.Value)) +
              (touchedTargets.Count > BaselineNoteIdLimit ? $", and {touchedTargets.Count - BaselineNoteIdLimit} more" : "") + ").";

        // Binds a subsequent Apply to exactly this evaluated baseline (docs/adr/0017, decision 4).
        var anchor = new BoundDryRunAnchor(
            IntentDigest: intentDigest,
            FootprintDigest: footprintDigest,
            EffectDigest: effectDigest,
            RunnerVersion: typeof(ProposalDryRunner).Assembly.GetName().Version?.ToString() ?? "0.0.0.0",
            LibLcmVersion: typeof(LcmCache).Assembly.GetName().Version?.ToString() ?? "unknown",
            ProjectionVersion: SnapshotFields.ProjectionVersion,
            DryRunAtUtc: AppliedLogFormat.FormatTimestamp(TimeProvider.System.GetUtcNow().UtcDateTime));

        return new DryRunModel(intentDigest, baselineNote, effects, effectDigest, anchor);
    }

}
