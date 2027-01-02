using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Renders the shared Trial review without changing its evidence.</summary>
public static class TrialReviewTextRenderer
{
    private const int TextListLimit = 10;
    private const int RegressionTextWords = 2;

    /// <summary>Renders a saved report, pending Trial, or absence of a Trial.</summary>
    public static string Render(TrialReviewResult result) => result switch
    {
        NoTrialResult none => SIL.Motif.Commands.Queries.TrialAdvice.None(null, none.ProposalId) + "\n",
        AppliedTrialResult applied => applied.Note + "\n" +
            (applied.AppliedUtc is null ? "" : $"Applied {applied.AppliedUtc}, Receipt {applied.ReceiptId}\n") +
            (applied.Trial is not { } kept ? "" : $"Trial {kept.JobId}: {kept.Standing}, gate {kept.Gate ?? "none"}\n") +
            (applied.Forced is not { } force ? "" : SIL.Motif.Projection.Rendering.ProjectionTextRenderer.ForcedText(force, "")) +
            $"Read the Receipt: motif show --project <fwdata> {applied.ProposalId}\n",
        PendingTrialResult pending => $"Trial {pending.JobId}: {pending.JobState}\n",
        TrialJobResult job => $"Trial {job.JobId}: {JobStatusJson.ToWire(job.JobStatus)}" +
            (job.ReportId is null ? "\n" : $", report {job.ReportId} ({job.ReportDigest})\n"),
        AvailableTrialResult available => RenderReport(available.Report) +
            RenderFeatureChanges(available.Alerts) +
            (available is { TotalSeconds: { } total, Phases: { } phases }
                ? SIL.Motif.Commands.TrialTimes.Line(total, phases, available.BeforeParsedAgain) + "\n" : "") +
            (available.LatestWorkingSetTrial is { } wordList ? $"Newer word-list Trial {wordList} (does not gate).\n" : "") +
            (available.SizeGuidance?.ToLine() is { } guidance ? $"Size: {guidance}\n" : ""),
        _ => throw new ArgumentException("Unknown Trial review result.", nameof(result))
    };

    internal static string RenderSameShapes(SameShapeSummary shapes)
    {
        var text = new StringBuilder();
        AppendSameShapes(text, shapes);
        return text.ToString();
    }

    private static string RenderFeatureChanges(System.Text.Json.Nodes.JsonObject? alerts)
    {
        if (alerts?["featureChanges"] is not System.Text.Json.Nodes.JsonArray { Count: > 0 } changes)
            return "";
        var text = new StringBuilder();
        text.AppendLine("Feature changes:");
        foreach (var node in changes)
        {
            if (node is not System.Text.Json.Nodes.JsonObject item) continue;
            var morpheme = item["morpheme"]?.GetValue<string>() ?? "";
            var feature = item["feature"]?.GetValue<string>() ?? "";
            var value = item["value"]?.GetValue<string>() ?? "";
            var change = item["change"]?.GetValue<string>() ?? "";
            var count = item["count"] is System.Text.Json.Nodes.JsonValue countNode
                ? (countNode.TryGetValue<long>(out var l) ? l : countNode.TryGetValue<int>(out var n) ? n : 0L)
                : 0L;
            var example = item["exampleWord"]?.GetValue<string>() ?? "";
            var noun = count == 1 ? "reading" : "readings";
            text.AppendLine($"  {morpheme}: {feature} = {value} {change} ({Count(count)} {noun}, e.g. {example})");
        }
        return text.ToString();
    }

