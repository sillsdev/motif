using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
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

    /// <summary>The facts of one Apply, taken before the Receipt releases the Trial jobs.</summary>
    internal static ProgressEvent ForApply(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        int operations, ProgressGrammarCounts? before, ProgressGrammarCounts? after, string? gateJobId, bool recovered = false)
    {
        var trial = ReadTrial(database, project, proposal, gateJobId);
        double? applySeconds = !recovered && ApplyStarted.Value is { } started
            ? Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds, 3) : null;
        var facts = trial.Facts with
        {
            ProposalId = proposal.Value,
            Outcome = ProgressOutcome.Applied,
            OperationCount = operations,
            ApplySeconds = applySeconds,
            WallSeconds = applySeconds is { } apply && (trial.Facts.TrialSeconds is not null || trial.Facts.TrialsBeforeApply == 0)
                ? Math.Round(apply + (trial.Facts.TrialSeconds ?? 0), 3) : null,
            LexicalEntries = after?.Entries,
            PhonologicalRules = after?.PhonRules,
            MorphologicalRules = after?.MorphRules,
            Delta = before is null || after is null ? null : new ProgressGrammarCounts(after.Entries - before.Entries,
                after.PhonRules - before.PhonRules, after.MorphRules - before.MorphRules,
                after.Allomorphs - before.Allomorphs),
        };
        var countsReason = recovered ? ProgressUnavailable.Recovered : ProgressUnavailable.ReadFailed;
        return Seal(facts, countsReason, trial.Missing,
            recovered ? ProgressUnavailable.Recovered : ProgressUnavailable.ReadFailed);
    }

    /// <summary>The facts of a discard or a status change, which open no project.</summary>
    internal static ProgressEvent ForClosing(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        string outcome, int? operations)
    {
        var trial = ReadTrial(database, project, proposal, gateJobId: null);
        var facts = trial.Facts with
        {
            ProposalId = proposal.Value,
            Outcome = outcome,
            OperationCount = operations,
            WallSeconds = trial.Facts.TrialSeconds,
        };
        return Seal(facts, ProgressUnavailable.ProjectNotOpen, trial.Missing, ProgressUnavailable.NotAnApply);
    }

    /// <summary>
    /// The facts of an undo. The project is put back from a copy and not opened, so its counts are the recorded Apply's
    /// taken back; without that record they are unknown.
    /// </summary>
    internal static ProgressEvent ForRevert(string proposalId, ProgressEvent? applied)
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
        return Seal(facts, ProgressUnavailable.ProjectNotOpen, ProgressUnavailable.NotAnApply,
            ProgressUnavailable.NotAnApply);
    }

    // Names every value the event lacks under its reason, so no reader takes an absent one for zero.
    internal static ProgressEvent Seal(ProgressEvent facts, string countsReason, string trialReason, string applyReason)
    {
        var missing = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Lacks(object? value, string field, string reason)
        {
            if (value is not null) return;
            if (!missing.TryGetValue(reason, out var fields)) missing[reason] = fields = [];
            fields.Add(field);
        }
        Lacks(facts.ApplySeconds, "applySeconds", applyReason);
        Lacks(facts.TrialSeconds, "trialSeconds", trialReason);
        Lacks(facts.WallSeconds, "wallSeconds",
            facts.Outcome == ProgressOutcome.Applied && facts.ApplySeconds is null ? applyReason : trialReason);
        Lacks(facts.TrialsBeforeApply, "trialsBeforeApply", trialReason);
        Lacks(facts.OperationCount, "operationCount", ProgressUnavailable.ReadFailed);
        Lacks(facts.Delta, "delta", countsReason);
        Lacks(facts.LexicalEntries, "lexicalEntries", countsReason);
        Lacks(facts.PhonologicalRules, "phonologicalRules", countsReason);
        Lacks(facts.MorphologicalRules, "morphologicalRules", countsReason);
        Lacks(facts.MsPerWord, "msPerWord", trialReason);
        Lacks(facts.ParserWorkRatio, "parserWorkRatio", trialReason);
        Lacks(facts.WordsAtWorkCap, "wordsAtWorkCap", trialReason);
        Lacks(facts.TokenCoverage, "tokenCoverage", ProgressUnavailable.NoCorpusParse);
        Lacks(facts.TypeCoverage, "typeCoverage", ProgressUnavailable.NoCorpusParse);
        Lacks(facts.GrammarCompleteness, "grammarCompleteness", ProgressUnavailable.NoMeasure);
        Lacks(facts.LexicalCompleteness, "lexicalCompleteness", ProgressUnavailable.NoMeasure);
        Lacks(facts.DoubledStock, "doubledStock", ProgressUnavailable.NeedsScan);
        Lacks(facts.StructureDebt, "structureDebt", ProgressUnavailable.NeedsScan);
        Lacks(facts.InputTokens, "inputTokens", ProgressUnavailable.NotSupplied);
        Lacks(facts.OutputTokens, "outputTokens", ProgressUnavailable.NotSupplied);
        return facts with
        {
            Unavailable = missing.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value,
                StringComparer.Ordinal),
        };
    }

    private static (ProgressEvent Facts, string Missing) ReadTrial(MotifDatabase database, ProjectLocator project,
        CanonicalId proposal, string? gateJobId)
    {
        try
        {
            var listings = Trials.OrderedListingsFor(database, ProjectWorkspaceKey.Compute(project));
            var jobs = Trials.ReadJobsFor(database, listings, proposal.Value);
            if (jobs.Count == 0) return (new ProgressEvent { TrialsBeforeApply = 0 }, ProgressUnavailable.NoTrial);
            var completed = jobs.Where(job => job.Status == JobStatus.Completed).ToArray();
            var times = completed.Select(TrialTimes.Of).ToArray();
            var gate = jobs.FirstOrDefault(job => job.JobId == gateJobId)
                ?? completed.FirstOrDefault(job => !TrialSampleKind.IsWorkingSet(TrialJobInput.Parse(job.InputJson).Sample));
            var parsed = gate is null ? null : TrialTimes.Of(gate)?.Phases
                .FirstOrDefault(phase => phase.Name == TrialPhaseNames.ParseAfter && phase.Seconds > 0);
            var (ratio, atCap, compared) = gate is null ? (null, null, null) : ReadReport(database, proposal.Value, gate.JobId);
            return (new ProgressEvent
            {
                TrialsBeforeApply = jobs.Count,
                TrialSeconds = times.Length == 0 || times.Any(time => time is null)
                    ? null : Math.Round(times.Sum(time => time!.TotalSeconds), 3),
                MsPerWord = parsed is null || compared is not > 0 ? null
                    : Math.Round(parsed.Seconds * 1000 / compared.Value, 3),
                ParserWorkRatio = ratio is null ? null : Math.Round(ratio.Value, 3),
                WordsAtWorkCap = atCap,
            }, ProgressUnavailable.NotInTrial);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The Trials of Proposal '{0}' could not be read: {1}", proposal.Value, exception.Message);
            return (new ProgressEvent(), ProgressUnavailable.ReadFailed);
        }
    }

    // Three numbers read in place, so the saved report is never loaded.
    private static (double? Ratio, int? WordsAtCap, int? WordsCompared) ReadReport(MotifDatabase database, string proposalId, string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(SummaryJson, '$.summary.parserWork.ratio'), " +
            "json_extract(SummaryJson, '$.summary.parseCost.wordsAtLimit'), " +
            "json_extract(SummaryJson, '$.summary.parserWork.wordsCompared') FROM ReviewReports " +
            "WHERE ProposalId = $proposal AND TrialJobId = $job ORDER BY CreatedUtc DESC LIMIT 1;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$job", jobId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (null, null, null);
        return (reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2));
    }
}
