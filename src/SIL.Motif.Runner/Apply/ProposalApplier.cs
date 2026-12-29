using SIL.Motif.Runner.Snapshotting;
using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using ContractIntentDigest = SIL.Motif.Contract.Canonicalization.IntentDigest;

namespace SIL.Motif.Runner.Apply;

/// <summary>
/// Stage D's committing Apply: idempotent, applied-log-writing counterpart to
/// <see cref="SIL.Motif.Runner.DryRun.ProposalDryRunner"/>. Applies every operation, reads back the
/// actual effects, and returns a <see cref="Receipt"/> — emitted only after all operations,
/// read-back, and invariant validation succeed and the unit of work commits; no receipt is emitted
/// for a rolled-back application.
/// </summary>
/// <remarks>
/// Dispatch is by <see cref="OperationHandlerRegistry"/> lookup, matching
/// <see cref="SIL.Motif.Runner.DryRun.ProposalDryRunner"/>. Apply never calls
/// <c>LcmCache.ActionHandlerAccessor.Commit()</c>/saves the project itself — the core does not save
/// projects; that is <see cref="SIL.Motif.Host.LcmUtils.FwDataProjectLoader.Save"/>'s job, run by the
/// host after this method returns.
/// </remarks>
public static class ProposalApplier
{
    /// <summary>Lets a test remove something inside Apply's unit of work that its Dry Run did not list.</summary>
    internal static readonly AsyncLocal<Action<LcmCache>?> BeforeRemovalCheckForTest = new();

    /// <param name="cache">The already-loaded, already-exclusively-writable project (ADR 0017 decision 5).</param>
    /// <param name="proposal">The Proposal to apply.</param>
    /// <param name="anchor">
    /// The <see cref="BoundDryRunAnchor"/> a prior <see cref="SIL.Motif.Runner.DryRun.ProposalDryRunner.Run"/>
    /// call produced against this same baseline (ADR 0017 decision 4). Required: a bare apply with no
    /// bound DryRun is a hard error (<see cref="PreconditionRefusal"/>), and so is one bound to
    /// a different Proposal's content (<see cref="BoundDryRunAnchor.IntentDigest"/> mismatch) — an
    /// anchor authorizes exactly the content its DryRun evaluated, never a substitute with the same
    /// footprint. Apply re-reads the current footprint and hard-stops with a drift diagnostic if it no
    /// longer matches <see cref="BoundDryRunAnchor.FootprintDigest"/>.
    /// </param>
    /// <param name="applierIdentity">
    /// Opaque, host-supplied applier identity: FieldWorks supplies its configured user when it has
    /// one, an agent supplies its own name (for example <c>external-host</c>), and empty is
    /// permitted — the runner is stateless and never infers identity itself. Must not contain
    /// <c>|</c> or a control character, and must be at most
    /// <see cref="AppliedLogFormat.MaxUserLength"/> characters.
    /// </param>
    /// <param name="description">
    /// Free single-line human-facing text for the applied-log entry. May contain <c>|</c>; must not
    /// contain a control character or exceed <see cref="AppliedLogFormat.MaxDescriptionLength"/>
    /// characters.
    /// </param>
    /// <remarks>
    /// The whole Proposal runs inside one outer, undoable unit of work — the only rollback left in
    /// Motif, forced by the rule that one Change Set is one atomic unit of work. A rollback can leave
    /// derived caches stale and nothing here can repair that, so the obligation lands on the caller:
    /// <b>if this throws, discard <paramref name="cache"/> and reload the project from the file that
    /// was saved before the Dry Run</b> — strictly stronger than the rollback, since reload also
    /// discards the non-undoable schema phase (ADR 0017) rollback cannot reach (ADR 0017).
    /// </remarks>
    /// <param name="mode">
    /// <c>person</c> or <c>autonomous</c>, recorded in the applied-log entry and so in the Receipt.
    /// </param>
    /// <param name="dryRunEffects">
    /// The bound Dry Run's effects: what they list as removed may be removed, and an effect-drift message names the
    /// first differing one. Ignored unless they are the effects <paramref name="anchor"/> names.
    /// </param>
    /// <param name="note">
    /// When not <see langword="null"/>, one Notebook record is written in the same unit of work, so it commits
    /// and rolls back with the changes.
    /// </param>
    /// <param name="checkAfterState">
    /// When not <see langword="null"/>, called with the cache once every operation has run and before anything commits; a
    /// <see cref="ProposalRefusalException"/> it throws rolls the unit of work back (#1459: staleness never lands through a Proposal).
    /// </param>
    public static Receipt Apply(
        LcmCache cache,
        Proposal proposal,
        BoundDryRunAnchor anchor,
        string applierIdentity,
        string description,
        string mode,
        ApplyNote? note = null,
        IReadOnlyList<ExpectedEffect>? dryRunEffects = null,
        Action<LcmCache>? checkAfterState = null) =>
        Apply(cache, proposal, anchor, applierIdentity, description, mode, note, null, dryRunEffects, checkAfterState);