    private static string RenderReport(ReportView report)
    {
        var text = new StringBuilder();
        // Whatever the word gate says, dropped grammar stops Apply; skip only what the gate reason already says.
        if (report.DroppedGrammar is { IsClean: false } dropped)
        {
            var (code, why) = dropped.Introduced.Count > 0
                ? (RefusalCodes.ApplyDroppedGrammar, Readiness.DescribeDroppedGrammar(dropped))
                : (RefusalCodes.ApplyNotReady, Readiness.DescribeUncheckedGrammar(dropped));
            if (report.Gate?.Reason?.Contains(why, StringComparison.Ordinal) != true)
                text.AppendLine($"Apply will refuse this Proposal ({code}): {why}");
        }
        if (report.HermitCrabDrops is { } unreadable)
            foreach (var line in unreadable.Describe()) text.AppendLine(line);
        if (report.Summary.Flags.Count == 0) text.AppendLine("No red flags observed.");
        else
            foreach (var flag in report.Summary.Flags)
                text.AppendLine(flag.Text + ": " + Flag(flag));
        text.AppendLine(report.Summary.Notice);
        if (report.Summary.WordsInNoText is { } inNoText) text.AppendLine(inNoText);
        if (report.Gate is { } gate)
        {
            text.AppendLine("Gate: " + gate.State.Name() + (gate.Reason is null ? "" : "; " + gate.Reason));
            if (gate.UnlistedWordSets is { Count: > 0 } unlistedSets)
                text.AppendLine($"Warning: review word set(s) omitted from [gate] word-sets (skipped by this Trial): {string.Join(", ", unlistedSets)}");
            if (gate.UnregisteredWordSets is { Count: > 0 } unregisteredSets)
                text.AppendLine($"Warning: unregistered review word set file(s) in SharedSettings (not in motif.toml): {string.Join(", ", unregisteredSets)}");
            if (gate.UnreadableWordSets is { Count: > 0 } unreadableSets)
                text.AppendLine($"Warning: unreadable review word set(s): {string.Join("; ", unreadableSets.Select(item => $"{(item.Id is { } id ? $"{id} ({item.Path})" : item.Path)}: {item.Reason}"))}");
            if (gate.ExpectedLosses.Count > 0) text.AppendLine("Expected losses: " + Capped(gate.ExpectedLosses));
            if (gate.UnexpectedLosses.Count > 0) text.AppendLine("Unexpected losses: " + Capped(gate.UnexpectedLosses));
            if (report.StoppedUnheldLine() is { } unheld) text.AppendLine(unheld);
        }
        if (report.Affected?.MaxWords is { Limited: true } maxWords)
            text.AppendLine($"Limited Trial (max-words {maxWords.Limit}; seed {maxWords.Seed}): {maxWords.Parsed} parsed, {maxWords.NotParsed} not-parsed of {maxWords.Total}.");
        if (report.Affected?.Audit is { } audit)
            text.AppendLine(FormatAffectedAudit(audit));
        if (report.GuideSections is { } guideSections) text.AppendLine(guideSections.ToText());
        if (report.Reaffirmations is { } reaffirmations) text.AppendLine(reaffirmations.ToText());
        if (report.DeclaredGate is { } declaredGate) text.AppendLine("Declared sets: " + declaredGate.DeclaredSets.Summary());
        if (report.Regressions is { } regressions) AppendRegressions(text, regressions);
        if (report.Losses is { } losses)
        {
            if (losses.NewNoParseWords.Count > 0) text.AppendLine("New no-parse words: " + string.Join(", ", losses.NewNoParseWords));
            if (losses.NewApprovedLossWords.Count > 0) text.AppendLine("New Approved losses: " + string.Join(", ", losses.NewApprovedLossWords));
            if (losses.PartialLosses is { WordCount: > 0 } partial)
                text.AppendLine($"{partial.WordCount} word{(partial.WordCount == 1 ? "" : "s")} lost a reading and still {(partial.WordCount == 1 ? "has" : "have")} others, " +
                    $"{partial.UndeclaredWordCount} of them not declared " +
                    "(advisory, not a hold; see losses.retirementAttestation or run 'motif proposal trial --project <fwdata> " +
                    $"{report.Pins.ProposalId} --job {report.Pins.TrialJobId} --out <file.jsonl>' to list them and what each word still reads).");
            if (losses.PartialLosses?.FeatureOnly is { } restated)
                foreach (var change in restated.Changes)
                    text.AppendLine($"Reading changed: {change.Morpheme}: {change.Feature}={change.Value} {change.Change}, " +
                        $"{change.Count} word{(change.Count == 1 ? "" : "s")} (not a lost reading; e.g. {change.ExampleWord})");
            if (losses.PartialLosses?.AllomorphOnly is { } allomorphOnly)
                foreach (var change in allomorphOnly.Changes)
                    text.AppendLine($"Allomorph changed: {change.EntryId}: {change.OldAllomorphId} -> {change.NewAllomorphId}, " +
                        $"{change.Count} word{(change.Count == 1 ? "" : "s")} (not a lost reading; e.g. {change.ExampleWord})");
            if (losses.PartialLosses?.SenseReduced is { } senseReduced)
                foreach (var change in senseReduced.Changes)
                    text.AppendLine($"Senses narrowed: {change.EntryId}: {change.RemovedSenseIds.Count} " +
                        $"sense{(change.RemovedSenseIds.Count == 1 ? "" : "s")} removed from reading, " +
                        $"{change.Count} word{(change.Count == 1 ? "" : "s")} (not a lost reading; e.g. {change.ExampleWord})");
            foreach (var reading in losses.NewlyLostReadings)
                text.AppendLine("Lost reading: " + reading.Word + "; " + reading.ReadingIdentity +
                    (reading.Count is { } copies ? "; " + copies + " lost, " + reading.RemainingReadingCount + " lexicon-backed remaining" : ""));
            if (losses.LostGoldReadings is null)
                text.AppendLine("Lost readings of gold words: not judged; this report was made before Motif recorded them.");
            foreach (var group in losses.LostGoldReadings ?? [])
                text.AppendLine($"Gold words that lost a reading ({group.Cause}): {group.WordCount}, approved reading lost on {group.ApprovedWordCount}; " +
                    (group.Reason is { } why ? "declared: " + why : "holding") + " (" + Capped(group.Words) + ")");
            foreach (var group in losses.LostGoldReadings?.Where(group => group.Reason is null) ?? [])
                text.AppendLine(group.DeclarationLine(LostReadingCauses.ReasonPlaceholder));
            foreach (var declared in losses.DeclaredLostReadings ?? [])
                text.AppendLine($"Declared lost reading of {declared.Word}: before {string.Join(", ", declared.OldReadings)}; " +
                    "after " + string.Join(", ", declared.NewReadings));
            if (losses.UnmatchedLostReadingLines is { Count: > 0 } unmatched)
                text.AppendLine("--expect-lost-reading lines that matched no lost reading: " + string.Join(", ", unmatched));
            if (losses.RetirementAttestation is { } attestation)
                text.AppendLine("Retirement multiset of " + attestation.WaivedWords.Count + " waived word(s): " +
                    (attestation.Complete ? "complete" : "incomplete (" + string.Join(", ", attestation.Limitations) + ")") +
                    "; " + attestation.LostCopies + " lost copies across " + attestation.CaseCount + " case(s)");
            foreach (var unresolved in losses.RetirementAttestation?.UnresolvedWords ?? [])
                text.AppendLine("Waived word not relied on: " + unresolved.Replace('\t', ' '));
            if (losses.RetirementAttestation is { NextCursor: { } nextRows })
                text.AppendLine("Retirement rows: " + losses.RetirementAttestation.RowCount +
                    " in all; read the next with --cursor " + nextRows + ".");
        }
        if (report.Summary.Negatives is { } negatives)
        {
            if (negatives.NewlyRejectedWords is > 0)
                text.AppendLine($"Newly rejected negatives (stopped parsing): {negatives.NewlyRejectedWords}" +
                    (negatives.NewlyRejected is { Count: > 0 } rejected ? " (" + Capped(rejected) + ")" : ""));
            if (negatives.AlreadyAcceptedWords is > 0)
                text.AppendLine($"Still-accepted negatives (parsed before and after): {negatives.AlreadyAcceptedWords}" +
                    (negatives.AlreadyAccepted is { Count: > 0 } stillAccepted ? " (" + Capped(stillAccepted) + ")" : ""));
        }
        if (report.HeldWords is { Count: > 0 } held)
            text.AppendLine("New second readings held for review: " + string.Join(", ", held));
        if (report.DoubledWords is { Count: > 0 } doubled)
            text.AppendLine("New double readings outside the approved words (holding): " + Capped(doubled));
        if (report.SplitListedWords is { Count: > 0 } splitListed)
            text.AppendLine($"New second readings that split a listed word ({(report.ExpectedSplitListedReason is null ? "holding" : "declared")}, {splitListed.Count}): " + Capped(splitListed));
        if (report.ExpectedSplitListedReason is { } splitReason)
            text.AppendLine("Second readings that split a listed word declared with --expect-split-listed: " + splitReason);
        if (report.UnusedSplitListedReason is { } unusedSplitReason)
            text.AppendLine("--expect-split-listed was not needed, since no word gained only a second reading that splits a listed word: " + unusedSplitReason);
        foreach (var excused in report.PatternExcused ?? [])
            text.AppendLine($"Double readings accepted by {excused.Name} [{excused.PatternId}] (not holding): {excused.WordCount} word(s): " +
                string.Join(", ", excused.Words) +
                (excused.WordCount > excused.Words.Count ? $" and {excused.WordCount - excused.Words.Count} more" : ""));
        if (report.PatternExcusedTotal is { } patterns && report.PatternExcused is { } shown)
            text.AppendLine($"Double readings accepted by patterns (not holding): and {patterns - shown.Count} more pattern(s).");
        if (report.HeldWaivedWords is { Count: > 0 } waivedHeld)
            text.AppendLine("Double or second readings waived by --expect-gold-doubled: " + string.Join(", ", waivedHeld.Select(row => row.Replace('\t', ' '))));
        if (report.OpenWords is { Count: > 0 } open)
            text.AppendLine("Approved or gold words with no reading (holding): " + string.Join(", ", open));
        if (report.OpenWaivedWords is { Count: > 0 } openWaived)
            text.AppendLine("Words without a reading, declared with --expect-open: " + string.Join(", ", openWaived.Select(row => row.Replace('\t', ' '))));
        if (report.DeclaredOpenButRead is { Count: > 0 } openRead)
            text.AppendLine("No longer open, remove from the --expect-open file: " + string.Join(", ", openRead));
        if (report.ExpectedCappedWords is { Count: > 0 } expectedCapped)
            text.AppendLine("expected-capped (declared with --expect-capped, stopped on a parser budget; the limit each word hit is shown): " + string.Join(", ", expectedCapped.Select(row => row.Replace("\t", " (") + ")")));
        if (report.DeclaredCappedButParsed is { Count: > 0 } cappedParsed)
            text.AppendLine("declared-capped-but-parsed (declared with --expect-capped, did not stop on a parser budget): " + string.Join(", ", cappedParsed));
        if (report.ExpectedWorkReason is { } meantWork)
            text.AppendLine("Rise in parser work declared with --expect-work: " + meantWork);
        if (report.UnusedWorkReason is { } unusedWork)
            text.AppendLine("--expect-work was not needed, since parser work was not measured above the limit: " + unusedWork);
        foreach (var later in report.LaterDeclarations ?? [])
            text.AppendLine("Declared after the Trial (" + later.Kind + ") by " + later.DeclaredBy + " at " + later.DeclaredUtc + ": " +
                string.Join(", ", later.Lines.Select(line => line.Replace('\t', ' '))) +
                (later.NotMeasured.Count == 0 ? "" : "; the Trial did not measure " + string.Join(", ", later.NotMeasured)));
        if (report.GainTargets is { Count: > 0 } gainTargets)
            text.AppendLine("gain targets (declared with --expect-gain): " + string.Join(", ", gainTargets.Select(row => row.Word + " (" + row.Status + ")")));
        foreach (var stopped in report.StoppedWords ?? [])
            text.AppendLine(stopped.Word + " (" + stopped.Side.ToString().ToLowerInvariant() + "): " +
                string.Join(", ", stopped.Reasons) + "; " + string.Join("; ", stopped.Details));
        if (report.Summary.Warnings is { NewCount: > 0 } warnings)
        {
            text.AppendLine($"New warnings: {warnings.NewCount}" + (warnings.Added is { Count: > 0 }
                ? " (summary.warnings.added)" : " (motif warnings --proposal " + report.Pins.ProposalId + ")"));
            foreach (var item in warnings.Added ?? [])
                text.AppendLine($"  [{item.Severity}] {item.Code}: {item.Description}" +
                    (item.SubjectIds.Count > 0 ? " (" + string.Join(", ", item.SubjectIds) + ")" : ""));
        }
        text.AppendLine($"Incomplete: {Count(report.Summary.Incomplete.AffectedWords)} wordforms; {Count(report.Summary.Incomplete.RequiredCases)} required cases");
        if (report.Limitations.Count != 0 || report.Summary.Incomplete.EvidenceGapCount != 0)
            text.AppendLine("Some comparisons could not be made; see Incomplete and limitations.");
        foreach (var limitation in report.Limitations.Where(item => item.Code == TrialGateEvaluation.BaselineRowsDisagree))
            text.AppendLine("Warning: " + limitation.Text);
        text.AppendLine("Wordforms: " + Coverage(report.Summary.Wordforms.Before) + " before; " + Coverage(report.Summary.Wordforms.After) + " after");
        if (report.Summary.Wordforms.DeclaredOnly is { Count: > 0 } declaredOnly)
        {
            var noun = declaredOnly.Count == 1 ? "word" : "words";
            var parsed = declaredOnly.BeforeParsed == declaredOnly.AfterParsed
                ? $"{Count(declaredOnly.AfterParsed)} parsed"
                : $"{Count(declaredOnly.BeforeParsed)} before, {Count(declaredOnly.AfterParsed)} after parsed";
            text.AppendLine($"{Count(declaredOnly.Count)} more {noun} only this Trial's declarations name, {parsed}.");
        }
        if (report.Summary.Wordforms.UntrackedDeclaredWords is { Count: > 0 } untracked)
        {
            var noun = untracked.Count == 1 ? "word is" : "words are";
            text.AppendLine($"Warning: {Count(untracked.Count)} declared {noun} in no kept word set and will " +
                $"drop out of later Trials: {Capped(untracked)}");
        }
        text.AppendLine("Sampled tokens: " + Coverage(report.Summary.SampledTokens.Before) + " before; " + Coverage(report.Summary.SampledTokens.After) + " after");
        text.AppendLine("Paradigm cells: " + Coverage(report.Summary.ParadigmCells.Before) + " before; " + Coverage(report.Summary.ParadigmCells.After) + " after");
        if (report.Summary.Gains is { } gains) AppendGains(text, gains);
        if (report.Summary.SameShapes is { Groups.Count: > 0 } shapes) AppendSameShapes(text, shapes);
        if (report.Summary.ShadowedAlternates is { } shadowed) AppendShadowedAlternates(text, shadowed);
        if (report.Summary.GdrSync is { } gdr && (gdr.InSync != true || gdr.ClaimsTouched is not null)) AppendGdrSync(text, gdr);
        AppendParserWork(text, report.Summary.ParserWork);
        AppendParseReuse(text, report.Summary.ParseReuse);
        AppendParseCost(text, report.Summary.ParseCost);
        text.AppendLine($"Trial {report.Pins.TrialJobId}; report {report.ReportId}; {report.Freshness.Relation}");
        text.AppendLine("Made by: " + (report.Build?.Describe() ?? "no build recorded; Apply refuses it, so run the Trial again") + ".");
        if (report.Freshness.Reasons.Count > 0)
            text.AppendLine("Freshness: " + string.Join(", ", report.Freshness.Reasons) +
                (report.Freshness.Detail is { } detail ? " \u2014 " + detail.ReplaceLineEndings(" ") : ""));
        foreach (var section in report.Sections)
        {
            text.AppendLine(section.Label + ":");
            foreach (var group in section.Groups)
            {
                text.AppendLine($"  {group.Cause}: {Count(group.Count)} {group.Unit} ({Count(group.Remaining)} more)" +
                    (group.SamplePositionsTotal is { } positions ? $"; {positions} sampled positions" : ""));
                foreach (var sample in group.Samples) text.AppendLine("    " + Row(sample));
            }
        }
        if (report.Page is { } page)
        {
            text.AppendLine($"{page.Section}: {Count(page.TotalMatching)} {page.Unit}");
            foreach (var item in page.Items) text.AppendLine("  " + Row(item));
            if (page.NextCursor is not null) text.AppendLine("Next cursor: " + page.NextCursor);
        }
        if (report.Word is { } word)
        {
            text.AppendLine(Row(word.Row));
            text.AppendLine("  Before: " + SideSummary(word.Row.Before));
            text.AppendLine("  After: " + SideSummary(word.Row.After));
            foreach (var childPage in new[] { word.Memberships, word.Expectations, word.Readings, word.SourceReferences })
            {
                text.AppendLine($"  {childPage.Section}: {Count(childPage.TotalMatching)} ({childPage.ListAvailability})");
                foreach (var item in childPage.Items) text.AppendLine("    " + Row(item));
                if (childPage.NextCursor is not null) text.AppendLine($"    {childPage.Section} next cursor: {childPage.NextCursor}");
            }
        }
        if (report.Trace is { } trace)
        {
            text.AppendLine($"Trace {trace.TraceId} ({trace.Side}, {trace.Origin}, {trace.Completion})");
            foreach (var node in trace.Nodes)
                text.AppendLine($"  {node.Id}: {node.Label}" + (node.ReasonCode is null ? "" : $" — {node.ReasonCode}"));
            if (trace.NextCursor is not null) text.AppendLine("Next cursor: " + trace.NextCursor);
            if (!trace.CaptureComplete) text.AppendLine("Trace capture was truncated: " + trace.TruncationReason);
            if (trace.ReadingAgreement == ReadingAgreement.Different)
                text.AppendLine("The diagnostic readings differ from the saved Trial evidence.");
        }
        return text.ToString();
    }

