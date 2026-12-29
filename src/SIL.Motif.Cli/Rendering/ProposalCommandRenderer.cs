using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using ProjectionText = SIL.Motif.Projection.Rendering.ProjectionTextRenderer;

namespace SIL.Motif.Cli.Rendering;

/// <summary>
/// Turns a Proposal command's typed <see cref="CommandOutcome{T}"/> into the same human text and
/// <c>--json</c> shape the pre-typed handlers used to render themselves. A <see cref="Refusal"/>
/// becomes a <see cref="FailureEnvelope"/> only here — a command handler never constructs one.
/// </summary>
public static class ProposalCommandRenderer
{
    public static CommandResult Render<T>(CommandOutcome<T> outcome, bool asJson, bool includeEffects = false)
        where T : class =>
        outcome.Succeeded
            ? RenderSuccess(outcome.Value!, asJson, includeEffects)
            : RenderRefusal(outcome.Refusal!, asJson);

    private static CommandResult RenderSuccess<T>(T value, bool asJson, bool includeEffects) where T : class
    {
        if (!asJson && value is ComposedBatchResponse batch) value = (T)(object)batch.Bounded();
        // An --out receipt is JSON in both modes, and the intents with no file print as the file they would fill.
        if (value is ProposalDetailProjection { Out: not null }) asJson = true;
        if (asJson)
            return new CommandResult(0, ProjectionJson.Serialize(value) + Environment.NewLine);

        var text = value switch
        {
            ProposalDetailProjection { Intents: { } intents } => intents.GetRawText() + Environment.NewLine,
            ProjectSummaryProjection p => ProjectionText.Render(p),
            ProposalListProjection p => ProjectionText.Render(p),
            ProposalDetailProjection p => ProjectionText.Render(p),
            PendingChangesSnapshot p => RenderPendingChanges(p),
            ApplyProjection p => ProjectionText.Render(p, includeEffects),
            ApplyPendingResult { Receipt: { } receipt } => ProjectionText.Render(receipt, includeEffects),
            ApplyPendingResult => "Nothing to apply." + Environment.NewLine,
            AppliedLogProjection p => ProjectionText.Render(p),
            DecisionEvidenceShowResponse r => RenderEvidenceShow(r),
            DecisionEvidenceListResponse r => RenderEvidenceList(r),
            DecisionEvidenceExportSummary r => RenderEvidenceExport(r),
            TrialReportRowsSummary r => $"Wrote {r.Rows} row(s) ({r.RetirementRows} retirement, {r.Rows - r.RetirementRows - r.WitnessRows - r.StoppedRows} loss, {r.StoppedRows} stopped, {r.WitnessRows} witness; {r.Bytes} bytes, sha256 {r.Sha256}) to {r.Path}; attestation {(!r.HasAttestation ? "absent" : r.Complete ? "complete" : "incomplete: " + string.Join(", ", r.Limitations))}.{Environment.NewLine}",
            DraftCreatedResponse r => RenderDraftCreated(r),
            SetGlossAddedResponse r => RenderSetGlossAdded(r),
            DeleteLexemeFormAddedResponse r => RenderDeleteLexemeFormAdded(r),
            ComposedOperationsResponse r => RenderComposedOperations(r),
            ComposedBatchResponse r => RenderComposedBatch(r),
            PromoteGlossAddedResponse r => RenderPromoteGlossAdded(r),
            DraftFieldChangedResponse r => $"Set {r.Field} on draft '{r.DraftName}'.{Environment.NewLine}",
            ProposalTextChangedResponse r => RenderTextChanged(r),
            ProposalTextCheckResponse r => RenderTextCheck(r),
            ProposalCommentChangedResponse r => RenderCommentChanged(r),
            ProposalPictureChangedResponse r => RenderPictureChanged(r),
            ProposalPicturesResponse r => RenderPictures(r),
            ProposalFinalizedResponse r => RenderProposalFinalized(r),
            DraftDiscardedResponse r => RenderDraftDiscarded(r),
            ReopenedResponse r => RenderReopened(r),
            OperationsRemovedResponse r => RenderOperationsRemoved(r),
            ProposalStatusChangedResponse r => RenderStatusChanged(r),
            _ => throw new NotSupportedException($"No text rendering registered for '{typeof(T)}'."),
        };
        return new CommandResult(0, text);
    }

