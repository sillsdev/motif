using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Gathers a <see cref="ProgressEvent"/> from what a command already holds: the open project's object counts, and the
/// Proposal's Trial jobs and saved report. It loads no project and parses nothing, and no failure here reaches the
/// command: the value is left out with its reason.
/// </summary>
internal static class ProgressEventFacts
{
    private static readonly AsyncLocal<long?> ApplyStarted = new();

    /// <summary>
    /// Starts timing an Apply unless an outer front door already did, so the event times the project load and Dry Run
    /// too. Disposing ends it.
    /// </summary>
    internal static IDisposable TimeApply()
    {
        var outer = ApplyStarted.Value;
        ApplyStarted.Value = outer ?? Stopwatch.GetTimestamp();
        return new Restore(outer);
    }

    /// <summary>The largest token count an event holds.</summary>
    internal const long MostTokens = 1_000_000_000_000;

    private static readonly AsyncLocal<(long? Input, long? Output)> CallerTokens = new();

    /// <summary>Gives every event recorded before disposal the token counts this caller passed.</summary>
    internal static IDisposable WithTokens(long? input, long? output)
    {
        var outer = CallerTokens.Value;
        CallerTokens.Value = (input, output);
        return new RestoreTokens(outer);
    }

    private sealed class RestoreTokens((long?, long?) outer) : IDisposable
    {
        public void Dispose() => CallerTokens.Value = outer;
    }

    private sealed class Restore(long? outer) : IDisposable
    {
        public void Dispose() => ApplyStarted.Value = outer;
    }

    /// <summary>The object counts of an open project, or null when they could not be read.</summary>
    internal static ProgressGrammarCounts? Count(LcmCache cache)
    {
        try
        {
            var services = cache.ServiceLocator;
            var morphology = cache.LangProject.MorphologicalDataOA;
            return new ProgressGrammarCounts(
                services.GetInstance<ILexEntryRepository>().Count,
                cache.LangProject.PhonologicalDataOA?.PhonRulesOS.Count ?? 0,
                (morphology?.CompoundRulesOS.Count ?? 0) +
                    services.GetInstance<IMoInflAffMsaRepository>().Count +
                    services.GetInstance<IMoDerivAffMsaRepository>().Count +
                    services.GetInstance<IMoDerivStepMsaRepository>().Count +
                    services.GetInstance<IMoUnclassifiedAffixMsaRepository>().Count,
                services.GetInstance<IMoStemAllomorphRepository>().Count +
                    services.GetInstance<IMoAffixAllomorphRepository>().Count +
                    services.GetInstance<IMoAffixProcessRepository>().Count);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The grammar's objects could not be counted: {0}", exception.Message);
            return null;
        }
    }