    internal static string RenderLossList(IReadOnlyList<string> words) => Capped(words);

    internal static string RenderRegressions(TrialRegressions regressions)
    {
        var text = new StringBuilder();
        AppendRegressions(text, regressions);
        return text.ToString();
    }

    private static string FormatAffectedAudit(SIL.Motif.Contract.Responses.TrialAffectedAudit audit)
    {
        var screen = audit.NoScreenReason is { } reason
            ? $"no screen: {reason}"
            : audit.ScreenSeconds is { } seconds
                ? $"screen {seconds.ToString(seconds < 10 ? "0.###" : "N1", CultureInfo.InvariantCulture)} s"
                : "no screen";
        var prefix = $"Affected Set audit: {Count(audit.SetSize)} of {Count(audit.UniverseWords)} words ({screen}); ";
        if (audit.MissedCount is not { } missed)
            return prefix + "not yet compared.";
        if (missed == 0)
            return prefix + "0 changed words outside set.";
        var noun = missed == 1 ? "word" : "words";
        var names = audit.MissedWords is { Count: > 0 } words
            ? ": " + string.Join(", ", words) + (missed > words.Count ? $" and {Count(missed - words.Count)} more" : "")
            : "";
        return prefix + $"{Count(missed)} changed {noun} outside set (not holding){names}.";
    }

