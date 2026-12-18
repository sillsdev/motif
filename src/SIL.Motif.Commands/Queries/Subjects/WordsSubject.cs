using SIL.Motif.Host;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Review;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Corpus.Ledger;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>What the words subject reads of one word from the current Baseline besides its analyses.</summary>
/// <param name="InFieldWorks">Whether the Baseline holds a wordform with this spelling.</param>
/// <param name="WordLink">The silfw: link that opens the wordform's Word Analyses; null when several wordforms share the spelling.</param>
/// <param name="ScriptSpelling">The spelling in the project's other vernacular writing system; null when the wordform has none.</param>
internal sealed record WordsStanding(bool InFieldWorks, string? WordLink, string? ScriptSpelling);

/// <summary>The current Baseline's Guide as the words subject joins it: the index, and the sections that cite each word type.</summary>
/// <param name="Index">The Guide's link index; it holds no project object, so it outlives the open copy.</param>
/// <param name="ByWord">The sections that cite each word type, keyed by <c>WordTypeKey.Of</c>, in outline order.</param>
/// <param name="Patterns">The matcher of the Guide's ambiguity patterns, which also read the project copy's narrowing; the pattern column calls it.</param>
internal sealed record WordsGuides(SIL.Motif.Host.Gdr.GuideLinkIndex Index, IReadOnlyDictionary<string, IReadOnlyList<GuideRef>> ByWord, SIL.Motif.Host.Gdr.GuidePatternMatcher Patterns);

/// <summary>What <c>+analyses</c> and <c>+positions</c> ask the store for.</summary>
/// <param name="Positions">Whether to read where Texts use each analysis.</param>
/// <param name="PositionCap">The most positions listed per analysis; the count is never cut.</param>
internal sealed record WordsAnalysesAsk(bool Positions, int PositionCap);

/// <summary>The stored analyses of the words asked for, each as the compact rows the <c>analyses</c> preset shows, keyed by the word as the rows spell it.</summary>
/// <param name="ByForm">One array per word that has stored analyses.</param>
/// <param name="Note">Why nothing was read, such as no Baseline; null when the read was complete.</param>
internal sealed record WordsStoredAnalyses(IReadOnlyDictionary<string, JsonArray> ByForm, string? Note)
{
    /// <summary>Each asked word's membership, links and other spelling.</summary>
    public IReadOnlyDictionary<string, WordsStanding> Standing { get; init; } = new Dictionary<string, WordsStanding>();

    /// <summary>For each word with a position, one {id, positions} per analysis; read only when asked.</summary>
    public IReadOnlyDictionary<string, JsonArray> Positions { get; init; } = new Dictionary<string, JsonArray>();

    /// <summary>The Baseline token and times of the read; null before a Baseline.</summary>
    public JsonNode? Source { get; init; }

    /// <summary>Whether the saved FieldWorks project is newer than the Baseline; null before a Baseline.</summary>
    public bool? IsStale { get; init; }
}

