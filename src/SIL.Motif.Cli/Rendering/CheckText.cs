using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Cli.Rendering;

internal static class CheckText
{
    internal static string Render(CheckResponse check)
    {
        var text = new StringBuilder();
        var page = check.Page ?? CheckPage.Build(check);
        foreach (var line in page.ToLines())
            text.AppendLine(line);
        text.AppendLine();
        text.AppendLine("Details:");
        void Line(FormattableString line) => text.AppendLine(line.ToString(CultureInfo.InvariantCulture));
        void Rows<T>(string title, CheckRows<T> rows, Func<T, string> row)
        {
            Line($"{title}: {rows.Total}");
            foreach (var item in rows.Rows.Take(CheckResponse.RowsShown)) text.AppendLine("  " + row(item));
            if (rows.Total > CheckResponse.RowsShown)
                Line($"  and {rows.Total - CheckResponse.RowsShown} more; --json lists every one");
        }

        Line($"Check of {check.Draft} ({check.Revision}) against the {(check.ComparedWith == "baseline" ? "Baseline" : "saved project")}.");
        var reuseDetails = new List<string>();
        if (check.WordsParsedBefore is { } parsedBefore && check.WordsReusedBefore is { } reusedBefore)
            reuseDetails.Add($"before forms: {reusedBefore} reused, {parsedBefore} parsed");
        if (check.WordsParsedAfter is { } parsedAfter)
            reuseDetails.Add($"after forms parsed: {parsedAfter}");
        if (!string.IsNullOrWhiteSpace(check.BeforeReuseReason))
            reuseDetails.Add($"before reuse: {check.BeforeReuseReason}");
        var reuseSuffix = reuseDetails.Count == 0 ? "" : $" ({string.Join("; ", reuseDetails)})";
        Line($"{check.Words} words; before readings from stored evidence: {check.BeforeFromStore}{reuseSuffix}.");
        if (check.GateSetsNotRead.Count > 0)
            Line($"Gate sets not read without a Baseline: {string.Join(", ", check.GateSetsNotRead)}.");
        if (check.PatternsNotRead is { } unread) text.AppendLine(unread);
        Rows("Words that stopped parsing", check.StoppedParsing, Readings);
        Rows("Words that lost an approved reading", check.LostApproved, Readings);
        if (check.UnlistedGold is { } unlistedGold)
        {
            Line($"Unlisted gold/approved words: {unlistedGold.Checked} of {unlistedGold.TotalUnlisted} checked ({unlistedGold.Selection}); {unlistedGold.Losses.Count} lost a reading.");
            if (unlistedGold.Skipped > 0)
                Line($"  {unlistedGold.Skipped} unlisted gold/approved word(s) were not checked.");
            if (unlistedGold.Note is { } note)
                text.AppendLine("  " + note);
            foreach (var loss in unlistedGold.Losses.Take(CheckResponse.RowsShown))
            {
                var kindLabel = loss.Kind switch
                {
                    "stopped-parsing" => "stopped parsing",
                    "lost-approved" => "lost an approved reading",
                    _ => "lost a reading",
                };
                Line($"  {loss.Word} ({kindLabel}): {string.Join(" | ", loss.LostReadings)}");
            }
            if (unlistedGold.Losses.Count > CheckResponse.RowsShown)
                Line($"  and {unlistedGold.Losses.Count - CheckResponse.RowsShown} more; --json lists every one");
            foreach (var cause in unlistedGold.Causes.Take(TrialGateEvaluation.MaxNamedLostCauses))
            {
                var approved = cause.ApprovedWordCount > 0 ? $" ({cause.ApprovedWordCount} approved)" : "";
                Line($"  cause {cause.Cause}: {cause.WordCount} word(s){approved} -- {cause.DeclarationLine(LostReadingCauses.ReasonPlaceholder)}");
            }
            if (unlistedGold.Causes.Count > TrialGateEvaluation.MaxNamedLostCauses)
                Line($"  and {unlistedGold.Causes.Count - TrialGateEvaluation.MaxNamedLostCauses} more cause(s); --json lists every one");
        }
        if (check.DroppedGrammar is { } dropped)
        {
            if (!dropped.Checked)
                text.AppendLine((dropped.CheckNotNeeded ? "Dropped grammar did not need a check: "
                    : "Dropped grammar was not checked: ") + dropped.NotCheckedReason);
            else
            {
                Line($"Grammar the parser drops because of the Draft: {dropped.Introduced.Count + dropped.OmittedFindings}");
                AssessmentTextRenderer.AppendFindings(text, dropped);
                if (dropped.PreExisting > 0)
                    Line($"  {dropped.PreExisting} dropped finding(s) were already in the Baseline's grammar.");
            }
        }
        if (check.HermitCrabDrops is { } unreadable)
            foreach (var line in unreadable.Describe()) text.AppendLine(line);
        if (check.Hold is { } hold) text.AppendLine("Held: " + hold);
        Rows("No reading before or after; a Trial holds on these unless --expect-open declares them", check.OpenWords,
            word => word);
        Rows("Same reading, other form", check.SameReading, row => $"{row.Word}: {row.Before} -> {row.After}");
        if (check.AllomorphChanges is { Total: > 0 } allomorphChanges)
            Rows("Allomorph changed (not a lost reading)", allomorphChanges,
                row => $"{row.EntryId}: {row.OldAllomorphId} -> {row.NewAllomorphId}, {row.Count} word{(row.Count == 1 ? "" : "s")} (e.g. {row.ExampleWord})");
        if (check.SenseReduced is { Total: > 0 } senseReduced)
            Rows("Senses narrowed (not a lost reading)", senseReduced,
                row => $"{row.EntryId}: {row.RemovedSenseIds.Count} sense{(row.RemovedSenseIds.Count == 1 ? "" : "s")} removed from reading, {row.Count} word{(row.Count == 1 ? "" : "s")} (e.g. {row.ExampleWord})");
        Rows("Words that gained other readings", check.Gained,
            row => $"{row.Word} ({row.Before} -> {row.After}{(row.Note is null ? "" : $"; {row.Note}")}): " + string.Join(" | ", row.Readings));
        if (check.NegativeSetConflicts is { Total: > 0 } conflicts)
        {
            Rows("Gained words in declared negative review word sets", conflicts,
                row => $"{row.Word} (set: {string.Join(", ", row.SetIds)}): " + string.Join(" | ", row.Readings));
            text.AppendLine("  To settle: change the Draft, or correct the list if the word is good.");
        }
        Rows("Words that lost other readings", check.Lost, Readings);
        if (check.SameTextOtherObjects > 0)
            Line($"Words with readings that read the same but name other objects: {check.SameTextOtherObjects}");
        Rows("Words with a further reading a Trial would hold", check.Doubled, row => $"{row.Word}: {row.Before} -> {row.After}");
        if (check.Never.Named == 0)
            Line($"Never-forms: 0 judged, none named.");
        else
        {
            Line($"Never-forms: {check.Never.Judged} of {check.Never.Named} judged, {check.Never.Parsing.Count} parse.");
            foreach (var row in check.Never.Parsing) text.AppendLine("  parses " + Readings(row));
            foreach (var row in check.Never.Unknown) Line($"  unknown {row.Word}: {row.Why}");
            if (check.Never.Unkept is { Count: > 0 } unkept)
                Line($"  Notice: {unkept.Count} never-form(s) are not in any active negative review word set ([gate] word-sets). To keep them for future Trials (after confirming each word is wrong): {unkept.KeepCommand}");
        }
        Rows("Unknown, in neither list above", check.Unknown, row => $"{row.Word}: {row.Why} ({row.Side})");
        Rows("Words with no reading before (or unsegmentable before) and after", check.NoReading, word => word);
        if (check.RefusedListedStemGuesses is { Total: > 0 } refusedGuesses)
            Rows("Words with a guess refused (matched a listed stem)", refusedGuesses,
                row => row.NoReading
                    ? $"{row.Word}: no reading; refused guess matched listed stem {string.Join(", ", row.Stems)}"
                    : $"{row.Word}: refused guess matched listed stem {string.Join(", ", row.Stems)}");
        if (check.AlreadyBuilt.Total > 0)
            Rows("Warnings, not abstract but already built", check.AlreadyBuilt, row =>
                $"'{row.Word}' is not abstract, but the grammar already builds it from {string.Join(" + ", row.Components)} " +
                $"({row.Reading}), so the parser reads it twice. Compose it again with abstract true, or change the rules " +
                "if that reading is wrong.");
        if (check.AlreadyBuiltNotTold.Total > 0)
            Rows("Not abstract, and not told whether already built", check.AlreadyBuiltNotTold,
                row => $"{row.Word}: {row.Why}");
        if (check.MissingValues is { } missing)
            Rows("Notices, a new stem without a value its like stems have", missing, row =>
                $"{row.PartOfSpeech}{(row.InflectionClass is { } inflectionClass ? ", class " + inflectionClass : "")}: " +
                $"no {row.Feature} on {row.Added} new ({string.Join(", ", row.Entries)}" +
                $"{(row.Added > row.Entries.Count ? $" and {row.Added - row.Entries.Count} more" : "")}); " +
                $"{row.WithValue} of {row.Stems} other live stems have one.");
        if (check.CategoryMoveDrops is { } drops)
            Rows("Notices, metadata dropped by a part-of-speech change", drops, row =>
                $"'{row.Stem}' [{row.AnalysisId}]: dropped {row.ItemKind} {row.Name}" +
                (row.Value is { Length: > 0 } value ? $"={value}" : "") + ".");
        if (check.UnmarkedVariants is { Total: > 0 } unmarkedVariants)
            Rows("Notices, new listed form or variant entry reads as multiple values of one feature", unmarkedVariants, row =>
                $"{row.Word}: {row.ReadingCount} readings that differ only in {row.Feature} ({string.Join(", ", row.Values)}); the entry names no {row.Feature}.");
        if (check.MeaningLosses is { TotalChanges: > 0 } meaningLosses)
        {
            static string UsesText(long? uses) => uses switch
            {
                null => "uses unknown",
                1 => "1 use",
                { } count => $"{count.ToString(CultureInfo.InvariantCulture)} uses",
            };
            static string KindText(MeaningLossKind kind) => kind switch
            {
                MeaningLossKind.RemovedEntry => "Entry removed",
                MeaningLossKind.RemovedSense => "Sense removed",
                _ => "Sense gloss dropped",
            };
            static string PartsText(IReadOnlyList<MeaningLossGlossPart> parts) =>
                string.Join(", ", parts.Select(p => $"{p.Ws}:\"{p.Text}\""));
            if (!meaningLosses.ReadingsAvailable)
                Line($"Meaning changes (advisory; saved readings unavailable): {meaningLosses.TotalChanges}");
            else
                Line($"Meaning changes (advisory): {meaningLosses.TotalChanges} change(s), {meaningLosses.TotalWords} word(s) ({UsesText(meaningLosses.TotalUses)}), {meaningLosses.NowhereElseWords} nowhere else ({UsesText(meaningLosses.NowhereElseUses)})");
            foreach (var change in meaningLosses.Changes.Take(CheckResponse.RowsShown))
            {
                Line($"  {KindText(change.Kind)} on {change.Headword} ({change.TargetId}) — dropped {PartsText(change.Dropped)}: {change.TotalWords} word(s) ({UsesText(change.TotalUses)}), {change.NowhereElseWords} nowhere else");
                foreach (var word in change.Words.Take(CheckResponse.RowsShown))
                {
                    var texts = word.Texts.Count == 0 ? "unknown source"
                        : string.Join(", ", word.Texts.Select(t => $"{t.Title} ({t.Uses.ToString(CultureInfo.InvariantCulture)})")) +
                          (word.TextsTotal > word.Texts.Count ? $" and {word.TextsTotal - word.Texts.Count} more" : "");
                    var status = word.NowhereElse ? "nowhere else" : "supplied elsewhere";
                    var estimated = word.AfterMeasured ? "" : ", estimated";
                    var droppedText = word.Dropped.Count == 0 ? "" : $" dropped [{PartsText(word.Dropped)}]";
                    text.AppendLine($"    {word.Word} ({UsesText(word.Uses)}, {status}{estimated}):{droppedText} from {texts}");
                }
                if (change.TotalWords > Math.Min(change.Words.Count, CheckResponse.RowsShown))
                    Line($"    and {change.TotalWords - Math.Min(change.Words.Count, CheckResponse.RowsShown)} more (meaningLosses is capped at {MeaningLossSummary.CheckChangesKept} changes, {MeaningLossSummary.CheckWordsKept} words per change, and {MeaningLossSummary.TextsPerWordKept} Texts per word)");
            }
            if (meaningLosses.OmittedChanges > 0)
                Line($"  and {meaningLosses.OmittedChanges} more meaning change(s) (meaningLosses is capped at {MeaningLossSummary.CheckChangesKept} changes, {MeaningLossSummary.CheckWordsKept} words per change, and {MeaningLossSummary.TextsPerWordKept} Texts per word)");
            if (meaningLosses.SourceNote is { } note)
                text.AppendLine("  Note: " + note);
        }
        foreach (var warning in check.ParserWarnings.Take(CheckResponse.RowsShown)) text.AppendLine(warning);
        if (check.ParserWarnings.Count > CheckResponse.RowsShown)
            Line($"and {check.ParserWarnings.Count - CheckResponse.RowsShown} more parser warnings; --json lists every one");
        var work = check.ParserWork;
        var reasons = new (int Count, string Why)[]
        {
            (work.LeftOut.StoppedOnlyAfter, "finished before and stopped after"), (work.LeftOut.Stopped, "stopped by a limit"),
            (work.LeftOut.NoAnswer, "without an answer"), (work.LeftOut.NoBaseline, "not parsed before"),
            (work.LeftOut.NotMeasured, "not parsed after"), (work.LeftOut.NoCount, "without a work count"),
            (work.LeftOut.Screened, "screened out on a side"),
        }.Where(item => item.Count > 0).Select(item => $"{item.Count} {item.Why}").ToArray();
        var leftOut = reasons.Length == 0 ? "" : "; left out: " + string.Join(", ", reasons);
        var inPart = work.GrammarLoadedInPart ? "; the grammar loaded in part" : "";
        Line($"Parser work over {work.Words} rows: {work.Before} -> {work.After}{leftOut}{inPart}.");
        Line($"Summary: {check.Summary}");
        text.AppendLine(check.Authorizes);
        var written = check.MegabytesWritten is { } megabytes
            ? megabytes.ToString("0.##", CultureInfo.InvariantCulture) + " MB written" : "MB written not measured here";
        var phaseSummary = check.Phases is { Count: > 0 } phases
            ? " [" + string.Join(", ", phases.Select(phase => $"{ShortPhaseName(phase.Name)} {phase.Seconds.ToString("0.##", CultureInfo.InvariantCulture)}s")) + "]"
            : "";
        Line($"Cost: {check.Seconds} s, {written}{phaseSummary}.");
        return text.ToString();
    }

    private static string ShortPhaseName(string name) => name switch
    {
        CheckPhaseNames.ApplyDraft => "apply",
        CheckPhaseNames.ParseBefore => "before",
        CheckPhaseNames.ParseAfter => "after",
        CheckPhaseNames.GrammarChecks => "checks",
        CheckPhaseNames.Waiting => "wait",
        _ => name,
    };

    private static string Readings(CheckReadings row) => row.Word + ": " + string.Join(" | ", row.Readings);
}