    private static string RenderEvidenceShow(DecisionEvidenceShowResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{Math.Max(response.Total, response.Records.Count)} source-validated record(s) for {response.Subject} (not a person's decision).");
        foreach (var row in response.Records) AppendEvidenceRow(text, row);
        if (response.NextCursor is { } next) text.AppendLine($"More: --cursor {next}");
        return text.ToString();
    }

    private static string RenderEvidenceList(DecisionEvidenceListResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{response.Total} source-validated record(s) in {response.AppliedProposals} Applied Proposal(s):");
        foreach (var (tier, count) in response.TierCounts) text.AppendLine($"  {tier}: {count}");
        text.AppendLine($"Showing {response.Rows.Count} of {response.Total}.");
        foreach (var row in response.Rows) AppendEvidenceRow(text, row);
        if (response.NextCursor is { } next) text.AppendLine($"More: --cursor {next}");
        return text.ToString();
    }

    private static string RenderEvidenceExport(DecisionEvidenceExportSummary response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Wrote {response.Total} source-validated record(s) to {response.Path}.");
        foreach (var (tier, count) in response.TierCounts) text.AppendLine($"  {tier}: {count}");
        return text.ToString();
    }

    private static void AppendEvidenceRow(StringBuilder text, DecisionEvidenceRow row)
    {
        text.AppendLine($"  {row.Subject}  [{row.Tier}] source-validated, not a person  (proposal {row.ProposalId}, {row.OperationId})");
        if (row.Agent is { } agent)
            text.AppendLine($"    decided by: {agent.Name} (version {agent.Version}, not a person) {agent.Opinion}");
        foreach (var source in row.Sources)
            text.AppendLine($"    {source.Kind}: {source.Source}{(source.Locator is null ? "" : ", " + source.Locator)}");
        foreach (var (name, value) in row.Detail) text.AppendLine($"    {name}: {value}");
        if (row.StagedBy is not null) text.AppendLine($"    staged by: {row.StagedBy}");
    }

    private static string RenderPendingChanges(PendingChangesSnapshot snapshot)
    {
        var text = $"Draft '{snapshot.DraftId ?? "none"}' has {snapshot.Changes.Count} pending change(s) " +
            $"at revision {snapshot.Revision}.{Environment.NewLine}";
        if (snapshot.ReplacedChangeId is { } replaced)
            text += $"Replaced pending change {replaced}.{Environment.NewLine}";
        if (snapshot.CancelledChangeId is { } cancelled)
            text += $"Cancelled pending change {cancelled}.{Environment.NewLine}";
        if (snapshot.RemovedUnknownAuthorChangeIds is { Count: > 0 } unknownAuthor)
            text += $"Removed unknown-author change(s) under [agents] may-remove-unknown-author: {string.Join(", ", unknownAuthor)}.{Environment.NewLine}";
        if (snapshot.SkippedWord is { } skipped)
            text += $"Skipped {skipped}: an explicit choice is already pending for this word.{Environment.NewLine}";
        return text;
    }

    private static CommandResult RenderRefusal(Refusal refusal, bool asJson)
    {
        if (asJson)
        {
            var envelope = CliNext.Envelope(
                refusal.Reason, RefusalText.Bound(refusal.Message), refusal.Facts.Count > 0 ? RefusalText.Bound(refusal.Facts) : null,
                refusal.Code, refusal.ParserDiagnostic, refusal.Facts.GetValueOrDefault("jobId"));
            return new CommandResult(
                FailureEnvelope.ExitCodeFor(refusal.Reason),
                ProjectionJson.Serialize(envelope) + Environment.NewLine, refusal.Reason);
        }

        return new CommandResult(
            FailureEnvelope.ExitCodeFor(refusal.Reason), "error: " + RefusalText.ForTerminal(refusal.Message, refusal.Code) + Environment.NewLine,
            refusal.Reason);
    }

    private static string RenderDraftCreated(DraftCreatedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Before composing rules, read: motif help guide:encoding/workflow --full");
        sb.AppendLine($"Created draft '{r.DraftName}'.");
        sb.AppendLine($"  proposalId: {r.ProposalId}");
        if (r.Label is not null) sb.AppendLine($"  label:       {r.Label}");
        return sb.ToString();
    }

    private static string RenderSetGlossAdded(SetGlossAddedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            $"Added operation '{r.OperationId}' ({LexicalSenseOperationKinds.SetGloss}) to draft '{r.DraftName}'.");
        sb.AppendLine($"  target: {r.Target}");
        sb.AppendLine($"  after:  ws={r.Ws} text=\"{r.Text}\"");
        if (r.DependsOn.Count > 0) sb.AppendLine($"  dependsOn: {string.Join(", ", r.DependsOn)}");
        sb.AppendLine($"Draft now has {r.OperationCount} operation(s).");
        return sb.ToString();
    }

