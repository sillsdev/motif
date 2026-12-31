using SIL.Motif.Scripture;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Grammar;

/// <summary>
/// The coverage and doubled-word figures of the grammar an Apply saved, without a parse: the words the Trial parsed,
/// and for the rest a whole-list measurement of the grammar before. The figures come from the functions
/// <c>grammar progress</c> uses, and there is none unless they describe exactly the saved grammar.
/// </summary>
internal static class GrammarCoverage
{
    /// <summary>The word list the figures are over, as <c>grammar progress</c> chooses it.</summary>
    internal sealed record WordList(string Name, string Hash, IReadOnlyList<string> Words,
        IReadOnlyDictionary<string, int>? Tokens, IReadOnlyList<string> Files)
    {
        /// <summary>The Sources the list was chosen from.</summary>
        public IReadOnlyList<TrialSource> Sources { get; init; } = [];

        /// <summary>The splitting rule of a list some of which was split from a folder of texts, else null.</summary>
        public string? Splitting { get; init; }
    }

    /// <summary>What a Trial hands its Apply.</summary>
    internal sealed record Trialled(TrialCoverageIdentity Identity, IReadOnlyList<string> AssessmentIds,
        string JobId, DateTimeOffset Created)
    {
        /// <summary>Whether the Trial screened the change for affected words.</summary>
        public bool Screened { get; init; }
    }

    /// <summary>The figures, or the <see cref="ProgressUnavailable"/> reason there are none.</summary>
    internal sealed record Outcome(string? Reason, string Detail = "")
    {
        public ProgressCoverageFacts? Coverage { get; init; }
        public double? TokenShare { get; init; }
        public string? TokenReason { get; init; }
        public double? TypeShare { get; init; }
        public double? DoubledShare { get; init; }
        public CoverageState? State { get; init; }
        public int? Words { get; init; }
    }

    /// <summary>Whether a Trial screened the change for affected words, so words it did not parse are unaffected.</summary>
    internal static bool Screened(JobRecord job) =>
        job.InputJson is { } json && TrialJobInput.Parse(json).Affected is not null;

    /// <summary>What a completed Trial job measured under, or null when it recorded no grammar digests.</summary>
    internal static Trialled? TrialledOf(JobRecord job)
    {
        if (job.ResultJson is null) return null;
        using var result = JsonDocument.Parse(job.ResultJson);
        return result.RootElement.TryGetProperty("coverage", out var held) &&
            result.RootElement.TryGetProperty("assessmentIds", out var ids)
            ? new Trialled(held.Deserialize<TrialCoverageIdentity>(MotifJson.CreateOptions())!,
                ids.Deserialize<string[]>()!, job.JobId, DateTimeOffset.Parse(job.CreatedUtc,
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind))
            {
                Screened = Screened(job),
            }
            : null;
    }

    /// <summary>One line saying why there are no figures and what brings them back.</summary>
    internal static string Notice(Outcome outcome, ProjectLocator project, bool applied)
    {
        var head = applied ? "This Apply recorded no coverage" : "Its Apply will record no coverage";
        var toStart = applied
            ? "That cannot be added to this Apply. To start the record for later Applies, run once, after " +
              $"`motif baseline capture --project \"{project.FullFwDataPath}\"`"
            : "To record it, run once";
        var path = project.FullFwDataPath;
        var words = outcome.Words is { } count ? $" (it parses {count:N0} words)" : "";
        var longer = outcome.Reason == ProgressUnavailable.StoppedByClock ? " --time-limit-ms <a longer limit>" : "";
        var fix = outcome.Reason == ProgressUnavailable.NoWordList
            ? "Register the corpus with `motif source add`, or set a default Selection."
            : toStart + $": motif assess \"{path}\" --words <file with every corpus word, one per line> --no-background{longer}{words}";
        return $"{head}: {outcome.Detail} {fix}";
    }