/// <summary>What the words subject reads from the project's stores; a test replaces it.</summary>
/// <param name="Dispositions">The category of every standing disposition of the project, keyed by <c>WordTypeKey.Of</c>.</param>
/// <param name="Analyses">The stored analyses of the given words in the project's current Baseline.</param>
internal sealed record WordsStore(
    Func<string, CommandOutcome<IReadOnlyDictionary<string, string>>> Dispositions,
    Func<string, IReadOnlyList<string>, WordsAnalysesAsk, CommandOutcome<WordsStoredAnalyses>> Analyses)
{
    internal const string NoBaseline = "The project has no Baseline; capture one to read its stored analyses.";

    /// <summary>The project's Motif store and current Baseline.</summary>
    internal static WordsStore Project { get; } = new(ReadDispositions, ReadAnalyses);

    /// <summary>Reads the Guide of the state <c>--at</c> names (null is the current Baseline); a test replaces it.</summary>
    internal Func<string, string?, CancellationToken, CommandOutcome<WordsGuides>> Guides { get; init; } = ReadGuides;

    /// <summary>Reads the grapheme codes of the project's phonemes in its default vernacular writing system; a test replaces it.</summary>
    internal Func<string, IReadOnlyList<string>> Graphemes { get; init; } = ReadGraphemes;

    private static IReadOnlyList<string> ReadGraphemes(string project) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<IReadOnlyList<string>>.Success([]), (database, located) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(located));
            if (baseline is null || !File.Exists(baseline.FwDataPath)) return CommandOutcome<IReadOnlyList<string>>.Success([]);
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            return CommandOutcome<IReadOnlyList<string>>.Success(FormSegmentation.Graphemes(reader.Cache));
        }).Value ?? [];

    private static CommandOutcome<WordsGuides> ReadGuides(string project, string? at, CancellationToken cancellationToken) =>
        GuideSubject.ReadAt(project, at, "words", (index, cache) =>
        {
            var byWord = new Dictionary<string, List<GuideRef>>(StringComparer.Ordinal);
            foreach (var section in index.Sections)
                foreach (var word in section.Words)
                {
                    var key = SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word.Form);
                    if (!byWord.TryGetValue(key, out var list)) byWord[key] = list = [];
                    var cell = new GuideRef(section.CanonicalIdText, section.Number.Length > 0 ? section.Number : section.Title, section.Title);
                    if (!list.Contains(cell)) list.Add(cell);
                }
            return CommandOutcome<WordsGuides>.Success(new WordsGuides(index, byWord.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<GuideRef>)pair.Value, StringComparer.Ordinal),
                SIL.Motif.Host.Gdr.GuidePatternMatcher.Build(cache, index)));
        }, cancellationToken);

    private static CommandOutcome<IReadOnlyDictionary<string, string>> ReadDispositions(string project) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<IReadOnlyDictionary<string, string>>.Success(new Dictionary<string, string>()),
            (database, _) => CommandOutcome<IReadOnlyDictionary<string, string>>.Success(StoreDispositionReader.Read(new WordTypeDispositionRepository(database))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Category, StringComparer.Ordinal)));

    private static CommandOutcome<WordsStoredAnalyses> ReadAnalyses(string project, IReadOnlyList<string> forms, WordsAnalysesAsk ask) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), NoBaseline)), (database, located) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(located));
            if (baseline is null) return CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), NoBaseline));
            if (!File.Exists(baseline.FwDataPath))
                return CommandOutcome<WordsStoredAnalyses>.Refused(new Refusal(RefusalCodes.WordsBaselineUnavailable, FailureReason.StoreInconsistent,
                    "The exact Baseline file is unavailable. Capture a new Baseline to read its analyses."));
            var liveSave = File.Exists(located.FullFwDataPath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(located.FullFwDataPath), TimeSpan.Zero) : (DateTimeOffset?)null;
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var decomposed = forms.ToDictionary(form => form, form => form.Normalize(NormalizationForm.FormD), StringComparer.Ordinal);
            var context = BaselineWordContext.Read(reader.Cache, SavedProjectNavigation.Read(located.FullFwDataPath, baseline.Token.ProjectIdentity),
                [.. decomposed.Values.Distinct(StringComparer.Ordinal)]);
            var objects = reader.Cache.ServiceLocator.ObjectRepository;
            var byForm = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            var standing = new Dictionary<string, WordsStanding>(StringComparer.Ordinal);
            var positions = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            foreach (var (form, key) in decomposed)
            {
                standing[form] = new(context.PresentWords.Contains(key), context.WordLinks.GetValueOrDefault(key), context.ScriptSpellings.GetValueOrDefault(key));
                if (!context.Analyses.TryGetValue(key, out var readings) || readings.Count == 0) continue;
                var spots = readings.Select(reading => Positions(objects, reading)).ToList();
                byForm[form] = Compact(readings, spots.Select(list => list.Count).ToList());
                if (ask.Positions)
                    positions[form] = new([.. readings.Select((reading, index) => (JsonNode)new JsonObject
                    {
                        ["id"] = reading.StoredAnalysisId,
                        ["positions"] = new JsonArray([.. spots[index].Take(ask.PositionCap).Select(item => (JsonNode)item)]),
                    }).Where(item => item["positions"]!.AsArray().Count > 0)]);
            }
            return CommandOutcome<WordsStoredAnalyses>.Success(new(byForm, null)
            {
                Standing = standing, Positions = positions,
                Source = ProjectionJson.ToNode(new BaselineReadSource(baseline.Token, baseline.SourceLastWriteUtc, baseline.PublishedUtc)),
                IsStale = liveSave > baseline.SourceLastWriteUtc,
            });
        });

    // Where Texts use the stored analysis, as <segment guid>:<index>, in order.
    private static List<string> Positions(SIL.LCModel.ICmObjectRepository objects, ParserReading reading) =>
        SIL.Motif.Contract.Ids.CanonicalId.TryParse(reading.StoredAnalysisId, out var id) && objects.TryGetObject(id.ToGuid(), out var found) && found is SIL.LCModel.IWfiAnalysis analysis
            ? [.. analysis.OccurrencesInTexts
                .SelectMany(segment => segment.GetOccurrencesOfAnalysis(analysis, int.MaxValue, includeChildren: true))
                .Select(occurrence => $"{occurrence.Segment.Guid:D}:{occurrence.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)}")
                .Order(StringComparer.Ordinal)]
            : [];

    /// <summary>The compact form of stored readings: the opinion, the analysis id, how many positions in Texts use it and each morph's form, gloss, category and link.</summary>
    internal static JsonArray Compact(IReadOnlyList<ParserReading> readings, IReadOnlyList<int>? occurrences = null) =>
        new([.. readings.Select((reading, index) => (JsonNode)new JsonObject
        {
            ["opinion"] = reading.StoredAnalysisOpinion,
            ["id"] = reading.StoredAnalysisId,
            ["occurrences"] = occurrences?[index] ?? 0,
            ["morphs"] = new JsonArray([.. reading.Morphs.Select(morph => (JsonNode)new JsonObject
            {
                ["form"] = morph.Form, ["gloss"] = morph.Gloss, ["category"] = morph.Category, ["link"] = morph.FieldWorksLink,
            })]),
        })]);
}

/// <summary>The <c>words</c> subject: one row per word type of a corpus, a word list or the project's Texts, read by the corpus forms engine.</summary>
internal static class WordsSubject
{
    /// <summary>The column that names the approved ambiguity patterns covering a word (#1467).</summary>
    internal const string PatternColumn = "pattern";

    private static readonly string[] Sources = ["corpus", "corpus:<paths>", "file:<words>", "texts", "texts:<guids>", "examples"];

