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

/// <summary>Human text renderers for Grammar Decision Record (Guide) responses.</summary>
internal static class GuideTextRenderer
{
    internal static string RenderGdrList(GdrListResponse response)
    {
        if (!response.HasBaseline) return "No Baseline yet. Capture a Baseline before reading or adding to the Grammar Guide: motif baseline capture --project <fwdata>. Then add a new project's first section with guide add." + Environment.NewLine;
        if (response.Records.Count == 0) return "This project has no Grammar Guide." + Environment.NewLine;
        var text = new StringBuilder();
        foreach (var record in response.Records) text.AppendLine($"{record.Abbreviation}  {record.Title}");
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        CliTextFormatting.AppendPageFooter(text, response.Out, response.NextCursor, response.NextStep, response.Records.Count, response.Total ?? response.Records.Count);
        return text.ToString();
    }

    internal static string RenderGdrDecideBatch(GdrDecideBatchResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine(response.Staged
            ? $"Staged {response.Rows.Count} decision(s) in {response.DraftName} ({response.OperationCount} operation(s))."
            : $"Dry run: {response.Rows.Count} decision(s) read cleanly and nothing was staged.");
        foreach (var row in response.Rows)
        {
            text.AppendLine($"line {row.Row} {row.Abbreviation}: {row.Entry}");
            if (row.UnlinkedProposalObjectCount > 0)
                text.AppendLine(UnlinkedProposalObjectsWarning(row.Abbreviation, row.UnlinkedProposalObjects, row.UnlinkedProposalObjectCount));
        }
        if (response.StylesCreated.Count > 0)
            text.AppendLine($"Also creates the FieldWorks standard style(s) the project lacks: {string.Join(", ", response.StylesCreated)}.");
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        if (response.Staged) text.AppendLine($"Apply it with the rest of {response.DraftName}.");
        return text.ToString();
    }

    private static string UnlinkedProposalObjectsWarning(string abbreviation, IReadOnlyList<GdrUnlinkedObject> objects, int count) =>
        $"warning: {abbreviation} links none of the {count:N0} object(s) this Proposal changes, so the decision may be under the wrong section: " +
        string.Join("; ", objects.Select(item => $"{item.Id} ({string.Join(", ", item.OperationKinds)})")) +
        (count > objects.Count ? $"; and {count - objects.Count:N0} more" : "") +
        ". Link them from the section with guide edit, or file the decision under a section that links them.";

    internal static string RenderGdrEditBatch(GdrEditBatchResponse response)
    {
        var text = new StringBuilder();
        var changed = response.Rows.Count(row => row.Status == "changed");
        var unchanged = response.Rows.Count(row => row.Status == "unchanged");
        text.AppendLine(response.Staged
            ? $"Staged {changed} changed section(s) ({unchanged} unchanged) in {response.DraftName} ({response.OperationCount} operation(s))."
            : $"No section changed ({unchanged} unchanged); nothing was staged in {response.DraftName}.");
        foreach (var row in response.Rows)
        {
            var label = row.Abbreviation is { Length: > 0 } abbr ? abbr : row.Section;
            var detail = row.Status switch
            {
                "changed" => $"changed ({string.Join(", ", row.Fields)})",
                "refused" => $"refused: {row.Reason}",
                _ => row.Status,
            };
            text.AppendLine($"line {row.Row} {label}: {detail}");
        }
        if (response.StylesCreated.Count > 0)
            text.AppendLine($"Also creates the FieldWorks standard style(s) the project lacks: {string.Join(", ", response.StylesCreated)}.");
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        if (response.Staged) text.AppendLine($"Apply it with the rest of {response.DraftName}.");
        return text.ToString();
    }

    internal static string RenderGdrEdit(GdrEditResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine(response.Fields.Count == 0
            ? $"{response.Abbreviation}: the Markdown matches the section, so nothing was staged in {response.DraftName}."
            : $"{response.Abbreviation}: staged {string.Join(", ", response.Fields)} in {response.DraftName} ({response.OperationCount} operation(s)).");
        if (response.StylesCreated.Count > 0)
            text.AppendLine($"Also creates the FieldWorks standard style(s) the project lacks: {string.Join(", ", response.StylesCreated)}.");
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        if (response.UnlinkedProposalObjectCount > 0)
            text.AppendLine(UnlinkedProposalObjectsWarning(response.Abbreviation, response.UnlinkedProposalObjects, response.UnlinkedProposalObjectCount));
        if (response.Fields.Count > 0)
            text.AppendLine($"Preview it with 'guide show {response.Abbreviation} --as-of {response.DraftName}'; Apply it with the rest of {response.DraftName}.");
        return text.ToString();
    }

