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
public static class ProjectionTextRenderer
{
    public static string Render(ProjectSummaryProjection projection)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Project: {projection.ProjectName}");
        sb.AppendLine($"Lexical entries: {projection.LexicalEntryCount}");
        var store = projection.Store;
        sb.AppendLine(store.State switch
        {
            StoreOpenState.Upgraded => store.FromSchema is { } fromSchema
                ? $"Motif store: upgraded from schema {fromSchema} to {store.ToSchema}; what was written there was kept."
                : $"Motif store: upgraded to schema {store.ToSchema} (previous schema unavailable); what was written there was kept.",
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
        if (projection.Labels is { Count: > 0 } labels)
            sb.AppendLine($"  labels:              {string.Join(", ", labels)}");
        foreach (var link in projection.Links ?? [])
            sb.AppendLine($"  link:                {link.Kind} {link.Ref}" + (link.Text is null ? "" : $" ({link.Text})") +
                (link.NotInProject ? " (not in this project)" : "") + (link.Cleared ? " (cleared)" : "") + (link.Answer is null ? "" : $" -> {link.Answer}"));
        if (projection.RecordImportIncomplete is { } incomplete)
        {
            var verb = projection.Status switch
            {
                "applied" => "were made",
                "rejected" or "superseded" => "would have been made",
                _ => "will be made",
            };
            sb.AppendLine($"  incompleteRecords:   {incomplete.Count:N0} new record(s) {verb} without part of their file");
            foreach (var item in incomplete.First)
                sb.AppendLine($"    {item.Path}: {item.Refused:N0} change(s) refused");
        }
        if (projection.GuideSections is { } guideSections)
            sb.AppendLine($"  {guideSections.ToText()}");
        if (projection.Reaffirmations is { } reaffirmations)
            sb.AppendLine($"  {reaffirmations.ToText()}");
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
            if (applied.Forced is { } force) sb.Append(ForcedText(force, "  "));
            foreach (var effect in applied.Effects)
                sb.AppendLine($"    changed: {effect.Field} {JsonSerializer.Serialize(effect.Before)} -> {JsonSerializer.Serialize(effect.After)}");
            foreach (var evidence in applied.Evidence)
                sb.AppendLine($"    evidence: {evidence.TextTitle}: {evidence.Words} words, {evidence.ImprovedWords} improved, {evidence.CouldBeBadWords} could be worse");
        }
        return sb.ToString();
    }

    /// <summary>The lines that say an Apply was forced, and why.</summary>
    public static string ForcedText(AppliedForce force, string indent) => force.NotRecorded
        ? indent + "forced: not recorded; this Receipt was rebuilt from the project's applied log\n"
        : indent + (force.Reasons.Count == 0 ? "forced: nothing stood in the way\n" : "forced past:\n") +
        string.Concat(force.Reasons.Select(item => $"{indent}  {item.Code}: {item.Reason}\n"));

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

        if (projection.Out is { } written) sb.AppendLine($"Wrote {written.Rows:N0} rows to {written.Path} ({written.Sha256}).");
        if (projection.NextCursor is { } next)
            sb.AppendLine($"Showing {projection.Entries.Count:N0} of {projection.EntryCount:N0} rows. Next: {projection.NextStep ?? "read with cursor " + next}");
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
        if (projection.GuideSections is { } guideSections)
            sb.AppendLine($"  {guideSections.ToText()}");
        if (projection.Reaffirmations is { } reaffirmations)
            sb.AppendLine($"  {reaffirmations.ToText()}");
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