    private static string Capped(IReadOnlyList<string> words) => words.Count <= TextListLimit
        ? string.Join(", ", words)
        : string.Join(", ", words.Take(TextListLimit)) + $" and {words.Count - TextListLimit:N0} more; use --json for all";

    private static void AppendRegressions(StringBuilder text, TrialRegressions regressions)
    {
        var parts = regressions.Groups.Select(group =>
        {
            var shown = group.Words.Take(RegressionTextWords).Select(word => $"{word.Word} ({Analyses(word.Before)} -> " +
                (word.AfterReadingCount == 0 && word.After.Count == 0 ? "no analysis" : Analyses(word.After)) + ")").ToList();
            var rest = group.Total - shown.Count;
            return $"{group.Cause}: {group.Total:N0}: {string.Join("; ", shown)}" +
                (rest > 0 ? $"; and {rest:N0} more. Next: {group.NextStep}" : "");
        }).ToList();
        if (parts.Count == 0) return;
        var first = regressions.Groups.SelectMany(group => group.Words).FirstOrDefault();
        var detail = first is null ? "" : $" || First word {first.Word}: " + (first.TouchedBy is null
            ? "the overlap with the Proposal's operations was not computed (see Limitations)"
            : first.TouchedBy.Count == 0
            ? "no Proposal operation names an object its Baseline reading uses (this says nothing about cause)"
            : "touched by " + string.Join("; ", first.TouchedBy.Select(touch =>
                $"operation {touch.Position} ({touch.Kind}) sharing {string.Join(", ", touch.SharedIds)}")) +
              " (an overlap of ids, not a cause)") + $"{(first.TraceBaseline is null ? "" : $". Trace: {first.TraceBaseline} | {first.TraceTrial}")}; --json has every word's ids, overlap and trace.";
        text.AppendLine("Regressed words, " + string.Join(" || ", parts) + detail);
    }

