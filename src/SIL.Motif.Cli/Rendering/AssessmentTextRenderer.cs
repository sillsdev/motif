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

/// <summary>Human text renderers for Assessment, Trial, Baseline, Selection, Job, Progress, and Overview responses.</summary>
internal static class AssessmentTextRenderer
{
    private static string RenderProposalComparison(ProposalComparison comparison)
    {
        var text = new StringBuilder();
        text.Append("Comparison of each Proposal's Trial before and after, and of the approved analyses each Proposal keeps and loses.\n");
        text.Append($"Snapshot {comparison.Snapshot} (pass it with --cursor)\n" +
            $"Forms compared: {comparison.FormsCompared:N0}  Diverging: {comparison.FormsDiverging:N0}  Rows: {comparison.RowsTotal:N0}\n");
        for (var index = 0; index < comparison.Columns.Count; index++)
        {
            var column = comparison.Columns[index];
            text.Append($"{index + 1}. {column.ProposalId}: {column.Gained:N0} gained, {column.Lost:N0} lost, " +
                $"{column.Unchanged:N0} unchanged, {column.NotMeasured:N0} not measured, {column.Incomplete:N0} incomplete; " +
                $"approved: {column.ApprovedKept:N0} kept, {column.ApprovedLost:N0} lost\n");
        }
        text.Append($"Approved analyses: {comparison.ApprovedTotal:N0}; {comparison.ApprovedUncounted:N0} counted in no column.\n");
        text.Append(comparison.Complete ? "Comparison complete" :
            "Comparison incomplete: " + string.Join(", ", comparison.Limitations.Select(CliTextFormatting.RenderLimitation)));
        if (comparison.Page is { } page)
        {
            foreach (var row in page.Rows) text.Append('\n').Append(ProjectionJson.Serialize(row));
            if (page.NextCursor is { } next) text.Append("\nMore: --cursor ").Append(next);
        }
        return text.ToString();
    }

    internal static string RenderTrial(TrialRecord trial)
    {
        var text = new StringBuilder();
        text.AppendLine($"Trial {trial.JobId}: {trial.Status} ({trial.Freshness})");
        text.AppendLine("Made by: " + (trial.Build?.Describe() ?? "no build recorded; Apply refuses it, so run the Trial again") + ".");
        if (trial.FreshnessReasons is { Count: > 1 } reasons) text.AppendLine("Out of date because: " + string.Join(", ", reasons) + ".");
        if (trial.Population is { } population) text.AppendLine("Population: " + CliTextFormatting.PopulationLine(population));
        if ((trial.Work?.PerWordParserWorkLimit ?? trial.Limits?.PerWordParserWorkLimit) is { } workLimit)
            text.AppendLine("Parser work limit: " + (workLimit.Work is { } limit
                ? limit.ToString("N0", CultureInfo.CurrentCulture) + " per word." : "none."));
        AppendDroppedGrammar(text, trial);
        if (trial.TakenOver is { } taken && TakenOverLine(taken) is { } takenLine) text.AppendLine(takenLine);
        if (trial.ReadingIdentity is { } identity) ProjectionTextRenderer.AppendReadingIdentity(text, identity);
        if (trial.Work is not { } work)
        {
            text.AppendLine("Parser work is unavailable.");
            AppendWordResults(text, trial);
            return text.ToString();
        }
        if (work.PercentChange is { } change)
            text.AppendLine((change == 0 ? "These words took the same parser work"
                : $"These words took {Math.Abs(change):0.#}% {(change > 0 ? "more" : "less")} work to parse") + ".");
        else text.AppendLine("Parser work cannot be compared for every Trial word.");
        if (work.WorkIncreaseWarning)
            text.AppendLine("Parser work increased by more than 20% over the Baseline.");
        if (work.IncreasedWords.Count > 0) text.AppendLine("Words with more than 5% extra work:");
        foreach (var word in work.IncreasedWords)
            text.AppendLine($"  {word.Word}: {word.PercentMore:0.#}% more work");
        text.AppendLine($"Stopped: {work.WorkLimitStops} at a parser limit; {work.TimeSafetyNetStops} at the time safety net.");
        if (work.WorkLimitWords.Count > 0) text.AppendLine("  Parser limit: " + string.Join(", ", work.WorkLimitWords));
        if (work.TimeSafetyNetWords.Count > 0) text.AppendLine("  Time safety net: " + string.Join(", ", work.TimeSafetyNetWords));
        if (work.WorkLimitStops + work.TimeSafetyNetStops > 0) AppendSuspectRules(text, trial);
        AppendWordResults(text, trial);
        return text.ToString();
    }

