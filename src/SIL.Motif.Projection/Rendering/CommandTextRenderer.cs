using SIL.Motif.Contract.Responses;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace SIL.Motif.Projection.Rendering;

/// <summary>
/// Turns each read-surface projection into the same text a reviewer reads at a terminal — a pure
/// function of the projection, never of anything the projection itself does not carry (ADR 0013
/// decision 2). <see cref="ProjectionJson.Serialize{T}"/> is the other renderer over the same
/// object, so every figure below also appears in that JSON by construction.
/// </summary>
public static class CommandTextRenderer
{
    public static string Render(ProjectSummaryProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Project: {projection.ProjectName}");
        sb.AppendLine($"Lexical entries: {projection.LexicalEntryCount}");
        var store = projection.Store;
        sb.AppendLine(store.State switch
        {
            StoreOpenState.Upgraded => $"Motif store: upgraded from schema {store.FromSchema?.ToString() ?? "?"} to {store.ToSchema}" +
                (store.BackupDirectory is null ? "." : $"; backup {store.BackupDirectory}.") +
                (store.ReportPath is null ? "" : $" Report {store.ReportPath}."),
            StoreOpenState.Current => $"Motif store: already current (schema {store.ToSchema}).",
            _ => "Motif store: none yet.",
        });
        return sb.ToString();
    }

    public static string Render(ProposalListProjection projection)
    {
        var sb = new StringBuilder();
        if (projection.Proposals.Count == 0)
        {
            sb.AppendLine(projection.Total is { } known && known > 0 && projection.Offset is { } at
                ? $"0 shown; {known:N0} proposals; last offset {Math.Max(0, known - 1)} (asked for offset {at})."
                : "No proposals in store.");
            return sb.ToString();
        }

        foreach (var item in projection.Proposals)
            sb.AppendLine($"{item.ProposalId}  {item.Status,-8}  {item.Label}");
        if (projection.Total is { } total && projection.Offset is { } offset)
        {
            sb.AppendLine($"Showing {offset + 1}-{offset + projection.Proposals.Count} of {total:N0}.");
            if (projection.NextCursor is { } next)
                sb.AppendLine("Next: " + (projection.NextStep ?? $"--cursor {next} --limit {projection.Proposals.Count}"));
        }
        return sb.ToString();
    }

    private static string ChangesText(ProposalChangesSince? changes) => changes is null
        ? "the Proposal changed after this was written"
        : $"+{changes.Added} -{changes.Removed} ~{changes.Changed} operations since this was written";

