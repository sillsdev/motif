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
        Func<string, CorpusGrammar?>? currentGrammar = null,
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
                rows.AddRange(ParseMeasures(database, project, evidence, now, currentGrammar, readSources));
                rows.Add(StructureDebtRow(project, evidence, now, structureSource));
                rows.AddRange(ProcessMeasures(database, project, now));
                rows.Add(SurfaceEchoRow(project, evidence, now));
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

    private const string CorpusSource =
        "The saved measurements of the corpus Sources' words on the current grammar, PanGloss build and parser work limit";

    private static IEnumerable<GrammarProgressMeasure> ParseMeasures(MotifDatabase database, ProjectLocator project,
        CurrentEvidenceSnapshot evidence, DateTimeOffset now, Func<string, CorpusGrammar?>? currentGrammar,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? readSources)
    {
        var (configuration, configurationProblem) = ReadConfiguration(project);
        // Listed once, so a refused listing cannot pass for a project that has no Sources.
        var entries = (readSources ?? ProjectSources.Entries)(project.FullFwDataPath);
        CommandOutcome<IReadOnlyList<SourceListEntry>> Listed(string _) => entries;
        var refusal = !entries.Succeeded && entries.Refusal!.Code != RefusalCodes.BaselineMissing ? entries.Refusal : null;
        var declares = entries.Succeeded && ProjectSources.Declares(project.FullFwDataPath, Listed);
        if (declares) refusal = ProjectSources.Resolve(null, project.FullFwDataPath, "--corpus", Listed).Refusal;
        if (refusal is not null || declares)
        {
            var problem = refusal?.Message ?? (configuration is null ? configurationProblem : null);
            foreach (var measure in CorpusMeasures(database, project, evidence, entries.Value, problem, now, currentGrammar))
                yield return measure;
            yield break;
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
        $"(the word list that `query words` reads when it is given no --in), then run once: {AssessSources(project)}. " +
        "Or choose Texts for a default Selection, then assess." + (configurationProblem is null ? "" : " " + configurationProblem);

    private static string AssessSources(ProjectLocator project) =>
        $"motif query words --project \"{project.FullFwDataPath}\" --in corpus --select form --where \"not form ~ \\s\" " +
        "--out words.txt --format words --force, then: " +
        $"motif assess \"{project.FullFwDataPath}\" --words words.txt --no-background";

    private const string ApprovalsMayBeOld =
        "These words were parsed before the project was last saved, so approvals changed since then are not counted. " +
        "Assess the Sources' words again to count them.";

    private const string CarriedOver =
        "Some words' figures were carried over by an Apply, which keeps no readings, approvals or parser work for them.";

    // Measures of the Sources' words from what is already saved about them; no word is parsed here.
    private static IEnumerable<GrammarProgressMeasure> CorpusMeasures(MotifDatabase database, ProjectLocator project,
        CurrentEvidenceSnapshot evidence, IReadOnlyList<SourceListEntry>? sources, string? problem, DateTimeOffset now,
        Func<string, CorpusGrammar?>? currentGrammar)
    {
        var (parse, missing, grammar, coverage) = problem is null
            ? ReadCorpusParse(database, project, sources!, currentGrammar ?? CorpusGrammar.Read)
            : (null, problem, "", null);
        var newest = coverage?.Runs.FirstOrDefault();
        var tokenJson = evidence.Baseline is { } baseline
            ? JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions())
            : null;
        // Each row holds the approvals of the Baseline it was parsed from.
        var approvalsCurrent = evidence.Freshness != EvidenceFreshness.Stale &&
            coverage?.Runs.All(run => run.BaselineToken == tokenJson) == true;
        DateTimeOffset? measured = newest is null ? null
            : DateTimeOffset.Parse(newest.SavedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var asOf = new GrammarProgressAsOf(newest is null ? "saved word figures" : $"newest measurement {newest.AssessmentId}",
            newest?.GrammarSourceSha256, null, null, measured, measured is { } at ? Age(now, at) : null);
        var carried = coverage?.Carried > 0;
        IReadOnlyList<GateWords> sets = [];
        string? gateProblem = null;
        if (parse is not null)
        {
            var (resolved, unresolved) = TrialCoverage.Resolve(database, project);
            sets = [.. resolved.Select(set => new GateWords(set.Id, set.Role, set.Words))];
            gateProblem = unresolved;
        }
        MeasureResult Of(Func<StoredParse, MeasureResult> measure) => parse is null ? MeasureResult.None(missing!) : measure(parse);
        GrammarProgressMeasure Make(string id, string name, string definition, string detail, Func<StoredParse, MeasureResult> measure) =>
            Row(id, name, definition, CorpusSource + detail, asOf, Of(measure), GrammarProgressStatus.Current, null);
        GrammarProgressMeasure ByApprovals(string id, string name, string definition, string detail,
            Func<StoredParse, MeasureResult> measure) =>
            Row(id, name, definition, CorpusSource + detail, asOf, Of(measure),
                approvalsCurrent ? GrammarProgressStatus.Current : GrammarProgressStatus.Stale, ApprovalsMayBeOld);

        yield return Make("1", "Token coverage",
            "Corpus tokens whose word type the grammar parsed, over tokens of types whose search completed.",
            "; tokens are the corpus's counts.", p => GrammarProgressMeasures.TokenCoverage(p, grammar));
        yield return Make("2", "Type coverage",
            "Word types the grammar parsed, over word types whose search completed (GrammarCoverageFigure).",
            ".", p => GrammarProgressMeasures.TypeCoverage(p, grammar));
        yield return Make("3", "Coverage per frequency band",
            "Type and token coverage within words that occur 1, 2-4, 5-19, 20-99 and 100 or more times.",
            "; places are the corpus's counts.", p => GrammarProgressMeasures.BandCoverage(p, grammar));
        yield return Make("7a", "Gold acceptance",
            "Declared gold words (reference and regression review word sets) that the stored parse parses, over those it measured.",
            ", and the review word sets of [gate] word-sets.", p => GrammarProgressMeasures.GoldAcceptance(p, sets, gateProblem));
        yield return ByApprovals("7b", "Approved readings matched on the top 500",
            "Among the 500 most used words, those with an approved reading whose parse is exactly the approved readings, over those with one.",
            ".", p => carried ? MeasureResult.None(CarriedOver) : GrammarProgressMeasures.ApprovedStrictShare(p));
        yield return Make("8", "Negatives accepted",
            "Declared negative words (negative review word sets) that the stored parse parses, which it should not.",
            ", and the review word sets of [gate] word-sets.", p => GrammarProgressMeasures.NegativesAccepted(p, sets, gateProblem));
        yield return ByApprovals("9", "Doubled share",
            "Parsed word types with two or more readings, over parsed word types, split into homographs and junk where approvals tell them apart.",
            "; each word's readings.", GrammarProgressMeasures.DoubledShare);
        yield return Make("11a", "Parser work, 95th percentile",
            "The 95th percentile of PanGloss parser work over word types whose stored row recorded it.",
            "; parser work per word.",
            p => carried ? MeasureResult.None(CarriedOver) : GrammarProgressMeasures.WorkP95(p));
        yield return Make("11b", "Words at the work cap",
            "Word types whose search stopped at the per-word parser work limit.",
            "; the outcome of each word.", GrammarProgressMeasures.WordsAtWorkCap);
    }

    private static (StoredParse? Parse, string? Missing, string Grammar, CorpusCoverage? Coverage) ReadCorpusParse(
        MotifDatabase database, ProjectLocator project, IReadOnlyList<SourceListEntry> sources,
        Func<string, CorpusGrammar?> currentGrammar)
    {
        var named = string.Join(", ", sources.Where(source => source.Kind is SourceKind.Corpus or SourceKind.WordList)
            .Select(source => source.Id));
        GrammarCoverage.WordList? list;
        CorpusGrammar? grammar;
        try
        {
            list = GrammarCoverage.ReadList(database, project, sources);
            if (list is null) return (null, $"The corpus Sources {named} hold no word.", "", null);
            grammar = currentGrammar(project.FullFwDataPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException
            or ArgumentException or RealizesIndexException)
        {
            return (null, $"The corpus Sources {named} could not be measured: {exception.Message}", "", null);
        }
        if (grammar is null) return (null, "PanGloss was not found, so the current grammar cannot be identified.", "", null);
        var work = JobCommands.ReadTrialLimitPolicy(database, project, null)?.PerWordParserWorkLimit.Work;
        var coverage = CorpusCoverage.Read(database, list, grammar, work);
        var lacking = list.Words.Count - coverage.Words.Count;
        if (lacking > 0)
        {
            var clocked = coverage.Clocked == 0 ? ""
                : $" {coverage.Clocked:N0} of them stopped at a time or memory limit; assess with a longer --time-limit-ms.";
            var spaced = list.Words.Count(word => !coverage.Words.ContainsKey(word) && word.Any(char.IsWhiteSpace));
            var unassessable = spaced == 0 ? ""
                : $" {spaced:N0} of them hold a space, which assess refuses: split or remove those entries in the Source's file.";
            return (null, $"{lacking:N0} of {list.Words.Count:N0} word(s) of the Sources {named} have no saved measurement on " +
                $"the current grammar, PanGloss build and parser work limit.{clocked}{unassessable} Run: {AssessSources(project)}",
                grammar.Digest, coverage);
        }
        // A figure from runs under different time limits has no one time limit to report.
        var times = coverage.Runs.Select(run => ReadLimits(run).Time).Distinct().ToArray();
        var time = times.Length == 1 ? times[0] : null;
        return (new StoredParse(list.Name, "sha256:" + list.Hash, list.Words, list.Tokens, coverage.Words, time, work)
            { Patterns = PatternRead.Read(database, project) }, null, grammar.Digest, coverage);
    }

    internal static Dictionary<string, int> TokensByType(CorpusWordList corpus) => corpus.Words
        .GroupBy(word => WordTypeKey.Of(word.Form), StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => (int)Math.Min(group.Sum(word => word.Tokens), int.MaxValue),
            StringComparer.Ordinal);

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

    private sealed record WordsGainedValue(int Applied, int WithWordsGained, double MedianGained, double? MedianLost, string Basis);

    private static IEnumerable<GrammarProgressMeasure> ProcessMeasures(MotifDatabase database, ProjectLocator project, DateTimeOffset now)
    {
        const string source = "The project store's Receipts of applied Proposals, standing Apply progress events, and Trial jobs.";
        var applied = new List<(string Proposal, DateTimeOffset At, DateTimeOffset? FirstTrial)>();
        IReadOnlyDictionary<string, ProgressEvent> events;
        using (var connection = database.OpenConnection())
        {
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
            events = ProgressEventStore.LastApplied(connection, applied.Select(item => item.Proposal));
        }
        var newest = applied.Count == 0 ? (DateTimeOffset?)null : applied.Max(item => item.At);
        var asOf = new GrammarProgressAsOf("Apply records and Trial jobs", null, null, null, newest, newest is { } at ? Age(now, at) : null);

        var gained = new List<double>();
        var lost = new List<double>();
        foreach (var (proposal, _, _) in applied)
        {
            if (!events.TryGetValue(proposal, out var row)) continue;
            if (row.WordsGained is { } g) gained.Add(g);
            if (row.WordsLost is { } l) lost.Add(l);
        }
        var gainedResult = applied.Count == 0 ? MeasureResult.None("No Proposal has been applied in this project.")
            : gained.Count == 0 ? MeasureResult.None($"None of the last {applied.Count} applied Proposals has words gained recorded in its progress event; " +
                "a Proposal applied before progress events recorded words gained, or without a completed non-working-set Trial report of that revision, has none.")
            : MeasureResult.Of(new WordsGainedValue(applied.Count, gained.Count, MedianOf(gained), lost.Count == 0 ? null : MedianOf(lost),
                "From the Trial report recorded on each applied Proposal's standing progress event (attestedGained + generatedGained; lost is newNoParseWords)."));
        yield return Row("12", "Words gained per applied Proposal",
            "The median, over the last 10 applied Proposals with words gained on record, of the words that parsed after and not before.",
            source, asOf, gainedResult, GrammarProgressStatus.Current, null);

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

    private sealed record SurfaceEchoValue(double? Share, string Statement, Contract.Diagnostics.SurfaceEchoSummary Summary);

    private static GrammarProgressMeasure SurfaceEchoRow(ProjectLocator project, CurrentEvidenceSnapshot evidence, DateTimeOffset now)
    {
        const string definition = "Glossed senses whose gloss repeats a lexical form (excluding Title-Case proper-name stems), weighted by running words with a reading using one.";
        const string source = "The lexicon and sense glosses of the saved project, weighted by the stored Assessment readings and token counts when available.";
        DateTimeOffset? saved = evidence.LastFieldWorksSaveUtc;
        var asOf = new GrammarProgressAsOf("the saved project", null, null, null, saved, saved is { } at ? Age(now, at) : null);
        try
        {
            var ticks = File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks;
            var facts = ProjectReadCache.ReadCurrent(project, evidence.Baseline, ticks,
                (cache, _) => SIL.Motif.Host.Review.SurfaceEchoSweep.ReadFacts(cache));
            Contract.Diagnostics.SurfaceEchoSummary summary;
            if (evidence.MatchingAssessment is not null && evidence.EffectiveWords.Count > 0)
            {
                summary = WarningWordsQuery.ComputeSurfaceEchoes(
                    facts, evidence.EffectiveWords.Select(w => (w.Word, w.Morphology)), evidence.Selection?.RankCounts);
            }
            else
            {
                var index = Contract.Diagnostics.SurfaceEchoDetector.BuildIndex(facts.Entries, facts.Senses);
                summary = Contract.Diagnostics.SurfaceEchoDetector.Summarize(index, null, null, readingsAvailable: false);
            }
            if (!summary.ReadingsAvailable || summary.EchoRunningWords is null || summary.TotalRunningWords is null)
            {
                return Row("14", "Surface-echo glosses", definition, source, asOf,
                    MeasureResult.None(Contract.Review.ShortPageLines.SurfaceEchoGrammarLine(summary)),
                    GrammarProgressStatus.Current, null);
            }
            var share = summary.TotalRunningWords == 0 ? (double?)null : (double)summary.EchoRunningWords.Value / summary.TotalRunningWords.Value;
            return Row("14", "Surface-echo glosses", definition, source, asOf,
                MeasureResult.Of(new SurfaceEchoValue(share, Contract.Review.ShortPageLines.SurfaceEchoGrammarLine(summary), summary)),
                GrammarProgressStatus.Current, null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ProjectSavingException or ProjectBaselineBusyException
            or SIL.LCModel.LcmFileLockedException or SIL.Motif.Projection.ProjectWritingSystemsUnavailableException)
        {
            return Row("14", "Surface-echo glosses", definition, source, asOf,
                MeasureResult.None("The saved project could not be read: " + exception.Message),
                GrammarProgressStatus.Current, null);
        }
    }

    private static double MedianOf(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private static LaunchValue Median(int applied, List<double> seconds)
    {
        var median = MedianOf(seconds);
        return new LaunchValue(applied, seconds.Count, Math.Round(median, 1), Math.Round(median / 3600, 2),
            "From the first Trial job created for the Proposal to its Apply. Waits on locks are inside the span, not separated.");
    }
}
