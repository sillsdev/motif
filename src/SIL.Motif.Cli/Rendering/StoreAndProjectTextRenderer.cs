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
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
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

/// <summary>Human text renderers for store, worker, project, corpus, report, and record import/export responses.</summary>
internal static class StoreAndProjectTextRenderer
{
    internal static string RenderWorkerStop(WorkerStopResponse r)
    {
        if (r.Workers.Count == 0)
            return string.Format(CultureInfo.CurrentCulture, r.ProjectPath is null
                ? CliStrings.WorkerStopNoneForRoot : CliStrings.WorkerStopNoneForProject,
                r.ProjectPath ?? r.Root) + Environment.NewLine;
        return string.Concat(r.Workers.Select(worker => string.Format(CultureInfo.CurrentCulture,
            worker.Outcome == "stopped" ? CliStrings.WorkerStopStopped : CliStrings.WorkerStopSkipped,
            worker.Pid, worker.Build, worker.Root, worker.Note) + Environment.NewLine));
    }

    internal static string RenderStorePrune(StorePruneResponse r)
    {
        if (!r.Applied) return RenderStorePrunePlan(r);
        var text = string.Format(CultureInfo.CurrentCulture, CliStrings.StorePruneFormat,
            r.AssessmentsRemoved, r.BytesBefore, r.BytesAfter, r.InvocationDirectoriesRemoved,
            r.UnownedDirectoriesKept, r.UnownedBytesKept, r.InvocationParentPath);
        text += Reasons(CliStrings.StorePruneKeptAssessments, r.AssessmentsKept) +
            Reasons(CliStrings.StorePruneKeptRuns, r.RunDirectoriesKept);
        text += string.Format(CultureInfo.CurrentCulture, CliStrings.StorePruneTrialEvidenceFormat, r.ClosedProposalsEvicted,
            r.TrialJobsRemoved, r.SidecarBytesRemoved, r.SidecarBytesKept,
            r.SidecarOverBudget ? CliStrings.StorePruneSidecarOverBudget : "", r.SchemaBackupsRemoved,
            r.SchemaBackupBytesRemoved);
        if (r.HolderFilesRemoved > 0)
            text += string.Format(CultureInfo.CurrentCulture, CliStrings.StorePruneHolderFormat, r.HolderFilesRemoved,
                r.HolderBytesRemoved);
        if (r.UserDataKept is not null)
            text += string.Format(CultureInfo.CurrentCulture, CliStrings.StorePruneUserDataFormat, r.SourcesRemoved,
                r.BaselinesRemoved, r.UserDataBytesRemoved, r.UserDataBytesKept) +
                Reasons(CliStrings.StorePruneKeptUserData, r.UserDataKept);
        return text + (r.UnownedSizeComplete ? "" : CliStrings.StorePruneSizeIncomplete) +
            (r.CheckpointComplete ? "" : CliStrings.StorePruneIncomplete) + Environment.NewLine;

        static string Reasons(string format, IReadOnlyDictionary<string, int>? counts) =>
            counts is null || counts.Count == 0 ? "" : string.Format(CultureInfo.CurrentCulture, format,
                string.Join(", ", counts.Select(pair => $"{pair.Key}={pair.Value}")));
    }

