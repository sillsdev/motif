using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.Rendering;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Human text renderers for Proposal, Draft, Compose, Apply, and decision-evidence responses.</summary>
internal static class ProposalTextRenderer
{
    internal static string RenderEvidenceShow(DecisionEvidenceShowResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{Math.Max(response.Total, response.Records.Count)} source-validated record(s) for {response.Subject} (not a person's decision).");
        foreach (var row in response.Records) AppendEvidenceRow(text, row);
        if (response.NextCursor is { } next) text.AppendLine($"More: --cursor {next}");
        return text.ToString();
    }

    internal static string RenderEvidenceList(DecisionEvidenceListResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{response.Total} source-validated record(s) in {response.AppliedProposals} Applied Proposal(s):");
        foreach (var (tier, count) in response.TierCounts) text.AppendLine($"  {tier}: {count}");
        text.AppendLine($"Showing {response.Rows.Count} of {response.Total}.");
        foreach (var row in response.Rows) AppendEvidenceRow(text, row);
        if (response.NextCursor is { } next) text.AppendLine($"More: --cursor {next}");
        return text.ToString();
    }

    internal static string RenderEvidenceExport(DecisionEvidenceExportSummary response)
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

    internal static string RenderPendingChanges(PendingChangesSnapshot snapshot)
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

    internal static string RenderDraftCreated(DraftCreatedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Before composing rules, read: motif help guide:encoding/workflow --full");
        sb.AppendLine($"Created draft '{r.DraftName}'.");
        sb.AppendLine($"  proposalId: {r.ProposalId}");
        if (r.Label is not null) sb.AppendLine($"  label:       {r.Label}");
        return sb.ToString();
    }

    internal static string RenderSetGlossAdded(SetGlossAddedResponse r)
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

    internal static string RenderDeleteLexemeFormAdded(DeleteLexemeFormAddedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            $"Added operation '{r.OperationId}' ({LexEntryLexemeFormOperationKinds.DeleteLexemeForm}) to draft " +
            $"'{r.DraftName}'.");
        sb.AppendLine($"  target: {r.Target}");
        sb.AppendLine($"Draft now has {r.OperationCount} operation(s).");
        return sb.ToString();
    }

    internal static string RenderComposedBatch(ComposedBatchResponse r)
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

    internal static string RenderComposedOperations(ComposedOperationsResponse r)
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

    internal static string RenderPromoteGlossAdded(PromoteGlossAddedResponse r)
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