    public static string Render(ProposalDetailProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Proposal {projection.ProposalId}");
        sb.AppendLine($"  status:              {projection.Status}");
        sb.AppendLine($"  label:               {projection.Label}");
        if (projection.Rationale is { } rationale)
        {
            sb.AppendLine($"  rationale:           {rationale.Markdown}");
            if (rationale.OutOfDate)
                sb.AppendLine($"  rationaleOutOfDate:  {ChangesText(rationale.ChangesSince)}");
        }
        else sb.AppendLine("  rationale:           (none)");
        foreach (var comment in projection.Comments ?? [])
        {
            var author = comment.AuthorLabel is null
                ? (comment.PersonName.Length == 0 ? "person" : comment.PersonName)
                : comment.PersonName.Length == 0 ? comment.AuthorLabel : $"{comment.AuthorLabel} for {comment.PersonName}";
            var edited = comment.EditedUtc is null ? "" : $", edited {comment.EditedUtc}";
            sb.AppendLine($"  comment {comment.CommentId}:".PadRight(23) + $"{comment.Markdown} ({author}, {comment.CreatedUtc}{edited})");
            if (comment.OutOfDate)
                sb.AppendLine($"  commentOutOfDate:    {ChangesText(comment.ChangesSince)}");
        }
        if (projection.CommentsChanged)
            sb.AppendLine("  commentsChanged:     the person wrote after the Rationale");
        if (projection.DraftName is not null)
            sb.AppendLine($"  draftName:           {projection.DraftName}");
        if (projection.DraftRevision is not null)
            sb.AppendLine($"  draftRevision:       {projection.DraftRevision}");
        if (projection.CurrentIntentDigest is not null)
            sb.AppendLine($"  currentIntentDigest: {projection.CurrentIntentDigest}");
        if (projection.SupersededBy is not null)
            sb.AppendLine($"  supersededBy:        {projection.SupersededBy}");
        if (projection.ExtensionsJson is not null)
        {
            using var extensions = JsonDocument.Parse(projection.ExtensionsJson);
            sb.AppendLine($"  extensions:          {JsonSerializer.Serialize(extensions.RootElement)}");
        }
        if (projection.ExtensionsOmittedBytes is { } omittedBytes)
            sb.AppendLine($"  extensions:          omitted ({omittedBytes:N0} bytes); show --select intents --out <file> writes the composing intents");
        if (projection.Records is { } records)
        {
            var recordOffset = projection.OperationOffset ?? 0;
            sb.AppendLine(projection.RecordTotal is { } recordTotal && projection.OperationOffset is not null
                ? $"  records (showing {(records.Count == 0 ? 0 : recordOffset + 1):N0}-{recordOffset + records.Count:N0} of {recordTotal:N0}; {projection.OperationTotal:N0} operations):"
                : $"  records ({records.Count}; {projection.OperationTotal:N0} operations):");
            foreach (var row in records)
                sb.AppendLine($"    {row.Path}  {row.Change}  {row.Kind}  {row.Record}  operations {row.Operations?.ToString() ?? "?"}  batchEdges {row.BatchEdges}" +
                    (row.Code is null ? "" : "  " + row.Code));
            if (projection.NextCursor is { } nextRecord)
                sb.AppendLine("  more records: " + (projection.NextStep ?? $"--cursor {nextRecord} --limit {records.Count}") + ", or --limit 200 for bigger pages");
        }
        else
        {
            sb.AppendLine(projection.OperationTotal is { } operationTotal && projection.OperationOffset is { } operationOffset
                ? (projection.Operations.Count == 0
                    ? $"  operations (none at offset {operationOffset:N0}; {operationTotal:N0} in all):"
                    : $"  operations (showing {operationOffset + 1:N0}-{operationOffset + projection.Operations.Count:N0} of {operationTotal:N0}):")
                : $"  operations ({projection.Operations.Count}):");
            foreach (var op in projection.Operations)
            {
                sb.AppendLine($"    {op.OperationId}  ({op.Kind})");
                if (op.Answer)
                    sb.AppendLine("      answer:    true");
                if (op.Target is not null)
                    sb.AppendLine($"      target:    {op.Target}");
                if (op.EntityId is not null)
                    sb.AppendLine($"      entityId:  {op.EntityId}");
                if (op.DependsOn.Count > 0)
                    sb.AppendLine($"      dependsOn: {string.Join(", ", op.DependsOn)}");
                if (op.AfterJson is not null)
                    sb.AppendLine($"      after:     {op.AfterJson}");
                if (op.Citation is not null)
                    sb.AppendLine($"      cites:     {op.Citation}");
                foreach (var entry in op.Entries ?? [])
                    sb.AppendLine(entry.Missing
                        ? $"      entry:     {entry.Id}  (not in the saved project)"
                        : $"      entry:     {entry.Id}  {entry.Headword ?? "(no headword)"}  {entry.MorphType ?? "(no morph type)"}");
                if (op.EntriesUnavailable is not null)
                    sb.AppendLine($"      entriesUnavailable: {op.EntriesUnavailable}");
                foreach (var current in op.Current ?? [])
                    sb.AppendLine($"      current:   {current.Field} {JsonSerializer.Serialize(current.Value)}");
        }
        if (projection.NextCursor is { } nextOperation)
            sb.AppendLine("  more operations: " + (projection.NextStep ?? $"--cursor {nextOperation} --limit {projection.Operations.Count}") +
                ", or --limit 200 for bigger pages");
        }
        if (projection.CurrentUnavailable is not null)
            sb.AppendLine($"  currentUnavailable:  {projection.CurrentUnavailable}");
        if (projection.AppliedRecord is { } applied)
        {
            sb.AppendLine($"  applied:   {applied.AppliedUtc} by {applied.User} ({applied.Mode}) {applied.Message}");
            foreach (var effect in applied.Effects)
                sb.AppendLine($"    changed: {effect.Field} {JsonSerializer.Serialize(effect.Before)} -> {JsonSerializer.Serialize(effect.After)}");
            foreach (var evidence in applied.Evidence)
                sb.AppendLine($"    evidence: {evidence.TextTitle}: {evidence.Words} words, {evidence.ImprovedWords} improved, {evidence.CouldBeBadWords} could be worse");
        }
        return sb.ToString();
    }