    private static string RenderStorePrunePlan(StorePruneResponse r)
    {
        var lines = new List<string>
        {
            string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanFormat, r.AssessmentsRemoved,
                r.AssessmentBytesRemoved, r.InvocationDirectoriesRemoved, r.SourcesRemoved, r.BaselinesRemoved,
                r.UserDataBytesRemoved, r.UserDataBytesKept, r.BytesInUse, r.PlanId),
        };
        if (r.AssessmentsKept is { Count: > 0 })
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePruneKeptAssessments.TrimStart(),
                string.Join(", ", r.AssessmentsKept.Select(pair => $"{pair.Key}={pair.Value}"))));
        foreach (var group in r.UserDataGroups ?? [])
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanGroup, group.Family,
                group.Disposition == "removed" ? "would remove" : "keep", group.Reason, group.Count, group.Bytes));
        foreach (var retained in r.Retained ?? [])
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanRetained, retained.Family,
                retained.Name, retained.Bytes,
                retained.RetainedBy.Count == 0 ? CliStrings.StorePrunePlanNoRetainer : string.Join("; ", retained.RetainedBy),
                retained.More == 0 ? "" : string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanMore, retained.More)));
        if (r.UserDataOverBudget)
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePruneOverBudget, r.UserDataBytesKept, StorePruneResponse.UserDataBudgetBytes));
        foreach (var project in r.MissingProjects ?? [])
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanMissing, project.Path,
                project.FirstMissingUtc?.ToString("u", CultureInfo.InvariantCulture) ?? "not yet recorded",
                project.Forgotten ? "forgotten" : "kept"));
        if (r.HolderFilesRemoved > 0)
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanHolders, r.HolderFilesRemoved,
                r.HolderBytesRemoved));
        foreach (var file in r.HolderFilesKeptHostUnknown ?? [])
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanHolderKept, file));
        foreach (var file in r.Files ?? [])
            lines.Add(string.Format(CultureInfo.CurrentCulture, CliStrings.StorePrunePlanFile, file));
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    internal static string RenderCorpusAdded(CorpusAddedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Created corpus '{r.CorpusId}'.");
        sb.AppendLine($"  Origin:       {r.Description}");
        if (!string.IsNullOrWhiteSpace(r.Uri)) sb.AppendLine($"  Location:     {r.Uri}");
        sb.AppendLine($"  Licence:      {r.Licence ?? "(none recorded)"}");
        sb.AppendLine($"  Tokenisation: {r.Tokeniser} {r.TokeniserVersion}");
        sb.AppendLine();
        sb.AppendLine(r.DerivationNote);
        return sb.ToString();
    }

    internal static string RenderCorpusBundleAdded(CorpusBundleAddedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Ingested corpus '{r.CorpusId}' from bundle: {r.DocumentCount} document(s).");
        sb.AppendLine($"  Origin:  {r.OriginDescription}");
        sb.AppendLine($"  Licence: {r.Licence ?? "(none recorded)"}");
        sb.AppendLine();
        sb.AppendLine(r.DerivationRestrictions);
        sb.AppendLine();
        sb.AppendLine(r.AccuracyClaimsNote);
        return sb.ToString();
    }

    internal static string RenderProjectInitialization(ProjectInitializationResponse response)
    {
        var text = response.Status == "already-initialized"
            ? "This project is already prepared for Motif Proposals."
            : "Project prepared for Motif Proposals.";
        if (response.ActiveParserSet is { } parser)
            text += " Its parser was not named, so Motif set it to " + parser + " (HermitCrab).";
        if (response.ListsAdded is { Count: > 0 } lists)
            text += " Added the FieldWorks lists it lacked: " + string.Join(", ", lists) + ".";
        if (response.RecoveryCopyPath is not null)
            text += " Keep the recovery copy at '" + response.RecoveryCopyPath + "'.";
        if (response.SemanticDomainsNote is { } domains)
            text += Environment.NewLine + domains;
        if (response.ParserWarning is { } warning)
            text += Environment.NewLine + "warning: " + warning;
        return text + Environment.NewLine;
    }

    internal static string RenderProjectWordForming(ProjectWordFormingResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.Added.Count > 0
            ? $"Declared word-forming in '{r.Vernacular}': {string.Join(" ", r.Added)}"
            : $"Nothing to add: those characters are already word-forming in '{r.Vernacular}'.");
        if (r.WordFormingCharacters.Count > 0)
            sb.AppendLine($"  Word-forming beyond letters: {string.Join(" ", r.WordFormingCharacters)}");
        sb.AppendLine("A word the parser reads also needs each of these as a phoneme grapheme (compose-author-phoneme).");
        return sb.ToString();
    }

    internal static string RenderProjectCopied(ProjectCopiedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.Baseline is null
            ? $"Copied '{r.SourcePath}' and its Motif store to '{r.FwDataPath}' ({r.CopiedBytes:N0} bytes)."
            : $"Copied '{r.SourcePath}' to '{r.FwDataPath}' and captured its Baseline.");
        sb.AppendLine($"  Tag: {r.Tag}");
        sb.AppendLine($"  Files: {string.Join(", ", r.CopiedFiles)}");
        if (r.Baseline is { } baseline) sb.AppendLine($"  Baseline: {baseline.BundleDigest}");
        sb.AppendLine();
        sb.AppendLine("Next: motif overview --project \"" + r.FwDataPath + "\"");
        return sb.ToString();
    }

    internal static string RenderProjectPublished(ProjectPublishedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Wrote a copy of '{r.SourcePath}' to '{r.FwDataPath}'.");
        sb.AppendLine($"  {r.LeftOut} issues left out, {r.Kept} kept.");
        if (r.StrippedTexts > 0) sb.AppendLine($"  {r.StrippedTexts} text(s) stripped.");
        if (r.FieldWorksOpen) sb.AppendLine("  FieldWorks has the project open: the copy holds its last saved state.");
        if (r.KeptIssues.Count > 0) sb.AppendLine($"  Kept: {string.Join(", ", r.KeptIssues)}");
        if (r.ParentLeftOut.Count > 0)
            sb.AppendLine($"  At the top level because the parent was left out: {string.Join(", ", r.ParentLeftOut)}");
        foreach (var mention in r.Mentions)
            sb.AppendLine($"  Check before publishing: {mention.Issue} names {string.Join(", ", mention.Names)}, left out.");
        foreach (var links in r.Links)
            sb.AppendLine($"  Check before publishing: {links.Issue} links to {string.Join(", ", links.Targets)}");
        if (r.Cleaned.Count > 0) sb.AppendLine("  Cut from the copy only:");
        foreach (var cleaned in r.Cleaned)
        {
            sb.AppendLine($"    {cleaned.Kind}: {cleaned.Count}");
            foreach (var place in cleaned.Places) sb.AppendLine($"      {place}");
        }
        if (r.Warnings.Count > 0) sb.AppendLine("  May name a person or machine; read before publishing (all with --json):");
        foreach (var warning in r.Warnings)
        {
            sb.AppendLine($"    {warning.Kind}: {warning.Count}");
            var shown = warning.Kind == "look-before-publishing" ? CliTextFormatting.TextListLimit : 3;
            foreach (var place in warning.Places.Take(shown)) sb.AppendLine($"      {place}");
        }
        sb.AppendLine("  The copy's linked files folder is its own LinkedFiles folder; " +
            $"{r.UnresolvedMediaLinks} media link(s) will not resolve, since linked files are not copied.");
        if (r.LinksRemoved > 0) sb.AppendLine($"  Links to left-out issues removed: {r.LinksRemoved}");
        sb.AppendLine($"  Files: {string.Join(", ", r.CopiedFiles)}");
        sb.AppendLine("  " + r.NotCopied);
        if (r.PrivateWordsNote is { } privateWordsNote) sb.AppendLine("  " + privateWordsNote);
        sb.AppendLine();
        sb.AppendLine("Next: motif project publish-check --project \"" + r.FwDataPath + "\"");
        return sb.ToString();
    }

    internal static string RenderProjectPublishCheck(ProjectPublishCheckResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"'{r.FwDataPath}' holds {r.IssueCount} issues; {r.WithOtherFields} hold more than number, title, status " +
            $"and description; {r.UnnumberedRecords} records hold issue fields without a number.");
        foreach (var issue in r.Issues)
            sb.AppendLine($"  {issue.Id} {issue.Title}" +
                (issue.OtherFields.Count > 0 ? $" (also holds: {string.Join(", ", issue.OtherFields)})" : ""));
        if (r.IssueCount > r.Issues.Count) sb.AppendLine($"  and {r.IssueCount - r.Issues.Count} more.");
        if (r.PrivateWordsNote is { } privateWordsNote) sb.AppendLine("  " + privateWordsNote);
        return sb.ToString();
    }

    internal static string RenderProjectExported(ProjectExportedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Exported '{r.SourcePath}' to '{r.BackupPath}' ({r.Bytes:N0} bytes).");
        sb.AppendLine("  Contains: the project and its writing systems" +
            (r.Included.Count > 0 ? ", plus " + string.Join(", ", r.Included) : "") + ".");
        if (r.SkippedFiles.Count > 0) sb.AppendLine($"  Left out (unreadable): {string.Join(", ", r.SkippedFiles)}");
        sb.AppendLine();
        sb.AppendLine("Next: FieldWorks, Project > Restore a Project from a Backup.");
        return sb.ToString();
    }

    internal static string RenderProjectCreated(ProjectCreatedResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Created project '{r.ProjectName}' at '{r.FwDataPath}'.");
        var vernacularDetail = string.IsNullOrEmpty(r.VernacularAbbreviation)
            ? r.VernacularName
            : $"{r.VernacularName}, {r.VernacularAbbreviation}";
        sb.AppendLine($"  Vernacular: {r.Vernacular} ({vernacularDetail})");
        if (r.WordFormingCharacters.Count > 0)
            sb.AppendLine($"  Word-forming beyond letters: {string.Join(" ", r.WordFormingCharacters)}");
        if (!string.IsNullOrEmpty(r.WordFormingNotice))
            sb.AppendLine($"  Notice: {r.WordFormingNotice}");
        sb.AppendLine($"  Analysis:   {r.Analysis}");
        sb.AppendLine("  " + r.SemanticDomainsNote);
        sb.AppendLine();
        sb.AppendLine("Next: motif project initialize --project \"" + r.FwDataPath + "\" --confirm \"" +
            "Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?\"");
        return sb.ToString();
    }

    internal static string RenderIdConvert(IdConvertResponse response)
    {
        var text = new StringBuilder();
        foreach (var item in response)
        {
            if (item.Code is null) text.AppendLine($"{item.Input}  guid {item.Guid}  canonical {item.Canonical}");
            else text.AppendLine($"{item.Input}  {item.Code}: {item.Message}");
        }
        return text.ToString();
    }

    internal static string RenderReportKindList(ReportKindListResponse response)
    {
        var text = new StringBuilder();
        if (response.Kinds.Count == 0)
        {
            text.AppendLine("No report kinds registered.");
            return text.ToString();
        }
        foreach (var kind in response.Kinds)
            text.AppendLine(kind.Kind + "  " + kind.Description);
        return text.ToString();
    }

    internal static string RenderReport(ReportResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine("Report");
        text.AppendLine("  Assessment: " + response.AssessmentId);
        text.AppendLine("  Kind:       " + response.Kind);
        if (response.GrammarExportFormat is { } format)
            text.AppendLine($"  Grammar format: {format.Name} v{format.Version}");
        text.AppendLine(response.Text);
        return text.ToString();
    }

    internal static string RenderTextInventory(TextInventoryResponse response)
    {
        var notCounted = response.NotCounted is not { } apart ? string.Empty
            : $"Not counted: {apart.Total:N0} Texts. {apart.Reason}" + Environment.NewLine +
              string.Concat(apart.Texts.Select(text => $"  {text.Title}  {text.Id:D}" + Environment.NewLine));
        notCounted += string.Concat((response.Warnings ?? []).Select(warning => "Warning: " + warning + Environment.NewLine));
        if (response.Texts.Count == 0)
            return (response.NotCounted is null ? "This Baseline has no Texts." + Environment.NewLine : string.Empty) + notCounted;
        return string.Join(Environment.NewLine, response.Texts.Select(text =>
            $"{text.Title}  {text.InterlinearizationPercent:0}% interlinearized  {text.Id:D}")) + Environment.NewLine +
            (response.NextCursor is { } next ? $"Showing {response.Texts.Count:N0} of {response.Total:N0} Texts. Next page: --cursor {next}" + Environment.NewLine : string.Empty) +
            notCounted;
    }

    internal static string RenderLexiconDocumentImport(LexiconDocumentImportResponse r)
    {
        var text = new StringBuilder();
        text.AppendLine(r.Mode == "staged"
            ? $"Staged {r.Staged:N0} new entr(ies) from lexicon '{r.GrammarName}' in Draft {r.DraftName} ({r.ProposalId}). Nothing was applied."
            : $"Dry run of lexicon '{r.GrammarName}': {r.Staged:N0} of {r.Entries:N0} entr(ies) would be staged. Nothing was written.");
        text.AppendLine($"  already in the project: {r.SkippedIdentical:N0}; superseded: {r.SkippedSuperseded:N0}; cannot be mapped: {r.UnmappedCount:N0}");
        text.AppendLine($"  source grammar fingerprint: {r.SourceGrammarFingerprint} (Motif does not compare it)");
        foreach (var item in r.Unmapped)
            text.AppendLine($"  unmapped {item.Id}  {item.Stem}: {item.Reason}");
        if (r.NearMatches is { } near)
        {
            text.AppendLine($"  {r.NearMatchCount:N0} stem(s) share form, category and gloss with an existing entry but differ in another part, so they are staged as separate entries:");
            foreach (var item in near)
                text.AppendLine($"  near-match {item.Id}  {item.Stem}: entry {item.ExistingEntry} from {item.Origin} differs in {item.Differs}");
        }
        if (r.NextCursor is { } next)
            text.AppendLine($"  More unmapped stems: --cursor {next} (and --limit <n>).");
        text.AppendLine(r.Mode == "staged"
            ? "  Next: review the Proposal, then a person applies it."
            : "  Next: repeat with --draft <name> to stage the entries in a Draft.");
        return text.ToString();
    }

    internal static string RenderRecordExport(RecordExportResponse r)
    {
        var text = new StringBuilder();
        text.AppendLine($"Wrote {r.WrittenCount:N0} of {r.RecordCount:N0} {r.RecordKind} record file(s) to {r.OutPath}. The project was not changed.");
        if (r.NotWrittenCount > 0) text.AppendLine($"  not written: {r.NotWrittenCount:N0}");
        text.AppendLine($"  left out of the file(s): {r.UnexportedCount:N0} value(s)");
        foreach (var item in r.Unexported)
            text.AppendLine($"  {item.Count:N0} x {item.Class}.{item.Field}: {item.Reason}");
        text.AppendLine(r.Next);
        return text.ToString();
    }

    private static string RenderRecordImportDir(RecordImportResponse r)
    {
        var d = r.Dir!;
        var text = new StringBuilder();
        text.AppendLine(r.Mode == "draft"
            ? $"Staged {r.OperationCount:N0} operation(s) from {d.Files:N0} file(s) in Draft {r.DraftName} ({r.ProposalId}). Nothing was applied."
            : $"Dry run of {d.Files:N0} file(s): {r.OperationCount:N0} operation(s) would be staged. Nothing was written.");
        text.AppendLine($"  created: {d.Created:N0}; updated: {d.Updated:N0}; unchanged: {d.Unchanged:N0}; refused: {d.Refused:N0}; refused changes: {r.RefusalCount - d.Refused:N0}; ignored: {d.Ignored:N0}");
        AppendIncomplete(text, r);
        text.AppendLine($"  manifest: {d.Manifest}");
        if (d.Source is not null || d.Revision is not null || d.Licence is not null)
            text.AppendLine($"  source: {d.Source}; revision: {d.Revision}; licence: {d.Licence}");
        if (d.Review is { } review)
        {
            text.AppendLine($"  review: {review.HomographsRenumbered:N0} existing entr(ies) renumbered; {review.BackReferenced:N0} existing entr(ies) gain back-references; {review.BatchEdges:N0} link(s) between files");
            foreach (var row in review.FirstHomographs)
                text.AppendLine($"  homograph {row.Entry}: {row.Before} -> {row.After}");
            foreach (var row in review.FirstBackReferences)
                text.AppendLine($"  back-reference {row.Entry}: {row.Variants} variant(s), {row.ComplexForms} complex form(s)");
        }
        if (r.Files is { } rows)
            foreach (var row in rows) text.AppendLine(ProjectionJson.SerializeLine(row));
        else text.AppendLine("  Rows: --rows lists the file rows, one JSON line each; --refused-only lists the refused ones.");
        if (r.NextCursor is { } nextRows) text.AppendLine($"  More: --cursor {nextRows}");
        return text.ToString();
    }

    internal static string RenderRecordImport(RecordImportResponse r)
    {
        if (r.Dir is not null) return RenderRecordImportDir(r);
        var text = new StringBuilder();
        text.AppendLine(r.Mode == "draft"
            ? $"Staged {r.OperationCount:N0} operation(s) from the {r.RecordKind} file in Draft {r.DraftName} ({r.ProposalId}); {r.RefusalCount:N0} change(s) refused and not staged. Nothing was applied."
            : $"Dry run of the {r.RecordKind} file: {r.ChangeCount:N0} change(s) lower to {r.OperationCount:N0} operation(s). Nothing was written.");
        text.AppendLine($"  record: {r.RecordId}; base: {r.BaseVerdict}{(r.AlreadyApplied == true ? " (already applied)" : "")}; refused: {r.RefusalCount:N0}");
        AppendIncomplete(text, r);
        AppendImportTally(text, "changes by field", r.ChangesByField);
        AppendImportTally(text, "operations by kind", r.OperationsByKind);
        AppendImportTally(text, "refusals by code", r.RefusalsByCode);
        foreach (var change in r.Changes ?? [])
            text.AppendLine($"  change {(change.Status == "refused" ? "REFUSED " + change.RefusalCode + " " : "")}{change.Kind}  {change.Class}.{change.Field}{(change.WritingSystem is null ? "" : "[" + change.WritingSystem + "]")}: " +
                $"{change.Old ?? "(none)"} -> {change.New ?? "(cleared)"}");
        foreach (var operation in r.Operations)
            text.AppendLine($"  op {operation.OperationId}  {operation.Kind}  {operation.Target}");
        foreach (var refusal in r.Refusals)
            text.AppendLine($"  refused {refusal.Code}  {refusal.Class}.{refusal.Field}: {refusal.Reason}");
        if (r.NextCursor is { } next)
            text.AppendLine(r.Changes is null
                ? $"  The changes, operations and refusals are listed by page: --cursor {next} (and --limit <n>)."
                : $"  More: --cursor {next}");
        return text.ToString();
    }

    private static void AppendIncomplete(StringBuilder text, RecordImportResponse r)
    {
        if (r.Incomplete is not { } incomplete) return;
        text.AppendLine($"  INCOMPLETE: {incomplete.Count:N0} new record(s) {(r.Mode == "draft" ? "will" : "would")} be made without part of their file.");
        foreach (var item in incomplete.First)
            text.AppendLine($"    {item.Path}: {item.Refused:N0} change(s) refused" +
                (item.Missing is { Count: > 0 } missing ? $" ({string.Join(", ", missing)})" : ""));
    }

    private static void AppendImportTally(StringBuilder text, string title, RecordImportTally? tally)
    {
        if (tally is null || tally.Items.Count == 0 && tally.Omitted == 0) return;
        text.Append("  ").Append(title).Append(": ")
            .Append(string.Join("; ", tally.Items.Select(item => $"{item.Name} {item.Count:N0}")))
            .AppendLine(tally.Omitted > 0 ? $" (+{tally.Omitted:N0} more)" : "");
    }

    internal static string RenderWritingSystems(WritingSystemsResponse response)
    {
        if (!response.HasBaseline) return "No Baseline yet. Run: motif baseline capture --project <fwdata>" + Environment.NewLine;
        var text = new StringBuilder();
        foreach (var ws in response.WritingSystems)
        {
            text.AppendLine($"{ws.Kind} {ws.Position + 1}: {ws.Name} ({ws.Id}, {ws.Abbreviation}){(ws.IsDefault ? " [default]" : "")}");
            text.AppendLine($"  {ws.FontFamily}; {(ws.RightToLeft ? "right to left" : "left to right")}; features: {ws.FontFeatures}");
            foreach (var size in ws.StyleSizes) text.AppendLine($"  {size.Key}: {size.Value.ToString(CultureInfo.InvariantCulture)} pt");
        }
        foreach (var warning in response.Warnings ?? []) text.AppendLine("warning: " + warning);
        text.AppendLine("Change fonts and direction in FieldWorks: Format > Set up Vernacular/Analysis Writing Systems; sizes: Format > Styles.");
        return text.ToString();
    }

    internal static string RenderStatus(StatusResponse r)
    {
        var text = new StringBuilder();
        text.AppendLine($"Project: {r.ProjectPath}");
        text.AppendLine($"FLEx open: {(r.FlexOpen ? "yes (close FieldWorks before Apply or undo)" : "no")}");
        text.AppendLine($"External changes: {(r.ExternalChangeDetected ? "yes (recapture baseline before Apply)" : "no")}");
        text.AppendLine($"Store state: {r.CacheState}");
        if (r.ActiveJob is { } job)
        {
            var eta = job.EtaSeconds is { } s ? $", eta {s}s" : "";
            text.AppendLine($"Active job: {job.Id} (step {job.Step}/{job.TotalSteps}{eta}, safe to close: {(job.SafeToClose ? "yes" : "no")})");
        }
        else
        {
            text.AppendLine("Active job: none");
        }
        if (r.LastSavedChange is { } change)
            text.AppendLine($"Last saved change: {change.Name} at {change.Timestamp} (applied: {(change.Applied ? "yes" : "no")})");
        else
            text.AppendLine("Last saved change: none");
        text.AppendLine($"Pending undo points: {r.PendingUndoCount}");
        if (r.ReconciliationNeeded)
            text.AppendLine("Warning: an earlier Apply needs reconciliation; inspect the project before retrying.");
        if (r.StaleLocksCleared > 0)
            text.AppendLine($"Stale Trial locks cleared: {r.StaleLocksCleared}");
        if (!string.IsNullOrWhiteSpace(r.StoreProblem))
            text.AppendLine($"Store: {r.StoreProblem}");
        if (!string.IsNullOrWhiteSpace(r.RepairSummary))
            text.AppendLine($"Repair: {r.RepairSummary}");
        if (!string.IsNullOrWhiteSpace(r.NextCommand))
            text.AppendLine($"Next: {r.NextCommand}");
        return text.ToString();
    }

    internal static string RenderUndo(UndoResponse r)
    {
        var text = new StringBuilder();
        text.AppendLine($"Undid Apply for Proposal {r.ProposalId} (restore point from {r.PointCreatedUtc:u}).");
        text.AppendLine($"Restored {r.FwDataPath} and put back {r.ProposalRows} Proposal row(s). The restore point has been removed.");
        if (r.KeptProjectFile is not null)
            text.AppendLine($"The replaced project file was kept at {r.KeptProjectFile}.");
        text.AppendLine($"Next: run `motif status --project \"{r.FwDataPath}\"` or `motif baseline capture --project \"{r.FwDataPath}\"`.");
        return text.ToString();
    }

    internal static string RenderReportProblem(ReportProblemResponse r)
    {
        var text = new StringBuilder();
        text.AppendLine("Problem report (local redacted bundle — nothing sent)");
        text.AppendLine($"Motif: {r.MotifVersion}");
        text.AppendLine($"Runtime: {r.Runtime} | OS: {r.OperatingSystem}");
        text.AppendLine($"Project: {r.ProjectLabel}");
        if (r.CacheState is not null)
            text.AppendLine($"FLEx open: {(r.FlexOpen == true ? "yes" : "no")} | External changes: {(r.ExternalChangeDetected == true ? "yes" : "no")} | Store state: {r.CacheState} | Pending undo: {r.PendingUndoCount ?? 0}");
        if (r.ReconciliationNeeded == true)
            text.AppendLine("Reconciliation needed: yes");
        text.AppendLine($"Redacted categories: {string.Join(", ", r.StrippedCategories)}");
        if (r.RedactedLogLines.Count > 0)
        {
            text.AppendLine("Recent redacted log lines:");
            foreach (var line in r.RedactedLogLines)
                text.AppendLine("  " + line);
        }
        text.AppendLine(r.Summary);
        return text.ToString();
    }
}