    private static string? TakenOverLine(TrialTakenOver taken)
    {
        var unreadable = taken.SourceUnreadable
            ? $"The words of Trial {taken.SourceTrialJobId} could not be read" : null;
        if (unreadable is not null && taken.Words == 0 && taken.SampleDifferences == 0)
            return unreadable + ", so every word was parsed.";
        var said = unreadable is null ? "" : unreadable + ". ";
        if (taken.Warning is { } warning) said = "Warning: " + warning + " " + said;
        if (taken.NotTakenReason is { } reason) return said + $"Every word was parsed: {reason}.";
        var trial = taken.SourceTrialJobId is { } id && !taken.SourceUnreadable ? $"Trial {id}" : null;
        if (taken.SampleDifferences > 0)
            return said + $"Words from {trial ?? "the Before side"} were not taken over: {taken.SampleDifferences:N0} of " +
                $"{taken.SampledWords:N0} sampled words answered differently, so every word was parsed.";
        if (taken.Words == 0) return null;
        var source = trial is null ? "the Before side"
            : taken.WordsFromBefore == 0 ? trial
            : $"{trial} and the Before side ({taken.WordsFromBefore:N0} of them)";
        return said + $"Took over {taken.Words:N0} word(s) from {source} without parsing them, and " +
            "measured them under the present Baseline. " + (taken.SampledWords > 0
                ? $"{taken.SampledWords:N0} word(s) parsed anyway agreed."
                : "No word was parsed anyway to check them.");
    }

    // A stopped word has no per-rule cost, so rules the Dry Run flagged as expensive are the suspects.
    private static void AppendSuspectRules(StringBuilder text, TrialRecord trial)
    {
        var suspects = trial.DryRun?.Warnings
            .Where(warning => warning.Contains(DryRunWarningMarkers.AlphaRuleExpansion, StringComparison.Ordinal)).ToArray() ?? [];
        text.AppendLine("  No per-rule cost is recorded for stopped words." +
            (suspects.Length == 0 ? "" : " Rules this Proposal adds or edits that the Dry Run flagged as expensive:"));
        foreach (var suspect in suspects) text.AppendLine("    " + suspect);
    }

    private static void AppendWordResults(StringBuilder text, TrialRecord trial)
    {
        if (trial.WordResults.Count == 0) return;
        text.AppendLine($"Words ({trial.WordResults.Count:N0}):");
        foreach (var word in trial.WordResults)
        {
            text.AppendLine($"  {word.Word}: {word.Outcome}" + (word.IsIncomplete ? $" ({word.CompletionStatus})" : string.Empty));
            if (word.Comparison is { } comparison) text.AppendLine("    " + comparison.Headline);
            foreach (var reading in word.Readings ?? [])
            {
                foreach (var list in ShownMorphs.Of(reading.Morphs, reading.Occurrences))
                    text.AppendLine("    " + string.Join(" + ", list.Select(morph =>
                        morph.Gloss.Length == 0 ? morph.Form : $"{morph.Form} ({morph.Gloss})")));
                if (reading.SplitOfListedEntry is not null) text.AppendLine("      " + CliTextFormatting.SplitsListedEntry);
            }
        }
    }

    // Only a finished Trial has a dropped-grammar check to report; an active one has none yet.
    private static void AppendDroppedGrammar(StringBuilder text, TrialRecord trial)
    {
        if (trial.Status != JobStatus.Completed) return;
        var dropped = trial.DroppedGrammarOrUnchecked;
        if (!dropped.Checked)
        {
            text.AppendLine("  Dropped grammar was not checked, so this Trial is not clean: " + dropped.NotCheckedReason +
                " Run a new Trial.");
            return;
        }
        text.AppendLine(dropped.IsClean
            ? "  Clean: the parser dropped no grammar that the Proposal adds or edits."
            : "  NOT clean: PanGloss dropped grammar that the Proposal adds or edits, with only a warning. " +
              $"Apply will refuse this Proposal ({RefusalCodes.ApplyDroppedGrammar}).");
        AppendFindings(text, dropped);
        if (dropped.PreExisting > 0)
            text.AppendLine($"  {dropped.PreExisting} dropped finding(s) were already in the Baseline's grammar.");
    }

    // The findings a Trial and a check both list.
    internal static void AppendFindings(StringBuilder text, DroppedGrammar dropped)
    {
        foreach (var finding in dropped.Introduced)
        {
            var named = finding.Objects.Count == 0
                ? "an object PanGloss did not identify"
                : string.Join(", ", finding.Objects.Select(item =>
                    $"{item.Kind ?? "object"} {item.Name} ({item.MotifId})"));
            text.AppendLine($"    {finding.Code} on {named}: {finding.Message}");
        }
        if (dropped.OmittedFindings > 0) text.AppendLine($"    and {dropped.OmittedFindings} more.");
    }