    /// <summary>The notice for a Trial whose Apply would record no coverage; null when it would, or nothing can be said.</summary>
    internal static string? ForTrial(MotifDatabase database, ProjectLocator project, string jobId)
    {
        try
        {
            var job = new JobRepository(database).GetWithoutDryRun(jobId);
            if (job is { Status: JobStatus.Completed, InputJson: { } input } &&
                TrialJobInput.Parse(input).UnreadSource is { } unread)
                return $"This Trial does not count for Apply, because a Source could not be read: {unread} " +
                    "Make the Source readable, then run the Trial again.";
            if (job is not { Status: JobStatus.Completed } || TrialledOf(job) is not { } trial ||
                trial.Identity.Sources is not { } sources)
                return null;
            var list = ReadList(database, project, [.. sources.Select(source => new SourceListEntry(source.Id, "",
                Enum.Parse<SourceKind>(source.Kind), "", "", null, source.Error,
                Enum.Parse<SourceStatus>(source.Status), Path: source.Path))]);
            var outcome = list is null
                ? new Outcome(ProgressUnavailable.NoWordList, "The project names no readable word list.")
                : ForApplied(database, list, trial, trial.Identity.GrammarAfter, universe: null);
            return outcome.Reason is null ? null : Notice(outcome, project, applied: false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.TraceWarning("The coverage a Trial's Apply would record could not be foreseen: {0}", exception.Message);
            return null;
        }
    }

    // The Sources are the caller's: reading them from the Baseline would load a project.
    internal static WordList? ReadList(MotifDatabase database, ProjectLocator project,
        IReadOnlyList<SourceListEntry> sources) =>
        ChosenList(database, project, sources) is { } list
            ? list with
            {
                Sources = [.. sources.Select(source => new TrialSource(source.Id, source.Kind.ToString(),
                    source.Status.ToString(), source.Error, source.Path))],
            }
            : null;

    private static WordList? ChosenList(MotifDatabase database, ProjectLocator project,
        IReadOnlyList<SourceListEntry> sources)
    {
        CommandOutcome<IReadOnlyList<SourceListEntry>> Held(string _) =>
            CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(sources);
        if (ProjectSources.Declares(project.FullFwDataPath, Held))
        {
            var declared = ProjectSources.Resolve(null, project.FullFwDataPath, "--corpus", Held);
            // Another list in place of a Source that cannot be read would give figures over other words.
            if (!declared.Succeeded) return null;
            {
                var files = CorpusWordList.SplitSources(declared.Value!.Path).ToList();
                var corpus = CorpusWordList.LoadMany(files, new CorpusOptions(), out _);
                var selection = Selection.Create("corpus: " + declared.Value.Path, corpus.Words.Select(word => word.Form));
                var list = Of(selection.Name, selection.Words, GrammarProgressCommand.TokensByType(corpus), files);
                // The hash keeps what the files hold; only real occurrence counts are given out as tokens.
                if (list is null) return null;
                var splitting = files.Any(Directory.Exists) ? CorpusWordList.FolderSplitting : null;
                return list with { Splitting = splitting, Tokens = corpus.HasCounts ? list.Tokens : null };
            }
        }
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var current = new BaselineRepository(database)
            .GetCurrentEvidence(connection, transaction, ProjectWorkspaceKey.Compute(project));
        var saved = new NamedSelectionRepository(database).GetDefault(connection, transaction);
        if (current is null || saved is null) return null;
        var resolved = CurrentEvidenceQuery.ResolveSelection(current.Summary, saved);
        if (!resolved.Succeeded) return null;
        var counts = resolved.Value!.RankCounts;
        return Of(resolved.Value.Selection.Name, resolved.Value.Selection.Words, counts.Count == 0 ? null : counts, []);
    }

    private static WordList? Of(string name, IReadOnlyList<string> words, IReadOnlyDictionary<string, int>? tokens,
        IReadOnlyList<string> files)
    {
        if (words.Count == 0) return null;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var word in words)
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"{word}\t{tokens?.GetValueOrDefault(word)}\n"));
        return new WordList(name, Convert.ToHexStringLower(hash.GetHashAndReset()), words, tokens, files);
    }

    /// <summary>The figures of <paramref name="appliedGrammar"/>.</summary>
    internal static Outcome ForApplied(MotifDatabase database, WordList list, Trialled trial, string? appliedGrammar,
        Func<IReadOnlySet<string>>? universe)
    {
        var outcome = ForAppliedFigures(database, list, trial, appliedGrammar, universe);
        return outcome with { Words = list.Words.Count };
    }

    private static Outcome ForAppliedFigures(MotifDatabase database, WordList list, Trialled trial, string? appliedGrammar,
        Func<IReadOnlySet<string>>? universe)
    {
        var identity = trial.Identity;
        if (appliedGrammar is null || appliedGrammar != identity.GrammarAfter)
            return new Outcome(ProgressUnavailable.GrammarNotTrialled,
                "The saved grammar is not the one the Trial measured.");
        var repository = new AssessmentRepository(database);
        var listed = list.Words.ToHashSet(StringComparer.Ordinal);
        var fresh = new Dictionary<string, char>(StringComparer.Ordinal);
        foreach (var id in trial.AssessmentIds)
        {
            if (repository.GetHeader(id) is not { } header) continue;
            Read(repository, header, listed, fresh);
        }
        var states = new char[list.Words.Count];
        var applies = 0;
        var carried = 0;
        if (fresh.Count < listed.Count)
        {
            if (!trial.Screened)
                return new Outcome(ProgressUnavailable.WordListTrialOnly,
                    "The Trial screened nothing and did not parse every word of the list.");
            // A Source the Trial did not have brings words its screen never saw, however old their file.
            if (identity.Sources is not { } screened || !screened.SequenceEqual(list.Sources))
                return new Outcome(ProgressUnavailable.WordsUnmeasured,
                    "The project's Sources differ from those the Trial's screen covered.");
            if (CanaryDiffers(database, trial.JobId))
                return new Outcome(ProgressUnavailable.CanaryChanged,
                    "A canary word changed or could not be compared, or the canary was not reported.");
            var rest = new HashSet<string>(listed.Where(word => !fresh.ContainsKey(word)), StringComparer.Ordinal);
            if (list.Files.Any(file => LastWrite(file) > trial.Created) ||
                (list.Files.Count == 0 && universe is not null && !rest.IsSubsetOf(universe())))
                return new Outcome(ProgressUnavailable.WordsUnmeasured,
                    "The word list holds words the Trial's screen did not cover.");
            var before = FromAssessments(repository, database, identity, rest);
            if (before.Count == rest.Count)
            {
                applies = 1;
                foreach (var pair in before) fresh.TryAdd(pair.Key, pair.Value);
            }
            else
            {
                using var connection = database.OpenConnection();
                var held = CoverageStateStore.Read(connection, out var lost);
                var state = held.FirstOrDefault(item => item.Grammar == identity.GrammarBefore && item.List == list.Hash &&
                    Matches(item, identity) && item.Words.Length == list.Words.Count);
                if (state is null)
                    return new Outcome(ProgressUnavailable.NoBase,
                        WhyNoBase(repository, held, lost, list, identity, rest.Count - before.Count));
                applies = state.AppliesSinceWholeList + 1;
                for (var at = 0; at < list.Words.Count; at++)
                    if (rest.Contains(list.Words[at])) fresh.TryAdd(list.Words[at], state.Words[at]);
            }
            carried = rest.Count;
        }
        for (var at = 0; at < list.Words.Count; at++)
        {
            if (!fresh.TryGetValue(list.Words[at], out var standing))
                return new Outcome(ProgressUnavailable.WordsUnmeasured, "A word of the list has no parse.");
            states[at] = standing;
        }
        var clocked = states.Count(standing => standing == CoverageWord.StoppedByClock);
        if (carried > 0 && clocked > 0)
            return new Outcome(ProgressUnavailable.StoppedByClock,
                $"{clocked:N0} word(s) stopped at a time or memory limit, so no carried figure is exact.");
        return Figures(list, identity, new string(states), applies, carried);
    }

    private static Outcome Figures(WordList list, TrialCoverageIdentity identity, string states, int applies, int carried)
    {
        var measured = new Dictionary<string, AssessedWord>(list.Words.Count, StringComparer.Ordinal);
        for (var at = 0; at < list.Words.Count; at++)
            measured[list.Words[at]] = GrammarProgressMeasures.WordOf(list.Words[at], states[at]);
        var parse = new StoredParse(list.Name, "sha256:" + list.Hash, list.Words, list.Tokens, measured,
            identity.TimeLimitMs, identity.WorkLimit);
        var type = GrammarProgressMeasures.TypeCoverage(parse, identity.GrammarAfter);
        var token = GrammarProgressMeasures.TokenCoverage(parse, identity.GrammarAfter);
        var types = type.Value as GrammarProgressMeasures.CoverageValue;
        var tokens = token.Value as GrammarProgressMeasures.CoverageValue;
        var doubled = GrammarProgressMeasures.DoubledShare(parse).Value as GrammarProgressMeasures.DoubledValue;
        return new Outcome(null)
        {
            TypeShare = types?.Share,
            TokenShare = tokens?.Share,
            TokenReason = tokens is null ? ProgressUnavailable.NoWordCounts : null,
            DoubledShare = doubled?.TypeShare,
            Coverage = new ProgressCoverageFacts(
                applies == 0 ? ProgressCoverageSource.WholeCorpus : ProgressCoverageSource.BaselineAndAffectedTrial,
                applies, list.Words.Count, list.Words.Count - carried, carried, (int)(types?.Adjudicated ?? 0),
                tokens?.Adjudicated, states.Count(standing => standing is CoverageWord.Stopped or CoverageWord.StoppedByClock),
                states.Count(standing => standing == CoverageWord.Skipped))
            {
                ListHash = list.Hash,
                WordSplitting = list.Splitting,
                Parser = identity.Parser,
                WorkLimit = identity.WorkLimit,
                TimeLimitMs = identity.TimeLimitMs,
            },
            State = new CoverageState(list.Hash, identity.GrammarAfter, identity.Parser, identity.WorkLimit,
                identity.TimeLimitMs, applies, states),
        };
    }

    private static DateTimeOffset LastWrite(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path)
        : Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Select(file => (DateTimeOffset)File.GetLastWriteTimeUtc(file)).DefaultIfEmpty().Max()
        : DateTimeOffset.MaxValue;

    private static bool Matches(CoverageState state, TrialCoverageIdentity identity) =>
        state.Parser == identity.Parser && state.WorkLimit == identity.WorkLimit;

    // Each answer states only what the store shows.
    private static string WhyNoBase(AssessmentRepository repository, IReadOnlyList<CoverageState> held, int lost,
        WordList list, TrialCoverageIdentity identity, int wanted)
    {
        if (held.FirstOrDefault(state => state.Grammar == identity.GrammarBefore) is { } same)
        {
            if (same.Parser != identity.Parser) return "The parser build changed since the grammar was last measured.";
            if (same.WorkLimit != identity.WorkLimit) return "The parser work limit changed since the grammar was last measured.";
            return "The word list changed since the grammar was last measured.";
        }
        if (held.Count == 0 && lost > 0) return "The earlier figures' word states are gone, after a store upgrade or a prune.";
        var runs = repository.ListByGrammar(identity.GrammarBefore, identity.Parser,
            PanGlossInterfaceVersions.GrammarDigestSemantics);
        if (runs.Count > 0)
            return runs.Select(repository.GetHeader).All(header => header is not null &&
                    GrammarProgressCommand.ReadLimits(header).Work != identity.WorkLimit)
                ? "The saved measurements of this grammar used another parser work limit."
                : $"The saved measurements of this grammar do not cover the {wanted:N0} word(s) still needed.";
        return "No measurement of the grammar before this change is saved for this parser build: it changed outside a " +
            "measured Apply, or the parser did, or it was never measured.";
    }

    // Words measured at the grammar before by saved runs, newest first, so a run in parts or resumed counts as one.
    private static Dictionary<string, char> FromAssessments(AssessmentRepository repository, MotifDatabase database,
        TrialCoverageIdentity identity, IReadOnlySet<string> wanted)
    {
        var found = new Dictionary<string, char>(StringComparer.Ordinal);
        if (wanted.Count == 0) return found;
        foreach (var id in repository.ListByGrammar(identity.GrammarBefore, identity.Parser,
                     PanGlossInterfaceVersions.GrammarDigestSemantics))
        {
            if (repository.GetHeader(id) is not { } header) continue;
            var (_, work) = GrammarProgressCommand.ReadLimits(header);
            if (work != identity.WorkLimit) continue;
            Read(repository, header, wanted, found);
            if (found.Count == wanted.Count) break;
        }
        return found;
    }

    // Only the words this run itself was given: a run's rows also hold what it was layered on.
    private static void Read(AssessmentRepository repository, AssessmentRecord header, IReadOnlySet<string> wanted,
        Dictionary<string, char> into)
    {
        var words = header.Selection.Words.Where(word => wanted.Contains(word) && !into.ContainsKey(word)).ToArray();
        if (words.Length == 0) return;
        foreach (var batch in repository.ReadWordBatches(header.AssessmentId, words))
            foreach (var word in batch)
                if (word.LowercaseOf is null) into.TryAdd(word.Word, GrammarProgressMeasures.StandingCharOf(word));
    }

    // True when the Trial's report does not show an unchanged canary.
    private static bool CanaryDiffers(MotifDatabase database, string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM ReviewReports WHERE TrialJobId = $job), " +
            "(SELECT COUNT(*) FROM ReviewReports r, json_tree(r.SummaryJson) t WHERE r.TrialJobId = $job " +
            "AND t.value IN ('changed-canary-words', 'uncomparable-canary-words', 'canary-changed'));";
        command.Parameters.AddWithValue("$job", jobId);
        using var reader = command.ExecuteReader();
        return !reader.Read() || reader.GetInt64(0) == 0 || reader.GetInt64(1) > 0;
    }
}