    private static string Analyses(IReadOnlyList<string> analyses) =>
        analyses.Count == 0 ? "not retained" : string.Join(" | ", analyses);

    private static void AppendParserWork(StringBuilder text, ParserWorkChange work)
    {
        var left = work.LeftOut;
        var reasons = new (int Count, string Why)[]
        {
            (left.Stopped, "stopped by a limit"), (left.NoAnswer, "without an answer"), (left.NoBaseline, "not parsed before"),
            (left.NotMeasured, "not parsed after"), (left.NoCount, "without a work count"),
            (left.Screened, "screened out on a side"),
        }.Where(item => item.Count > 0).Select(item => $"{item.Count:N0} {item.Why}").ToArray();
        var leftOut = reasons.Length == 0 ? "" : "; left out: " + string.Join(", ", reasons);
        if (left.StoppedOnlyAfter > 0)
            leftOut += $"; {left.StoppedOnlyAfter:N0} finished before and stopped after, so the change costs more than this shows";
        if (work.GrammarLoadedInPart) leftOut += "; the grammar loaded in part";
        if (work.WordsCompared == 0 || work.Ratio is null)
        {
            text.AppendLine("Parser work: not measured" + leftOut + ".");
            return;
        }
        var ratio = work.Ratio.Value.ToString("0.00", CultureInfo.InvariantCulture) + "x";
        var limitRatio = work.LimitRatio.ToString("0.0#", CultureInfo.InvariantCulture);
        var limit = work.OverLimit is { } over
            ? (over ? $"; above the limit of {limitRatio}" : $"; within the limit of {limitRatio}")
            : left.StoppedOnlyAfter > 0 ? $"; whether it is within the limit of {limitRatio} was not measured" : "";
        text.AppendLine($"Parser work: {ratio} ({work.WorkBefore:N0} before, {work.WorkAfter:N0} after over " +
            $"{work.WordsCompared:N0} words){leftOut}{limit}.");
        if (work.LargestIncreases.Count > 0)
            text.AppendLine("Largest increases: " + string.Join("; ", work.LargestIncreases.Select(word =>
                $"{word.Word} {word.Before:N0} -> {word.After:N0}")));
    }