    internal static string RenderActivity(ActivitySummary summary)
    {
        var text = new StringBuilder();
        text.AppendLine($"Calls: {summary.Total}, errors: {summary.Errors}");
        text.AppendLine($"Followed next: {summary.FollowedNext}, ignored next: {summary.IgnoredNext}");
        text.AppendLine("Calls by tool:");
        foreach (var (tool, count) in summary.ByTool) text.AppendLine($"  {tool}: {count}");
        text.AppendLine("Refusals by code:");
        foreach (var (code, count) in summary.RefusalsByCode) text.AppendLine($"  {code}: {count}");
        if (summary.RefusalsByCode.Count == 0) text.AppendLine("  none");
        if (summary.First is { } first && summary.Last is { } last)
            text.AppendLine($"Span: {first.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}Z to {last.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}Z ({(last - first).TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} hours)");
        text.AppendLine($"Calls with no lane: {summary.NoLane} of {summary.Total}" +
            (summary.Total == 0 ? string.Empty : $" ({100.0 * summary.NoLane / summary.Total:0.#}%)"));
        text.AppendLine("Calls by surface:");
        foreach (var (surface, count) in summary.BySurface) text.AppendLine($"  {surface}: {count}");
        text.AppendLine("Calls by lane:");
        foreach (var (lane, count) in summary.ByLane) text.AppendLine($"  {lane}: {count}");
        text.AppendLine("Calls by profile:");
        foreach (var (profile, count) in summary.ByProfile) text.AppendLine($"  {profile}: {count}");
        text.AppendLine($"Calls by session ({summary.SectionTotals.GetValueOrDefault(nameof(summary.BySession), summary.BySession.Count)} sessions):");
        foreach (var (session, count) in summary.BySession) text.AppendLine($"  {session}: {count}");
        text.AppendLine("Top tools per lane:");
        foreach (var (lane, tools) in summary.ByLaneTool)
            text.AppendLine($"  {lane}: " + string.Join(", ", tools.OrderByDescending(tool => tool.Value).ThenBy(tool => tool.Key, StringComparer.Ordinal)
                .Take(5).Select(tool => $"{tool.Key} {tool.Value}")));
        text.AppendLine($"Repeated calls (same lane, tool and arguments): {summary.RepeatedCalls}");
        foreach (var repeat in summary.Repeats)
            text.AppendLine($"  {repeat.Lane} {repeat.Tool}: {repeat.Repeated} repeats of {repeat.Calls} calls, {repeat.DistinctArguments} distinct, {repeat.Paged} paged");
        if (summary.RepeatsByLaneHour.Count > 0)
            text.AppendLine("Busiest repeat hours: " + string.Join(", ", summary.RepeatsByLaneHour
                .OrderByDescending(hour => hour.Value).ThenBy(hour => hour.Key, StringComparer.Ordinal).Take(5).Select(hour => $"{hour.Key} {hour.Value}")));
        text.AppendLine($"Never called: {summary.SectionTotals.GetValueOrDefault(nameof(summary.NeverCalledVerbs), summary.NeverCalledVerbs.Count)} catalog verbs, {summary.SectionTotals.GetValueOrDefault(nameof(summary.NeverCalledDefaultTools), summary.NeverCalledDefaultTools.Count)} default-profile tools");
        if (summary.NeverCalledVerbs.Count > 0) text.AppendLine("  verbs: " + string.Join(", ", summary.NeverCalledVerbs));
        if (summary.NeverCalledDefaultTools.Count > 0) text.AppendLine("  default tools: " + string.Join(", ", summary.NeverCalledDefaultTools));
        if (SIL.Motif.Contract.Query.Subjects.ReadBudget.NotShownLine(summary.NotShown) is { } cutRow) text.AppendLine(cutRow + (summary.NextStep is null ? "" : " " + summary.NextStep));
        if (summary.NextCursor is { } next)
            text.AppendLine($"The rows (lists, then tables) continue; {summary.RowTotal:N0} in all. Next page: --cursor {next}");
        return text.ToString();
    }

    internal static string TrialStandingText(TrialStanding standing) => standing.Kind switch
    {
        TrialStandingKind.NotTried => "Not tried yet",
        TrialStandingKind.Trying => "In progress",
        TrialStandingKind.Failed => "Did not finish",
        TrialStandingKind.Current => "Current",
        TrialStandingKind.WorkingSetOnly => "Working-set Trial only",
        TrialStandingKind.NeedsAnotherTry when standing.Reason == TrialStaleReason.BaselineMoved =>
            "Needs another try because the project changed",
        TrialStandingKind.NeedsAnotherTry when standing.Reason == TrialStaleReason.DroppedGrammarNotChecked =>
            "Needs another try because the check for dropped grammar did not finish",
        TrialStandingKind.NeedsAnotherTry when standing.Reason == TrialStaleReason.ParserChanged =>
            "Needs another try because the parser changed",
        TrialStandingKind.NeedsAnotherTry when standing.Reason == TrialStaleReason.ListedStemSettingChanged =>
            "Needs another try because the [parser] refuse-listed-stem-guesses setting changed",
        TrialStandingKind.NeedsAnotherTry when standing.Reason == TrialStaleReason.EvidenceUnverified =>
            "Needs another try because the evidence could not establish current results",
        TrialStandingKind.NeedsAnotherTry when standing.Reason == TrialStaleReason.ContentUnreadable =>
            "Needs another try because its content can't be read, so it can't be compared or applied",
        TrialStandingKind.NeedsAnotherTry => "Needs another try because the Proposal changed",
        _ => throw new ArgumentOutOfRangeException(nameof(standing), standing.Kind, null),
    };