    private static string RenderDeleteLexemeFormAdded(DeleteLexemeFormAddedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            $"Added operation '{r.OperationId}' ({LexEntryLexemeFormOperationKinds.DeleteLexemeForm}) to draft " +
            $"'{r.DraftName}'.");
        sb.AppendLine($"  target: {r.Target}");
        sb.AppendLine($"Draft now has {r.OperationCount} operation(s).");
        return sb.ToString();
    }

    private static string RenderComposedBatch(ComposedBatchResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.Validated == true
            ? $"Validated {r.IntentTotal ?? r.Intents.Count} intent(s) against draft '{r.DraftName}': every one composes, " +
              $"{r.OperationsAdded ?? r.Intents.Sum(intent => intent.Operations.Count)} operation(s) would be added; nothing was saved."
            : $"Composed {r.IntentTotal ?? r.Intents.Count} intent(s) against draft '{r.DraftName}': " +
              $"{r.OperationsAdded ?? r.Intents.Sum(intent => intent.Operations.Count)} operation(s) added.");
        foreach (var intent in r.Intents)
        {
            sb.AppendLine($"  [{intent.Index}] {intent.Verb}: {intent.OperationTotal ?? intent.Operations.Count} operation(s)");
            foreach (var op in intent.Operations)
                sb.AppendLine(op.EntityId is { } created
                    ? $"    {op.OperationId}  ({op.Kind}) creates {created}"
                    : $"    {op.OperationId}  ({op.Kind})");
        }
        if (r.NextStep is { } nextStep) sb.AppendLine(nextStep);
        foreach (var advisory in r.Advisories ?? [])
            sb.AppendLine($"Advisory {advisory.Code} (intents {string.Join(", ", advisory.Intents)}): {advisory.Message}");
        sb.AppendLine(r.Validated == true
            ? $"A real run would leave the Draft with {r.OperationCount} operation(s)."
            : $"Draft now has {r.OperationCount} operation(s).");
        return sb.ToString();
    }

    private static string RenderComposedOperations(ComposedOperationsResponse r)
    {
        if (r.Outcome == "already-recorded")
            return $"This decision is already recorded; nothing was staged in draft '{r.DraftName}'.{Environment.NewLine}";
        var sb = new StringBuilder();
        sb.AppendLine(
            $"Composed '{r.ComposerName}' against draft '{r.DraftName}': {r.OperationTotal ?? r.Operations.Count} operation(s) added." +
            (r.OperationTotal is not null ? $" The first {r.Operations.Count} are listed." : ""));
        foreach (var op in r.Operations)
            sb.AppendLine(op.EntityId is { Length: > 0 } created
                ? $"  {op.OperationId}  ({op.Kind}) creates {created}"
                : $"  {op.OperationId}  ({op.Kind})");
        if (r.ReplacedOperations is { Count: > 0 } replaced)
            sb.AppendLine($"Replaced {replaced.Count} previous Draft operation(s): " +
                string.Join(", ", replaced.Select(op => op.OperationId)) + ".");
        if (r.RelatedObjects is { Count: > 0 } related)
        {
            foreach (var direction in related.Where(item => item.Kind == DerivationDirection.Kind))
                sb.AppendLine($"Derivation: {direction.Name}");
            foreach (var normalized in related.Where(item => item.Kind == EditTextNotesComposer.NormalizedKind))
                sb.AppendLine(normalized.Name);
            var grows = related.Where(item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind).ToArray();
            if (grows.Length > 0) sb.AppendLine("Warning: these natural classes now list phonemes that other natural classes also list:");
            foreach (var item in grows)
                sb.AppendLine($"  {item.Name} ({item.Id}): {string.Join("; ", item.Where ?? [])}");
            var matchesEverywhere = related.Where(item => item.Kind == DetachEnvironmentComposer.MatchesEverywhereKind).ToArray();
            if (matchesEverywhere.Length > 0) sb.AppendLine("Warning: these allomorphs are left with no environment and match everywhere:");
            foreach (var item in matchesEverywhere)
                sb.AppendLine($"  {item.Name} ({item.Id})");
            var others = related.Where(item => item.Kind != DerivationDirection.Kind && item.Kind != EditTextNotesComposer.NormalizedKind &&
                item.Kind != NaturalClassMembershipChanges.ClassGrowsKind && item.Kind != DetachEnvironmentComposer.MatchesEverywhereKind).ToArray();
            if (others.Length > 0) sb.AppendLine("The changed slot is used by:");
            foreach (var item in others)
            {
                sb.AppendLine($"  {item.Kind}: {item.Name} ({item.Id})");
                if (item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind)
                    foreach (var line in item.Where ?? []) sb.AppendLine($"    {line}");
            }
        }
        if (r.NewlyMetRules is { Count: > 0 } newlyMet)
        {
            sb.AppendLine("Rules the merged phoneme newly meets (the source phoneme never met them):");
            foreach (var rule in newlyMet)
                sb.AppendLine($"  {rule.RuleName} ({rule.RuleId}): {string.Join("; ", rule.Where)}");
        }
        if (r.UncheckedRules is { Count: > 0 } unchecked_)
        {
            sb.AppendLine("Rules not checked (feature-based classes; see #649):");
            foreach (var rule in unchecked_)
                sb.AppendLine($"  {rule.RuleName} ({rule.RuleId}): {rule.Reason}");
        }
        foreach (var advisory in r.Advisories ?? [])
            sb.AppendLine($"Advisory {advisory.Code}: {advisory.Message}");
        sb.AppendLine($"Draft now has {r.OperationCount} operation(s).");
        return sb.ToString();
    }

    private static string RenderPromoteGlossAdded(PromoteGlossAddedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            $"Added operation '{r.OperationId}' ({LexicalSenseOperationKinds.SetGloss}) to draft '{r.DraftName}', " +
            $"promoted from corpus '{r.CorpusId}'.");
        sb.AppendLine($"  target: {r.Target}");
        sb.AppendLine($"  after:  ws={r.Ws} text=\"{r.Text}\"");
        if (r.Licence is not null) sb.AppendLine($"  licence: {r.Licence}");
        sb.AppendLine($"Draft now has {r.OperationCount} operation(s).");
        return sb.ToString();
    }

    internal static string RenderStatusChanged(ProposalStatusChangedResponse response)
    {
        var text = $"Proposal {response.ProposalId} is now '{response.Status}'.{Environment.NewLine}";
        if (response.CancelledJobIds is { Count: > 0 } cancelled)
            text += $"Cancelled its queued job(s): {string.Join(", ", cancelled)}.{Environment.NewLine}";
        if (response.CancelRequestedJobIds is { Count: > 0 } requested)
            text += $"Asked its running job(s) to stop: {string.Join(", ", requested)}; " +
                $"they end cancelled once the runner acts.{Environment.NewLine}";
        if (response.CancelFailedJobIds is { Count: > 0 } failed)
            text += $"Could not cancel its job(s): {string.Join(", ", failed)}. " +
                $"Run `motif jobs cancel <jobId>`.{Environment.NewLine}";
        if (response.CancelWarning is { } warning)
            text += $"warning: {warning}{Environment.NewLine}";
        return text;
    }

    internal static string RenderTextChanged(ProposalTextChangedResponse response)
    {
        var text = $"Wrote the {response.Field} on Proposal {response.ProposalId}.{Environment.NewLine}" +
            Findings(response.Findings, "It cannot be finalized until these are fixed:");
        return response.CommentsChanged ? text + CommentsNewer : text;
    }

    internal static string RenderTextCheck(ProposalTextCheckResponse response)
    {
        var sb = new StringBuilder(response.Normalized
            ? "Rationale is clean (would be normalized when saved, e.g. blank lines before lists or escaped <)."
            : "Rationale is clean.").Append(Environment.NewLine);
        foreach (var warning in response.Warnings)
            sb.Append("warning: ").Append(warning).Append(Environment.NewLine);
        return sb.ToString();
    }

    internal static string RenderCommentChanged(ProposalCommentChangedResponse response)
    {
        var text = $"Comment {response.CommentId} {response.Change} on Proposal {response.ProposalId}.{Environment.NewLine}" +
            Findings(response.Findings, "A reader would see these as wrong:");
        return response.CommentsChanged ? text + CommentsNewer : text;
    }

    private static string Findings(IReadOnlyList<TextFinding> findings, string lead)
    {
        if (findings.Count == 0) return "";
        var sb = new StringBuilder(lead).Append(Environment.NewLine);
        foreach (var finding in findings)
            sb.Append(CultureInfo.InvariantCulture, $"  {finding.Line}:{finding.Column} {finding.Id} {finding.Message}")
                .Append(Environment.NewLine);
        return sb.ToString();
    }

    internal static string RenderPictureChanged(ProposalPictureChangedResponse response) =>
        $"Picture {response.PictureId} {response.Change} on Proposal {response.ProposalId}.{Environment.NewLine}";

    internal static string RenderPictures(ProposalPicturesResponse response)
    {
        if (response.Pictures.Count == 0)
            return $"Proposal {response.ProposalId} has no pictures.{Environment.NewLine}";
        var sb = new StringBuilder($"Pictures on Proposal {response.ProposalId}:{Environment.NewLine}");
        foreach (var p in response.Pictures)
            sb.AppendLine($"  {p.PictureId}  {p.MediaType}  {p.Width}x{p.Height}  {p.ByteCount} bytes" +
                (p.CommentId is { } c ? $"  on Comment {c}" : "") +
                (p.Caption is { } caption ? $"  \"{caption}\"" : ""));
        return sb.ToString();
    }

    private static readonly string CommentsNewer =
        "A person's Comment is newer than the Rationale; read it with `show`." + Environment.NewLine;

    private static string RenderProposalFinalized(ProposalFinalizedResponse r)
    {
        var sb = new StringBuilder();
        if (r.IsAmend)
        {
            sb.AppendLine($"Amended draft '{r.DraftName}' -> Proposal {r.ProposalId} (status: proposed).");
            sb.AppendLine("  (id unchanged; intentDigest moved to a new revision; prior revision retained)");
        }
        else
        {
            sb.AppendLine($"Finalized draft '{r.DraftName}' -> Proposal {r.ProposalId} (status: proposed).");
        }
        sb.AppendLine($"  operations:   {r.OperationCount}");
        sb.AppendLine($"  intentDigest: {r.IntentDigest}");
        if (r.TrackedBy is not null)
            sb.AppendLine($"  tracked by:   {r.TrackedBy}{(r.ItemFiled ? " (filed at finalize)" : "")}");
        if (r.TrackingProblem is not null)
            sb.AppendLine($"  not tracked:  {r.TrackingProblem}");
        return sb.ToString();
    }

    private static string RenderDraftDiscarded(DraftDiscardedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Discarded draft '{r.DraftName}'.");
        if (r.WasReopened)
        {
            sb.AppendLine(
                "  (it was reopened from a finalized Proposal, which remains at its prior committed revision)");
        }
        else
        {
            sb.AppendLine("  (its Rationale, Comments, pictures, Trial jobs and their evidence were deleted with it)");
        }
        return sb.ToString();
    }

    internal static string RenderReopened(ReopenedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Reopened Proposal {r.ProposalId} for editing as draft '{r.DraftName}'.");
        if (r.CurrentIntentDigest is not null) sb.AppendLine($"  currentIntentDigest: {r.CurrentIntentDigest}");
        sb.AppendLine($"  operations:          {r.OperationCount}");
        sb.AppendLine(
            "Finalizing this draft will amend the Proposal: same id, new intentDigest, status reset to proposed.");
        return sb.ToString();
    }

    private static string RenderOperationsRemoved(OperationsRemovedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Removed {DescribeOperationIds(r.RemovedOperationIds)} from draft '{r.DraftName}'.");
        if (r.ForcedDependents.Count > 0)
        {
            sb.AppendLine($"  --force also removed {r.ForcedDependents.Count} dependent operation(s) named above:");
            foreach (var dependent in r.ForcedDependents)
                sb.AppendLine($"  - {dependent.OperationId} ({dependent.Kind})");
        }
        sb.AppendLine($"Draft now has {r.OperationCount} operation(s).");
        sb.AppendLine(
            "Run 'finalize' to commit this as a new revision (an amend, clearing any bound-DryRun " +
            "anchor, if this draft came from 'reopen').");
        return sb.ToString();
    }

    private static string DescribeOperationIds(IReadOnlyList<string> ids) =>
        ids.Count == 1 ? $"operation '{ids[0]}'" : $"operations {string.Join(", ", ids.Select(i => $"'{i}'"))}";
}