    /// <summary>Reads the pairs of the words' source (<c>--pair</c>), paged as words are.</summary>
    internal static CommandOutcome<JsonObject> RunPairs(SubjectQueryRequest request, SubjectOut? output, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var next = ReadSubjects.Words.Example;
        if (request.Limit is < 1 or > ResultPaging.MaxLimit)
            return Refuse($"--limit is a whole number from 1 to {ResultPaging.MaxLimit}; to read every row, write them with --out rows.tsv.", "limit", [], next);
        if (!ResultPaging.TryOffset(request.Cursor, out var offset))
            return Refuse("--cursor must be the nextCursor a previous page returned.", "cursor", [], next);
        return WordsPairs.Run(request, output, offset, request.Limit, actor);
    }

    /// <summary>Reads the subject; <paramref name="engine"/> replaces the corpus forms engine in a test.</summary>
    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectOut? output, Actor actor, CancellationToken cancellationToken,
        Func<CorpusFormsRequest, CommandOutcome<CorpusFormsResponse>>? engine = null, WordsStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        store ??= WordsStore.Project;
        var subject = ReadSubjects.Words;
        var next = subject.Example;
        if (request.Limit is < 1 or > ResultPaging.MaxLimit)
            return Refuse($"--limit is a whole number from 1 to {ResultPaging.MaxLimit}; to read every row, write them with --out rows.tsv.", "limit", [], next + " --out words.txt --format words");
        if (!ResultPaging.TryOffset(request.Cursor, out var offset))
            return Refuse("--cursor must be the nextCursor a previous page returned.", "cursor", [], next);
        if (request.Examples != 0)
            return Refuse("words groups do not list examples; read the rows of a group with --where.", "examples", [], next + " --group parse.state");
        foreach (var (argument, text) in new[] { ("where", request.Where), ("select", request.Select), ("sort", request.Sort), ("group", request.Group), ("having", request.Having) })
            if (WordsAnswer.RetiredSignatures(text) is { } retired)
                return Refuse($"{retired} is retired from words; +{WordsAnswer.ParsePreset} lists each reading's morphs with their spans, ids and lexicon: read the readings at one state with --at, and a second state with a second read.", argument, [],
                    "motif query words --in corpus:<words.tsv> --project <fwdata> --at baseline --select form,+" + WordsAnswer.ParsePreset);
        var patternNext = next + " --project <fwdata> --at baseline --select form,pattern";
        if (new[] { request.Where, request.Sort, request.Group, request.Having }.Any(text => WordsAnswer.Names(text, PatternColumn)))
            return Refuse("pattern is a column of rows: it names the approved ambiguity patterns that cover the word, so select it; filter with --where 'ambiguity exists' and read the pattern column of those rows.", "select", [], patternNext);
        if (WordsAnswer.Names(request.Group, "guide"))
            return Refuse("guide lists several sections for a word, so a group cannot count by it; group by another column, or read the rows with --where 'guide is <section>'.", "group", [], next + " --project <fwdata> --where 'guide exists'");
        var group = SubjectEngine.SplitList(request.Group);
        if (group.Count > 2 || group.Distinct(StringComparer.Ordinal).Count() != group.Count)
            return Refuse("--group names one or two different columns.", "group",
                [.. subject.Groupable.Select(column => column.Name)], next + " --group parse.state");
        if (group.FirstOrDefault(column => subject.FindConcrete(column) is not { CanGroup: true }) is { } unknown)
            return Refuse($"{unknown} is not a column words can group by.", "group",
                [.. subject.Groupable.Select(column => column.Name)], next + " --group parse.state");
        var chosenPresets = SplitPresets(subject, request.Select, out var plainSelect, out var badPreset, out var glossWritingSystems);
        var withParse = chosenPresets.Remove(WordsAnswer.ParsePreset);
        var presets = chosenPresets.Count > 0;
        if (badPreset is not null)
        {
            var presetNames = subject.Presets.Select(preset => "+" + preset.Name).ToArray();
            var presetText = presetNames.Length <= 1 ? string.Join("", presetNames) : string.Join(", ", presetNames[..^1]) + " and " + presetNames[^1];
            return Refuse($"{badPreset} is not a preset of words; the presets are {presetText}.", "select",
                presetNames, next + $" --select {string.Join(',', subject.DefaultSelect)},{presetNames[0]}");
        }
        if (withParse)
        {
            var parsesNext = next + " --project <fwdata> --at baseline --select form,+" + WordsAnswer.ParsePreset;
            if (string.IsNullOrWhiteSpace(request.ProjectPath))
                return Refuse($"+{WordsAnswer.ParsePreset} reads each morph's lexicon entry, senses and forms from the project: give --project <fwdata>.", "project", [], parsesNext);
            if (request.At is null)
                return Refuse($"+{WordsAnswer.ParsePreset} lists the readings of the grammar at a state: give --at (baseline, a Proposal id or trial:<jobId>).", "at", [], parsesNext);
            if (group.Count > 0)
                return Refuse($"+{WordsAnswer.ParsePreset} is a column of rows; drop --group, or read the groups without it.", "select", [], parsesNext);
            if (SubjectEngine.SplitList(plainSelect) is { Count: > 0 } chosenColumns && !chosenColumns.Contains("form"))
                return Refuse($"+{WordsAnswer.ParsePreset} lists the readings of each row's word: add form to --select.", "select", [], parsesNext);
        }
        if (presets)
        {
            var named = string.Join(",", chosenPresets.Select(name => "+" + name));
            if (string.IsNullOrWhiteSpace(request.ProjectPath))
                return Refuse($"{named} reads the project's stored analyses: give --project <fwdata>.", "project", [], next + $" --project <fwdata> --select {named}");
            if (group.Count > 0)
                return Refuse($"{named} is a column of rows; drop --group, or read the groups without it.", "select", [], next + $" --select form,tokens,{named}");
            if (SubjectEngine.SplitList(plainSelect) is { Count: > 0 } chosen && !chosen.Contains("form"))
                return Refuse($"{named} joins each row to its stored analyses by form: add form to --select.", "select", [], next + $" --select form,tokens,{named}");
        }
        var wantsDisposition = new[] { request.Where, request.Select, request.Group, request.Sort, request.Having }.Any(text => WordsAnswer.Names(text, "disposition"));
        if (wantsDisposition && string.IsNullOrWhiteSpace(request.ProjectPath))
            return Refuse("disposition reads the project's standing word type dispositions: give --project <fwdata>.", "project", [], next + " --project <fwdata> --where 'disposition exists'");
        var wantsGuide = new[] { request.Where, request.Select, request.Sort }.Any(text => WordsAnswer.Names(text, "guide"));
        var wantsPattern = WordsAnswer.Names(plainSelect, PatternColumn);
        if (wantsPattern && (string.IsNullOrWhiteSpace(request.ProjectPath) || request.At is null))
            return Refuse("pattern reads the project's Guide and the readings of the grammar at a state: give --project <fwdata> and --at (baseline, a Proposal id or trial:<jobId>).", string.IsNullOrWhiteSpace(request.ProjectPath) ? "project" : "at", [], patternNext);
        wantsGuide |= wantsPattern;
        if (wantsGuide && string.IsNullOrWhiteSpace(request.ProjectPath))
            return Refuse("guide reads the project's Grammar Guide: give --project <fwdata>.", "project", [], next + " --project <fwdata> --where 'guide exists'");
        if (output is not null)
        {
            if (group.Count > 0) return Refuse("--out writes rows, never groups; drop --group, or read the groups without --out.", "out", [], next + " --out words.txt --format words");
            if (output.Format is not ("tsv" or "jsonl" or "words" or WordsExportFormat.FormatName))
                return Refuse($"--format is tsv, jsonl, words or export, not {output.Format}.", "format", ["tsv", "jsonl", "words", WordsExportFormat.FormatName], next + " --out words.txt --format words");
            if (output.Format == WordsExportFormat.FormatName && request.At is null)
                return Refuse("--format export writes the readings of the grammar at a state: give --at (baseline, a Proposal id, trial:<jobId> or file:<fwdata>).", "at", [],
                    next + " --project <fwdata> --at baseline --out words.export --format export");
            if (output.Format == WordsExportFormat.FormatName && (request.At!.StartsWith("draft:", StringComparison.Ordinal) || request.At.StartsWith("retire:", StringComparison.Ordinal)))
                return Refuse("--format export writes the parse of a grammar, and a draft: or retire: state is a what-if the parse index does not hold: use --at baseline, a Proposal id, trial:<jobId> or file:<fwdata>.", "at", ["baseline", "<proposalId>", "trial:<jobId>", "file:<fwdata>"],
                    next + " --project <fwdata> --at baseline --out words.export --format export");
            if (File.Exists(output.Path) && !output.Force)
                return Refuse($"{output.Path} exists; add --force to replace it.", "out", [], next + $" --out {output.Path} --force");
        }
        if (!string.IsNullOrWhiteSpace(request.Where) && WordsAnswer.EngineSpellings(request.Where) is { Count: > 0 } spelled)
            return Refuse($"--where names {string.Join(", ", spelled.Select(pair => pair.Old).Distinct())}; words spells it {string.Join(", ", spelled.Select(pair => pair.New).Distinct())}.", "where",
                [.. spelled.Select(pair => pair.New).Distinct()], next + " --where 'twin.in-corpus is true'");
        if (!TrySample(request.Sample, out var sample, out var seed))
            return Refuse("--sample is n or n:seed, whole numbers; n is at least 1.", "sample", [], next + " --sample 20:7");
        DeclaredReadingChanges? declaredChanges = null;
        if (request.ExpectLoss is not null || request.ExpectChanged is not null || request.ExpectGoldDoubled is not null)
        {
            var expectNext = next + " --project <fwdata> --at <proposalId> --vs baseline --expect-loss losses.txt";
            var expectFlag = request.ExpectLoss is not null ? "expect-loss" : request.ExpectChanged is not null ? "expect-changed" : "expect-gold-doubled";
            if (request.Vs?.StartsWith("approved:", StringComparison.Ordinal) == true)
                return Refuse("An approved: comparison lists words, not changes; judge a change from baseline, a Proposal id, trial:<jobId>, file:<fwdata> or export:<file>.", expectFlag, [], expectNext);
            if (group.Count > 0)
                return Refuse("The expectations judge words; drop --group, or read the groups without them.", expectFlag, [], expectNext);
            var (declared, problem, refusal) = DeclaredReadingChanges.Read(request.ExpectLoss, request.ExpectChanged, request.ExpectGoldDoubled);
            if (refusal is not null) return CommandOutcome<JsonObject>.Refused(refusal);
            if (declared is null) return Refuse(problem!, expectFlag, [], expectNext);
            declaredChanges = declared;
        }
        var source = Source(request);
        if (!source.Succeeded) return CommandOutcome<JsonObject>.Refused(source.Refusal!);
        var (corpusPath, label, needsTexts, textIds, examples) = source.Value!;
        var estimate = request.At?.StartsWith("retire:", StringComparison.Ordinal) == true || request.At?.StartsWith("draft:", StringComparison.Ordinal) == true;
        var all = output is not null || declaredChanges is not null || estimate || request.Vs?.StartsWith("approved:", StringComparison.Ordinal) == true ||
            !string.IsNullOrWhiteSpace(request.Sort) && group.Count == 0;
        // One row more than the page ends at, so the page knows another follows and names its cursor.
        var limit = request.Limit;
        string? textsFolder = null;
        QueryTexts? textSet = null;
        JsonObject? examplesHeader = null;
        try
        {
            if (needsTexts)
            {
                var read = ReadProjectWords(request.ProjectPath!, textIds, examples, out textsFolder);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                corpusPath = read.Value!.Path;
                textSet = read.Value.Set;
                examplesHeader = read.Value.ExamplesHeader;
            }
            IReadOnlyDictionary<string, string>? dispositions = null;
            if (wantsDisposition)
            {
                var read = store.Dispositions(request.ProjectPath!);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                dispositions = read.Value!;
            }
            WordsGuides? guides = null;
            if (wantsGuide)
            {
                var read = store.Guides(request.ProjectPath!, request.At, cancellationToken);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                guides = read.Value!;
                if (GuideSubject.Unknown(guides.Index, request.Where, "guide") is { } noSection) return CommandOutcome<JsonObject>.Refused(noSection);
            }
            var parseRead = request.At is not null && (withParse || wantsPattern || NamesParse(request));
            // A no-limit parse read parses in growing chunks and stops once the budget is full.
            var chunks = limit is null && output is null && !all && group.Count == 0 && parseRead ? new[] { 25, 50, 100, ResultPaging.MaxLimit } : [limit ?? ResultPaging.MaxLimit];
            CommandOutcome<JsonObject> Attempt(int rowsWanted)
            {
                var forms = new CorpusFormsRequest(corpusPath, string.IsNullOrWhiteSpace(request.Where) ? null : WordsAnswer.EngineWhere(request.Where),
                    FoldCase: request.FoldCase, Limit: all || group.Count > 0 ? int.MaxValue : Math.Max(1, rowsWanted + offset) + 1, ProjectPath: request.ProjectPath,
                    GroupBy: group.Count == 0 ? null : string.Join(',', group.Select(WordsAnswer.EngineColumn)), Sum: "tokens", Sample: sample, Seed: seed,
                    Twin: request.Twin is { Count: > 0 } ? request.Twin : null, NoWait: request.NoWait, At: request.At, Vs: request.Vs)
                {
                    ApprovedVs = true, ExportVs = true, WithExport = output?.Format == WordsExportFormat.FormatName, GlossWritingSystems = glossWritingSystems, Signature = request.Signature, ReadParse = parseRead, WithParse = withParse, Dispositions = dispositions, Guides = guides?.ByWord,
                    PatternOf = wantsPattern ? readingsOf => [.. guides!.Patterns.Cover(readingsOf.Readings).Select(pattern => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pattern.Id).Value)] : null,
                    WithCause = WordsAnswer.Names(plainSelect, ReadingColumns.Cause) || WordsAnswer.Names(plainSelect, ReadingColumns.CauseDetail),
                    WithMorphSeq = WordsAnswer.Names(plainSelect, ReadingColumns.MorphSeq),
                    WithAmbiguity = WordsAnswer.Names(plainSelect, ReadingColumns.Ambiguity) || WordsAnswer.Names(plainSelect, ReadingColumns.AmbiguityIds),
                };
                var outcome = engine is null
                    ? CorpusQueryCommand.Forms(forms, actor, JobRunnerLaunchOptions.ResolveParserPath(), cancellationToken, (Action<string>?)null)
                    : engine(forms);
                if (!outcome.Succeeded) return CommandOutcome<JsonObject>.Refused(outcome.Refusal!);
                var response = ProjectionJson.ToNode(outcome.Value!)!.AsObject();
                if (withParse && response["rows"] is JsonArray engineRows && engineRows.Count == outcome.Value!.Rows.Count && outcome.Value.ParseInfo is { } parseInfo)
                    for (var index = 0; index < engineRows.Count; index++)
                        engineRows[index]![WordsAnswer.ParsePreset] = outcome.Value.Rows[index].Parse is { } parse ? ParseJson.Of(parse, parseInfo.GlossWritingSystems) : null;
                if ((forms.WithCause || forms.WithMorphSeq || forms.WithAmbiguity) && response["rows"] is JsonArray readingRows && readingRows.Count == outcome.Value!.Rows.Count)
                    for (var index = 0; index < readingRows.Count; index++)
                    {
                        var forRow = outcome.Value.Rows[index];
                        if (forRow.Cause is not null) readingRows[index]!["cause"] = forRow.Cause;
                        if (forRow.CauseDetail is not null) readingRows[index]!["causeDetail"] = forRow.CauseDetail;
                        if (forRow.Ambiguity is not null) readingRows[index]!["ambiguity"] = forRow.Ambiguity;
                        if (forRow.AmbiguityIds is not null) readingRows[index]!["ambiguityIds"] = JsonSerializer.SerializeToNode(forRow.AmbiguityIds);
                        if (forRow.MorphSeq is not null) readingRows[index]!["morphSeq"] = JsonSerializer.SerializeToNode(forRow.MorphSeq);
                    }
                if (wantsPattern && response["rows"] is JsonArray patternRows && patternRows.Count == outcome.Value!.Rows.Count)
                    for (var index = 0; index < patternRows.Count; index++)
                        patternRows[index]![PatternColumn] = new JsonArray([.. SIL.Motif.Host.Gdr.GuidePatternRules.Cell(outcome.Value.Rows[index].Pattern ?? []).Select(id => (JsonNode)id)]);
                if (needsTexts && response["corpus"] is JsonObject corpus) corpus["source"] = examples ? "examples" : "texts";
                var header = new JsonObject { ["subject"] = subject.Name, ["in"] = label };
                if (textSet is not null) header["texts"] = textSet.Header();
                if (examplesHeader is not null) header["examples"] = examplesHeader;
                if (request.At is not null) header["at"] = request.At;
                if (request.Vs is not null) header["vs"] = request.Vs;
                if (outcome.Value!.VsExport is { } vsExport) header["vsExport"] = JsonSerializer.SerializeToNode(vsExport, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (request.Signature is not null) header["signature"] = request.Signature;
                if (withParse && outcome.Value!.ParseInfo is { } parseHeader) header["parseInfo"] = parseHeader.ToJson();
                if (outcome.Value!.ParseLimits is { } parseLimits) header["parseLimits"] = ProjectionJson.ToNode(parseLimits);
                var selected = (presets || withParse) && string.IsNullOrWhiteSpace(plainSelect) ? string.Join(',', subject.DefaultSelect) : plainSelect;
                var reshaped = WordsAnswer.Reshape(response, group, header);
                if (group.Count == 0 && (WordsAnswer.Names(selected, "shape") || WordsAnswer.Names(selected, "syllables")))
                {
                    var graphemes = string.IsNullOrWhiteSpace(request.ProjectPath) ? [] : store.Graphemes(request.ProjectPath);
                    WordsAnswer.AddShape(reshaped, graphemes);
                    if (graphemes.Count == 0)
                        reshaped["warnings"] = new JsonArray(FormSegmentation.CodePointWarning(["the words"]));
                }
                if (declaredChanges is not null) reshaped["expectations"] = declaredChanges.Judge(ChangedRows(reshaped));
                var arranged = WordsAnswer.Arrange(reshaped, group, selected, request.Sort, request.Having, withParse);
                if (!arranged.Succeeded) return arranged;
                var answer = arranged.Value!;
                if (presets)
                {
                    var joined = JoinAnalyses(answer, request.ProjectPath!, store, chosenPresets, offset, output is null ? limit ?? rowsWanted : request.Limit ?? int.MaxValue, output is null);
                    if (!joined.Succeeded) return joined;
                }
                return output is null ? CommandOutcome<JsonObject>.Success(WordsAnswer.Page(answer, group.Count > 0, offset, limit, limit is null ? rowsWanted : null)) : WriteOut(answer, request, output, offset, outcome.Value!.Export, label, actor);
            }
            CommandOutcome<JsonObject> page = Attempt(chunks[0]);
            for (var step = 1; step < chunks.Length && page.Succeeded && page.Value!["nextCursor"] is not null; step++)
            {
                var shown = (page.Value["rows"] as JsonArray)?.Count ?? 0;
                if (shown < chunks[step - 1]) break;
                page = Attempt(chunks[step]);
            }
            return page;
        }
        finally
        {
            if (textsFolder is not null && Directory.Exists(textsFolder)) Directory.Delete(textsFolder, true);
        }
    }

    // Every word of the whole read with its change kind, before --select, --sort and the page cut any of it.
    private static IEnumerable<(string Form, long Tokens, string Kind)> ChangedRows(JsonObject answer) =>
        (answer["rows"] as JsonArray ?? []).OfType<JsonObject>().Where(row => row["changeKind"] is not null && row["form"] is not null)
            .Select(row => (row["form"]!.GetValue<string>(), row["tokens"]?.GetValue<long>() ?? 0, row["changeKind"]!.GetValue<string>()));

    // Presets --select names; plain is the rest; bad is a + token that is none.
    private static List<string> SplitPresets(SubjectDescriptor subject, string? select, out string? plain, out string? bad, out IReadOnlyList<string>? glossWritingSystems)
    {
        var tokens = SubjectEngine.SplitList(select);
        var presets = tokens.Where(token => token.StartsWith('+')).ToList();
        const string parseAt = "+" + WordsAnswer.ParsePreset + "@";
        bad = presets.FirstOrDefault(token => subject.Find(token[1..]) is not { Preset: true });
        var named = presets.Where(token => token.StartsWith(parseAt, StringComparison.Ordinal)).Select(token => token[parseAt.Length..]).Distinct(StringComparer.Ordinal).ToList();
        glossWritingSystems = named.Count > 0 ? named : null;
        plain = tokens.Count == 0 ? null : string.Join(',', tokens.Where(token => !token.StartsWith('+')));
        return [.. presets.Select(token => token.StartsWith(parseAt, StringComparison.Ordinal) ? WordsAnswer.ParsePreset : token[1..]).Distinct(StringComparer.Ordinal)];
    }

    // A page lists this many positions per analysis, so one frequent word cannot fill 8 KB; --out lists all.
    private const int PagePositionCap = 12;

    // Adds stored analyses, and with +positions where Texts use them, to the rows of the page only.
    private static CommandOutcome<JsonObject> JoinAnalyses(JsonObject answer, string project, WordsStore store, IReadOnlyList<string> wanted, int offset, int count, bool paged)
    {
        var rows = ((JsonArray)answer["rows"]!).Skip(offset).Take(count).Select(row => row!.AsObject()).ToList();
        var forms = rows.Select(row => row["form"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToList();
        var asksPositions = wanted.Contains(WordsAnswer.PositionsPreset);
        var read = forms.Count == 0 ? CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), null))
            : store.Analyses(project, forms, new WordsAnalysesAsk(asksPositions, paged ? PagePositionCap : int.MaxValue));
        if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
        var value = read.Value!;
        foreach (var row in rows)
        {
            var form = row["form"]!.GetValue<string>();
            if (wanted.Contains(WordsAnswer.AnalysesPreset))
            {
                row[WordsAnswer.AnalysesPreset] = value.ByForm.TryGetValue(form, out var found) ? found.DeepClone() : value.Note is null ? new JsonArray() : null;
                if (value.Standing.TryGetValue(form, out var standing))
                {
                    row["inFieldWorks"] = standing.InFieldWorks;
                    row["wordLink"] = standing.WordLink;
                    row["scriptSpelling"] = standing.ScriptSpelling;
                }
            }
            if (asksPositions) row[WordsAnswer.PositionsPreset] = value.Positions.TryGetValue(form, out var spots) ? spots.DeepClone() : value.Note is null ? new JsonArray() : null;
        }
        if (value.Note is { } note) answer["analysesNote"] = note;
        if (value.Source is { } source) answer["baseline"] = source.DeepClone();
        if (value.IsStale is { } stale) answer["isStale"] = stale;
        return CommandOutcome<JsonObject>.Success(answer);
    }

    // True when a parse column is selected or sorted on.
    private static bool NamesParse(SubjectQueryRequest request)
    {
        var sort = request.Sort is null ? null : string.Join(',', SubjectEngine.SplitList(request.Sort)
            .Select(item => item.Replace(":desc", "", StringComparison.Ordinal).Replace(":asc", "", StringComparison.Ordinal)));
        return new[] { request.Select, sort }.Any(text =>
            WordsAnswer.Names(text, CorpusFormsQuery.ParseStateColumn) || WordsAnswer.Names(text, CorpusFormsQuery.ReadingsColumn));
    }

    // The rows written one line each in the requested format, then the answer without them and with the receipt.
    private static CommandOutcome<JsonObject> WriteOut(JsonObject answer, SubjectQueryRequest request, SubjectOut output, int offset, WordsExportBody? export, string source, Actor actor)
    {
        if (SubjectFiles.Guard(output.Path, output.Force, request.ProjectPath, actor) is { } confined) return CommandOutcome<JsonObject>.Refused(confined);
        var matched = ((JsonArray)answer["rows"]!).Count;
        var rows = ((JsonArray)answer["rows"]!).Skip(offset).Take(output.Limit ?? int.MaxValue).Select(row => row!.AsObject()).ToList();
        var columns = rows.Count > 0 ? rows[0].Select(pair => pair.Key).ToList()
            : [.. (SubjectEngine.SplitList(request.Select) is { Count: > 0 } chosen ? chosen.Select(SubjectNaming.CamelCase) : ReadSubjects.Words.DefaultSelect.Select(SubjectNaming.CamelCase))];
        if (output.Format == WordsExportFormat.FormatName)
        {
            var kept = rows.Select(row => row["form"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var held = export!.Words.Where(word => kept.Contains(word.Form)).ToDictionary(word => word.Form, StringComparer.Ordinal);
            var listed = rows.Select(row => held[row["form"]!.GetValue<string>()]).ToList();
            var projectGuid = string.IsNullOrWhiteSpace(request.ProjectPath) ? null : FwDataProjectGuid.TryRead(request.ProjectPath);
            var header = WordsExportFile.HeaderOf(export.GrammarDigest, request.At!, source, request.Where, request.Sample, listed.Count, projectGuid);
            if (!SubjectFiles.TryWriteStream(output.Path, output.Force, request.ProjectPath, actor, writer => WordsExportFile.Write(writer, header, listed), out var digest, out var failure)) return Refuse(failure, "out", [], ReadSubjects.Words.Example);
            answer.Remove("rows");
            answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, listed.Count, digest);
            if (offset + rows.Count < matched) answer["nextCursor"] = ResultPaging.Cursor(offset + rows.Count);
            return CommandOutcome<JsonObject>.Success(answer);
        }
        var text = new StringBuilder();
        if (output.Format == "jsonl")
        {
            // The first line says what the rows rest on: the answer's header fields, no rows.
            var header = new JsonObject { ["type"] = "header" };
            foreach (var pair in answer.Where(pair => pair.Key != "rows")) header[pair.Key] = pair.Value?.DeepClone();
            text.Append(SubjectRunner.RawJson(header)).Append('\n');
        }
        if (output.Format == "tsv") text.Append(string.Join('\t', columns)).Append('\n');
        foreach (var row in rows)
        {
            if (output.Format == "jsonl")
            {
                var typed = new JsonObject { ["type"] = "row" };
                foreach (var pair in row) typed[pair.Key] = pair.Value?.DeepClone();
                text.Append(SubjectRunner.RawJson(typed)).Append('\n');
            }
            else text.Append(string.Join('\t', columns.Select(column => column == WordsAnswer.ParsePreset && row[column] is { } parses ? SubjectRunner.RawJson(parses) : SubjectRunner.Cell(row[column], output.Format == "words" ? ',' : ';')))).Append('\n');
        }
        var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
        if (!SubjectFiles.TryWrite(output.Path, output.Force, request.ProjectPath, actor, bytes, out var error)) return Refuse(error, "out", [], ReadSubjects.Words.Example);
        answer.Remove("rows");
        answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, rows.Count, bytes);
        if (offset + rows.Count < matched) answer["nextCursor"] = ResultPaging.Cursor(offset + rows.Count);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static bool TrySample(string? text, out int? sample, out long? seed)
    {
        sample = null;
        seed = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var parts = text.Split(':');
        if (parts.Length > 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1) return false;
        sample = count;
        if (parts.Length == 2)
        {
            if (!long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)) return false;
            seed = parsed;
        }
        return true;
    }

    /// <summary>Where a words read gets its word list: a file, the project's Texts (<paramref name="Texts"/>), or its lexicon example sentences (<paramref name="Examples"/>, which also sets Texts: both read the project).</summary>
    internal sealed record WordSource(string? CorpusPath, string Label, bool Texts, IReadOnlyList<Guid>? TextIds = null, bool Examples = false);

    internal sealed record TextsRead(string Path, QueryTexts? Set, JsonObject? ExamplesHeader = null);

    internal static CommandOutcome<WordSource> Source(SubjectQueryRequest request, SubjectDescriptor? reader = null)
    {
        reader ??= ReadSubjects.Words;
        var next = reader.Example;
        var given = request.In?.Trim();
        var project = request.ProjectPath;
        if (string.IsNullOrEmpty(given))
        {
            if (string.IsNullOrWhiteSpace(project))
                return Fail($"{reader.Name} reads a source: give --in corpus:<paths>, file:<words>, texts or examples.", "in", next);
            given = ProjectSources.Declares(project) ? "corpus" : "texts";
        }
        if (given == "examples")
        {
            if (string.IsNullOrWhiteSpace(project))
                return Fail("--in examples reads the project's lexicon example sentences: give --project <fwdata>.", "project", next);
            return CommandOutcome<WordSource>.Success(new WordSource(null, given, true, null, true));
        }
        if (given == "texts" || given.StartsWith("texts:", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(project))
                return Fail("--in texts reads the project's Texts: give --project <fwdata>.", "project", next);
            if (given == "texts") return CommandOutcome<WordSource>.Success(new WordSource(null, given, true));
            var parts = given[6..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var ids = new List<Guid>();
            foreach (var part in parts)
            {
                if (!Guid.TryParse(part, out var id) || id == Guid.Empty)
                    return Fail($"--in texts:<guids> takes Text GUIDs, comma-separated; '{part}' is not one. `motif texts list` shows them.", "in", next);
                ids.Add(id);
            }
            return ids.Count == 0
                ? Fail("--in texts:<guids> names no Text; give at least one GUID, or --in texts for the default Selection's Texts.", "in", next)
                : CommandOutcome<WordSource>.Success(new WordSource(null, given, true, ids));
        }
        if (given == "corpus") return CommandOutcome<WordSource>.Success(new WordSource(null, given, false));
        if (given.StartsWith("corpus:", StringComparison.Ordinal) && given.Length > 7) return CommandOutcome<WordSource>.Success(new WordSource(given[7..], given, false));
        if (given.StartsWith("file:", StringComparison.Ordinal) && given.Length > 5) return CommandOutcome<WordSource>.Success(new WordSource(given[5..], given, false));
        return Fail($"--in names a word source ({string.Join(", ", Sources)}); '{given}' is none of them.", "in", next);

        CommandOutcome<WordSource> Fail(string message, string argument, string next) =>
            CommandOutcome<WordSource>.Refused(SubjectEngine.RefusalFor(reader, message, argument, Sources, next));
    }

    internal static CommandOutcome<TextsRead> ReadProjectWords(string projectPath, IReadOnlyList<Guid>? named, bool examples, out string folder) =>
        examples ? ExampleWords.Read(projectPath, out folder) : ReadTexts(projectPath, named, out folder);

    // The word types of the chosen Texts with their token counts, as a word list the engine reads.
    internal static CommandOutcome<TextsRead> ReadTexts(string projectPath, IReadOnlyList<Guid>? named, out string folder)
    {
        folder = MachineScope.UniqueScratch("motif-words-");
        var located = ProjectStoreCommand.LocateProject(projectPath);
        if (!located.Succeeded) return CommandOutcome<TextsRead>.Refused(located.Refusal!);
        var made = folder;
        var saved = named is { Count: > 0 } ? null : QueryTexts.ReadDefault(projectPath);
        return ProjectStoreCommand.RunOperation(projectPath, () => ProjectReadCache.ReadSaved(located.Value!, (copy, cache) =>
        {
            var set = QueryTexts.Resolve(cache, projectPath, saved, named);
            if (!set.Succeeded) return CommandOutcome<TextsRead>.Refused(set.Refusal!);
            var words = GroupQueryCommand.ReadCorpus(cache, out _, set.Value!.Ids);
            Directory.CreateDirectory(made);
            var path = Path.Combine(made, "texts.tsv");
            File.WriteAllText(path, string.Concat(words.GroupBy(word => word.Form, StringComparer.Ordinal).OrderBy(word => word.Key, StringComparer.Ordinal)
                .Select(word => word.Key + "\t" + word.Sum(item => item.Tokens).ToString(CultureInfo.InvariantCulture) + "\n")), new UTF8Encoding(false));
            return CommandOutcome<TextsRead>.Success(new TextsRead(path, set.Value));
        }));
    }

    private static CommandOutcome<JsonObject> Refuse(string message, string argument, IReadOnlyList<string> allowed, string next) =>
        SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, message, argument, allowed, next);
}