    public static string Render(CorpusListProjection projection)
    {
        var sb = new StringBuilder();
        if (projection.Corpora.Count == 0)
        {
            sb.AppendLine("No corpora in store.");
            return sb.ToString();
        }

        foreach (var corpus in projection.Corpora)
        {
            sb.AppendLine(corpus.CorpusId);
            sb.AppendLine($"  {corpus.Description}");
            sb.AppendLine(
                $"  {corpus.DocumentCount} document(s); {corpus.DerivableDocumentCount} permit derived works");
            sb.AppendLine(
                $"  accuracy figures: {(corpus.SupportsAccuracyClaims ? "permitted" : "not computable — no attestation")}");
        }

        return sb.ToString();
    }

    public static string Render(CorpusDetailProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Corpus:       {projection.CorpusId}");
        sb.AppendLine($"Origin:       {projection.Description}");
        if (projection.Uri is not null) sb.AppendLine($"Location:     {projection.Uri}");
        sb.AppendLine($"Retrieved:    {projection.RetrievedUtc}");
        sb.AppendLine($"Licence:      {projection.Licence ?? "(none recorded)"}");
        sb.AppendLine($"Tokenisation: {projection.Tokeniser} {projection.TokeniserVersion}");
        if (projection.TokeniserNotes is not null)
            sb.AppendLine($"              {projection.TokeniserNotes}");

        sb.AppendLine();
        sb.AppendLine(projection.AccuracyStatement);
        sb.AppendLine();
        sb.AppendLine($"Documents ({projection.Documents.Count}):");
        foreach (var document in projection.Documents)
        {
            sb.AppendLine($"  {document.DocumentId}  {document.Title}");
            sb.AppendLine($"    {document.CharacterCount:N0} characters, sha256 {document.ContentSha256[..12]}...");
            sb.AppendLine(
                $"    licence: {document.Licence ?? "(none recorded)"}; derived works: " +
                (document.PermitsDerivedArtefacts ? "permitted" : "not permitted"));
        }

        sb.AppendLine();
        sb.AppendLine(projection.DerivationStatement);
        return sb.ToString();
    }

