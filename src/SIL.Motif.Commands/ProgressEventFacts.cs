using SIL.Motif.Scripture;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Contract;
using SIL.Motif.Commands.Grammar;
using System.Diagnostics;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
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
                    services.GetInstance<IMoAffixProcessRepository>().Count)
            {
                AdHocRules = GrammarStructureDebtReader.AdHocProhibitions(cache).Length,
                Templates = services.GetInstance<IMoInflAffixTemplateRepository>().Count,
                Slots = services.GetInstance<IMoInflAffixSlotRepository>().Count,
                NaturalClasses = services.GetInstance<IPhNaturalClassRepository>().Count,
                Environments = services.GetInstance<IPhEnvironmentRepository>().Count,
                Phonemes = services.GetInstance<IPhPhonemeRepository>().Count,
                InflectionClasses = services.GetInstance<IMoInflClassRepository>().Count,
                StemNames = services.GetInstance<IMoStemNameRepository>().Count,
                InflectionFeatures = cache.LangProject.MsFeatureSystemOA?.FeaturesOC.Count ?? 0,
                PhonologicalFeatures = cache.LangProject.PhFeatureSystemOA?.FeaturesOC.Count ?? 0,
            };
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The grammar's objects could not be counted: {0}", exception.Message);
            return null;
        }
    }

    private static readonly ProgressGrammarCounts NoObjects = new(0, 0, 0, 0)
    {
        AdHocRules = 0, Templates = 0, Slots = 0, NaturalClasses = 0, Environments = 0, Phonemes = 0,
        InflectionClasses = 0, StemNames = 0, InflectionFeatures = 0, PhonologicalFeatures = 0,
    };

    // A count either side lacks stays absent.
    private static ProgressGrammarCounts Change(ProgressGrammarCounts from, ProgressGrammarCounts to) =>
        new(to.Entries - from.Entries, to.PhonRules - from.PhonRules, to.MorphRules - from.MorphRules,
            to.Allomorphs - from.Allomorphs)
        {
            AdHocRules = to.AdHocRules - from.AdHocRules,
            Templates = to.Templates - from.Templates,
            Slots = to.Slots - from.Slots,
            NaturalClasses = to.NaturalClasses - from.NaturalClasses,
            Environments = to.Environments - from.Environments,
            Phonemes = to.Phonemes - from.Phonemes,
            InflectionClasses = to.InflectionClasses - from.InflectionClasses,
            StemNames = to.StemNames - from.StemNames,
            InflectionFeatures = to.InflectionFeatures - from.InflectionFeatures,
            PhonologicalFeatures = to.PhonologicalFeatures - from.PhonologicalFeatures,
        };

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
        bool alreadyApplied = false, bool recovered = false, AppliedProject? saved = null)
    {
        var measures = Measure(database, project, proposal, gateJobId, revision, recovered ? null : saved);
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
            Inventory = after,
            LexicalEntries = after?.Entries,
            PhonologicalRules = after?.PhonRules,
            MorphologicalRules = after?.MorphRules,
            Delta = alreadyApplied || before is null || after is null ? null : Change(before, after),
        };
        var unseen = recovered ? ProgressUnavailable.Recovered : ProgressUnavailable.ReadFailed;
        var coverage = measures.Coverage;
        if (coverage is { Reason: null, State: { } state })
        {
            var (key, payload) = CoverageStateStore.Encode(state);
            facts = facts with
            {
                TokenCoverage = coverage.TokenShare, TypeCoverage = coverage.TypeShare,
                DoubledStock = coverage.DoubledShare, Coverage = coverage.Coverage,
                CoverageState = key, CoverageStatePayload = payload,
            };
        }
        facts = facts with { StructureDebt = measures.Debt };
        if (!recovered && saved is not null && facts.Coverage is null)
            facts = facts with
            {
                CoverageNotice = GrammarCoverage.Notice(coverage ?? new GrammarCoverage.Outcome(
                    ProgressUnavailable.NoTrialHeld, "There is no Trial of this revision."), project, applied: true),
            };
        return Seal(facts, new Reasons(unseen, alreadyApplied ? ProgressUnavailable.AlreadyApplied : unseen, unseen,
            ProgressUnavailable.ReadFailed, trial.Totals, trial.Figures, trial.Parse)
        {
            Coverage = coverage?.Reason ?? (recovered ? ProgressUnavailable.Recovered : trial.Figures),
            TokenCoverage = coverage?.TokenReason,
            DoubledStock = coverage is { Reason: null, DoubledShare: null } ? ProgressUnavailable.NoParsedWord : null,
            Debt = unseen,
        });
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
            Delta = delta is null ? null : Change(delta, NoObjects),
            Inventory = applied?.Inventory is { } inventory && delta is not null ? Change(delta, inventory) : null,
            LexicalEntries = applied?.LexicalEntries - delta?.Entries,
            PhonologicalRules = applied?.PhonologicalRules - delta?.PhonRules,
            MorphologicalRules = applied?.MorphologicalRules - delta?.MorphRules,
        };
        var none = unread ? ProgressUnavailable.ReadFailed : ProgressUnavailable.NoRecordedApply;
        return Seal(facts, new Reasons(none, none, ProgressUnavailable.NotAnApply, none, ProgressUnavailable.NotAnApply,
            ProgressUnavailable.NotAnApply, ProgressUnavailable.NotAnApply));
    }

    /// <summary>The project an Apply just saved, still open.</summary>
    internal sealed record AppliedProject(LcmCache Cache, string? ParserPath);

    private sealed record Measures2(GrammarCoverage.Outcome? Coverage, StructureDebt? Debt);

    // Each measure fails alone, and none of them fails the Apply.
    private static Measures2 Measure(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        string? gateJobId, string? revision, AppliedProject? saved)
    {
        if (saved is null) return new Measures2(null, null);
        StructureDebt? debt = null;
        GrammarCoverage.Outcome? coverage = null;
        try
        {
            debt = CostTally.Time("progress-structure-debt", () => GrammarStructureDebtReader.Read(saved.Cache));
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The structure debt could not be counted: {0}", exception.Message);
        }
        try
        {
            coverage = CostTally.Time("progress-coverage", () => Coverage(database, project, proposal, gateJobId, revision, saved));
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The coverage of Proposal '{0}' could not be composed: {1}", proposal.Value, exception.Message);
            coverage = new GrammarCoverage.Outcome(ProgressUnavailable.ReadFailed, exception.Message);
        }
        return new Measures2(coverage, debt);
    }

    // Null when no Trial of this revision is held; its own reason then stands for the figures.
    private static GrammarCoverage.Outcome? Coverage(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        string? gateJobId, string? revision, AppliedProject saved)
    {
        var jobs = Trials.ReadJobsFor(database,
            Trials.OrderedListingsFor(database, ProjectWorkspaceKey.Compute(project)), proposal.Value);
        var completed = jobs.Where(job => job.Status == JobStatus.Completed).ToArray();
        var ofRevision = completed.Where(job => Measures(job, revision) == Measured.Revision).ToArray();
        // A newer Trial of chosen words must not hide the corpus Trial that admitted the Apply.
        var corpus = ofRevision.Where(job => ApplyAuthorization.StandsForCorpus(TrialJobInput.Parse(job.InputJson)));
        var gate = GateJob(corpus.ToArray(), gateJobId, revision) ?? GateJob(ofRevision, gateJobId, revision);
        if (gate is null) return null;
        if (GrammarCoverage.TrialledOf(gate) is not { } trialled)
            return new GrammarCoverage.Outcome(ProgressUnavailable.GrammarNotTrialled,
                "The Trial recorded no grammar digests.");
        var identity = trialled.Identity;
        var current = saved.ParserPath is not null && File.Exists(saved.ParserPath)
            ? EffectiveParserKey.ForProject(project.FullFwDataPath, saved.ParserPath) : null;
        var parserFreshness = current is not null ? current.Compare(identity.Parser)
            : new ParserFreshness(ParserFreshnessKind.Unavailable, "parser-unavailable", null);
        if (!parserFreshness.IsCurrent)
            return new GrammarCoverage.Outcome(ProgressUnavailable.NoBase,
                parserFreshness.Kind == ParserFreshnessKind.SettingOnlyChanged
                    ? "Since the Trial, " + parserFreshness.Reason + "."
                    : "The parser changed since the Trial.");
        var list = GrammarCoverage.ReadList(database, project, SourceList.Read(saved.Cache));
        if (list is null)
            return new GrammarCoverage.Outcome(ProgressUnavailable.NoWordList, "The project names no readable word list.");
        var applied = ProposalCommands.ReadAppliedDigest(saved.ParserPath!, project.FullFwDataPath,
            "apply-coverage-digest", CancellationToken.None);
        return GrammarCoverage.ForApplied(database, list, trialled, applied, () => Universe(saved.Cache));
    }

    private static IReadOnlySet<string> Universe(LcmCache cache) =>
        Selection.Create("universe", LcmWordformCorpus.ExtractForms(cache)).Words.ToHashSet(StringComparer.Ordinal);

    private static JobRecord? GateJob(IReadOnlyList<JobRecord> completed, string? gateJobId, string? revision)
    {
        var ofRevision = completed.Where(job => Measures(job, revision) == Measured.Revision).ToArray();
        return ofRevision.FirstOrDefault(job => job.JobId == gateJobId) ?? ofRevision.FirstOrDefault();
    }

    // Why each group of values is absent, when it is.
    private sealed record Reasons(string Counts, string Delta, string Apply, string Operations, string Totals,
        string Figures, string Parse)
    {
        public string Coverage { get; init; } = ProgressUnavailable.NotAnApply;
        public string? TokenCoverage { get; init; }
        public string? DoubledStock { get; init; }
        public string Debt { get; init; } = ProgressUnavailable.NotAnApply;
    }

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
        Lacks(facts.Inventory, "inventory",
            facts.LexicalEntries is null ? why.Counts : ProgressUnavailable.NotRecorded);
        if (facts.Delta is not null) Lacks(facts.Delta.AdHocRules, "delta.adHocRules", ProgressUnavailable.NotRecorded);
        Lacks(facts.LexicalEntries, "lexicalEntries", why.Counts);
        Lacks(facts.PhonologicalRules, "phonologicalRules", why.Counts);
        Lacks(facts.MorphologicalRules, "morphologicalRules", why.Counts);
        Lacks(facts.MsPerWord, "msPerWord", why.Parse);
        Lacks(facts.WordsParsed, "wordsParsed", why.Figures);
        Lacks(facts.WordsReused, "wordsReused", why.Figures);
        Lacks(facts.ParserWorkRatio, "parserWorkRatio", why.Figures);
        Lacks(facts.WordsAtWorkCap, "wordsAtWorkCap", why.Figures);
        Lacks(facts.WordsGained, "wordsGained", why.Figures);
        Lacks(facts.WordsLost, "wordsLost", why.Figures);
        Lacks(facts.TokenCoverage, "tokenCoverage", why.TokenCoverage ?? why.Coverage);
        Lacks(facts.TypeCoverage, "typeCoverage", why.Coverage);
        Lacks(facts.GrammarCompleteness, "grammarCompleteness", ProgressUnavailable.NoMeasure);
        Lacks(facts.LexicalCompleteness, "lexicalCompleteness", ProgressUnavailable.NoMeasure);
        Lacks(facts.DoubledStock, "doubledStock", why.DoubledStock ?? why.Coverage);
        Lacks(facts.StructureDebt, "structureDebt", why.Debt);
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
            var gate = GateJob(completed, gateJobId, revision);
            if (gate is null)
            {
                var none = completed.Length == 0 ? ProgressUnavailable.NoCompletedTrial
                    : revision is null ? ProgressUnavailable.ReadFailed
                    : completed.Any(job => Measures(job, revision) == Measured.WordList)
                        ? ProgressUnavailable.WordListTrialOnly
                    : ProgressUnavailable.NoTrialOfRevision;
                return new TrialFacts(totals, untimed, none, none);
            }
            var (ratio, atCap, gained, lost) = ReadReport(database, proposal.Value, gate.JobId);
            var parse = ReadParse(gate);
            return new TrialFacts(totals with
            {
                MsPerWord = parse.MsPerWord,
                WordsParsed = parse.Parsed,
                WordsReused = parse.Reused,
                ParserWorkRatio = ratio is null ? null : Math.Round(ratio.Value, 3),
                WordsAtWorkCap = atCap,
                WordsGained = gained,
                WordsLost = lost,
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

    // Read in place, so the saved report is never loaded.
    private static (double? Ratio, int? WordsAtCap, int? WordsGained, int? WordsLost) ReadReport(
        MotifDatabase database, string proposalId, string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(SummaryJson, '$.summary.parserWork.ratio'), " +
            "json_extract(SummaryJson, '$.summary.parseCost.wordsAtLimit'), " +
            "json_extract(SummaryJson, '$.summary.gains.attestedGained'), " +
            "json_extract(SummaryJson, '$.summary.gains.generatedGained'), " +
            "json_extract(SummaryJson, '$.summary.wordforms.newNoParseWords') FROM ReviewReports " +
            "WHERE ProposalId = $proposal AND TrialJobId = $job ORDER BY CreatedUtc DESC LIMIT 1;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        command.Parameters.AddWithValue("$job", jobId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (null, null, null, null);
        static int? NonNegativeInt(SqliteDataReader row, int ordinal) =>
            !row.IsDBNull(ordinal) && row.GetInt64(ordinal) is >= 0 and <= int.MaxValue and var value
                ? (int)value : null;
        var ratio = reader.IsDBNull(0) ? (double?)null : reader.GetDouble(0);
        var atCap = NonNegativeInt(reader, 1);
        var attested = NonNegativeInt(reader, 2);
        var generated = NonNegativeInt(reader, 3);
        int? gained = attested is { } a && generated is { } g && (long)a + g <= int.MaxValue ? a + g : null;
        var lost = NonNegativeInt(reader, 4);
        return (ratio, atCap, gained, lost);
    }
}