    /// <summary>Observes each completed operation inside Apply's unit of work, pinned by <c>FailureAfterEachDispositionWriteRollsBackTheWholeNotebookRevision</c>.</summary>
    internal static Receipt Apply(
        LcmCache cache,
        Proposal proposal,
        BoundDryRunAnchor anchor,
        string applierIdentity,
        string description,
        string mode,
        Action<int, OperationEnvelope>? afterOperation) =>
        Apply(cache, proposal, anchor, applierIdentity, description, mode, null, afterOperation, null, null);

    private static Receipt Apply(
        LcmCache cache,
        Proposal proposal,
        BoundDryRunAnchor anchor,
        string applierIdentity,
        string description,
        string mode,
        ApplyNote? note,
        Action<int, OperationEnvelope>? afterOperation,
        IReadOnlyList<ExpectedEffect>? dryRunEffects,
        Action<LcmCache>? checkAfterState)
    {
        if (cache is null) throw new ArgumentNullException(nameof(cache));
        if (proposal is null) throw new ArgumentNullException(nameof(proposal));
        if (applierIdentity is null) throw new ArgumentNullException(nameof(applierIdentity));
        if (description is null) throw new ArgumentNullException(nameof(description));
        if (mode is null) throw new ArgumentNullException(nameof(mode));
        ProposalOperationSlotValidator.Validate(proposal);
        var operationOrder = OperationExecutionOrder.Sort(proposal.Operations);

        if (anchor is null)
        {
            throw new PreconditionRefusal(
                PreconditionKind.DryRunMissing,
                "Apply requires a prior bound DryRun (docs/adr/0017, decision 4): call " +
                "ProposalDryRunner.Run first and pass its BoundDryRunAnchor here. A bare " +
                "apply with no bound DryRun is a hard error.");
        }

        var proposalGuid = proposal.ProposalId.ToGuid();
        var fullIntentDigest = ContractIntentDigest.Compute(proposal);
        var intentDigestHex = StripSha256Prefix(fullIntentDigest);

        // Idempotence first: reading the applied-log needs no unit of work (docs/adr/0017 decision 3).
        if (FindAlreadyApplied(cache, proposal) is { } alreadyApplied) return alreadyApplied;

        var appliedProposalIds = new HashSet<Guid>(
            ProjectAppliedLog.ReadAll(cache).Select(entry => entry.ProposalId));
        var missingPrerequisites = proposal.Requires
            .Where(required => !appliedProposalIds.Contains(required.ToGuid()))
            .Select(required => required.Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(required => required, StringComparer.Ordinal)
            .ToArray();
        if (missingPrerequisites.Length > 0)
        {
            throw new PreconditionRefusal(
                PreconditionKind.PrerequisiteMissing,
                "Apply refused because the live project's applied history is missing prerequisite " +
                $"Proposal(s): {string.Join(", ", missingPrerequisites)}. This dependency/order " +
                "error cannot be forced; apply every prerequisite first.");
        }

        // One-use authorization (see BoundDryRunAnchor.IntentDigest): reject a substitute Proposal outright.
        if (!string.Equals(anchor.IntentDigest, fullIntentDigest, StringComparison.Ordinal))
        {
            throw new PreconditionRefusal(
                PreconditionKind.AnchorMismatch,
                "This anchor was not bound to the Proposal presented here: its intent digest is " +
                $"{anchor.IntentDigest}, but the supplied Proposal's is {fullIntentDigest}. An anchor " +
                "authorizes apply only for the exact content its DryRun evaluated -- run DryRun again " +
                "against this Proposal and apply with the anchor it produces.");
        }

        if (!string.Equals(anchor.ProjectionVersion, SnapshotFields.ProjectionVersion, StringComparison.Ordinal))
        {
            throw new PreconditionRefusal(
                PreconditionKind.ProjectionVersion,
                $"This Dry Run was recorded with semantic snapshot projection version {anchor.ProjectionVersion}, " +
                $"but this Motif reads version {SnapshotFields.ProjectionVersion}, so its effects cannot be " +
                "compared with the project. Run a fresh Dry Run and apply with the anchor it produces.");
        }

        // Drift check (docs/adr/0017 decision 4): re-read footprint, hard-stop if it no longer matches the anchor.
        var currentFootprintDigest = FootprintProbe.ComputeCurrentFootprintDigest(cache, proposal);
        if (!string.Equals(currentFootprintDigest, anchor.FootprintDigest, StringComparison.Ordinal))
        {
            // Name both sides and where each came from, so a stale scratch copy is distinguishable from real drift.
            throw new PreconditionRefusal(
                PreconditionKind.FootprintDrift,
                "Footprint drift detected: the pre-mutation state of the objects this Proposal touches " +
                "is not what the bound DryRun measured." + Environment.NewLine +
                $"  bound DryRun baseline (measured {anchor.DryRunAtUtc} against a scratch copy of the " +
                $"project file): {anchor.FootprintDigest}" + Environment.NewLine +
                $"  live project now:  {currentFootprintDigest}" + Environment.NewLine +
                "Either something changed the project after the dry run — re-run it and review the new " +
                "effects — or the project was never saved before the dry run copied it, in which case " +
                "the copy was stale and nothing actually drifted. An older Motif may also have made this Dry Run; " +
                "a fresh one settles that too.");
        }

        // Build and validate the entry before opening a unit of work: bad input fails fast, nothing to roll back.
        var logEntry = new AppliedLogEntry(
            proposalGuid,
            AppliedLogFormat.CurrentFormatVersion,
            AppliedLogFormat.FormatTimestamp(DateTime.UtcNow),
            applierIdentity,
            intentDigestHex,
            description,
            mode);
        _ = AppliedLogFormat.Format(logEntry); // throws on invalid input; result discarded here

        var reviewed = dryRunEffects is not null &&
            ExpectedEffectSetDigest.Compute(dryRunEffects) == anchor.EffectDigest ? dryRunEffects : null;
        string removalNote = "";
        var effects = new List<ExpectedEffect>();
        var touchedTargets = new List<CanonicalId>();
        var actionHandler = cache.ServiceLocator.GetInstance<IActionHandler>();

        // One outer unit of work for the whole Proposal; see the remarks above for the failure-recovery contract.
        var removedByAnswers = new HashSet<Guid>();
        try
        {
            using var undoHelper = new UndoableUnitOfWorkHelper(actionHandler, "Motif apply", "Motif apply");
            var removedByName = RemovedObjects.NamedBy(cache, proposal);
            var processBefore = AffixProcessSnapshots.Read(cache);
            var segmentsBefore = RemovedSegmentEffects.Read(cache, proposal);
            var ruleTextBefore = PhonologicalRuleTextEffects.Read(cache);
            var operationIndex = 0;
            var answerEffectIndexes = new HashSet<int>();
            try
            {
                using (DeleteTextHandler.DeletedTogether(cache, proposal.Operations))
                using (var batch = DeferredWrites.Begin(cache))
                {
                    foreach (var operation in operationOrder)
                    {
                        var handler = OperationHandlerRegistry.Resolve(operation.Kind, "Stage D apply");
                        var before = effects.Count;
                        var answer = AnswerOperations.IsAnswer(operation);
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
            ProhibitionMsaCleanup.ValidateSlots(proposal, effects);

            // The host's last look at the after-state; a refusal thrown here rolls the unit of work back.
            checkAfterState?.Invoke(cache);

            BeforeRemovalCheckForTest.Value?.Invoke(cache);
            var removed = RemovedObjects.Read(cache);
            var listed = RemovedObjects.ListedIn(reviewed ?? []);
            var unlisted = RemovedObjects.Unlisted(cache, removed, removedByName, listed);
            if (unlisted.Count > 0) throw new RemovedObjects.Found(unlisted);
            // An object recreated under its own id was removed, so it was not kept.
            var gone = removed.Select(item => item.Id).ToHashSet();
            var kept = listed.Count(id => !gone.Contains(id) && cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
            if (kept > 0) removalNote = $" {kept} object(s) the Dry Run listed as removed were kept.";

            // Compared without Answers, which a Dry Run leaves out; removals were judged above, by inclusion.
            var reviewedEffects = effects.Where((_, at) => !answerEffectIndexes.Contains(at))
                .Concat((reviewed ?? []).Where(effect => effect.Field == RemovedObjectViews.Field)).ToList();
            if (proposal.Operations.Any(operation => operation.Kind is AdhocReferenceOperationKinds.Edit or AdhocReferenceOperationKinds.Delete) &&
                !string.Equals(ExpectedEffectSetDigest.Compute(reviewedEffects), anchor.EffectDigest, StringComparison.Ordinal))
            {
                var difference = dryRunEffects is null
                    ? $"the Dry Run's effects were not supplied to name it; Dry Run effect digest {anchor.EffectDigest}, Apply {ExpectedEffectSetDigest.Compute(reviewedEffects)}"
                    : ExpectedEffectSetDigest.DescribeFirstDifference(dryRunEffects, reviewedEffects) ?? "the effect digests differ but no single effect does";
                throw new PreconditionRefusal(PreconditionKind.EffectDrift,
                    "Apply's effects differ from the reviewed Dry Run (" + difference + "). " +
                    "The Proposal is stale; discard this cache, reload the saved project and review a fresh Dry Run.");
            }

            if (note is not null) ApplyNoteWriter.Write(cache, note, logEntry, description);

            // Exactly one applied-log entry, written inside this same unit of work, so a rollback leaves none.
            ProjectAppliedLog.WriteEntry(cache, logEntry);

            // Success: commit instead of rollback-on-Dispose. Never Save here — that is the host's job after this closes.
            undoHelper.RollBack = false;
        }
        catch (RemovedObjects.Found found)
        {
            // The unit of work has rolled back by now, so the objects can be read and named.
            throw RemovedObjects.Refusal(cache, found.Unlisted, removedByAnswers);
        }

        var effectDigest = ExpectedEffectSetDigest.Compute(effects);
        var baselineNote = touchedTargets.Count == 0
            ? "Empty footprint: no operations resolved a target."
            : $"Footprint-scoped baseline read back from LibLCM immediately before commit " +
              $"({touchedTargets.Count} target object(s)).";
        var resultNote =
            $"Applied {proposal.Operations.Count} operation(s) and committed; wrote one applied-log " +
            $"entry ({logEntry.TimestampUtc}, {mode}, user '{applierIdentity}')." + removalNote;

        return new Receipt(
            proposal.ProposalId,
            fullIntentDigest,
            AlreadyApplied: false,
            baselineNote,
            resultNote,
            effects,
            effectDigest,
            logEntry);
    }

    /// <summary>
    /// Reads the project's applied log for <paramref name="proposal"/> and returns the already-applied Receipt when
    /// the log holds an entry whose intent digest matches the Proposal's content; <see langword="null"/> when it holds none.
    /// Mutates nothing and needs no Dry Run.
    /// </summary>
    /// <exception cref="AppliedContentMismatchException">The log holds an entry for different content.</exception>
    public static Receipt? FindAlreadyApplied(LcmCache cache, Proposal proposal)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(proposal);
        var fullIntentDigest = ContractIntentDigest.Compute(proposal);
        if (!ProjectAppliedLog.TryFindByProposalId(cache, proposal.ProposalId.ToGuid(), out var existingEntry))
            return null;
        if (!string.Equals(existingEntry!.IntentDigest, StripSha256Prefix(fullIntentDigest), StringComparison.Ordinal))
            throw new AppliedContentMismatchException(
                $"Proposal {proposal.ProposalId.Value} was applied with different content. " +
                "Create a new Proposal for the amended intent.");
        return BuildAlreadyAppliedReceipt(proposal, fullIntentDigest, existingEntry);
    }

    private static Receipt BuildAlreadyAppliedReceipt(
        Proposal proposal, string fullIntentDigest, AppliedLogEntry existingEntry)
    {
        return new Receipt(
            proposal.ProposalId,
            fullIntentDigest,
            AlreadyApplied: true,
            BaselineNote: "No baseline read: the idempotence check short-circuited before any unit of " +
                          "work opened.",
            ResultNote: $"Already applied at {existingEntry.TimestampUtc} by '{existingEntry.User}'; " +
                        "no mutation performed (idempotent).",
            ActualEffects: Array.Empty<ExpectedEffect>(),
            EffectDigest: ExpectedEffectSetDigest.Compute(Array.Empty<ExpectedEffect>()),
            AppliedLogEntry: existingEntry);
    }

    private const string Sha256Prefix = "sha256:";

    private static string StripSha256Prefix(string digest) =>
        digest.StartsWith(Sha256Prefix, StringComparison.Ordinal)
            ? digest.Substring(Sha256Prefix.Length)
            : digest;
}