    private static void AppendParseReuse(StringBuilder text, ParseReuseSummary? reuse)
    {
        if (reuse is null || (reuse.Before is null && reuse.After is null)) return;
        static string Side(string label, SideReuseCounts counts) =>
            $"{label} {Count(counts.ReusedWords)} reused, {Count(counts.ParsedWords)} parsed" +
            (string.IsNullOrWhiteSpace(counts.ReuseRefusedReason) ? "" : $" ({counts.ReuseRefusedReason.ReplaceLineEndings(" ")})");
        var parts = new List<string>(2);
        if (reuse.Before is { } before) parts.Add(Side("before", before));
        if (reuse.After is { } after) parts.Add(Side("after", after));
        text.AppendLine("Parse reuse: " + string.Join("; ", parts) + ".");
    }

    private static void AppendParseCost(StringBuilder text, ParseCostSummary? cost)
    {
        // A report saved before parse cost was recorded adds no line, so the summary keeps its line budget.
        if (cost is null) return;
        var cap = cost.AfterWorkCap is { } limit ? limit.ToString("N0", CultureInfo.InvariantCulture) + " per word" +
            (cost.BeforeWorkCap != cost.AfterWorkCap ? " after, " + (cost.BeforeWorkCap?.ToString("N0", CultureInfo.InvariantCulture) ?? "none") + " before" : "")
            : "no work limit";
        text.AppendLine($"Parse cost per word ({cap}): {cost.SumBefore:N0} before, {cost.SumAfter:N0} after over " +
            $"{cost.PairedWords:N0} words; {cost.WordsOver50Percent:N0} past 50% of the limit; {cost.WordsAtLimit:N0} at the limit" +
            (cost.WordsBeforeCostNotRecorded > 0 ? $"; before cost not recorded for {cost.WordsBeforeCostNotRecorded:N0}" : "") + ".");
        string Work(long? value, double? percent, bool limited) => value is null ? "before cost not recorded" :
            value.Value.ToString("N0", CultureInfo.InvariantCulture) + (percent is { } p ? $" ({p:0.#}%)" : "") + (limited ? " limit" : "");
        foreach (var row in cost.Rows.Where(row => row.AtLimit || row.OverHalfCap))
            text.AppendLine($"  {row.Word}: {Work(row.BeforeWork, row.BeforePercentOfCap, row.BeforeAtLimit)} -> " +
                (row.AfterWork is null ? "not recorded" : Work(row.AfterWork, row.AfterPercentOfCap, row.AtLimit)));
    }