    internal static string RenderJobStatus(JobStatusResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine("Job " + response.JobId);
        text.AppendLine("  Kind:    " + response.Kind);
        text.AppendLine("  Status:  " + (response.Status is JobStatus.StoppedByBudget
            ? JobStatusJson.ToWire(JobStatus.StoppedByBudget) : response.Status?.ToString()));
        text.AppendLine("  Attempt: " + response.Attempt);
        text.AppendLine("  Updated: " + response.UpdatedUtc);
        if (response is { TotalSeconds: { } total, Phases: { } phases })
            text.AppendLine("  " + SIL.Motif.Commands.TrialTimes.Line(total, phases, response.BeforeParsedAgain));
        foreach (var warning in response.Warnings ?? [])
            text.AppendLine("  Warning: " + warning.Message);
        if (response.QueueOrder is { } queueOrder)
            text.AppendLine("  Queue order: " + queueOrder.ToString("R"));
        if (response.FailureCode is { } failureCode)
            text.AppendLine("  Failure: " + failureCode + (response.FailureDetail is { } detail ? " - " + detail : ""));
        else if (response.FailureDetail is { } uncodedDetail)
            text.AppendLine("  Failure: " + uncodedDetail);
        if (response.StageProgress is { } stage)
            text.AppendLine($"  Stage:   {stage.Stage} ({stage.Step} of {stage.Steps})" +
                (stage.Detail is null ? string.Empty : " " + stage.Detail));
        if (response.PanGlossInvocations is { } page)
        {
            text.AppendLine($"  PanGloss runs: {page.Items.Count} of {page.Total}" + (page.Dropped > 0 ? $" ({page.Dropped} more were dropped: older than the newest 200, or not written)" : string.Empty));
            foreach (var run in page.Items)
            {
                text.AppendLine($"    #{run.Sequence} {run.Label} {run.Subcommand} {run.Status}" +
                    (run.StopReason is { } stop ? " (" + stop + ")" : string.Empty) +
                    $" {run.WallSeconds:0.###}s exit {(run.ExitCode?.ToString() ?? "none")}" +
                    (run.PanGlossVersion is { } version ? " pangloss " + version : string.Empty) +
                    (run.ServeProcessId is { } serve ? " serve pid " + serve : string.Empty));
                text.AppendLine("      argv: " + string.Join(' ', run.Argv));
                text.AppendLine("      cwd: " + run.WorkingDirectory);
                foreach (var input in run.Inputs)
                    text.AppendLine($"      input: {input.Path} {input.Bytes} bytes sha256 {input.Sha256 ?? "not computed"}");
                if (run.KeptScratch is { } kept) text.AppendLine("      kept scratch: " + kept);
                if (run.Detail is { } why) text.AppendLine("      detail: " + why);
            }
            if (page.NextCursor is { } next) text.AppendLine("  Next page: --invocations --cursor " + next);
        }
        return text.ToString();
    }

    internal static string RenderJobQueueList(JobQueueListResponse response)
    {
        var text = new StringBuilder();
        if (response.Jobs.Count == 0) text.AppendLine("No active jobs.");
        foreach (var job in response.Jobs)
            text.AppendLine(job.JobId + "  " + job.Kind + "  " + JobStatusJson.ToWire(job.Status) + "  " + job.ProjectPath);
        if (response.NextCursor is { } next)
            text.AppendLine($"Showing {response.Jobs.Count:N0} of {response.Total:N0} jobs. Next page: --cursor {next}");
        foreach (var skipped in response.Unreadable ?? [])
        {
            var fix = skipped.Unreadable == UnreadableProject.NeedsUpgrade
                ? ": run `motif open \"" + skipped.Project + "\"`" : "";
            text.AppendLine("Could not read " + skipped.Project + " (" + skipped.Unreadable + fix + "); its jobs are not listed.");
        }
        return text.ToString();
    }

    internal static string RenderJobAssessments(JobAssessmentsResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine("Job " + response.JobId);
        if (response.Assessments.Count == 0)
        {
            text.AppendLine("  No Assessments.");
            return text.ToString();
        }
        foreach (var assessment in response.Assessments)
        {
            text.AppendLine("  " + assessment.AssessmentId + "  " + assessment.Assessor + "  " +
                assessment.Kind + "  " + assessment.SavedUtc);
        }
        return text.ToString();
    }