    internal static string RenderProposalFinalized(ProposalFinalizedResponse r)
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
        foreach (var warning in r.Warnings ?? [])
            sb.AppendLine($"  warning:      {warning}");
        return sb.ToString();
    }

    internal static string RenderDraftDiscarded(DraftDiscardedResponse r)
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

    internal static string RenderOperationsRemoved(OperationsRemovedResponse r)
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

    internal static string RenderDecisionEvidenceExportPage(DecisionEvidenceExportResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Decision evidence page: {response.Rows.Count:N0} record(s)." +
            (response.NextCursor is null ? " This is the last page." : " More records are available."));
        foreach (var row in response.Rows)
            text.AppendLine($"  Proposal {row.ProposalId}, {row.Kind} on {row.Subject} ({row.Tier}).");
        return text.ToString();
    }

    internal static string RenderProposalDeleted(ProposalDeletedResponse response) =>
        $"Deleted Proposal {response.ProposalId} and {response.TrialsDeleted:N0} Trial(s).{Environment.NewLine}";

    internal static string RenderProposalReview(ProposalReviewResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Proposal {response.ProposalId}" +
            (response.Label is null ? string.Empty : $" — {response.Label}") +
            $": {response.Entries.Count:N0} change(s), " +
            $"{response.LookedAtCount:N0} marked looked at.");
        if (response.SavedProjectNotice is not null) text.AppendLine($"# warning: {response.SavedProjectNotice}");
        foreach (var entry in response.Entries.Take(CliTextFormatting.TextListLimit))
        {
            text.AppendLine($"  {entry.Ordinal + 1}. {entry.Title} ({entry.EntryKey})");
            CliTextFormatting.RenderLimitedValues(text, "    operations", entry.OperationIds, id => id);
            if (entry.DependsOnEntries.Count > 0) CliTextFormatting.RenderLimitedValues(text, "    depends on", entry.DependsOnEntries, id => id);
            if (entry.Citations.Count > 0) CliTextFormatting.RenderLimitedValues(text, "    cites", entry.Citations,
                citation => citation.Locator is null ? citation.Source : $"{citation.Source}, {citation.Locator}");
            text.AppendLine($"    lookedAt: {entry.LookedAt.ToString().ToLowerInvariant()}");
            switch (entry)
            {
                case WordChangeEntry word:
                    RenderWordChangeEntry(text, word);
                    break;
                case GrammarChangeEntry grammar:
                    RenderGrammarChangeEntry(text, grammar);
                    break;
            }
        }
        CliTextFormatting.AppendTextListOverflow(text, response.Entries.Count, CliTextFormatting.TextListLimit);
        if (response.Trial is not null)
            text.AppendLine($"Latest Trial: {response.Trial.Status}, made by {response.Trial.Build?.Describe() ?? "an unrecorded build"}.");
        if (response.GateNote is { } gateNote) text.AppendLine(gateNote);
        if (response.Readiness is { } readiness)
        {
            text.AppendLine($"Apply readiness: {(readiness.IsReady ? "ready" : "not ready")}." +
                (readiness.CorrectnessAssessmentExempt
                    ? " Correctness Assessment is exempt: " + readiness.CorrectnessAssessmentExemptionReason
                    : readiness.CorrectnessAssessmentRequired ? " Correctness Assessment is required." : string.Empty));
            foreach (var reason in readiness.Reasons.Take(CliTextFormatting.TextListLimit)) text.AppendLine("  " + reason);
            CliTextFormatting.AppendTextListOverflow(text, readiness.Reasons.Count, CliTextFormatting.TextListLimit);
        }
        foreach (var fit in response.Fits.Take(CliTextFormatting.TextListLimit))
        {
            text.AppendLine($"Change {fit.ChangeId}: {fit.Status}.");
            foreach (var reason in fit.Reasons.Take(CliTextFormatting.TextListLimit)) text.AppendLine("  " + reason);
            CliTextFormatting.AppendTextListOverflow(text, fit.Reasons.Count, CliTextFormatting.TextListLimit);
        }
        CliTextFormatting.AppendTextListOverflow(text, response.Fits.Count, CliTextFormatting.TextListLimit);
        return text.ToString();
    }

    private static void RenderWordChangeEntry(StringBuilder text, WordChangeEntry entry)
    {
        var change = entry.Change;
        text.AppendLine($"    Change: {change.Kind} for {change.Word} ({change.WordformId}).");
        if (change.DisplayReading is not null) text.AppendLine("    Display reading: " + change.DisplayReading);
        if (change.AssessmentId is not null) text.AppendLine("    Assessment: " + change.AssessmentId);
        if (change.StoredAnalysisId is not null) text.AppendLine("    Stored analysis: " + change.StoredAnalysisId);
        if (change.ReadingIndex is { } index) text.AppendLine($"    Reading index: {index:N0}");
        if (change.OriginPage is not null) text.AppendLine("    Origin page: " + change.OriginPage);
        foreach (var analysis in change.Analyses.Take(CliTextFormatting.TextListLimit))
        {
            text.AppendLine($"    Existing analysis ({analysis.Opinion}; touched {analysis.Touched.ToString().ToLowerInvariant()}; " +
                $"stored {analysis.Stored.ToString().ToLowerInvariant()}):");
            RenderParserReading(text, "      ", analysis.Reading);
        }
        CliTextFormatting.AppendTextListOverflow(text, change.Analyses.Count, CliTextFormatting.TextListLimit);
        RenderPairedReading(text, "    Reading", entry.Reading);
        if (entry.Fit is { } fit) RenderReviewFit(text, fit);
    }

    private static void RenderPairedReading(StringBuilder text, string label, Paired<ParserReading?> reading)
    {
        if (reading.HasBefore && reading.Before is { } before)
        {
            text.AppendLine(label + " before:");
            RenderParserReading(text, "  ", before);
        }
        if (reading.HasAfter && reading.After is { } after)
        {
            text.AppendLine(label + " with Proposal:");
            RenderParserReading(text, "  ", after);
        }
        if (reading.AfterRefusal is { } refusal) text.AppendLine(label + " with Proposal unavailable: " + refusal.Message);
        if (!reading.HasBefore && !reading.HasAfter && reading.AfterRefusal is null)
            text.AppendLine(label + ": unavailable.");
    }

    private static void RenderParserReading(StringBuilder text, string indent, ParserReading reading)
    {
        if (reading.StoredAnalysisId is not null) text.AppendLine(indent + "Stored analysis: " + reading.StoredAnalysisId);
        if (reading.StoredAnalysisOpinion is not null) text.AppendLine(indent + "Stored opinion: " + reading.StoredAnalysisOpinion);
        if (reading.SplitOfListedEntry is not null) text.AppendLine(indent + CliTextFormatting.SplitsListedEntry);
        var lists = ShownMorphs.Of(reading.Morphs, reading.Occurrences);
        for (var at = 0; at < lists.Count; at++)
        {
            if (lists.Count > 1) text.AppendLine(indent + "Pattern " + (at + 1) + ":");
            RenderParserMorphs(text, indent, lists[at]);
        }
    }

    private static void RenderParserMorphs(StringBuilder text, string indent, IReadOnlyList<ParserReadingMorph> morphs)
    {
        foreach (var morph in morphs.Take(CliTextFormatting.TextListLimit))
        {
            text.Append(indent).Append("Morph: ").Append(morph.Form);
            if (morph.FormWritingSystem is not null) text.Append(" (").Append(morph.FormWritingSystem).Append(')');
            text.Append(" — ").Append(morph.Gloss).Append(" [").Append(morph.Category).Append(']');
            if (morph.InflectionType is not null) text.Append("; inflection ").Append(morph.InflectionType);
            if (morph.Guessed) text.Append("; guessed");
            if (morph.Entry is not null) text.Append("; entry ").Append(morph.Entry);
            text.AppendLine();
        }
        CliTextFormatting.AppendTextListOverflow(text, morphs.Count, CliTextFormatting.TextListLimit);
    }

    private static void RenderReviewFit(StringBuilder text, ChangeFit fit)
    {
        text.AppendLine($"    Fit: {fit.Status}.");
        foreach (var reason in fit.Reasons.Take(CliTextFormatting.TextListLimit)) text.AppendLine("      " + reason);
        CliTextFormatting.AppendTextListOverflow(text, fit.Reasons.Count, CliTextFormatting.TextListLimit);
        if (fit.Uncertainty is { } uncertainty)
            text.AppendLine("    Fit uncertainty: " + uncertainty.Reason);
    }

    private static void RenderGrammarChangeEntry(StringBuilder text, GrammarChangeEntry entry)
    {
        text.AppendLine("    Composer: " + entry.Composer);
        text.AppendLine("    Summary: " + entry.Summary);
        foreach (var effect in entry.Effects.Take(CliTextFormatting.TextListLimit)) CliTextFormatting.RenderEffectView(text, "    Effect", effect);
        CliTextFormatting.AppendTextListOverflow(text, entry.Effects.Count, CliTextFormatting.TextListLimit);
        foreach (var reading in entry.AffectedReadings.Take(CliTextFormatting.TextListLimit)) RenderAffectedReading(text, reading);
        CliTextFormatting.AppendTextListOverflow(text, entry.AffectedReadings.Count, CliTextFormatting.TextListLimit);
        foreach (var part in entry.Parts.Take(CliTextFormatting.TextListLimit)) RenderReviewPart(text, part);
        CliTextFormatting.AppendTextListOverflow(text, entry.Parts.Count, CliTextFormatting.TextListLimit);
    }

    private static void RenderAffectedReading(StringBuilder text, RetirementAffectedReading reading)
    {
        text.AppendLine($"    Affected reading {reading.CaseId} for {reading.Word} ({reading.WordformId ?? "no wordform id"}): " +
            $"{reading.SurfaceBefore} → {reading.SurfaceAfter ?? "(none)"}; {reading.Opinion}; {reading.VerificationStatus}.");
        text.AppendLine($"      Rule attribution: {reading.RuleAttributionStatus}" +
            (reading.RuleId is null ? "." : $" ({reading.RuleId})."));
        if (reading.AttributionDetail is not null) text.AppendLine("      Attribution detail: " + reading.AttributionDetail);
    }

    private static void RenderReviewPart(StringBuilder text, RetirementReviewPart part)
    {
        text.AppendLine($"    Part {part.Title} ({part.Id}):");
        CliTextFormatting.RenderLimitedValues(text, "      operations", part.OperationIds, id => id);
        foreach (var effect in part.Effects.Take(CliTextFormatting.TextListLimit)) CliTextFormatting.RenderEffectView(text, "      Effect", effect);
        CliTextFormatting.AppendTextListOverflow(text, part.Effects.Count, CliTextFormatting.TextListLimit);
        foreach (var detail in part.Details.Take(CliTextFormatting.TextListLimit))
            text.AppendLine($"      Detail {detail.Kind} {detail.Label}: {detail.BeforeText ?? "(none)"} → {detail.AfterText ?? "(none)"}");
        CliTextFormatting.AppendTextListOverflow(text, part.Details.Count, CliTextFormatting.TextListLimit);
    }

    internal static string RenderProposalStandings(ProposalStandings standings)
    {
        if (standings.Proposals.Count == 0)
            return (standings.SetAsideCount == 0
                ? "No Proposals yet." + Environment.NewLine
                : "No open Proposals. " + ClosedProposalHint(standings.SetAsideCount)) +
                UnreadableProposalsText(standings);

        var text = new StringBuilder("Proposals" + Environment.NewLine);
        foreach (var group in standings.Proposals.GroupBy(card => card.Group).OrderBy(group => group.Key))
        {
            text.AppendLine();
            text.AppendLine(ProposalGroupText(group.Key) + " (" + group.Count().ToString(CultureInfo.CurrentCulture) + ")");
            foreach (var card in group)
            {
                text.AppendLine("  " + card.Label + " — " + card.Status + (card.IsDraft ? " (Draft)" : string.Empty));
                text.AppendLine("    " + card.ProposalId);
                text.AppendLine("    Trial: " + AssessmentTextRenderer.TrialStandingText(card.Standing));
                if (card.ChangeKinds.Count > 0)
                    text.AppendLine("    Changes: " + string.Join(", ", card.ChangeKinds.Select(kind => kind.Text)));
                if (card.Labels is { Count: > 0 } cardLabels) text.AppendLine("    Labels: " + string.Join(", ", cardLabels));
                foreach (var link in card.Links ?? []) text.AppendLine("    " + IssueRenderer.ProposalLinkText(link));
            }
        }

        var closedShown = standings.Proposals.Count(card => card.Group == ProposalGroup.SetAside);
        if (closedShown < standings.SetAsideCount)
        {
            text.AppendLine();
            text.AppendLine(ClosedProposalHint(standings.SetAsideCount - closedShown));
        }
        if (standings.Total is { } listed && standings.Offset is { } skipped && skipped + standings.Proposals.Count < listed)
            text.AppendLine($"{listed - skipped - standings.Proposals.Count} more Proposals: {standings.NextStep ?? "--cursor " + standings.NextCursor}");
        return text.Append(UnreadableProposalsText(standings)).ToString();
    }

    private static string UnreadableProposalsText(ProposalStandings standings)
    {
        if (standings.Unreadable.Count == 0) return string.Empty;
        var text = new StringBuilder(Environment.NewLine);
        text.AppendLine(standings.Unreadable.Count == 1
            ? "1 Proposal could not be read, so it is not listed. Nothing was changed or deleted."
            : $"{standings.Unreadable.Count.ToString(CultureInfo.CurrentCulture)} Proposals could not be read, " +
                "so they are not listed. Nothing was changed or deleted.");
        foreach (var item in standings.Unreadable)
            text.AppendLine($"  {UnreadableProposalName(item)}: {item.Reason}");
        return text.ToString();
    }

    private static string UnreadableProposalName(UnreadableProposal item)
    {
        var notes = new List<string>();
        if (item.Label != item.ProposalId) notes.Add(item.Label);
        if (item.DraftName is not null) notes.Add("draft " + item.DraftName);
        return notes.Count == 0 ? item.ProposalId : $"{item.ProposalId} ({string.Join(", ", notes)})";
    }

    private static string ProposalGroupText(ProposalGroup group) => group switch
    {
        ProposalGroup.WaitingForYou => "Waiting for you",
        ProposalGroup.NeedsAnotherTry => "Needs another try",
        ProposalGroup.NotTried => "Not tried yet",
        ProposalGroup.NotAppliedYet => "Your changes not applied yet",
        ProposalGroup.SetAside => "Closed",
        _ => throw new ArgumentOutOfRangeException(nameof(group), group, null),
    };

    private static string ClosedProposalHint(int count) =>
        count.ToString(CultureInfo.CurrentCulture) + " closed Proposal" + (count == 1 ? " is" : "s are") +
        " hidden. Use --include-set-aside to show them.";
}