    private static void AppendGains(StringBuilder text, GainSummary gains)
    {
        var size = gains.Size;
        var extra = new List<string>();
        if (size.AdhocProhibitions > 0) extra.Add($"ad hoc prohibitions {size.AdhocProhibitions}");
        if (size.Slots > 0) extra.Add($"slots {size.Slots}");
        if (size.Templates > 0) extra.Add($"templates {size.Templates}");
        var extraText = extra.Count > 0 ? ", " + string.Join(", ", extra) : "";
        text.AppendLine($"Attested gained: {gains.AttestedGained}; generated gained: {gains.GeneratedGained} (probe forms, not evidence)");
        text.AppendLine($"Grammar size delta: {size.ObjectsAdded} objects (entries {size.Entries}, senses {size.Senses}, " +
            $"MSAs {size.Msas}, allomorphs {size.Allomorphs}, variants {size.Variants}, affix processes {size.AffixProcesses}, " +
            $"phonological rules {size.PhonologicalRules}, environments {size.Environments}, " +
            $"exception features {size.ExceptionFeatures} on {size.ExceptionFeatureHosts} hosts{extraText}, other {size.OtherObjects})");
        var ratio = gains.ObjectsPerAttestedType is { } value ? value.ToString("0.##", CultureInfo.InvariantCulture) : "none";
        text.AppendLine($"Objects per attested type gained: {ratio}; gain gate {gains.Gate.Mode.ToString().ToLowerInvariant()}: " +
            $"{gains.Gate.Outcome}" +
            (gains.Gate.Hold ? "; HOLD (Autonomous Apply reads this through a declared gate)" : ""));
    }

    // Definite rows read as a warning and maybe rows as a note.
    private static void AppendShadowedAlternates(StringBuilder text, SIL.Motif.Contract.Responses.ShadowedAlternatesReport report)
    {
        var definite = report.Definite.ToArray();
        var maybe = report.Maybe.ToArray();
        if (definite.Length > 0)
        {
            text.AppendLine($"Warning: {definite.Length} shadowed alternate{(definite.Length == 1 ? "" : "s")} can never be selected: " +
                string.Join("; ", definite.Take(TextListLimit).Select(row =>
                    $"{row.Label} is shadowed by {ShadowedBy(row)} ({string.Join(", ", row.Reasons)})")) +
                (definite.Length > TextListLimit ? $"; and {definite.Length - TextListLimit:N0} more; use --json for all" : "") +
                ". Remove the alternate or move it before the one that shadows it and narrow its environment.");
        }
        if (maybe.Length > 0)
        {
            text.AppendLine($"Note: {maybe.Length} alternate{(maybe.Length == 1 ? "" : "s")} may be shadowed (PanGloss could not prove it): " +
                string.Join("; ", maybe.Take(TextListLimit).Select(row =>
                    $"{row.Label} behind {ShadowedBy(row)} ({string.Join(", ", row.Reasons)})")) +
                (maybe.Length > TextListLimit ? $"; and {maybe.Length - TextListLimit:N0} more; use --json for all" : "") + ".");
        }
        foreach (var tier in new[] { SIL.Motif.Contract.Responses.ShadowedAlternateTiers.Definite, SIL.Motif.Contract.Responses.ShadowedAlternateTiers.Maybe })
        {
            var dead = report.DeadContinuations.Where(row => row.Tier == tier).ToArray();
            if (dead.Length == 0) continue;
            text.AppendLine((tier == SIL.Motif.Contract.Responses.ShadowedAlternateTiers.Definite ? "Warning: " : "Note: ") +
                $"{dead.Length} alternate{(dead.Length == 1 ? " is" : "s are")} " +
                (tier == SIL.Motif.Contract.Responses.ShadowedAlternateTiers.Definite ? "selected but rejected by every following affix: "
                    : "possibly selected but rejected by every following affix: ") +
                string.Join("; ", dead.Take(TextListLimit).Select(row =>
                    row.Label + (row.BlockedBy.Count > 0 ? $" ({string.Join(", ", row.BlockedBy)})" : ""))) +
                (dead.Length > TextListLimit ? $"; and {dead.Length - TextListLimit:N0} more; use --json for all" : "") + ".");
        }
    }

    private static string ShadowedBy(SIL.Motif.Contract.Responses.ShadowedAlternate row) => row.ShadowedBy.Count == 0
        ? "an earlier alternate" : string.Join(", ", row.ShadowedBy.Select(form => $"'{form}'"));

    private static void AppendGdrSync(StringBuilder text, SIL.Motif.Contract.Responses.GdrCheckResponse gdr)
    {
        if (gdr.InSync != true)
            foreach (var finding in gdr.Findings)
                text.AppendLine((SIL.Motif.Host.Gdr.GdrSyncChecker.IsNotMeasured(finding.Code)
                        ? "Guide check (advisory, not measured): " : "Guide check (advisory, incomplete until fixed): ") + finding.Message +
                    (finding.Subjects.Count == 0 ? "" : " First: " + string.Join(", ", finding.Subjects.Take(10)) + "."));
        foreach (var touched in gdr.ClaimsTouched ?? [])
            text.AppendLine("Guide claim (advisory): " + touched.Line);
        if (gdr.ClaimsTouchedMore > 0)
            text.AppendLine($"Guide claim (advisory): {gdr.ClaimsTouchedMore:N0} more claim(s) touched; run motif guide check --claims --at <proposal-id> for all.");
    }

    private static void AppendSameShapes(StringBuilder text, SameShapeSummary shapes)
    {
        if (shapes.Groups.Count == 0)
            text.AppendLine($"No same-shape group met the {shapes.Threshold}-variant threshold " +
                $"({shapes.ShapesEvaluated:N0} added objects checked).");
        foreach (var group in shapes.Groups.Take(TextListLimit))
            text.AppendLine($"Same shape: {group.Count} added variants share shape {group.ShapeKey}; one rule may cover them.");
        if (shapes.Groups.Count > TextListLimit)
            text.AppendLine($"  and {shapes.Groups.Count - TextListLimit:N0} more; use --json for all");
    }

