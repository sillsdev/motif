using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Grammar;

/// <summary>
/// <c>grammar progress</c>: where the grammar of a project stands, as one row per measure, each stating its definition, its
/// source and the grammar and age of the data it reads. It reads the stored corpus parse, the declared gold and negative sets,
/// the Trial records, the Receipts of applied Proposals and the lexicon, and writes nothing and runs no parser. A measure whose source is missing is
/// unavailable with the reason, and one measured before the project was last saved says it is stale and how old.
/// </summary>
/// <remarks>
/// The measures are the ordered <c>Rows</c> of <see cref="Run(GrammarProgressRequest, Actor)"/>;
/// a measure added later, such as a may-parse screen over the whole corpus, is one more row there and changes no shape.
/// </remarks>
public static partial class GrammarProgressCommand
{
    /// <summary>How many applied Proposals the process measures look back over.</summary>
    internal const int LastApplied = 10;

    private static readonly JsonSerializerOptions ValueOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Reads the progress measures of the project.</summary>
    public static CommandOutcome<GrammarProgressResponse> Run(GrammarProgressRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.Delta && request.Since is null)
            return CommandOutcome<GrammarProgressResponse>.Refused(new Refusal(RefusalCodes.ProgressSinceInvalid,
                FailureReason.InvalidArgument,
                "--delta needs --since: a date such as 2026-01-31, a UTC time or a Proposal id."));
        var whole = request.Since is { } since
            ? EventsSince(request.ProjectPath, since)
            : Run(request, DateTimeOffset.UtcNow, null);
        if (!whole.Succeeded) return whole;
        if (ReadPaging.Offset(request.Cursor, out var offset) is { } invalidCursor)
            return CommandOutcome<GrammarProgressResponse>.Refused(invalidCursor);
        if (request.Limit is { } asked && !ResultPaging.IsValid(offset, asked))
            return CommandOutcome<GrammarProgressResponse>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        var report = whole.Value!;
        if (request.Delta)
            report = report with { Events = null, EventsTotal = null, Delta = GrammarProgressDeltaRead.Over(report.Events!) };
        if (request.Out is { } path)
        {
            var written = OutFileGuard.WriteJson(path, request.Force,
                request.Limit is null && offset == 0 ? report : report.Window(offset, request.Limit ?? int.MaxValue),
                ReadFile.RowsWritten(report.Delta?.Numbers.Count ?? report.Events?.Count ?? report.Measures.Count, offset, request.Limit),
                request.ProjectPath, actor);
            if (written.Refusal is not null) return CommandOutcome<GrammarProgressResponse>.Refused(written.Refusal);
            report = report with { Out = written.Receipt };
        }
        GrammarProgressResponse Step(GrammarProgressResponse page) => request.NextStep is { } step ? page.WithNextStep(step) : page;
        return CommandOutcome<GrammarProgressResponse>.Success(Step(request.Limit is { } limit
            ? report.Window(offset, limit)
            : ReadBudget.Fit(ResultPaging.MaxLimit, rows => report.Window(offset, rows), Step)));
    }

    // A date or time starts at that moment in UTC; a Proposal id starts at its first recorded event.
    private static CommandOutcome<GrammarProgressResponse> EventsSince(string projectPath, string since)
    {
        DateTimeOffset? from = SinceTime().IsMatch(since) && DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : null;
        var proposal = from is null && CanonicalId.TryParse(since, out var id, out _) ? id.Value : null;
        if (from is null && proposal is null)
            return CommandOutcome<GrammarProgressResponse>.Refused(new Refusal(RefusalCodes.ProgressSinceInvalid,
                FailureReason.InvalidArgument,
                "Give --since a date such as 2026-01-31, a UTC time such as 2026-01-31T12:00:00Z, or a Proposal id."));
        CommandOutcome<GrammarProgressResponse> Answer(string name, IReadOnlyList<ProgressEvent> events) =>
            proposal is not null && events.Count == 0
                ? CommandOutcome<GrammarProgressResponse>.Refused(new Refusal(RefusalCodes.ProgressSinceNotRecorded,
                    FailureReason.NotFound, $"No progress event names Proposal '{proposal}'. Read from a date instead."))
                : CommandOutcome<GrammarProgressResponse>.Success(
                    new GrammarProgressResponse(GrammarProgressSchema.Id, name, [])
                    {
                        Events = events, EventsTotal = events.Count,
                    });
        return ProjectStoreCommand.ReadExisting(projectPath,
            Answer(Path.GetFileNameWithoutExtension(projectPath), []),
            (database, project) =>
            {
                using var connection = database.OpenConnection();
                return Answer(Path.GetFileNameWithoutExtension(project.FullFwDataPath),
                    ProgressEventStore.Read(connection, from, proposal));
            });
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})?)?$")]
    private static partial Regex SinceTime();

    internal static CommandOutcome<GrammarProgressResponse> Run(GrammarProgressRequest request, DateTimeOffset now,
        Func<ProjectLocator, BaselineRecord?, long, StructureDebt>? structureSource,
        Func<string, IReadOnlyList<string>, RealizesParseIndex?>? corpusIndex = null,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? readSources = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<GrammarProgressResponse>.Refused(BaselineMissingRefusal.ForProject(request.ProjectPath)),
            (database, project) =>
            {
                var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeResolvedReadings: false,
                    includeWordContext: false);
                if (!current.Succeeded) return CommandOutcome<GrammarProgressResponse>.Refused(current.Refusal!);
                var evidence = current.Value!;
                var rows = new List<GrammarProgressMeasure>();
                rows.AddRange(ParseMeasures(database, project, evidence, now, corpusIndex, readSources));
                rows.Add(StructureDebtRow(project, evidence, now, structureSource));
                rows.AddRange(ProcessMeasures(database, project, now));
                return CommandOutcome<GrammarProgressResponse>.Success(new GrammarProgressResponse(
                    GrammarProgressSchema.Id, evidence.ProjectName, rows));
            });
    }

    /// <summary>The stored parse of the default Selection with the Guide's patterns, or why there is none.</summary>
    internal static (StoredParse? Parse, string? Missing) SelectionParse(MotifDatabase database, ProjectLocator project,
        CurrentEvidenceSnapshot evidence, string? configurationProblem)
    {
        var assessment = evidence.MatchingAssessment;
        if (evidence.Baseline is null)
            return (null, "The project has no Baseline. Run: motif baseline capture --project <fwdata>, then assess.");
        if (evidence.Selection is null) return (null, NoCorpusMessage(project, configurationProblem));
        if (assessment is null)
            return (null, "No stored parse matches the current Baseline and default Selection. Run: motif assess <fwdata>.");
        var limits = ReadLimits(assessment);
        return (new StoredParse(evidence.Selection.Selection.Name, evidence.Selection.Selection.Sha256, evidence.Selection.Selection.Words,
            evidence.Selection.RankCounts.Count == 0 ? null : evidence.Selection.RankCounts, evidence.EffectiveWords.Where(word => word.LowercaseOf is null)
                .GroupBy(word => word.Word, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal),
            limits.Time, limits.Work) { Patterns = PatternRead.Read(database, project) }, null);
    }

    private static JsonElement? Json(object value) => JsonSerializer.SerializeToElement(value, ValueOptions);

    private static GrammarProgressMeasure Row(string id, string name, string definition, string source, GrammarProgressAsOf asOf,
        MeasureResult result, string status, string? staleReason) => result.Value is null
        ? new GrammarProgressMeasure(id, name, GrammarProgressStatus.Unavailable, null, definition, source, asOf, result.Unavailable)
        : new GrammarProgressMeasure(id, name, status, Json(result.Value), definition, source, asOf,
            status == GrammarProgressStatus.Stale ? staleReason : null);

    private static long Age(DateTimeOffset now, DateTimeOffset then) => Math.Max(0, (long)(now - then).TotalSeconds);

    private const string GateSetsNow =
        " The gate word sets are read as declared now, while the parse was measured earlier, so the two may not describe the same sets.";

    private const string ParseSource = "The stored corpus parse: the Assessment recorded for the current Baseline over the default Selection";

    private const string CorpusAssessmentSource = "The stored corpus parse: the Assessment recorded for the current Baseline over the corpus Sources' word list";

    private static IEnumerable<GrammarProgressMeasure> ParseMeasures(MotifDatabase database, ProjectLocator project,
        CurrentEvidenceSnapshot evidence, DateTimeOffset now, Func<string, IReadOnlyList<string>, RealizesParseIndex?>? corpusIndex,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? readSources)
    {
        var (configuration, configurationProblem) = ReadConfiguration(project);
        if (ProjectSources.Declares(project.FullFwDataPath, readSources))
        {
            var declared = ProjectSources.Resolve(null, project.FullFwDataPath, "--corpus", readSources);
            if (declared.Succeeded)
            {
                foreach (var measure in CorpusMeasures(database, project, declared.Value!, evidence, now, corpusIndex)) yield return measure;
                yield break;
            }
            if (declared.Refusal!.Code == RefusalCodes.SourcePathMissing)
            {
                foreach (var measure in AssessmentMeasures(database, project, evidence, now, null, null, declared.Refusal.Message,
                    CorpusAssessmentSource)) yield return measure;
                yield break;
            }
            configurationProblem = (configurationProblem is null ? "" : configurationProblem + " ") + declared.Refusal!.Message;
        }

        var (parse, missing) = SelectionParse(database, project, evidence, configurationProblem);
        foreach (var measure in AssessmentMeasures(database, project, evidence, now, evidence.MatchingAssessment, parse, missing, ParseSource))
            yield return measure;
    }

    private static IEnumerable<GrammarProgressMeasure> AssessmentMeasures(MotifDatabase database, ProjectLocator project,
        CurrentEvidenceSnapshot evidence, DateTimeOffset now, AssessmentRecord? assessment, StoredParse? parse, string? missing,
        string sourceDescription, string countSource = "the Selection's place counts")
    {
        var token = evidence.Baseline?.Token;
        var measured = assessment is null ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(assessment.SavedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var asOf = new GrammarProgressAsOf(assessment is null ? "no stored parse" : $"stored parse {assessment.AssessmentId}",
            assessment?.GrammarSourceSha256, token?.BundleDigest, token?.SemanticSnapshotDigest, measured, measured is { } at ? Age(now, at) : null);
        var stale = evidence.Freshness == EvidenceFreshness.Stale;
        var status = stale ? GrammarProgressStatus.Stale : GrammarProgressStatus.Current;
        var staleReason = stale
            ? $"The project was saved after the Baseline this parse read, so it describes the grammar as it stood {FormatAge(asOf.AgeSeconds)} ago. " +
              "Capture a new Baseline and assess to measure the grammar now."
            : null;

        var grammar = assessment?.GrammarSourceSha256 ?? "";
        IReadOnlyList<GateWords> sets = [];
        string? gateProblem = null;
        if (parse is not null)
        {
            var (resolved, problem) = TrialCoverage.Resolve(database, project);
            sets = [.. resolved.Select(set => new GateWords(set.Id, set.Role, set.Words))];
            gateProblem = problem;
        }

        MeasureResult Of(Func<StoredParse, MeasureResult> measure) => parse is null ? MeasureResult.None(missing!) : measure(parse);
        GrammarProgressMeasure Make(string id, string name, string definition, string source, Func<StoredParse, MeasureResult> measure,
            bool readsGateSets = false) =>
            Row(id, name, definition, source, asOf, Of(measure), status,
                readsGateSets && staleReason is not null ? staleReason + GateSetsNow : staleReason);

        yield return Make("1", "Token coverage",
            "Corpus tokens whose word type the grammar parsed, over tokens of types whose search completed.",
            sourceDescription + $"; tokens are {countSource}.", p => GrammarProgressMeasures.TokenCoverage(p, grammar));
        yield return Make("2", "Type coverage",
            "Word types the grammar parsed, over word types whose search completed (GrammarCoverageFigure).",
            sourceDescription + ".", p => GrammarProgressMeasures.TypeCoverage(p, grammar));
        yield return Make("3", "Coverage per frequency band",
            "Type and token coverage within words that occur 1, 2-4, 5-19, 20-99 and 100 or more times.",
            sourceDescription + $"; places are {countSource}.", p => GrammarProgressMeasures.BandCoverage(p, grammar));
        yield return Make("7a", "Gold acceptance",
            "Declared gold words (reference and regression review word sets) that the stored parse parses, over those it measured.",
            sourceDescription + ", and the project's declared gate word sets.", p => GrammarProgressMeasures.GoldAcceptance(p, sets, gateProblem), readsGateSets: true);
        yield return Make("7b", "Approved readings matched on the top 500",
            "Among the 500 most used words, those with an approved reading whose parse is exactly the approved readings, over those with one.",
            sourceDescription + "; the project's approvals as recorded with each stored word.", GrammarProgressMeasures.ApprovedStrictShare);
        yield return Make("8", "Negatives accepted",
            "Declared negative words (negative review word sets) that the stored parse parses, which it should not.",
            sourceDescription + ", and the project's declared gate word sets.", p => GrammarProgressMeasures.NegativesAccepted(p, sets, gateProblem), readsGateSets: true);
        yield return Make("9", "Doubled share",
            "Parsed word types with two or more readings, over parsed word types, split into homographs and junk where approvals tell them apart.",
            sourceDescription + "; each word's readings and their grades.", GrammarProgressMeasures.DoubledShare);
        yield return Make("11a", "Parser work, 95th percentile",
            "The 95th percentile of PanGloss parser work over word types whose stored row recorded it.",
            sourceDescription + "; parser work per word.", GrammarProgressMeasures.WorkP95);
        yield return Make("11b", "Words at the work cap",
            "Word types whose search stopped at the per-word parser work limit.",
            sourceDescription + "; the outcome of each word.", GrammarProgressMeasures.WordsAtWorkCap);
    }

    private static (ProjectConfiguration? Configuration, string? Problem) ReadConfiguration(ProjectLocator project)
    {
        try { return (new ProjectConfigurationReader().Read(project), null); }
        catch (Exception exception) when (exception is ProjectConfigurationException or IOException or UnauthorizedAccessException)
        {
            return (null, "The project configuration could not be read: " + exception.Message);
        }
    }

    private static string NoCorpusMessage(ProjectLocator project, string? configurationProblem) =>
        "The project declares no corpus and has no default Selection. " +
        "Register the corpus as a Source: `motif source add <id> --kind corpus --path <words.tsv or folder>` and apply it " +
        "(the word list that `query words` reads when it is given no --in), then run once " +
        $"`{StoreParseCommand}` to store its parse. " +
        "Or choose Texts for a default Selection, then assess." + (configurationProblem is null ? "" : " " + configurationProblem);

    // The index is keyed on the words as listed, so the command passes no --fold-case.
    private const string StoreParseCommand = "motif query words --project <fwdata> --at baseline --group readings";

    private const string StoreParseFold = " Pass no --fold-case: the stored parse index is keyed on the words as listed, and progress reads them as listed.";

    private const string CorpusParseSource = "The stored parse index of the corpus Sources of the project, " +
        "cached for the current grammar and PanGloss build";

    private const string CorpusNoApprovals =
        "The corpus parse index holds no approved readings; approved readings are measured on a default Selection's stored parse.";

    // Measures of a declared corpus from its cached index or a matching Baseline Coverage Assessment.
    private static IEnumerable<GrammarProgressMeasure> CorpusMeasures(MotifDatabase database, ProjectLocator project, ResolvedCorpus source,
        CurrentEvidenceSnapshot evidence, DateTimeOffset now, Func<string, IReadOnlyList<string>, RealizesParseIndex?>? corpusIndex)
    {
        var (parse, missing, corpus) = ReadCorpusParse(project, source, corpusIndex);
        if (parse is null && corpus is not null && FindCorpusAssessment(database, project, evidence, source.Path, corpus) is { } fallback)
        {
            foreach (var measure in AssessmentMeasures(database, project, evidence, now, fallback.Assessment, fallback.Parse, null,
                CorpusAssessmentSource, "the corpus Sources' counts"))
                yield return measure;
            yield break;
        }
        var grammarSha = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.Exists(project.FullFwDataPath)
            ? File.ReadAllBytes(project.FullFwDataPath) : []));
        var asOf = new GrammarProgressAsOf("stored corpus parse index", grammarSha, null, null, null, null);
        if (parse is not null) parse = parse with { Patterns = PatternRead.Read(database, project) };
        IReadOnlyList<GateWords> sets = [];
        string? gateProblem = null;
        if (parse is not null)
        {
            var (resolved, problem) = TrialCoverage.Resolve(database, project);
            sets = [.. resolved.Select(set => new GateWords(set.Id, set.Role, set.Words))];
            gateProblem = problem;
        }
        MeasureResult Of(Func<StoredParse, MeasureResult> measure) => parse is null ? MeasureResult.None(missing!) : measure(parse);
        GrammarProgressMeasure Make(string id, string name, string definition, string detail, Func<StoredParse, MeasureResult> measure) =>
            Row(id, name, definition, CorpusParseSource + detail, asOf, Of(measure), GrammarProgressStatus.Current, null);

        yield return Make("1", "Token coverage",
            "Corpus tokens whose word type the grammar parsed, over tokens of types whose search completed.",
            "; tokens are the corpus's counts.", p => GrammarProgressMeasures.TokenCoverage(p, grammarSha));
        yield return Make("2", "Type coverage",
            "Word types the grammar parsed, over word types whose search completed (GrammarCoverageFigure).",
            ".", p => GrammarProgressMeasures.TypeCoverage(p, grammarSha));
        yield return Make("3", "Coverage per frequency band",
            "Type and token coverage within words that occur 1, 2-4, 5-19, 20-99 and 100 or more times.",
            "; places are the corpus's counts.", p => GrammarProgressMeasures.BandCoverage(p, grammarSha));
        yield return Make("7a", "Gold acceptance",
            "Declared gold words (reference and regression review word sets) that the stored parse parses, over those it measured.",
            ", and the review word sets of [gate] word-sets.", p => GrammarProgressMeasures.GoldAcceptance(p, sets, gateProblem));
        yield return Make("7b", "Approved readings matched on the top 500",
            "Among the 500 most used words, those with an approved reading whose parse is exactly the approved readings, over those with one.",
            ".", _ => MeasureResult.None(CorpusNoApprovals));
        yield return Make("8", "Negatives accepted",
            "Declared negative words (negative review word sets) that the stored parse parses, which it should not.",
            ", and the review word sets of [gate] word-sets.", p => GrammarProgressMeasures.NegativesAccepted(p, sets, gateProblem));
        yield return Make("9", "Doubled share",
            "Parsed word types with two or more readings, over parsed word types, split into homographs and junk where approvals tell them apart.",
            "; each word's readings.", GrammarProgressMeasures.DoubledShare);
        yield return Make("11a", "Parser work, 95th percentile",
            "The 95th percentile of PanGloss parser work over word types whose stored row recorded it.",
            "; the index records no parser work.", GrammarProgressMeasures.WorkP95);
        yield return Make("11b", "Words at the work cap",
            "Word types whose search stopped at the per-word parser work limit.",
            "; the outcome of each word.", GrammarProgressMeasures.WordsAtWorkCap);
    }

    private static (AssessmentRecord Assessment, StoredParse Parse)? FindCorpusAssessment(MotifDatabase database, ProjectLocator project,
        CurrentEvidenceSnapshot evidence, string sourcePath, CorpusWordList corpus)
    {
        if (evidence.Baseline is not { } baseline) return null;
        var selection = Selection.Create("corpus: " + sourcePath, corpus.Words.Select(word => word.Form));
        var tokenJson = JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
        var repository = new AssessmentRepository(database);
        AssessmentRecord? assessment;
        IReadOnlyList<AssessmentRecord> reruns;
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction(deferred: true))
        {
            assessment = repository.FindLatestBaselineAssessment(connection, transaction,
                AssessmentKind.Coverage.ToStoredKind(), tokenJson, selection.Sha256, selection.Words,
                AssessmentRepository.WordProjection.Full);
            if (assessment is null) return null;
            var replacementHeaders = repository.ReadReplacementHeaders(connection, transaction,
                AssessmentKind.Coverage.ToStoredKind(), tokenJson, assessment.AssessmentId);
            reruns = AssessmentWordOverlay.ReplacementsFor(assessment, replacementHeaders)
                .Select(header => repository.Get(connection, transaction, header.AssessmentId, AssessmentRepository.WordProjection.Full))
                .ToArray();
        }
        var tokens = TokensByType(corpus);
        var measured = AssessmentEvidenceSet.Create(assessment, reruns).Words
            .Where(word => word.LowercaseOf is null)
            .GroupBy(word => word.Word, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var limits = ReadLimits(assessment);
        return (assessment, new StoredParse(selection.Name, selection.Sha256, selection.Words,
            corpus.HasCounts ? tokens : null, measured, limits.Time, limits.Work) { Patterns = PatternRead.Read(database, project) });
    }

    internal static Dictionary<string, int> TokensByType(CorpusWordList corpus) => corpus.Words
        .GroupBy(word => WordTypeKey.Of(word.Form), StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => (int)Math.Min(group.Sum(word => word.Tokens), int.MaxValue),
            StringComparer.Ordinal);

    private static (StoredParse? Parse, string? Missing, CorpusWordList? Corpus) ReadCorpusParse(ProjectLocator project, ResolvedCorpus source,
        Func<string, IReadOnlyList<string>, RealizesParseIndex?>? corpusIndex)
    {
        var paths = CorpusWordList.SplitSources(source.Path).ToList();
        CorpusWordList corpus;
        try { corpus = CorpusWordList.LoadMany(paths, new CorpusOptions(), out _); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return (null, $"The corpus Sources {string.Join(", ", source.Sources)} could not be read: {exception.Message}", null);
        }
        var words = corpus.Words.Select(word => word.Form).ToList();
        if (words.Count == 0) return (null, $"The corpus Sources {string.Join(", ", source.Sources)} hold no word.", null);
        var index = (corpusIndex ?? CachedIndex)(project.FullFwDataPath, words);
        if (index is null)
            return (null, $"No stored parse of the corpus Sources {string.Join(", ", source.Sources)} matches the current grammar and PanGloss build. Run once: " +
                $"`{StoreParseCommand}`, which reads the project's corpus Sources, parses them and stores the index." + StoreParseFold, corpus);
        var measured = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            if (index.Get(word) is not { } entry) continue;
            var outcome = entry.Status switch
            {
                IndexedStatus.Ok => entry.Analyses.Count > 0 ? WordOutcome.Analysed : WordOutcome.NoAnalysis,
                IndexedStatus.Capped => WordOutcome.Capped,
                IndexedStatus.MemoryCapped => WordOutcome.MemoryCapped,
                IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut => WordOutcome.TimedOut,
                _ => WordOutcome.Skipped,
            };
            measured[word] = new AssessedWord(word, outcome.ToStoredOutcome(),
                [.. entry.Analyses.Select((_, at) => new ParsedAnalysis(null, [], at, string.Empty))]);
        }
        var digest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\n", corpus.Words.Select(word => word.Form + "\t" + word.Tokens.ToString(CultureInfo.InvariantCulture))))));
        return (new StoredParse("corpus: " + source.Path, digest, words,
            corpus.HasCounts
                ? corpus.Words.ToDictionary(word => word.Form, word => (int)Math.Min(word.Tokens, int.MaxValue), StringComparer.Ordinal)
                : null,
            measured, null, null), null, corpus);
    }

    // The index the corpus verbs stored for this grammar, word list and PanGloss build; none is built here.
    private static RealizesParseIndex? CachedIndex(string grammarPath, IReadOnlyList<string> words)
    {
        var vernacularWritingSystem = RealizesParseIndexCache.TryReadDefaultVernacular(grammarPath);
        if (!RealizesParseIndexCache.HasAnyFor(RealizesParseIndexCache.DefaultRoot, words, vernacularWritingSystem)) return null;
        if (PanGlossExecutable.TryLocate() is not { } executable) return null;
        return RealizesParseIndexCache.TryLoad(RealizesParseIndexCache.DefaultRoot, grammarPath, words,
            new PanGlossIndexBuilder(executable, ParseReadLimits.For(grammarPath, null, executable)), CancellationToken.None,
            vernacularWritingSystem: vernacularWritingSystem);
    }

    internal static (long? Time, long? Work) ReadLimits(AssessmentRecord assessment)
    {
        try
        {
            var scope = ScopeCodec.ReadTrial(assessment.ScopeJson, "grammar progress");
            return (scope.PerWordLimit is { } limit ? (long)limit.TotalMilliseconds : null, scope.PerWordParserWorkLimit?.Work);
        }
        catch (Exception exception) when (exception is ReportRefusalException or JsonException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private static string FormatAge(long? seconds) => seconds is not { } total ? "an unknown time"
        : total >= 86_400 ? $"{total / 86_400} days" : total >= 3_600 ? $"{total / 3_600} hours" : $"{total / 60} minutes";

    private static GrammarProgressMeasure StructureDebtRow(ProjectLocator project, CurrentEvidenceSnapshot evidence, DateTimeOffset now,
        Func<ProjectLocator, BaselineRecord?, long, StructureDebt>? structureSource)
    {
        const string definition = "Ad hoc prohibitions, duplicate analyses (MSAs) within an entry, alternate forms listed per entry, and stems with no inflection class where an affix is restricted by class.";
        const string source = "The lexicon and morphological data of the project, read through LibLCM from the saved project.";
        DateTimeOffset? saved = evidence.LastFieldWorksSaveUtc;
        var asOf = new GrammarProgressAsOf("the saved project", null, null, null, saved, saved is { } at ? Age(now, at) : null);
        try
        {
            var ticks = File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks;
            var debt = structureSource is not null ? structureSource(project, evidence.Baseline, ticks)
                : ProjectReadCache.ReadCurrent(project, evidence.Baseline, ticks, (cache, _) => GrammarStructureDebtReader.Read(cache));
            return Row("10", "Structure debt", definition, source, asOf, MeasureResult.Of(debt), GrammarProgressStatus.Current, null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ProjectSavingException or ProjectBaselineBusyException
            or SIL.LCModel.LcmFileLockedException or SIL.Motif.Projection.ProjectWritingSystemsUnavailableException)
        {
            return Row("10", "Structure debt", definition, source, asOf,
                MeasureResult.None("The saved project could not be read: " + exception.Message), GrammarProgressStatus.Current, null);
        }
    }

    private sealed record LaunchValue(int Applied, int WithLaunch, double? MedianSeconds, double? MedianHours, string Basis);

    private static IEnumerable<GrammarProgressMeasure> ProcessMeasures(MotifDatabase database, ProjectLocator project, DateTimeOffset now)
    {
        const string source = "The project store's Receipts of applied Proposals, and Trial jobs.";
        var applied = new List<(string Proposal, DateTimeOffset At, DateTimeOffset? FirstTrial)>();
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT r.ProposalId, MAX(r.RecordedUtc) AS AppliedUtc, MIN(json_extract(r.ReceiptJson, '$.firstTrialUtc')) FROM Receipts r
                JOIN Proposals p ON p.ProposalId = r.ProposalId
                WHERE p.Status = 'applied'
                GROUP BY r.ProposalId ORDER BY AppliedUtc DESC, r.ProposalId DESC LIMIT $n;
                """;
            command.Parameters.AddWithValue("$n", LastApplied);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                applied.Add((reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        var newest = applied.Count == 0 ? (DateTimeOffset?)null : applied.Max(item => item.At);
        var asOf = new GrammarProgressAsOf("Apply records and Trial jobs", null, null, null, newest, newest is { } at ? Age(now, at) : null);

        yield return Row("12", "Words gained per applied Proposal",
            "The median, over the last 10 applied Proposals, of the words that parsed after and not before.",
            source, asOf,
            MeasureResult.None("Not recorded. A Trial keeps the words it measured and the ids of its Assessments, not the words it gained; the gain is derived " +
                "by reading each Trial's Reading delta, and a working-set Trial measures a sample, not the corpus, so no per-Proposal corpus gain can be read from the records."),
            GrammarProgressStatus.Current, null);

        var launches = new List<double>();
        foreach (var (proposal, appliedAt, recorded) in applied)
        {
            // The Receipt keeps the first Trial time, since Apply releases the Trial jobs.
            var first = recorded ?? Trials.JobsFor(database, project, CanonicalId.Parse(proposal))
                .Select(job => DateTimeOffset.Parse(job.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
                .Where(created => created <= appliedAt).OrderBy(created => created).Cast<DateTimeOffset?>().FirstOrDefault();
            if (first is { } launched) launches.Add((appliedAt - launched).TotalSeconds);
        }
        var result = applied.Count == 0 ? MeasureResult.None("No Proposal has been applied in this project.")
            : launches.Count == 0 ? MeasureResult.None($"None of the last {applied.Count} applied Proposals has a first-Trial time on record to count from; " +
                "a Proposal applied without a Trial, or before Receipts kept it, has none.")
            : MeasureResult.Of(Median(applied.Count, launches));
        yield return Row("13", "Launch to applied",
            "The median time, over the last 10 applied Proposals with a first-Trial time on record, from that Trial to the Apply.",
            source, asOf, result, GrammarProgressStatus.Current, null);
    }

    private static LaunchValue Median(int applied, List<double> seconds)
    {
        seconds.Sort();
        var mid = seconds.Count / 2;
        var median = seconds.Count % 2 == 1 ? seconds[mid] : (seconds[mid - 1] + seconds[mid]) / 2;
        return new LaunchValue(applied, seconds.Count, Math.Round(median, 1), Math.Round(median / 3600, 2),
            "From the first Trial job created for the Proposal to its Apply. Waits on locks are inside the span, not separated.");
    }
}