    public static string Render(AnalysisAggregateProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Analysis aggregate");
        sb.AppendLine($"Word forms: {projection.WordFormCount}");
        sb.AppendLine(projection.ProjectContext?.Source switch
        {
            "baseline" => "Manually approved analyses from the captured Baseline:",
            "saved-project" => "Manually approved analyses from the saved FieldWorks project:",
            _ => "Manual analysis source not recorded:",
        });
        if (projection.ProjectContext is { } context)
        {
            sb.AppendLine($"Source saved: {context.SourceLastWriteUtc:O}");
            if (context.Baseline is { } baseline)
                sb.AppendLine($"Baseline: {baseline.BundleDigest}, captured {baseline.CapturedUtc}");
        }

        foreach (var wordForm in projection.WordForms)
        {
            sb.AppendLine($"  {wordForm.Form}  {wordForm.WordformGuid}");
            sb.AppendLine($"    manually approved analyses: {wordForm.ManualAnalysisCount}");
            foreach (var analysis in wordForm.ManualAnalyses)
            {
                sb.AppendLine($"      {analysis.ContentDigest}");
                sb.AppendLine($"        {analysis.MorphBreakdown}");
                sb.AppendLine($"        occurrences: {analysis.OccurrenceCount}");
                foreach (var occurrence in analysis.Occurrences)
                    sb.AppendLine($"          {occurrence.SegmentGuid}[{occurrence.AnalysisIndex}]");
            }

            if (projection.AssessmentCases is not null)
            {
                continue;
            }
            if (wordForm.AutomaticAnalyses is null)
            {
                sb.AppendLine("    automatic analyses: not covered");
            }
            else
            {
                sb.AppendLine($"    automatic analyses: {wordForm.AutomaticAnalysisCount}");
                foreach (var analysis in wordForm.AutomaticAnalyses)
                {
                    sb.AppendLine($"      {analysis.ContentDigest}");
                    sb.AppendLine($"        {analysis.MorphBreakdown}");
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine(projection.AssessmentState);
        if (projection.AssessmentCases is { } cases)
        {
            sb.AppendLine($"Recorded Assessment cases: {cases.Count}");
            if (cases.Any(item => item.Correctness is not null))
                sb.AppendLine("Approved matches use expectations frozen when the Assessment was produced.");
            foreach (var item in cases)
            {
                var evidence = item.Morphology;
                var limits = string.Join(" and ", new[]
                    { evidence.Capped ? "work or memory limit" : null, evidence.TimedOut ? "time safety net" : null }.OfType<string>());
                var completion = evidence.Capped || evidence.TimedOut
                    ? $"INCOMPLETE — parsing did not finish ({limits})"
                    : evidence.InvalidShape ? "Not attempted: invalid shape" : "Search completed";
                sb.AppendLine($"  Case {evidence.Index}: {evidence.Word}: {completion}");
                sb.AppendLine($"    Elapsed: {evidence.ElapsedMs} ms");
                if (item.Correctness is { } correctness)
                    sb.AppendLine($"    {correctness.Matched}/{correctness.Expected} approved readings matched; {correctness.Status}");
                else
                    sb.AppendLine("    Approved expectations were not collected.");
                sb.AppendLine($"    Parser readings: {evidence.Analyses.Count}");
                foreach (var analysis in evidence.Analyses)
                    sb.AppendLine("      " + string.Join(" -> ", analysis.Morphs.Select(morph =>
                        $"Form={morph.Form}; MSA={morph.Msa}; InflType={morph.InflType ?? "absent"}; guessed={morph.GuessedString ?? "absent"}")));
                foreach (var reason in item.Correctness?.Unavailable ?? evidence.Unavailable)
                    sb.AppendLine($"    Unavailable: {reason}");
            }
        }
        if (projection.GrammarWarnings is { Count: > 0 } warnings)
        {
            sb.AppendLine();
            sb.AppendLine($"PanGloss messages: {warnings.Count}");
            foreach (var warning in warnings)
                sb.AppendLine($"  {warning}");
        }
        if (projection.UnanalysedReach is { } reach)
        {
            sb.AppendLine();
            sb.AppendLine($"Unanalysed word forms: {reach.UnanalysedCount}");
            sb.AppendLine($"Parsed unanalysed word forms: {reach.ParsedCount}");
            sb.AppendLine(reach.Statement);
        }
        return sb.ToString();
    }

    public static string Render(AppliedLogProjection projection)
    {
        var sb = new StringBuilder();
        var noun = projection.EntryCount == 1 ? "entry" : "entries";
        sb.AppendLine($"Applied-change log for '{projection.ProjectPath}' ({projection.EntryCount} Motif {noun}):");

        foreach (var entry in projection.Entries)
        {
            sb.AppendLine(
                $"  {entry.ProposalId}  ts={entry.TimestampUtc}  mode={entry.Mode}  user='{entry.User}'  " +
                $"intentDigest={entry.IntentDigest}  message=\"{entry.Description}\"");
        }

        foreach (var diagnostic in projection.Diagnostics)
            sb.AppendLine(diagnostic);

        return sb.ToString();
    }

    private static void AppendKeptApart(StringBuilder sb, KeptApartSummary? keptApart)
    {
        if (keptApart is null) return;
        sb.AppendLine($"  kept apart: {keptApart.Count} form pair(s) ({keptApart.PairsOmitted} omitted)");
        foreach (var pair in keptApart.Pairs) sb.AppendLine($"    {pair.Describe()}");
    }

    public static string Render(DryRunProjection projection, bool includeEffects = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DryRun of Proposal {projection.ProposalId}");
        sb.AppendLine($"  intentDigest: {projection.IntentDigest}");
        sb.AppendLine($"  baseline:     {projection.BaselineNote}");
        var summary = projection.EffectsSummary;
        sb.AppendLine($"  operations: {summary.OperationCount}");
        foreach (var (kind, count) in summary.OperationsByKind)
            sb.AppendLine($"    {kind}: {count}");
        sb.AppendLine($"  effects: {summary.EffectCount}");
        if (summary.Warnings.Count == 0)
            sb.AppendLine("  warnings: 0");
        else
        {
            sb.AppendLine($"  warnings: {summary.WarningCount} ({summary.WarningsOmitted} omitted)");
            foreach (var warning in summary.Warnings) sb.AppendLine($"    {warning}");
        }
        AppendKeptApart(sb, summary.KeptApart);
        if (summary.ProjectHashBefore is { } before)
            sb.AppendLine($"  project hash before: {before}");
        if (summary.ProjectHashAfter is { } after)
            sb.AppendLine($"  project hash after:  {after}");
        if (summary.EffectsFile is { } effectsFile)
            sb.AppendLine($"  full effects: {effectsFile}");
        if (includeEffects)
        {
            if (projection.Operations.Count > 0)
            {
                sb.AppendLine($"  operations ({projection.Operations.Count}):");
                foreach (var operation in projection.Operations)
                {
                    sb.AppendLine($"    {operation.OperationId}  ({operation.Kind})");
                    if (operation.DependsOn.Count > 0)
                        sb.AppendLine($"      dependsOn: {string.Join(", ", operation.DependsOn)}");
                    if (operation.Citation is not null)
                        sb.AppendLine($"      cites:     {operation.Citation}");
                }
            }
            sb.AppendLine($"  effects ({projection.Effects.Count}):");
            AppendEffects(sb, projection.Effects);
        }
        sb.AppendLine($"  effectDigest: {projection.EffectDigest}");
        sb.AppendLine($"  footprintDigest: {projection.FootprintDigest}");
        sb.AppendLine("  (bound-DryRun anchor recorded on the manifest; 'apply' will require it)");
        return sb.ToString();
    }

    /// <summary>Writes the reading-identity verdict, its counts, and each word that lost or gained a reading.</summary>
    public static void AppendReadingIdentity(StringBuilder sb, ReadingIdentityResult identity)
    {
        sb.AppendLine($"  readings of affected words: {identity.Status}; {identity.IdenticalWords} of " +
            $"{identity.AffectedWords} words identical; {identity.LostReadings} lost, {identity.NewReadings} new " +
            $"of {identity.ReadingsBefore} before");
        foreach (var difference in identity.Differences.Take(20))
            sb.AppendLine($"    {difference.Word}: lost [{string.Join("; ", difference.Lost)}] " +
                $"new [{string.Join("; ", difference.New)}]");
        if (identity.IncompleteWords.Count > 0)
            sb.AppendLine($"    incomplete: {string.Join(", ", identity.IncompleteWords.Take(20))}" +
                (identity.IncompleteWords.Count > 20 ? $" and {identity.IncompleteWords.Count - 20} more" : ""));
        foreach (var reason in identity.Unavailable)
            sb.AppendLine($"    unavailable: {reason}");
    }

    public static string Render(RetirementProposalReviewProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"One Proposal: {projection.ProposalId}");
        sb.AppendLine($"  intentDigest: {projection.IntentDigest}");
        sb.AppendLine("  This is one connected change; the displayed parts cannot be applied separately.");
        var statistics = projection.Statistics;
        sb.AppendLine($"  bundles repointed: {Counts(statistics.BundlesRepointed)}");
        sb.AppendLine($"  analyses repointed: {Counts(statistics.AnalysesRepointed)}");
        sb.AppendLine($"  words affected: {Counts(statistics.WordformsRepointed)}");
        sb.AppendLine($"  affected form cases checked: {statistics.AssessedFormCases}");
        sb.AppendLine($"  other references moved: {statistics.OtherReferences}");
        sb.AppendLine($"  objects deleted: {statistics.OwnedObjectsDeleted}");
        sb.AppendLine($"  bundle Form alternatives changed: {statistics.BundleTextAlternativesChanged}; " +
            $"cleared: {statistics.BundleTextAlternativesCleared}");
        foreach (var counts in statistics.Adhoc.OrderBy(item => item.Grouped).ThenBy(item => item.Enabled))
            sb.AppendLine($"  ad hoc ({(counts.Grouped ? "grouped" : "single")}, " +
                $"{(counts.Enabled ? "enabled" : "disabled")}): {counts.Rules} rules, " +
                $"{counts.TargetOccurrences} occurrences");

        foreach (var part in projection.Parts)
        {
            sb.AppendLine($"  {part.Title}:");
            foreach (var id in part.OperationIds)
            {
                var operation = projection.DryRun.Operations.Single(item => item.OperationId == id);
                sb.AppendLine($"    {id} ({operation.Kind})");
                if (operation.DependsOn.Count > 0)
                    sb.AppendLine($"      dependsOn: {string.Join(", ", operation.DependsOn)}");
            }
            AppendEffects(sb, part.Effects);
            foreach (var detail in part.Details)
            {
                sb.AppendLine($"    {detail.Kind}: {detail.Id}  {detail.Label}");
                if (detail.Opinion is not null) sb.AppendLine($"      Opinion: {detail.Opinion}");
                if (detail.BeforeText is not null || detail.AfterText is not null)
                    sb.AppendLine($"      bundle Form: {detail.BeforeText ?? "(absent)"} → {detail.AfterText ?? "(absent)"}");
            }
        }

        sb.AppendLine($"  tested readings ({projection.AffectedReadings.Count}):");
        foreach (var reading in projection.AffectedReadings)
        {
            sb.AppendLine($"    {reading.OpinionGlyph} {reading.Opinion}  {reading.Word}: " +
                $"{reading.VerificationStatus}; surface {reading.SurfaceBefore} → " +
                $"{reading.SurfaceAfter ?? "unavailable"}");
            sb.AppendLine($"      rule attribution: {reading.RuleAttributionStatus}" +
                (reading.RuleId is null ? string.Empty : $" ({reading.RuleId})") +
                (reading.AttributionDigest is null ? string.Empty : $" · {reading.AttributionDigest}"));
        }
        sb.AppendLine($"  finding: {(projection.Finding.Resolved ? "resolved" : "still present")}; " +
            $"{projection.Finding.BeforeNumerator}/{projection.Finding.BeforeDenominator} before, " +
            $"{projection.Finding.AfterNumerator}/{projection.Finding.AfterDenominator} after");
        sb.AppendLine($"  disposition: {projection.Finding.Suppressed switch
        {
            true => "Suppressed",
            false => "Not suppressed",
            null => "Unavailable",
        }}");
        if (projection.ReadingIdentity is { } identity) AppendReadingIdentity(sb, identity);
        if (projection.UnresolvedReferences.UnresolvedApprovedAnalyses > 0 ||
            projection.UnresolvedReferences.UnresolvedAdhocRules > 0 ||
            projection.UnresolvedReferences.OtherReferences > 0 ||
            projection.UnresolvedReferences.CustomReferences > 0)
        {
            sb.AppendLine("  destination needed:");
            sb.AppendLine($"    {projection.UnresolvedReferences.UnresolvedApprovedAnalyses} distinct unresolved Approved analyses; " +
                $"{projection.UnresolvedReferences.UnresolvedAdhocRules} unresolved ad hoc rules; " +
                $"{projection.UnresolvedReferences.OtherReferences + projection.UnresolvedReferences.CustomReferences} other references");
            if (projection.UnresolvedReferences.Message.Length > 0)
                sb.AppendLine($"    {projection.UnresolvedReferences.Message}");
        }
        foreach (var unavailable in projection.Unavailable)
            sb.AppendLine($"  unavailable: {unavailable}");
        sb.AppendLine("  observed Dry Run effects:");
        AppendEffects(sb, projection.DryRun.Effects);
        return sb.ToString();
    }

    private static string Counts(SIL.Motif.Contract.Retirement.RetirementOpinionCounts counts) =>
        $"{counts.Approved} Approved, {counts.Disapproved} Disapproved, {counts.Unknown} Unknown, {counts.Mixed} Mixed";

    public static string Render(ApplyProjection projection, bool includeEffects = false)
    {
        var sb = new StringBuilder();
        if (projection.AlreadyApplied)
        {
            sb.AppendLine($"Proposal {projection.ProposalId} was already applied (idempotent; no mutation performed).");
            sb.AppendLine($"  {projection.ResultNote}");
        }
        else
        {
            sb.AppendLine($"Applied Proposal {projection.ProposalId}.");
            sb.AppendLine($"  {projection.ResultNote}");
        }

        if (projection.WaivedLosses is { Count: > 0 } waived)
            sb.AppendLine($"  waived losses (declared expected): {string.Join(", ", waived)}");
        if (projection.DeclaredSets is { } declared)
        {
            if (declared.GoldDoubled.Count > 0)
                sb.AppendLine($"  gold words declared to gain a Reading: {string.Join(", ", declared.GoldDoubled.Select(row => row.Replace('\t', ' ')))}");
            if (declared.ExpectedCapped.Count > 0)
                sb.AppendLine($"  expected-capped words (stopped at the work limit, declared): {string.Join(", ", declared.ExpectedCapped)}");
            sb.AppendLine($"  declared sets used: report {declared.ReportId}, digest {declared.Digest}");
        }
        var summary = projection.EffectsSummary;
        sb.AppendLine($"  operations: {summary.OperationCount}");
        foreach (var (kind, count) in summary.OperationsByKind)
            sb.AppendLine($"    {kind}: {count}");
        sb.AppendLine($"  effects: {summary.EffectCount}");
        if (summary.Warnings.Count == 0)
            sb.AppendLine("  warnings: 0");
        else
        {
            sb.AppendLine($"  warnings: {summary.WarningCount} ({summary.WarningsOmitted} omitted)");
            foreach (var warning in summary.Warnings) sb.AppendLine($"    {warning}");
        }
        AppendKeptApart(sb, summary.KeptApart);
        if (summary.EffectsFile is { } effectsFile)
            sb.AppendLine($"  full effects: {effectsFile}");
        if (includeEffects)
        {
            sb.AppendLine($"  effects ({projection.Effects.Count}):");
            AppendEffects(sb, projection.Effects);
        }
        sb.AppendLine($"  effectDigest: {projection.EffectDigest}");
        if (projection.Parity is { } parity)
        {
            sb.AppendLine($"  grammar parity with the Trial: {(parity.Equal ? "equal" : "not equal")}");
            sb.AppendLine($"    trialGrammarDigest: {parity.TrialGrammarDigest ?? "(unavailable)"}");
            sb.AppendLine($"    appliedGrammarDigest: {parity.AppliedGrammarDigest ?? "(unavailable)"}");
            if (parity.Reason is { } why) sb.AppendLine($"    reason: {why}");
            if (parity.DifferingObjects is { Count: > 0 } differing)
                sb.AppendLine($"    differing objects ({differing.Count} shown): {string.Join(", ", differing)}");
        }

        if (projection.Readiness is { } readiness)
        {
            sb.AppendLine($"  Readiness: {(readiness.IsReady ? "ready" : readiness.Forced ? "not ready; --force used" : "not ready")}");
            if (readiness.CorrectnessAssessmentExempt)
            {
                sb.AppendLine("    Correctness Assessment not required.");
                if (readiness.CorrectnessAssessmentExemptionReason is { } reason)
                    sb.AppendLine($"    reason: {reason}");
            }
            else
            {
                sb.AppendLine($"    Correctness Assessment required: {(readiness.CorrectnessAssessmentRequired ? "yes" : "no")}");
                foreach (var reason in readiness.Reasons)
                    sb.AppendLine($"    reason: {reason}");
            }
        }

        var logEntry = projection.AppliedLogEntry;
        sb.AppendLine(
            $"  applied-log entry: proposalId={logEntry.ProposalId} timestamp={logEntry.TimestampUtc} " +
            $"user='{logEntry.User}' intentDigest={logEntry.IntentDigest}");
        sb.AppendLine($"  mode: {logEntry.Mode}");
        if (logEntry.Message.Length > 0) sb.AppendLine($"  message: {logEntry.Message}");
        return sb.ToString();
    }

    public static string Render(ProjectConfigurationProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Regression gate: {(projection.GateOnRegression ? "on" : "off")}");
        sb.AppendLine($"Purge on apply:  {(projection.PurgeOnApply ? "on" : "off")}");
        sb.AppendLine($"Standalone Assessments per kind: {projection.StandaloneAssessmentCount}");
        sb.AppendLine($"Parsimony block-on: {(projection.ParsimonyBlockOn.Count == 0 ? "(advisory)" : string.Join(", ", projection.ParsimonyBlockOn))}");
        sb.AppendLine($"Parsimony fold: {(projection.ParsimonyFold.Count == 0 ? "(none)" : string.Join(", ", projection.ParsimonyFold))}");
        sb.AppendLine($"Scopes ({projection.Scopes.Count}):");
        foreach (var scope in projection.Scopes)
        {
            sb.AppendLine($"  {scope.Name}");
            sb.AppendLine($"    query:          {scope.Query}");
            sb.AppendLine($"    assessor:       {scope.Assessor}");
            sb.AppendLine(
                $"    collect:        {(scope.Collect.Count == 0 ? "(assessor default)" : string.Join(", ", scope.Collect))}");
            sb.AppendLine($"    per-word limit: {scope.PerWordLimitMs} ms");
            sb.AppendLine($"    per-word parser work limit: {scope.PerWordParserWorkLimit.ToArgument()}");
            sb.AppendLine($"    timing detail words: {scope.TimingDetailWords}");
        }
        return sb.ToString();
    }

    private static string CategoryList(JsonElement names) =>
        names.GetArrayLength() == 0 ? "(any)" : string.Join(", ", names.EnumerateArray().Select(name => name.GetString()));

    private static void AppendEffects(StringBuilder sb, IReadOnlyList<EffectView> effects)
    {
        foreach (var effect in effects)
        {
            sb.AppendLine($"    {effect.CanonicalId}  field={effect.Field}");
            if (effect.OperationIds.Count > 0)
                sb.AppendLine($"      operations: {string.Join(", ", effect.OperationIds)}");
            else
                sb.AppendLine("      operations: (no direct operation link)");

            if (effect.Preview is { ValueKind: JsonValueKind.Object } details &&
                details.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String)
                sb.AppendLine($"      {summary.GetString()}");
            if (effect.Changes.Count == 0)
            {
                sb.AppendLine("      (no observable before/after change)");
                continue;
            }

            foreach (var change in effect.Changes)
                sb.AppendLine($"      [{change.Ws}] \"{change.Before ?? "(absent)"}\" -> \"{change.After ?? "(absent)"}\"");
            if (effect.Preview is { } preview && preview.ValueKind == System.Text.Json.JsonValueKind.Object &&
                preview.TryGetProperty("beforeTypeName", out var beforeType) && beforeType.ValueKind == JsonValueKind.String &&
                preview.TryGetProperty("afterTypeName", out var afterType) && afterType.ValueKind == JsonValueKind.String)
                sb.AppendLine($"      morph type: {beforeType.GetString()} -> {afterType.GetString()}");
            if (effect.Preview is { } categories && categories.ValueKind == JsonValueKind.Object &&
                categories.TryGetProperty("beforeCategoryNames", out var beforeNames) && beforeNames.ValueKind == JsonValueKind.Array &&
                categories.TryGetProperty("afterCategoryNames", out var afterNames) && afterNames.ValueKind == JsonValueKind.Array)
                sb.AppendLine($"      Attaches to Categories: {CategoryList(beforeNames)} -> {CategoryList(afterNames)}");
        }
    }
}
