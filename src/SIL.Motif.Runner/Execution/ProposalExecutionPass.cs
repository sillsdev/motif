using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Execution;

/// <summary>
/// The single execution, snapshot, validation, and post-effect pass shared by
/// <see cref="ProposalDryRunner"/> and <see cref="SIL.Motif.Runner.Apply.ProposalApplier"/>.
/// Callers own the unit of work, prerequisite preparation, and commit/rollback/removal policy.
/// </summary>
internal static class ProposalExecutionPass
{
    internal sealed record Result(
        List<ExpectedEffect> Effects,
        List<CanonicalId> TouchedTargets,
        HashSet<Guid> RemovedByName,
        HashSet<Guid> RemovedByAnswers,
        HashSet<int> AnswerEffectIndexes);

    /// <summary>Validates operation slots and computes execution order before a unit of work opens.</summary>
    internal static IReadOnlyList<OperationEnvelope> Prepare(Proposal proposal)
    {
        ProposalOperationSlotValidator.Validate(proposal);
        return OperationExecutionOrder.Sort(proposal.Operations);
    }

    /// <summary>
    /// Runs pre-snapshots, lowers operations in order inside one deferred-write batch, runs all
    /// semantic validators, appends post-effects and warnings, and validates prohibition cleanup slots.
    /// </summary>
    internal static Result Execute(
        LcmCache cache,
        Proposal proposal,
        IReadOnlyList<OperationEnvelope> operationOrder,
        string stageContext,
        BaselineParseUse? baselineParse = null,
        bool appendUnlistedRemovals = false,
        bool trackAnswers = false,
        Action<int, OperationEnvelope>? afterOperation = null,
        CancellationToken cancellationToken = default)
    {
        var effects = new List<ExpectedEffect>();
        var touchedTargets = new List<CanonicalId>();
        var removedByAnswers = new HashSet<Guid>();
        var answerEffectIndexes = new HashSet<int>();

        var removalMark = RemovedObjects.Mark(cache);
        var removedByName = RemovedObjects.NamedBy(cache, proposal);
        var processBefore = AffixProcessSnapshots.Read(cache);
        var segmentsBefore = RemovedSegmentEffects.Read(cache, proposal);
        var ruleTextBefore = PhonologicalRuleTextEffects.Read(cache);
        var formOwnersBefore = MergeDisjunctiveWarnings.OwnersBefore(cache, proposal.Operations);
        var reachBefore = ReparentReachWarnings.Before(cache, proposal.Operations);
        var categoryBefore = MsaCategoryChangeWarnings.Read(cache, proposal.Operations);
        var compoundRulesBefore = CompoundRuleDeleteWarnings.Read(cache, proposal.Operations);
        var duplicateBundlesBefore = DuplicateFeatureBundleWarnings.Before(cache, proposal.Operations);

        var operationIndex = 0;
        try
        {
            using (DeleteTextHandler.DeletedTogether(cache, proposal.Operations))
            using (var batch = DeferredWrites.Begin(cache))
            {
                foreach (var operation in operationOrder)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var handler = OperationHandlerRegistry.Resolve(operation.Kind, stageContext);
                    var before = effects.Count;
                    var answer = trackAnswers && AnswerOperations.IsAnswer(operation);
                    var mark = answer ? RemovedObjects.Mark(cache) : 0;
                    effects.AddRange(OperationEffectCapture.Apply(handler, cache, operation, touchedTargets));
                    if (answer)
                    {
                        for (var at = before; at < effects.Count; at++) answerEffectIndexes.Add(at);
                        removedByAnswers.UnionWith(RemovedObjects.Read(cache, mark).Select(item => item.Id));
                    }
                    afterOperation?.Invoke(++operationIndex, operation);
                }
                batch.Complete();
            }
        }
        catch (ArgumentOutOfRangeException failure) when (TagBlocksChangeException.Find(failure, cache, segmentsBefore) is { } blocked)
        {
            throw blocked;
        }

        AffixProcessSemanticValidator.ValidateProposal(cache, proposal.Operations);
        RuleContextSemanticValidator.ValidateProposal(cache, proposal.Operations);
        InflectionRegionSemanticValidator.ValidateProposal(cache, proposal.Operations);
        LexicalFormSemanticValidator.ValidateProposal(cache, proposal.Operations);
        InflFeatsSemanticValidator.ValidateProposal(cache, proposal.Operations);
        AffixProcessSnapshots.AppendGraphEffects(processBefore, cache, effects);
        PhonologicalRuleTextEffects.Append(ruleTextBefore, cache, effects);

        RemovedSegmentEffects.Append(segmentsBefore, cache, effects);
        ParagraphAnnotations.Warn(effects);
        AffixProcessSemanticValidator.AppendUnparsedShapeWarnings(cache, proposal.Operations, effects);
        DerivationalFeedWarnings.Append(cache, proposal.Operations, effects);
        InflectionClassStrandWarnings.Append(cache, proposal.Operations, effects);
        ReparentReachWarnings.Append(cache, proposal.Operations, reachBefore, effects);
        PartOfSpeechMoveWarnings.Append(cache, proposal.Operations, effects);
        SenselessVariantWarnings.Append(cache, proposal.Operations, effects);
        NonFinalTemplateWarnings.Append(cache, proposal.Operations, effects);
        AlphaRuleExpansionWarnings.Append(cache, proposal.Operations, effects);
        AllomorphBlockWarnings.Append(cache, proposal.Operations, effects);
        SameEnvironmentSiblingWarnings.Append(cache, proposal.Operations, effects);
        EnvironmentLetterNotes.Append(cache, proposal.Operations, effects);
        MergeDisjunctiveWarnings.Append(cache, proposal.Operations, baselineParse, formOwnersBefore, effects);
        AdhocProhibitionWarnings.Append(cache, proposal.Operations, baselineParse, effects);
        KeptApartWarnings.Append(effects);
        MsaCategoryChangeWarnings.Append(cache, proposal.Operations, categoryBefore, effects);
        CompoundRuleDeleteWarnings.Append(proposal.Operations, compoundRulesBefore, effects);
        DuplicateFeatureBundleWarnings.Append(cache, proposal.Operations, duplicateBundlesBefore, effects);
        StemInflectionClassFeatureWarnings.Append(cache, proposal.Operations, effects);
        MaxRootsCostWarnings.Append(proposal.Operations, effects);
        TextDeleteWarnings.Append(effects);
        UnattributedImportWarnings.Append(proposal.Operations, effects);

        if (appendUnlistedRemovals)
            RemovedObjects.Append(cache, proposal, removalMark, removedByName, effects);
        ProhibitionMsaCleanup.ValidateSlots(proposal, effects);

        return new Result(effects, touchedTargets, removedByName, removedByAnswers, answerEffectIndexes);
    }
}