    private static string Flag(FlagFact flag) => flag.Facts switch
    {
        NewWordFacts f => $"{Count(flag.WordCount)} wordforms ({f.NoParseWords} no parse; {f.LostApprovedWords} Approved lost)",
        ReadingLossFacts f => $"{f.UniqueReadings} readings",
        NegativeFacts f => $"{f.Words} wordforms; {f.Memberships} memberships",
        ParserWorkChange f => f.Ratio is { } ratio
            ? ratio.ToString("0.00", CultureInfo.InvariantCulture) + "x over " + f.WordsCompared + " words" : "not measured",
        NewFindingFacts f => $"{Count(f.Warnings)} warnings; " + string.Join(", ", f.Parsimony.Select(p => $"{p.MeasureId}: {p.Findings} {p.Unit}")),
        _ => "observed"
    };

    private static string Count(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
    private static string Coverage(Coverage value) => Count(value.Numerator) + "/" + Count(value.Denominator) +
        (value.Precision == CoveragePrecision.LowerBound ? " (lower bound)" : "");
    private static string SideSummary(WordSide side) =>
        $"{side.Completion}; readings {Count(side.ObservedReadingCount)}; Approved matched {Count(side.ApprovedMatched)}, " +
        $"missing {Count(side.ApprovedMissing)}, unknown {Count(side.ApprovedUnknown)}" +
        (side.StopDetails is { Count: > 0 } details ? "; " + string.Join("; ", details) : "");

    // Everything two cases of a word can differ in, so that "same result" is true of all of it.
    private static string CaseResult(WordSide before, WordSide after, IReadOnlyList<ReviewFlagId> flags)
    {
        static string Side(WordSide side) => SideSummary(side) +
            (side.ReferenceMatched is null && side.ReferenceMissing is null && side.ReferenceUnknown is null ? ""
                : $"; Reference matched {Count(side.ReferenceMatched)}, missing {Count(side.ReferenceMissing)}, " +
                  $"unknown {Count(side.ReferenceUnknown)}") +
            (side.DisapprovedReturned is > 0 ? $"; Disapproved returned {side.DisapprovedReturned}" : "");
        return Side(before) + " before; " + Side(after) + " after" +
            (flags.Count > 0 ? "; flags " + string.Join(", ", flags) : "");
    }

    // Every other case of the word is named, with its own result where that differs from the row's.
    private static string OtherCases(WordRow word) => word.OtherCases is not { } others ? "" : string.Concat(others.Select(other =>
    {
        var own = CaseResult(word.Before, word.After, word.FlagIds);
        var result = CaseResult(other.Before, other.After, other.FlagIds);
        return "; also case " + other.CaseKey + (other.SetIds.Count > 0 ? " in " + string.Join(", ", other.SetIds) : "") +
            ": " + (result == own ? "same result" : result);
    }));

    /// <summary>The page of a Trial summary as text; a summary with no page is printed as its JSON.</summary>
    public static string Summary(string json)
    {
        var summary = JsonNode.Parse(json)!.AsObject();
        return summary["page"] is JsonObject page
            ? string.Join(Environment.NewLine, TrialPage.Lines(page))
            : summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static string Row(ReviewRow row) => row switch
    {
        WordRow word => word.Word + " (" + word.CaseKey + ")" + OtherCases(word) +
            (word.SamplePositions is { } positions ? $"; {Count(word.SamplePositionsTotal)} positions: " +
                string.Join(", ", positions.Select(position => position.OccurrenceId + " " + position.SourceLocator)) : ""),
        ReadingRow reading => $"{reading.Side} reading" + (reading.IdentityDigest is { } id ? " " + id : "") +
            $" ({reading.IdentityState}): " +
            string.Join(" | ", SIL.Motif.Contract.Responses.ShownMorphs.Of(reading.Morphs, reading.Occurrences).Select(list =>
                string.Join("; ", list.Select(morph => $"{morph.Form} [{morph.FormId}, {morph.MsaId}] {morph.Gloss}")))) +
            " expectations: " + string.Join(", ", reading.ExpectationIds) + " sources: " + string.Join(", ", reading.SourceRefs),
        ExpectationRow expectation => $"{expectation.Id} ({expectation.Assertion}, {expectation.Reference}; " +
            $"{expectation.ActorId}, {expectation.RevisionId}): {expectation.Before} before; {expectation.After} after; " +
            "reading " + expectation.ReadingIdentityDigest + "; context: " + expectation.Context + "; sources: " + string.Join(", ", expectation.SourceRefs),
        SourceRow source => $"{source.Id}: {source.Citation} {source.Locator} {source.Excerpt} ({source.ActorId})",
        DiagnosticRow warning => warning.Code + ": " + warning.Description,
        FindingRow finding => finding.MeasureId + ": " + finding.FindingId,
        _ => row.ToString() ?? ""
    };
}