    internal static string RenderBaselineCaptured(BaselineCaptureResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine("Captured Baseline for " + response.FwDataPath);
        text.AppendLine("  Project identity: " + response.Token.ProjectIdentity);
        text.AppendLine("  Bundle digest:    " + response.Token.BundleDigest);
        text.AppendLine("  Captured:         " + response.Token.CapturedUtc);
        text.AppendLine("  Last save:        " + response.SourceLastWriteUtc.ToString("O") +
            "  (as of FieldWorks' last save)");
        text.AppendLine("  FieldWorks:       " + (response.FieldWorksHeldProject
            ? "holds the project open"
            : "does not currently hold the project"));
        text.AppendLine(response.ReusedExistingBytes
            ? "  The saved bytes matched the current Baseline; nothing new was written."
            : "  A new Baseline was captured and published.");
        if (response.RegistrationFailure is not null)
            text.AppendLine("  Warning: " + response.RegistrationFailure.Message);
        if (response.SourceIndexNote is not null) text.AppendLine("  Warning: " + response.SourceIndexNote);
        foreach (var warning in response.Warnings ?? []) text.AppendLine("  Warning: " + warning);
        return text.ToString();
    }

    /// <summary>The counts-and-one-page rendering <c>assess --summary</c> prints, as JSON or text.</summary>
    public static CommandResult RenderAssessSummary(System.Text.Json.Nodes.JsonObject page, string project, bool asJson)
    {
        if (asJson) return new CommandResult(0, page.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) +
            Environment.NewLine);
        var text = new StringBuilder();
        text.AppendLine(CountsLine(page["counts"]!.Deserialize<AssessmentCounts>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!));
        if (page["stoppedWords"] is System.Text.Json.Nodes.JsonObject stoppedPage)
            text.AppendLine(StoppedLine(stoppedPage["total"]!.GetValue<int>(),
                stoppedPage["words"]!.AsArray().Select(row => row!["word"]!.GetValue<string>()).ToArray()));
        text.AppendLine(WordsGivenLine(page["inputWords"]?.GetValue<int>() ?? 0, page["lowercaseWords"]?.GetValue<int>() ?? 0));
        var isNoStore = page["noStore"]?.GetValue<bool>() == true;
        text.AppendLine("Assessment: " + (isNoStore ? "(none — --no-store; nothing saved)" : page["assessment"]) + "  (" + page["showing"] + ")");
        if (page["projectRevision"] is { } projectRevision)
            text.AppendLine("  Project revision: " + projectRevision.GetValue<string>());
        if (page["baselineToken"]?["semanticSnapshotDigest"] is { } semanticDigest)
            text.AppendLine("  Semantic digest: " + semanticDigest.GetValue<string>());
        if (page["perWordParserWorkLimit"] is { } workLimit)
            text.AppendLine(LimitsLine(page["perWordTimeLimitMs"]?.GetValue<long>(),
                workLimit.Deserialize<SIL.Motif.Contract.Assess.ParserWorkLimit>()!.ToArgument()));
        if (page["parseLimit"] is System.Text.Json.Nodes.JsonObject parseLimit && parseLimit["limited"]?.GetValue<bool>() == true)
            text.AppendLine(MaxWordsLine(parseLimit["limit"]!.GetValue<string>(), parseLimit["seed"]!.Deserialize<long>(),
                parseLimit["parsed"]!.Deserialize<int>(), parseLimit["notParsed"]!.Deserialize<int>()));
        if (page["corpusWritingSystemWarning"] is { } corpusWarning) text.AppendLine("Warning: " + corpusWarning.GetValue<string>());
        foreach (var word in page["words"]!.AsArray())
            text.AppendLine($"  {word!["word"]}: {word["outcome"]}" +
                (word["reading"] is { } reading ? " (" + reading + ")" : string.Empty) +
                (word["stoppedBy"] is { } stoppedBy ? ", stopped by " + stoppedBy : string.Empty));
        if (page["nextCursor"] is { } next)
            text.AppendLine(page["assessment"] is { } stored
                ? $"More: motif assess \"{project}\" --assessment {stored} --cursor {next}"
                : "No Assessment was saved, so there is no further page: run without --summary for every word.");
        return new CommandResult(0, text.ToString());
    }

    private static string LimitsLine(long? timeLimitMs, string workLimit) =>
        $"  Per-word limits: parser work {workLimit}, time " +
        (timeLimitMs is { } ms ? ms.ToString("N0", CultureInfo.CurrentCulture) + " ms" : "none");

    private static string SecondPassLine(SecondPassReport pass)
    {
        var limits = "  Second pass: parser work " + pass.PerWordParserWorkLimit.ToArgument() + ", time " +
            (pass.PerWordTimeLimitMs is { } ms ? ms.ToString("N0", CultureInfo.CurrentCulture) + " ms" : "none");
        return pass.Words is { } words ? $"{limits}; {words:N0} words, {pass.Completed:N0} completed, {pass.Stopped:N0} stopped" : limits;
    }

    private static string WordsGivenLine(int given, int lowercase) =>
        $"  {given:N0} words given, {lowercase:N0} lowercase forms added";

    private static string StoppedLine(int total, IReadOnlyList<string> shown) =>
        $"  Stopped at a limit ({total:N0}): {string.Join(", ", shown)}" + (total > shown.Count ? $" and {total - shown.Count:N0} more" : "") +
        "; all of them with --json, or motif query words --at <state> --where 'parse.state = capped or parse.state = timed-out' --out stopped.txt";

    private static string CountsLine(AssessmentCounts counts) =>
        $"  Counts: {counts.Words} word(s); {counts.Analysed} analysed " +
        $"({counts.Accepted} accepted, {counts.GuessOnly} guess-only); {counts.NoAnalysis} no-analysis; " +
        $"{counts.Capped} stopped at a parser limit; {counts.TimedOut} stopped at the time safety net; {counts.Skipped} skipped" +
        (counts.NotParsed > 0 ? $"; {counts.NotParsed} not parsed" : string.Empty);

    private static string MaxWordsLine(string limit, long seed, int parsed, int notParsed) =>
        $"  Max-words limit: {limit} (seed {seed}); {parsed} parsed, {notParsed} not parsed; limited run not saved as a Coverage Assessment";

    internal static string RenderAssessed(AssessCommandResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine("Assessed " + response.Baseline.FwDataPath);
        text.AppendLine("  Last save: " + response.Baseline.SourceLastWriteUtc.ToString("O") +
            "  (as of FieldWorks' last save)");
        if (response.NoStore)
        {
            text.AppendLine("  Project revision: " + response.Baseline.Token.BundleDigest);
            text.AppendLine("  Semantic digest: " + response.Baseline.Token.SemanticSnapshotDigest);
        }
        text.AppendLine("  Selection: " + response.Selection.Words.Count + " word(s)");
        if (response.Population is { } population) text.AppendLine("  Population: " + CliTextFormatting.PopulationLine(population));
        if (AssessSummary.Scope(response) is { } scope) text.AppendLine("  Scope: " + scope);
        foreach (var entry in response.Selection.Provenance)
            text.AppendLine("    " + entry.Source + ": " + entry.Count);
        text.AppendLine("  Assessments: " + (response.AssessmentIds.Count == 0
            ? (response.NoStore ? "(none — --no-store; nothing saved)" : "(none — limited run not saved)")
            : string.Join(", ", response.AssessmentIds)));
        text.AppendLine(LimitsLine(response.PerWordTimeLimitMs, response.PerWordParserWorkLimit.ToArgument()));
        if (response.SecondPass is { } secondPass) text.AppendLine(SecondPassLine(secondPass));
        if (response.NoSecondPassReason is { } noSecondPass) text.AppendLine("  " + noSecondPass);
        if (response.ParseLimit is { Limited: true } parseLimit)
            text.AppendLine(MaxWordsLine(parseLimit.Limit, parseLimit.Seed, parseLimit.Parsed, parseLimit.NotParsed));
        text.AppendLine(CountsLine(response.Counts));
        if (AssessSummary.Stopped(response.Words) is { } stopped)
            text.AppendLine(StoppedLine(stopped.Total, [.. stopped.Words.Select(row => row.Word)]));
        text.AppendLine(WordsGivenLine(response.InputWords, response.LowercaseWords));
        if (response.CorpusWritingSystemWarning is { } corpusWarning) text.AppendLine("  Warning: " + corpusWarning);
        text.AppendLine();
        text.AppendLine(response.SummaryMarkdown);
        foreach (var word in response.Words)
        {
            if (word.Comparison is not { } comparison) continue;
            text.AppendLine($"  {word.Word}: {comparison.Headline}");
            if (comparison.Detail.Length > 0) text.AppendLine("    " + comparison.Detail);
        }
        return text.ToString();
    }

    internal static string RenderDefaultSelection(DefaultSelectionResponse response) =>
        RenderDefaultOnly(response) + RenderParsimonySelection(response.ParsimonySelection);

    private static string RenderParsimonySelection(NamedSelectionProjection? selection) => selection is null
        ? "No Parsimony Selection is saved." + Environment.NewLine
        : $"Parsimony Selection: {selection.Name}{Environment.NewLine}" +
            $"  Texts:           {selection.TextIds.Count:N0}{Environment.NewLine}" +
            $"  Updated:         {selection.UpdatedUtc}{Environment.NewLine}";

    private static string RenderDefaultOnly(DefaultSelectionResponse response)
    {
        if (response.Selection is null)
            return "No default Selection is saved." + Environment.NewLine +
                (response.SetupSkipped ? "Setup skipped for this project." + Environment.NewLine : string.Empty);
        var selection = response.Selection;
        var timeLimit = selection.Limits.TimeMode switch
        {
            SelectionTimeLimitMode.Explicit => $"{selection.Limits.ExplicitPerWordLimitMs!.Value:N0} ms on this computer",
            SelectionTimeLimitMode.Estimated when !selection.Limits.PerWordParserWorkLimit.IsUnbounded => "estimated",
            _ => "none",
        };
        return $"Default Selection: {selection.Name}{Environment.NewLine}" +
            (selection.TextIds.Count == 0 && selection.ExcludedTextIds.Count > 0
                ? $"  Texts:           every Text but the excluded{Environment.NewLine}"
                : $"  Texts:           {selection.TextIds.Count:N0}{Environment.NewLine}") +
            (selection.ExcludedTextIds.Count > 0
                ? $"  Excluded Texts:  {selection.ExcludedTextIds.Count:N0}: " +
                  $"{string.Join(",", selection.ExcludedTextIds.Select(id => id.ToString("D")))}{Environment.NewLine}"
                : string.Empty) +
            $"  Added words:     {selection.AddedWords.Count:N0}{Environment.NewLine}" +
            (selection.WordList is { } list
                ? $"  Word list:       {list.Source} {list.Sha256}, {list.Counts.Count:N0} words with a count, " +
                  $"{selection.AddedWords.Count - list.Counts.Count:N0} with none known{Environment.NewLine}"
                : string.Empty) +
            $"  Work limit:      {(selection.Limits.PerWordParserWorkLimit.Work is { } work ? work.ToString("N0", CultureInfo.CurrentCulture) + " parser work" : "none")}{Environment.NewLine}" +
            $"  Time safety net: {timeLimit}{Environment.NewLine}" +
            $"  Updated:         {selection.UpdatedUtc}{Environment.NewLine}";
    }

    internal static string RenderSourceProgress(SourceProgressResponse response)
    {
        var lines = new List<string>();
        if (response.ApprovedPlaces is { } approved)
        {
            lines.Add($"Source {response.Source}: {approved:N0} of {response.EligiblePlaces:N0} eligible places approved");
            lines.Add("Evidence revision: " + response.EvidenceRevision);
            lines.AddRange(response.Passages.Select(row => $"{row.Locator}: {row.ApprovedPlaces:N0} of {row.EligiblePlaces:N0} eligible places approved"));
        }
        else
        {
            lines.AddRange([$"Source {response.Source}: {response.EligiblePlaces:N0} eligible places", "Approved places: unavailable",
                "Evidence revision: " + response.EvidenceRevision]);
            lines.AddRange(response.Passages.Select(row => $"{row.Locator}: {row.EligiblePlaces:N0} eligible places; approved unavailable"));
        }
        if (response.UnreadableApprovals.Count > 0)
            lines.Add("Approvals that cannot be read, so not counted: " + string.Join(", ", response.UnreadableApprovals));
        foreach (var conflict in response.ConflictedApprovals)
            lines.Add($"{conflict.Anchor}: approved with different analyses ({string.Join(", ", conflict.Analyses)}), so not counted. Approve it again to choose one.");
        if (response.OrphanedApprovals.Count > 0)
            lines.Add("Approvals for Passages the Source no longer has, so not counted: " + string.Join(", ", response.OrphanedApprovals));
        foreach (var group in response.UnplacedText)
            lines.Add($"{group.Book}: {group.Verses:N0} verses with text have no Segment ({group.Reason}); first {string.Join(", ", group.First)}");
        foreach (var warning in response.Warnings)
            lines.Add("Warning: " + warning);
        if (response.NextCursor is { } cursor) lines.Add("Next cursor: " + cursor);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    internal static string RenderProgress(ProgressResponse response)
    {
        static string Counts(ProgressBuckets counts) =>
            $"{counts.Approved:N0}/{counts.Total:N0} approved, {counts.Misspelled:N0} misspelled, {counts.Unmeasured:N0} unmeasured";
        var lines = new List<string> { "Progress " + response.Revision };
        if (response.Totals is { } totals)
        {
            lines.Add("Tokens: " + Counts(totals.Tokens));
            lines.Add("Types:  " + Counts(totals.Types));
        }
        lines.AddRange(response.Rows.Select(row =>
            $"{row.Title} ({row.Id:D}): tokens {Counts(row.Tokens)}; types {Counts(row.Types)}"));
        if (!response.Freshness.JudgementsCurrent) lines.Add("Judgements may be stale; refresh the saved project.");
        lines.Add("Parser evidence, Checked and changed readings are unavailable.");
        if (response.NextCursor is { } cursor) lines.Add("Next cursor: " + cursor);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    internal static string RenderOverview(OverviewResponse response)
    {
        var text = new StringBuilder();
        var fileName = string.IsNullOrWhiteSpace(response.ProjectFileName)
            ? response.ProjectName
            : response.ProjectFileName;
        var freshness = response.BaselineCapturedUtc is null
            ? "No Baseline"
            : response.IsStale ? "Saved since Baseline" : "Current";
        var baselineTime = response.BaselineCapturedUtc?.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        var savedTime = response.LastFieldWorksSaveUtc?.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
            ?? "unknown";
        var timestamps = baselineTime is null ? string.Empty
            : $" (Baseline {baselineTime}, FieldWorks saved {savedTime})";
        text.AppendLine($"{response.ProjectName}  {fileName}  {freshness}{timestamps}");
        if (response.TrialScope is { } trialScope) text.AppendLine($"Trial scope: {trialScope}");
        if (response.SelectionResolved)
            text.AppendLine($"Selection default: {response.SelectionTextCount:N0} text + " +
                $"{response.SelectionAddedWordCount:N0} words = {response.SelectionWordCount:N0} words, " +
                $"{response.TextOccurrenceCount:N0} occurrences");
        else
            text.AppendLine("Selection default: not resolved against this Baseline");
        text.AppendLine($"Project    {response.WordformCount:N0} wordforms  {OverviewGrammarCounts(response)}  {response.LexemeCount:N0} lexemes");
        text.AppendLine($"Fingerprints baseline {CliTextFormatting.ShortHash(response.BaselineToken?.SemanticSnapshotDigest)}  " +
            $"grammar {CliTextFormatting.ShortHash(response.GrammarFingerprint)}  Selection {CliTextFormatting.ShortHash(response.SelectionFingerprint)}");
        var coverage = CliTextFormatting.FormatPercent(response.WordCoveragePercent);
        var occurrenceCoverage = CliTextFormatting.FormatPercent(response.TextCoverage.OccurrenceCoveragePercent);
        text.AppendLine($"Coverage   {response.TextCoverage.ParsedWords:N0}/{response.SelectionWordCount:N0} parse ({coverage})  " +
            $"{response.TextCoverage.NoParseWords:N0} no parse  {response.TextCoverage.UnknownWords:N0} limit  " +
            $"{response.TextCoverage.SkippedWords:N0} skipped");
        text.AppendLine($"           {response.TextCoverage.ParsedOccurrences:N0}/{response.TextCoverage.TotalOccurrences:N0} occurrences covered ({occurrenceCoverage})");
        OverviewMeasuresTextRenderer.AppendLeftOut(text, response.TextCoverage);
        OverviewMeasuresTextRenderer.AppendUnparsed(text, response.LookFirst.UnparsedWords);
        OverviewMeasuresTextRenderer.AppendUntaggedStems(text, response.LookFirst.StemsWithoutInflectionClass);
        OverviewMeasuresTextRenderer.AppendNotMeasured(text, response.TextCoverage);
        OverviewMeasuresTextRenderer.AppendBands(text, response.FrequencyBands);
        OverviewMeasuresTextRenderer.AppendAmbiguity(text, response.Ambiguity);
        text.AppendLine($"Accuracy   {response.Accuracy.ApprovedWordsKept:N0}/{response.Accuracy.ApprovedWordCount:N0} approved kept  " +
            $"{response.Accuracy.Violations:N0} violations  {response.Accuracy.UnknownWords:N0} unknown");
        text.AppendLine($"           rejected analyses rebuilt {response.Accuracy.RejectedAnalysesRebuilt:N0}  " +
            $"rejected words matched {response.Accuracy.RejectedWordsInMatchCell:N0}/{response.Accuracy.RejectedWordCount:N0}  " +
            $"candidates confirmed {response.Accuracy.CandidatesConfirmed:N0}/{response.Accuracy.CandidateWordCount:N0}");
        if (response.Warnings is not null)
            text.AppendLine($"Warnings   {response.Warnings.Count?.ToString("N0") ?? "unknown"} findings " +
                $"({CliTextFormatting.CountLabel(response.Warnings.ErrorCount, "error", "errors")}, " +
                $"{CliTextFormatting.CountLabel(response.Warnings.WarningCount, "warning", "warnings")}, " +
                $"{response.Warnings.InformationCount?.ToString("N0") ?? "unknown"} information)");
        if (response.Warnings?.YourWords is { } touched)
        {
            text.AppendLine($"           {DiagnosticsTextRenderer.TouchedLine(touched)}");
            if (DiagnosticsTextRenderer.CandidateLine(touched.ByMembershipOnly, touched.BySpellingOnly) is { } candidates)
                text.AppendLine($"           Not counted: {candidates}");
        }
        return text.ToString();
    }

    private static string OverviewGrammarCounts(OverviewResponse response) =>
        response.GrammarCounts is { } counts
            ? $"{counts.AffixForms:N0} affix forms, {counts.CompoundRules:N0} compound rules, {counts.PhonologicalRules:N0} phonological rules"
            : response.BaselineCapturedUtc is null ? "grammar counts: no Baseline yet" : "grammar counts: unavailable";
}