    internal static string RenderGdrRefresh(GdrRefreshTablesResponse response)
    {
        var text = new StringBuilder();
        foreach (var section in response.Sections)
            foreach (var table in section.Tables)
                text.AppendLine(table.Outcome == "saved"
                    ? $"{section.Abbreviation} {table.QueryId}: saved {table.RowsSaved} of {table.RowsInAll:N0} row(s) ({table.Message})."
                    : $"{section.Abbreviation} {table.QueryId}: {table.Outcome}, {table.Message}");
        if (response.Sections.Count == 0) text.AppendLine("No section has a query block, so there is no table to save.");
        if (response.StylesCreated.Count > 0)
            text.AppendLine($"Also creates the FieldWorks standard style(s) the project lacks: {string.Join(", ", response.StylesCreated)}.");
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        text.AppendLine(response.DraftName is null
            ? "Nothing was staged."
            : $"Staged {response.OperationCount} operation(s) in {response.DraftName}; Apply it with the rest of {response.DraftName}.");
        return text.ToString();
    }

    internal static string RenderGdrAdd(GdrAddResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{response.Abbreviation}: staged a new section{(response.ListCreated ? " and the Grammar Guide list" : "")} " +
            $"in {response.DraftName} ({response.OperationCount} operation(s)); its id is {response.Id}.");
        if (response.StylesCreated.Count > 0)
            text.AppendLine($"Also creates the FieldWorks standard style(s) the project lacks: {string.Join(", ", response.StylesCreated)}.");
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        text.AppendLine($"Apply {response.DraftName}, then run 'baseline capture --project <fwdata>'; 'guide show {response.Abbreviation}' and 'guide check' read the Baseline.");
        return text.ToString();
    }

    internal static string RenderGuideSourceAdd(GuideSourceAddResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Staged the {response.Kind} source '{response.Title}' as {response.Id} in {response.DraftName} ({response.OperationCount} operation(s))" +
            (response.ListCreated ? "; it also creates the 'Guide Sources' list." : response.KindCreated ? "; it also adds the kind to the list." : "."));
        text.AppendLine($"Cite it from a section: guide source link <section-id> {response.Id} --project <fwdata>. Apply, then run 'baseline capture --project <fwdata>'; 'guide source list' reads the Baseline.");
        return text.ToString();
    }

    internal static string RenderGuidePatternAdd(GuidePatternAddResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Staged the ambiguity pattern {response.Id} under {(response.Abbreviation.Length > 0 ? response.Abbreviation : response.Section)} " +
            $"in {response.DraftName} ({response.OperationCount} operation(s), stamp {response.Stamp}).");
        foreach (var form in response.Forms) text.AppendLine($"  {form.Id}  {form.Name}");
        text.AppendLine("Apply, then run 'baseline capture --project <fwdata>'; 'query guide --select +patterns' reads the Baseline.");
        return text.ToString();
    }

    internal static string RenderGuidePatternRetire(GuidePatternRetireResponse response) =>
        $"Staged the retirement of pattern {response.Pattern} in {response.DraftName} ({response.OperationCount} operation(s)). " +
        "Apply, then run 'baseline capture --project <fwdata>'; a retired pattern counts for nothing and nothing is deleted." + Environment.NewLine;

    internal static string RenderGuidePatternApprove(GuidePatternApproveResponse response) =>
        $"Staged the approval of pattern {response.Pattern} in {response.DraftName} ({response.OperationCount} operation(s)). " +
        "Apply, then run 'baseline capture --project <fwdata>'; an approved pattern shows approved in 'query guide --select +patterns'." + Environment.NewLine;

    internal static string RenderGuideReaffirm(GuideReaffirmResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Staged the reaffirmation of {response.Total} ambiguity pattern(s) in {response.DraftName} ({response.OperationCount} operation(s)); reason: {response.Reason}");
        foreach (var pattern in response.Patterns)
            text.AppendLine($"  {pattern.Pattern}  {(pattern.Abbreviation.Length > 0 ? pattern.Abbreviation : pattern.Section)}  changed: {pattern.Why}");
        if (response.Total > response.Patterns.Count) text.AppendLine($"  ... and {response.Total - response.Patterns.Count} more.");
        text.AppendLine("Finalize, dry-run and apply as usual; the Trial report counts the reaffirmations with their reasons.");
        return text.ToString();
    }

    internal static string RenderGuideSourceLink(GuideSourceLinkResponse response)
    {
        var section = response.Abbreviation.Length > 0 ? response.Abbreviation : response.Section;
        return response.Result == "unchanged"
            ? $"{section} already cites '{response.Title}'{(response.At is null ? "" : " at " + response.At)}; nothing staged." + Environment.NewLine
            : $"Staged a citation of '{response.Title}'{(response.At is null ? "" : " at " + response.At)} in {section} ({response.DraftName}, {response.OperationCount} operation(s)). " +
              "Apply, then run 'baseline capture --project <fwdata>'." + Environment.NewLine;
    }

    internal static string RenderGuideSourceLinkBatch(GuideSourceLinkBatchResponse response)
    {
        var text = new StringBuilder();
        var changed = response.Rows.Count(row => row.Result == "changed");
        text.AppendLine(response.DraftName is null
            ? $"Every citation is already there ({response.Rows.Count} unchanged); nothing was staged."
            : $"Staged {changed} citation(s) ({response.Rows.Count - changed} unchanged) in {response.DraftName} ({response.OperationCount} operation(s)).");
        foreach (var row in response.Rows)
        {
            var section = row.Abbreviation.Length > 0 ? row.Abbreviation : row.Section;
            text.AppendLine($"line {row.Row} {section}: {row.Result} '{row.Title}'{(row.At is null ? "" : " at " + row.At)}");
        }
        if (response.DraftName is not null) text.AppendLine("Apply, then run 'baseline capture --project <fwdata>'.");
        return text.ToString();
    }

    internal static string RenderGuideSourceList(GuideSourceListResponse response)
    {
        if (!response.HasBaseline)
            return response.Warnings.Count > 0
                ? string.Concat(response.Warnings.Select(warning => "warning: " + warning + Environment.NewLine))
                : "No Baseline yet. Capture a Baseline first: motif baseline capture --project <fwdata>." + Environment.NewLine;
        var text = new StringBuilder();
        text.AppendLine($"{response.Total} source(s).");
        foreach (var source in response.Items)
        {
            var detail = new[] { source.Citation, source.Url, source.Repo is null ? null : "repo " + source.Repo, source.Revision is null ? null : "rev " + source.Revision }
                .Where(part => part is not null);
            text.AppendLine($"  {source.Id}  {source.Kind}  {source.Title}" + (detail.Any() ? "  " + string.Join("; ", detail) : "") +
                (source.By is null ? "" : $"  by {source.By} ({source.Class})"));
            if (source.CitedBy.Count > 0)
                text.AppendLine("    cited by " + string.Join(", ", source.CitedBy.Select(c =>
                    (c.Abbreviation.Length > 0 ? c.Abbreviation : c.Id) + (c.At is null ? "" : " at " + c.At))));
            if (source.Problem is not null) text.AppendLine("    unreadable block: " + source.Problem);
        }
        foreach (var warning in response.Warnings) text.AppendLine("warning: " + warning);
        if (response.NextCursor is not null) text.AppendLine($"More: --cursor {response.NextCursor}");
        return text.ToString();
    }

    internal static string RenderGdrMove(GdrMoveResponse response) =>
        $"{response.Abbreviation}: staged a move with its subtree {(response.ParentId is null ? "to the top of the list" : "under " + response.ParentId)} " +
        $"in {response.DraftName} ({response.OperationCount} operation(s)); its number and id do not change." + Environment.NewLine +
        $"Preview it with 'guide show {response.Abbreviation} --as-of {response.DraftName}'; Apply it with the rest of {response.DraftName}, then run 'baseline capture --project <fwdata>'." + Environment.NewLine;

    private static string RenderGuideWording(GdrWordingScan scan)
    {
        var text = new StringBuilder();
        text.AppendLine(scan.HitCount == 0
            ? $"Read {scan.Scanned} section(s) or file(s); the wording is clean."
            : $"Read {scan.Scanned} section(s) or file(s); {scan.HitCount} wording hit(s) a reader of the grammar may not share.");
        foreach (var hit in scan.Hits)
            text.AppendLine($"  {hit.Section}{(hit.Line > 0 ? ":" + hit.Line.ToString(CultureInfo.InvariantCulture) : " (title)")}  '{hit.Text}'" +
                $"{(hit.Count > 1 ? $" x{hit.Count}" : "")}  {hit.Severity} {hit.Rule}: {hit.Reason} Use: {hit.Instead}.");
        if (scan.HitsOmitted > 0) text.AppendLine($"  ... {scan.HitsOmitted} more hit(s) are not listed; fix these and run it again.");
        return text.ToString();
    }

    internal static string RenderGdrCheck(GdrCheckResponse response)
    {
        if (!response.HasBaseline) return "Not measured: no Baseline yet. Capture a Baseline to check the Grammar Guide: motif baseline capture --project <fwdata>." + Environment.NewLine;
        var text = new StringBuilder();
        if (response.Wording is { } wording) return RenderGuideWording(wording);
        var counts = response.Counts;
        text.AppendLine(response.InSync switch
        {
            true => "The Grammar Guide is in sync with the grammar.",
            false => $"{response.Findings.Count + response.FindingsOmitted} Guide warning(s). The Grammar Guide is not in sync with the grammar.",
            null => "Not measured: whether the Grammar Guide is in sync with the grammar is not known.",
        });
        foreach (var missing in response.NotMeasured) text.AppendLine($"  Not measured: {missing.What} Run: {missing.Command}");
        text.AppendLine($"Read {counts.Records} record(s), {counts.Sections} section(s), {counts.Links} link(s); " +
            $"{counts.ExamplesChecked} of {counts.Examples} example word(s) settled by stored Trial or Assessment rows.");
        foreach (var kind in response.Coverage) text.AppendLine($"  {kind.Kind}: {kind.Covered} of {kind.Objects} have a section");
        if (response.QueryBlocks is { Count: > 0 } blocks)
        {
            text.AppendLine();
            text.AppendLine($"{blocks.Count} query block(s):");
            foreach (var block in blocks)
            {
                var place = block.Section is { Length: > 0 } ? $"{block.Gdr}, {block.Section}" : block.Gdr;
                var count = block.Rows is { } rows ? $"{(block.Complete == false ? "at least " : "")}{rows.ToString("N0", CultureInfo.InvariantCulture)} row(s)" : "no count";
                // A group-by block's rows are groups: the words and tokens beneath them say how much evidence there is.
                if (block.Words is { } words) count += $", {words.ToString("N0", CultureInfo.InvariantCulture)} word(s)";
                if (block.Tokens is { } tokens) count += $", {tokens.ToString("N0", CultureInfo.InvariantCulture)} token(s)";
                if (block.IndexBuilt) count += " (built the parse index)";
                var detail = block.Status switch
                {
                    GdrQueryBlockStatus.Ok => count,
                    GdrQueryBlockStatus.Skipped => "not run",
                    GdrQueryBlockStatus.Refused => block.Code ?? "refused",
                    GdrQueryBlockStatus.NotBuilt => "not built; run motif guide check --build",
                    _ => "failed",
                };
                text.AppendLine($"  {block.Id}  {place}  {block.Status}  {detail}  {block.Milliseconds.ToString("0.#", CultureInfo.InvariantCulture)} ms");
            }
        }
        if (response.Claims is { Count: > 0 } claims)
        {
            text.AppendLine();
            text.AppendLine($"{claims.Count} claim(s):");
            foreach (var claim in claims)
            {
                var place = claim.Section is { Length: > 0 } ? $"{claim.Gdr}, {claim.Section}" : claim.Gdr;
                text.AppendLine($"  {claim.Id}  {place}  {claim.Status}  {(claim.Status == GdrQueryBlockStatus.Ok ? claim.Message : claim.Code ?? claim.Message)}");
            }
        }
        if (response.Sections is { Count: > 0 } sections)
        {
            text.AppendLine();
            text.AppendLine($"{(response.SectionsTotal ?? sections.Count).ToString("N0", CultureInfo.InvariantCulture)} Guide section(s):");
            foreach (var section in sections)
            {
                var title = section.Title.Length > 0 && section.Title != section.Gdr ? $" {section.Title}" : "";
                var decision = section.Decision == GdrSectionDecision.None ? ""
                    : $"; decisions {section.Decisions} recorded{(section.DecisionsStaged > 0 ? $", {section.DecisionsStaged} staged" : "")}";
                text.AppendLine(section.Claims == 0
                    ? $"  {section.Gdr}{title}  {section.Status}{decision}"
                    : $"  {section.Gdr}{title}  {section.Status}  claims {section.ClaimsRun} of {section.Claims} ran; types {section.Words:N0}, tokens {section.Tokens:N0}: fit {section.Fits:N0}, " +
                      $"fit unverified {section.FitsUnverified:N0}, does not fit {section.DoesNotFit:N0}, unknown {(section.UnknownPredicted + section.Unknown):N0} " +
                      $"(predicted {section.UnknownPredicted:N0})" + (section.Findings > 0 ? $"; {section.Findings} finding(s)" : "") + decision);
            }
        }
        if (response.Remainder is { } remainder)
        {
            text.AppendLine();
            text.AppendLine(remainder.NotChecked is { } why
                ? $"Words no section covers: not checked ({why})."
                : $"Words no section covers: {(remainder.Complete == false ? "at least " : "")}{remainder.Types:N0} of {remainder.CorpusTypes:N0} type(s), {remainder.Tokens:N0} of {remainder.CorpusTokens:N0} token(s); " +
                  $"{remainder.ClaimsCounted} claim(s) counted{(remainder.ClaimsNotCounted > 0 ? $", {remainder.ClaimsNotCounted} not run, so their words stay in the remainder" : "")}.");
        }
        if (response.Out is not null || response.NextCursor is not null)
            CliTextFormatting.AppendPageFooter(text, response.Out, response.NextCursor, response.NextStep, response.Sections?.Count ?? 0, response.SectionsTotal ?? 0);
        foreach (var finding in response.Findings)
        {
            text.AppendLine();
            text.AppendLine($"warning {finding.Code}: {finding.Message}");
            if (finding.Subjects.Count > 0)
                text.AppendLine("  " + string.Join(", ", finding.Subjects) + (finding.Count > finding.Subjects.Count ? $", and {finding.Count - finding.Subjects.Count} more" : ""));
        }
        if (response.FindingsOmitted > 0)
            text.AppendLine().AppendLine($"{response.FindingsOmitted} more warning(s) are not shown on this page to keep it within the read budget; write them all with --out <file> (MCP: out).");
        if (response.IsStale) text.AppendLine().AppendLine("The project was saved since this Baseline, so capture a new one for a current check.");
        if (response.Timing is { } timing) text.AppendLine().AppendLine($"Opened the Baseline in {timing.LoadMilliseconds} ms; checked in {timing.CheckMilliseconds} ms.");
        return text.ToString();
    }

    internal static string RenderGdrShow(GdrShowResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"{response.Record.Abbreviation}  {response.Record.Title}");
        if (response.Record.Description.Length > 0) text.AppendLine(response.Record.Description);
        foreach (var paragraph in response.Discussion)
        {
            text.AppendLine();
            text.AppendLine(string.Concat(paragraph.Runs.Select(run => run.Text)));
        }
        var links = response.Discussion.SelectMany(paragraph => paragraph.Runs).Where(run => run.Target is not null).ToArray();
        if (links.Length > 0) text.AppendLine();
        foreach (var run in links)
        {
            var target = run.Target!;
            text.AppendLine(target.State switch
            {
                GdrLinkState.Resolved => $"Link '{run.Text}' -> {target.Kind}: {target.Name}" + (target.Description.Length > 0 ? $" ({target.Description})" : ""),
                GdrLinkState.External => $"Link '{run.Text}' -> {target.Name}",
                _ => $"Link '{run.Text}' is broken: its target is not in this project.",
            });
        }
        CliTextFormatting.AppendPageFooter(text, response.Out, response.NextCursor, response.NextStep, response.Discussion.Count,
            response.Total ?? response.Discussion.Count);
        return text.ToString();
    }
}