        var byId = projection.DryRun.Operations.ToLookup(item => item.OperationId);
        foreach (var part in projection.Parts)
        {
            sb.AppendLine($"  {part.Title}:");
            foreach (var id in part.OperationIds)
            {
                var operation = byId[id].Single();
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
            if (projection.BeforeEvidence is { NoTrial: false } lost && (!lost.Bound || lost.Unbound is { Count: > 0 }))
            {
                static string? OneLine(string? reason) => reason?.ReplaceLineEndings(" ").TrimEnd(' ', '.');
                var which = lost.Unbound is { Count: > 0 } runs
                    ? string.Join("; ", runs.Select(run => run.Words is { } count
                        ? $"{run.AssessmentId} ({count:N0} words): {OneLine(run.Reason)}"
                        : $"{run.AssessmentId}: {OneLine(run.Reason)}"))
                    : OneLine(lost.Reason);
                sb.AppendLine($"  The change is applied, but {(lost.Bound ? "some of " : "")}the Trial's results were not " +
                    $"kept as the new Before side: {which}. The next Trial measures " +
                    $"{(lost.Bound ? "those words" : "that side")} again. Nothing to do, and no Apply to repeat.");
            }
            sb.AppendLine($"  {projection.ResultNote}");
        }

        if (projection.WaivedLosses is { Count: > 0 } waived)
            sb.AppendLine($"  waived losses (declared expected): {string.Join(", ", waived)}");
        if (projection.DeclaredSets is { } declared)
        {
            if (declared.ExpectedOpen is { Count: > 0 } stayOpen)
                sb.AppendLine($"  words declared to stay without a reading: {string.Join(", ", stayOpen.Select(row => row.Replace('\t', ' ')))}");
            if (declared.GoldDoubled.Count > 0)
                sb.AppendLine($"  gold words declared to gain a Reading: {string.Join(", ", declared.GoldDoubled.Select(row => row.Replace('\t', ' ')))}");
            if (declared.ExpectedCapped.Count > 0)
                sb.AppendLine($"  expected-capped words (stopped on a parser budget, declared): {string.Join(", ", declared.ExpectedCapped)}");
            foreach (var group in declared.LostReadings ?? [])
                sb.AppendLine($"  lost readings declared ({group.Cause}, {group.WordCount} word(s)): {group.Reason}");
            if (declared.ExpectedWork is { } meantWork)
                sb.AppendLine($"  rise in parser work declared: {meantWork}");
            if (declared.ExpectedSplitListed is { } splitListedReason)
                sb.AppendLine($"  second readings that split a listed word declared: {splitListedReason}");
            foreach (var later in declared.LaterDeclarations ?? [])
                sb.AppendLine($"  declared after the Trial ({later.Kind}) by {later.DeclaredBy} at {later.DeclaredUtc}: " +
                    string.Join(", ", later.Lines.Select(line => line.Replace('\t', ' '))));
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
        sb.AppendLine($"Parsimony block-on: {(projection.ParsimonyBlockOn.Count == 0 ? "(advisory)" : string.Join(", ", projection.ParsimonyBlockOn))}");
        sb.AppendLine($"Parsimony fold: {(projection.ParsimonyFold.Count == 0 ? "(none)" : string.Join(", ", projection.ParsimonyFold))}");
        if (projection.MaxWords is { } maxWords)
            sb.AppendLine($"Parser max-words ([parser] max-words): {maxWords.ToArgument()}");
        sb.AppendLine($"Refuse a guess spelled like a listed stem ([parser] refuse-listed-stem-guesses): {(projection.RefuseListedStemGuesses ? "on" : "off")}");
        if (projection.RefuseListedStemGuessesNoEffect is { } noEffect) sb.AppendLine($"  No effect: {noEffect}");
        sb.AppendLine($"Agents may remove unknown-author pending changes ([agents] may-remove-unknown-author): {(projection.MayRemoveUnknownAuthor ? "on" : "off")}");
        if (projection.UnlistedWordSets is { Count: > 0 } unlisted)
            sb.AppendLine($"Warning: review word set(s) omitted from [gate] word-sets (skipped by Trials): {string.Join(", ", unlisted)}");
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
        }
        return sb.ToString();
    }

    private static string CategoryList(JsonElement names) =>
        names.GetArrayLength() == 0 ? "(any)" : string.Join(", ", names.EnumerateArray().Select(name => name.GetString()));

    // Every segment holding work is printed; the others are cut.
    private static void AppendRemovedSegments(StringBuilder sb, EffectView effect)
    {
        const int limit = 10;
        var held = new HashSet<string>(StringComparer.Ordinal);
        if (effect.Preview is { ValueKind: JsonValueKind.Object } preview &&
            preview.TryGetProperty(RemovedSegmentViews.Work, out var work))
            foreach (var segment in work.EnumerateArray())
            {
                var id = segment.GetProperty("segmentId").GetString()!;
                held.Add(id);
                var holds = string.Join(", ", segment.GetProperty("holds").EnumerateArray().Select(item => item.GetString()));
                sb.AppendLine($"      {id} \"{segment.GetProperty("text").GetString()}\" loses: {holds}");
            }
        var others = effect.Changes.Where(change => !held.Contains(change.Ws)).ToArray();
        foreach (var change in others.Take(limit))
            sb.AppendLine($"      {change.Ws} \"{change.Before}\"");
        if (others.Length > limit)
            sb.AppendLine($"      and {others.Length - limit} more with no work to lose");
    }

    private static void AppendAnnotations(StringBuilder sb, JsonElement items)
    {
        const int limit = 10;
        foreach (var item in items.EnumerateArray().Take(limit))
        {
            var after = item.TryGetProperty("wordsAfter", out var now) ? $" -> \"{now.GetString()}\"" : "";
            sb.AppendLine($"      {item.GetProperty("name").GetString()} at \"{item.GetProperty("place").GetString()}\": " +
                $"\"{item.GetProperty("words").GetString()}\"{after}");
        }
        if (items.GetArrayLength() > limit)
            sb.AppendLine($"      and {items.GetArrayLength() - limit} more");
    }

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
            if (effect.Field == RemovedSegmentViews.Field)
            {
                AppendRemovedSegments(sb, effect);
                continue;
            }

            if (effect.Preview is { ValueKind: JsonValueKind.Object } annotated &&
                annotated.TryGetProperty(ParagraphAnnotationViews.Items, out var items) &&
                effect.Field.StartsWith("analysis/stText/", StringComparison.Ordinal))
            {
                AppendAnnotations(sb, items);
                continue;
            }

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