    /// <summary>The revision a Trial must name for its figures to describe this Proposal, or null when unreadable.</summary>
    internal static string? RevisionOf(Func<ProposalRecord> read)
    {
        try { return IntentDigest.Compute(ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(read()))); }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("A Proposal's revision could not be read: {0}", exception.Message);
            return null;
        }
    }

    /// <summary>The facts of one Apply, taken before the Receipt releases the Trial jobs.</summary>
    internal static ProgressEvent ForApply(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        int operations, ProgressGrammarCounts? before, ProgressGrammarCounts? after, string? gateJobId, string? revision,
        bool alreadyApplied = false, bool recovered = false)
    {
        double? applySeconds = !recovered && ApplyStarted.Value is { } started
            ? Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds, 3) : null;
        // A Trial still running while this Apply ran must not count the same moments twice.
        var trial = ReadTrial(database, project, proposal, gateJobId, revision,
            DateTimeOffset.UtcNow.AddSeconds(-(applySeconds ?? 0)));
        var facts = trial.Facts with
        {
            ProposalId = proposal.Value,
            Outcome = ManifestStatus.Applied,
            OperationCount = operations,
            ApplySeconds = applySeconds,
            WallSecondsAtLeast = applySeconds is { } apply && trial.Facts.TrialSecondsAtLeast is { } tried
                ? Math.Round(apply + tried, 3) : null,
            LexicalEntries = after?.Entries,
            PhonologicalRules = after?.PhonRules,
            MorphologicalRules = after?.MorphRules,
            Delta = alreadyApplied || before is null || after is null ? null : new ProgressGrammarCounts(
                after.Entries - before.Entries, after.PhonRules - before.PhonRules,
                after.MorphRules - before.MorphRules, after.Allomorphs - before.Allomorphs),
        };
        var unseen = recovered ? ProgressUnavailable.Recovered : ProgressUnavailable.ReadFailed;
        return Seal(facts, new Reasons(unseen, alreadyApplied ? ProgressUnavailable.AlreadyApplied : unseen, unseen,
            ProgressUnavailable.ReadFailed, trial.Totals, trial.Figures, trial.Parse));
    }

    /// <summary>The facts of a discard or a status change, which open no project.</summary>
    internal static ProgressEvent ForClosing(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        string outcome, int? operations, string? revision)
    {
        var trial = ReadTrial(database, project, proposal, gateJobId: null, revision, DateTimeOffset.UtcNow);
        var facts = trial.Facts with
        {
            ProposalId = proposal.Value,
            Outcome = outcome,
            OperationCount = operations,
            WallSecondsAtLeast = trial.Facts.TrialSecondsAtLeast,
        };
        return Seal(facts, new Reasons(ProgressUnavailable.ProjectNotOpen, ProgressUnavailable.ProjectNotOpen,
            ProgressUnavailable.NotAnApply, ProgressUnavailable.ReadFailed, trial.Totals, trial.Figures, trial.Parse));
    }

    /// <summary>
    /// The facts of an undo. The project is put back from a copy and not opened, so its counts are the recorded Apply's
    /// taken back; without that record they are unknown.
    /// </summary>
    internal static ProgressEvent ForRevert(string proposalId, ProgressEvent? applied, bool unread = false)
    {
        var delta = applied?.Delta;
        var facts = new ProgressEvent
        {
            ProposalId = proposalId,
            Outcome = ProgressOutcome.Reverted,
            BacktrackOf = proposalId,
            OperationCount = applied?.OperationCount,
            Delta = delta is null ? null
                : new ProgressGrammarCounts(-delta.Entries, -delta.PhonRules, -delta.MorphRules, -delta.Allomorphs),
            LexicalEntries = applied?.LexicalEntries - delta?.Entries,
            PhonologicalRules = applied?.PhonologicalRules - delta?.PhonRules,
            MorphologicalRules = applied?.MorphologicalRules - delta?.MorphRules,
        };
        var none = unread ? ProgressUnavailable.ReadFailed : ProgressUnavailable.NoRecordedApply;
        return Seal(facts, new Reasons(none, none, ProgressUnavailable.NotAnApply, none, ProgressUnavailable.NotAnApply,
            ProgressUnavailable.NotAnApply, ProgressUnavailable.NotAnApply));
    }

    // Why each group of values is absent, when it is.
    private sealed record Reasons(string Counts, string Delta, string Apply, string Operations, string Totals,
        string Figures, string Parse);

    // Names every value the event lacks under its reason, so no reader takes an absent one for zero.
    private static ProgressEvent Seal(ProgressEvent facts, Reasons why)
    {
        static long? Held(long? tokens) => tokens is >= 0 and <= MostTokens ? tokens : null;
        static string WhyNot(long? tokens) =>
            tokens is null ? ProgressUnavailable.NotSupplied : ProgressUnavailable.OutOfRange;
        var (input, output) = CallerTokens.Value;
        facts = facts with { InputTokens = Held(input), OutputTokens = Held(output) };
        var missing = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Lacks(object? value, string field, string reason)
        {
            if (value is not null) return;
            if (!missing.TryGetValue(reason, out var fields)) missing[reason] = fields = [];
            fields.Add(field);
        }
        Lacks(facts.ApplySeconds, "applySeconds", why.Apply);
        Lacks(facts.TrialSecondsAtLeast, "trialSecondsAtLeast", why.Totals);
        Lacks(facts.WallSecondsAtLeast, "wallSecondsAtLeast",
            facts.Outcome == ManifestStatus.Applied && facts.ApplySeconds is null ? why.Apply : why.Totals);
        Lacks(facts.TrialsAtLeast, "trialsAtLeast", why.Totals);
        Lacks(facts.OperationCount, "operationCount", why.Operations);
        Lacks(facts.Delta, "delta", why.Delta);
        Lacks(facts.LexicalEntries, "lexicalEntries", why.Counts);
        Lacks(facts.PhonologicalRules, "phonologicalRules", why.Counts);
        Lacks(facts.MorphologicalRules, "morphologicalRules", why.Counts);
        Lacks(facts.MsPerWord, "msPerWord", why.Parse);
        Lacks(facts.WordsParsed, "wordsParsed", why.Figures);
        Lacks(facts.WordsReused, "wordsReused", why.Figures);
        Lacks(facts.ParserWorkRatio, "parserWorkRatio", why.Figures);
        Lacks(facts.WordsAtWorkCap, "wordsAtWorkCap", why.Figures);
        Lacks(facts.TokenCoverage, "tokenCoverage", ProgressUnavailable.NoCorpusParse);
        Lacks(facts.TypeCoverage, "typeCoverage", ProgressUnavailable.NoCorpusParse);
        Lacks(facts.GrammarCompleteness, "grammarCompleteness", ProgressUnavailable.NoMeasure);
        Lacks(facts.LexicalCompleteness, "lexicalCompleteness", ProgressUnavailable.NoMeasure);
        Lacks(facts.DoubledStock, "doubledStock", ProgressUnavailable.NeedsScan);
        Lacks(facts.StructureDebt, "structureDebt", ProgressUnavailable.NeedsScan);
        Lacks(facts.InputTokens, "inputTokens", WhyNot(input));
        Lacks(facts.OutputTokens, "outputTokens", WhyNot(output));
        return facts with
        {
            Unavailable = missing.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value,
                StringComparer.Ordinal),
        };
    }

    private sealed record TrialFacts(ProgressEvent Facts, string Totals, string Figures, string Parse)
    {
        internal static TrialFacts Missing(ProgressEvent facts, string reason) => new(facts, reason, reason, reason);
    }

    // The totals count every revision's Trials; the figures come only from a Trial of this one.
    private static TrialFacts ReadTrial(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        string? gateJobId, string? revision, DateTimeOffset until)
    {
        try
        {
            var listings = Trials.OrderedListingsFor(database, ProjectWorkspaceKey.Compute(project));
            var jobs = Trials.ReadJobsFor(database, listings, proposal.Value);
            // None held is not none run: a store upgrade, a purge and an eviction all remove Trial jobs.
            if (jobs.Count == 0) return TrialFacts.Missing(new ProgressEvent(), ProgressUnavailable.NoTrialHeld);
            var completed = jobs.Where(job => job.Status == JobStatus.Completed).ToArray();
            var underway = TrialTimes.SecondsUnderway(jobs, until);
            var totals = new ProgressEvent
            {
                TrialsAtLeast = jobs.Count,
                TrialSecondsAtLeast = underway is { } seconds ? Math.Round(seconds, 3) : null,
            };
            var untimed = completed.Length == 0 ? ProgressUnavailable.NoCompletedTrial : ProgressUnavailable.NotInTrial;
            var ofRevision = completed.Where(job => Measures(job, revision) == Measured.Revision).ToArray();
            var gate = ofRevision.FirstOrDefault(job => job.JobId == gateJobId) ?? ofRevision.FirstOrDefault();
            if (gate is null)
            {
                var none = completed.Length == 0 ? ProgressUnavailable.NoCompletedTrial
                    : revision is null ? ProgressUnavailable.ReadFailed
                    : completed.Any(job => Measures(job, revision) == Measured.WordList)
                        ? ProgressUnavailable.WordListTrialOnly
                    : ProgressUnavailable.NoTrialOfRevision;
                return new TrialFacts(totals, untimed, none, none);
            }
            var (ratio, atCap) = ReadReport(database, proposal.Value, gate.JobId);
            var parse = ReadParse(gate);
            return new TrialFacts(totals with
            {
                MsPerWord = parse.MsPerWord,
                WordsParsed = parse.Parsed,
                WordsReused = parse.Reused,
                ParserWorkRatio = ratio is null ? null : Math.Round(ratio.Value, 3),
                WordsAtWorkCap = atCap,
            }, untimed, ProgressUnavailable.NotInTrial, parse.Missing);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The Trials of Proposal '{0}' could not be read: {1}", proposal.Value, exception.Message);
            return TrialFacts.Missing(new ProgressEvent(), ProgressUnavailable.ReadFailed);
        }
    }

    private enum Measured { Other, WordList, Revision }

    // A word-list Trial measures only its chosen words, so it never stands for the revision.
    private static Measured Measures(JobRecord job, string? revision)
    {
        if (revision is null) return Measured.Other;
        try
        {
            var input = TrialJobInput.Parse(job.InputJson);
            if (input.Proposal?.IntentDigest != revision) return Measured.Other;
            return TrialSampleKind.IsWorkingSet(input.Sample) ? Measured.WordList : Measured.Revision;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException)
        {
            return Measured.Other;
        }
    }

    // Parse-after seconds over the words that pass parsed; the reused words cost it no parse time.
    private static (double? MsPerWord, int? Parsed, int? Reused, string Missing) ReadParse(JobRecord job)
    {
        var phase = TrialTimes.Of(job)?.Phases.FirstOrDefault(item => item.Name == TrialPhaseNames.ParseAfter);
        using var result = JsonDocument.Parse(job.ResultJson!);
        if (!result.RootElement.TryGetProperty("reviewAfterReuse", out var reuse) ||
            !reuse.TryGetProperty("reusedWords", out var reusedWords) ||
            !reuse.TryGetProperty("parsedWords", out var parsedWords))
            return (null, null, null, ProgressUnavailable.NotInTrial);
        int parsed = parsedWords.GetInt32(), reused = reusedWords.GetInt32();
        // A wholly reused pass still logs its overhead, which is no parse time.
        if (parsed == 0 && reused > 0) return (null, parsed, reused, ProgressUnavailable.ReusedParses);
        return (phase is { Seconds: > 0 } && parsed > 0 ? Math.Round(phase.Seconds * 1000 / parsed, 3) : null,
            parsed, reused, parsed == 0 ? ProgressUnavailable.NothingToParse : ProgressUnavailable.NotInTrial);
    }

    // Two numbers read in place, so the saved report is never loaded.
    private static (double? Ratio, int? WordsAtCap) ReadReport(MotifDatabase database, string proposalId, string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(SummaryJson, '$.summary.parserWork.ratio'), " +
            "json_extract(SummaryJson, '$.summary.parseCost.wordsAtLimit') FROM ReviewReports " +
            "WHERE ProposalId = $proposal AND TrialJobId = $job ORDER BY CreatedUtc DESC LIMIT 1;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$job", jobId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (null, null);
        return (reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.IsDBNull(1) ? null : reader.GetInt32(1));
    }
}
