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
using SIL.Motif.Host.HandAnalysis;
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

    /// <summary>Reads the phoneme-inventory vowel/consonant classes of the project in its default vernacular writing system; a test replaces it.</summary>
    internal Func<string, SegmentClasses> SegmentClasses { get; init; } = ReadSegmentClasses;

    private static IReadOnlyList<string> ReadGraphemes(string project) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<IReadOnlyList<string>>.Success([]), (database, located) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(located));
            if (baseline is null || !File.Exists(baseline.FwDataPath)) return CommandOutcome<IReadOnlyList<string>>.Success([]);
            using var reader = BaselineReadScope.Open(baseline.FwDataPath);
            return CommandOutcome<IReadOnlyList<string>>.Success(FormSegmentation.Graphemes(reader.Cache));
        }).Value ?? [];

    private static SegmentClasses ReadSegmentClasses(string project) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<SegmentClasses>.Success(SIL.Motif.Contract.Query.SegmentClasses.Empty), (database, located) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(located));
            if (baseline is null || !File.Exists(baseline.FwDataPath)) return CommandOutcome<SegmentClasses>.Success(SIL.Motif.Contract.Query.SegmentClasses.Empty);
            using var reader = BaselineReadScope.Open(baseline.FwDataPath);
            return CommandOutcome<SegmentClasses>.Success(FormSegmentation.Classes(reader.Cache));
        }).Value ?? SIL.Motif.Contract.Query.SegmentClasses.Empty;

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

    private static CommandOutcome<IReadOnlyDictionary<string, string>> ReadDispositions(string project)
    {
        var located = ProjectStoreCommand.Locate(project);
        var baseline = ProjectStoreCommand.ReadExisting(project, CommandOutcome<BaselineRecord?>.Success(null),
            (database, loc) => CommandOutcome<BaselineRecord?>.Success(
                new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(loc)))).Value;
        var liveTicks = File.Exists(located.FullFwDataPath) ? File.GetLastWriteTimeUtc(located.FullFwDataPath).Ticks : 0L;
        var dispositions = ProjectReadCache.ReadCurrent(located, baseline, liveTicks,
            (cache, _) => ProjectDispositions.Read(cache));
        return CommandOutcome<IReadOnlyDictionary<string, string>>.Success(
            dispositions.ToDictionary(pair => pair.Key, pair => pair.Value.Category, StringComparer.Ordinal));
    }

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
            using var reader = BaselineReadScope.Open(baseline.FwDataPath);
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
            ? [.. analysis.OccurrencesInTexts.Where(SIL.Motif.Host.Texts.CountedTexts.Counts)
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
        Func<CorpusFormsRequest, CommandOutcome<CorpusFormsResponse>>? engine = null, WordsStore? store = null,
        Action<string>? notice = null)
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
            if (request.At.StartsWith("retire:", StringComparison.Ordinal))
                return Refuse($"+{WordsAnswer.ParsePreset} cannot read post-retirement parses because --at retire: only estimates from the Baseline parse index without modifying the grammar. " +
                    "Use --select form,outcome,readings-via,readings-other,alternative with --at retire:, or stage the deletions in a Draft and run motif check <draft> --words <words>.",
                    "at", ["baseline", "<proposalId>", "trial:<jobId>", "file:<fwdata>"],
                    next + " --project <fwdata> --at " + request.At + " --select form,outcome,readings-via,readings-other,alternative");
            if (request.At.StartsWith("draft:", StringComparison.Ordinal))
                return Refuse($"+{WordsAnswer.ParsePreset} cannot read post-Draft parses because --at draft: is a structural what-if without modifying the grammar. " +
                    "Use --at <proposalId> (with the open Draft's Proposal id) to parse with the Draft applied and read post-Draft readings, " +
                    "use --select form,outcome,operations with --at draft:, or run motif check <draft> --words <words>.",
                    "at", ["baseline", "<proposalId>", "trial:<jobId>", "file:<fwdata>"],
                    next + " --project <fwdata> --at <proposalId> --select form,+" + WordsAnswer.ParsePreset);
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
        var wantsDictionaryMeaning = new[] { request.Where, plainSelect, request.Group, request.Having }.Any(text => WordsAnswer.Names(text, CorpusFormsQuery.DictionaryMeaningColumn));
        if (request.Dictionary is not null && (request.At?.StartsWith("draft:", StringComparison.Ordinal) == true || request.At?.StartsWith("retire:", StringComparison.Ordinal) == true))
            return Refuse("--dictionary does not apply with --at draft: or --at retire: (those what-if modes replace rows with whatIf/whatIfDraft).", "dictionary", [], next + " --at baseline --no-parse --dictionary headwords.tsv");
        if (wantsDictionaryMeaning && request.Dictionary is null)
            return Refuse("dictionary-meaning reads meanings from --dictionary <file>; pass --dictionary <file> to use it.", "dictionary", [], next + " --dictionary headwords.tsv --select form,tokens,dictionary-meaning");
        var wantsWholeEntry = new[] { request.Where, plainSelect, request.Group, request.Having }.Any(text => WordsAnswer.Names(text, CorpusFormsQuery.WholeEntryColumn));
        if (wantsWholeEntry && string.IsNullOrWhiteSpace(request.ProjectPath) && !(request.At?.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase) == true))
            return Refuse("whole-entry reads the queried state's lexicon: give --project <fwdata> or a .fwdata --at.", "project", [], next + " --project <fwdata> --where 'whole-entry is false'");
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
        SIL.Motif.Host.Texts.ScriptWordIndex? scriptWords = null;
        SIL.Motif.Host.Texts.ScriptWordIndex ScriptWords() => scriptWords ??= ScriptSpellingLookup.ReadIndex(request.ProjectPath);
        DeclaredReadingChanges? declaredChanges = null;
        if (request.ExpectLoss is not null || request.ExpectChanged is not null || request.ExpectGoldDoubled is not null)
        {
            var expectNext = next + " --project <fwdata> --at <proposalId> --vs baseline --expect-loss losses.txt";
            var expectFlag = request.ExpectLoss is not null ? "expect-loss" : request.ExpectChanged is not null ? "expect-changed" : "expect-gold-doubled";
            if (request.Vs?.StartsWith("approved:", StringComparison.Ordinal) == true)
                return Refuse("An approved: comparison lists words, not changes; judge a change from baseline, a Proposal id, trial:<jobId>, file:<fwdata> or export:<file>.", expectFlag, [], expectNext);
            if (group.Count > 0)
                return Refuse("The expectations judge words; drop --group, or read the groups without them.", expectFlag, [], expectNext);
            var (declared, problem, refusal) = DeclaredReadingChanges.Read(request.ExpectLoss, request.ExpectChanged, request.ExpectGoldDoubled, request.ProjectPath);
            if (refusal is not null) return CommandOutcome<JsonObject>.Refused(refusal);
            if (declared is null) return Refuse(problem!, expectFlag, [], expectNext);
            var resolvedDeclared = declared.ResolveWith(ScriptWords());
            if (!resolvedDeclared.Succeeded) return CommandOutcome<JsonObject>.Refused(resolvedDeclared.Refusal!);
            declaredChanges = resolvedDeclared.Value!;
        }
        if (!string.IsNullOrWhiteSpace(request.Where) && !string.IsNullOrWhiteSpace(request.ProjectPath))
        {
            var resolvedWhere = ScriptSpellingLookup.ResolveWhereWords(ScriptWords(), request.Where, "form", keepNamed: true);
            if (!resolvedWhere.Succeeded) return CommandOutcome<JsonObject>.Refused(resolvedWhere.Refusal!);
            if (resolvedWhere.Value != request.Where) request = request with { Where = resolvedWhere.Value };
        }
        // Reads share one Baseline load, released before a grammar is built or parsed to bound peak memory.
        using var baselineReads = BaselineReadScope.Begin();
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
                if (request.At is not (null or QueryState.BaselineText)) BaselineReadScope.ReleaseActiveCache();
                var read = store.Guides(request.ProjectPath!, request.At, cancellationToken);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                guides = read.Value!;
                if (GuideSubject.Unknown(guides.Index, request.Where, "guide") is { } noSection) return CommandOutcome<JsonObject>.Refused(noSection);
            }
            DictionaryFile? dictionary = null;
            if (request.Dictionary is not null)
            {
                try { dictionary = DictionaryFile.Read(request.Dictionary); }
                catch (QueryRefusalException refused) { return CommandOutcome<JsonObject>.Refused(refused.Refusal); }
            }
            var parseRead = request.At is not null && (withParse || wantsPattern || NamesParse(request));
            // The engine is asked once for as many rows as a page can hold, and Page cuts them to the read budget.
            var rowsWanted = limit ?? ResultPaging.MaxLimit;
            var forms = new CorpusFormsRequest(corpusPath, string.IsNullOrWhiteSpace(request.Where) ? null : WordsAnswer.EngineWhere(request.Where),
                FoldCase: request.FoldCase, Limit: all || group.Count > 0 ? int.MaxValue : Math.Max(1, rowsWanted + offset) + 1, ProjectPath: request.ProjectPath,
                GroupBy: group.Count == 0 ? null : string.Join(',', group.Select(WordsAnswer.EngineColumn)), Sum: "tokens", Sample: sample, Seed: seed,
                Twin: request.Twin is { Count: > 0 } ? request.Twin : null, NoWait: request.NoWait, At: request.At, Vs: request.Vs, NoParse: request.NoParse)
            {
                ApprovedVs = true, ExportVs = true, WithExport = output?.Format == WordsExportFormat.FormatName, GlossWritingSystems = glossWritingSystems, Signature = request.Signature, ReadParse = parseRead, WithParse = withParse, LazyRows = output is not null, Dispositions = dispositions, Guides = guides?.ByWord,
                PatternOf = wantsPattern ? readingsOf => [.. guides!.Patterns.Cover(readingsOf.Readings).Select(pattern => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pattern.Id).Value)] : null,
                WithCause = WordsAnswer.Names(plainSelect, ReadingColumns.Cause) || WordsAnswer.Names(plainSelect, ReadingColumns.CauseDetail),
                WithMorphSeq = WordsAnswer.Names(plainSelect, ReadingColumns.MorphSeq),
                WithAmbiguity = WordsAnswer.Names(plainSelect, ReadingColumns.Ambiguity) || WordsAnswer.Names(plainSelect, ReadingColumns.AmbiguityIds),
                WithBuilt = WordsAnswer.Names(plainSelect, ReadingColumns.Built),
                WithPartsGloss = WordsAnswer.Names(plainSelect, ReadingColumns.PartsGloss),
                WithWholeEntry = WordsAnswer.Names(plainSelect, CorpusFormsQuery.WholeEntryColumn),
                WithDictionaryMeaning = WordsAnswer.Names(plainSelect, CorpusFormsQuery.DictionaryMeaningColumn),
                DictionaryLookup = dictionary is null ? null : dictionary.Lookup,
                MaxWords = source.Value!.MaxWords(request.MaxWords),
                MaxWordsSeed = seed,
                LaterPage = !string.IsNullOrEmpty(request.Cursor),
                PageMark = ResultPaging.StampOf(request.Cursor),
                ExplicitWords = declaredChanges?.AllDeclaredKeys(),
                NamedList = label.StartsWith("file:", StringComparison.Ordinal),
            };
            if (request.At is not null || request.Vs is not null) BaselineReadScope.ReleaseActiveCache();
            var outcome = engine is null
                ? CorpusQueryCommand.Forms(forms, actor, JobRunnerLaunchOptions.ResolveParserPath(), cancellationToken, notice)
                : engine(forms);
            if (!outcome.Succeeded) return CommandOutcome<JsonObject>.Refused(outcome.Refusal!);
            if (output is not null)
                return Marked(WordsOutStream.Write(outcome.Value!, request, output, offset, label, needsTexts, examples, textSet, examplesHeader,
                    group, withParse, presets, chosenPresets, plainSelect, declaredChanges, store, actor, cancellationToken), outcome.Value!.PageMark);
            var response = ProjectionJson.ToNode(outcome.Value!)!.AsObject();
            if (withParse && response["rows"] is JsonArray engineRows && engineRows.Count == outcome.Value!.Rows.Count && outcome.Value.ParseInfo is { } parseInfo)
                for (var index = 0; index < engineRows.Count; index++)
                    engineRows[index]![WordsAnswer.ParsePreset] = outcome.Value.Rows[index].Parse is { } parse ? ParseJson.Of(parse, parseInfo.GlossWritingSystems) : null;
            if ((forms.WithCause || forms.WithMorphSeq || forms.WithAmbiguity || forms.WithBuilt || forms.WithPartsGloss || forms.WithWholeEntry || forms.WithDictionaryMeaning)
                && response["rows"] is JsonArray readingRows && readingRows.Count == outcome.Value!.Rows.Count)
                for (var index = 0; index < readingRows.Count; index++)
                {
                    var forRow = outcome.Value.Rows[index];
                    if (forRow.Cause is not null) readingRows[index]!["cause"] = forRow.Cause;
                    if (forRow.CauseDetail is not null) readingRows[index]!["causeDetail"] = forRow.CauseDetail;
                    if (forRow.Ambiguity is not null) readingRows[index]!["ambiguity"] = forRow.Ambiguity;
                    if (forRow.AmbiguityIds is not null) readingRows[index]!["ambiguityIds"] = JsonSerializer.SerializeToNode(forRow.AmbiguityIds);
                    if (forRow.MorphSeq is not null) readingRows[index]!["morphSeq"] = JsonSerializer.SerializeToNode(forRow.MorphSeq);
                    if (forRow.Built is not null) readingRows[index]!["built"] = forRow.Built;
                    if (forRow.PartsGloss is not null) readingRows[index]!["partsGloss"] = JsonSerializer.SerializeToNode(forRow.PartsGloss);
                    if (forRow.WholeEntry is not null) readingRows[index]!["wholeEntry"] = forRow.WholeEntry;
                    if (forRow.DictionaryMeaning is not null) readingRows[index]!["dictionaryMeaning"] = forRow.DictionaryMeaning;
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
            if (outcome.Value!.MaxWords is { } maxWordsInfo) header["maxWords"] = ProjectionJson.ToNode(maxWordsInfo);
            var selected = (presets || withParse) && string.IsNullOrWhiteSpace(plainSelect) ? string.Join(',', subject.DefaultSelect) : plainSelect;
            var reshaped = WordsAnswer.Reshape(response, group, header);
            if (group.Count == 0 && (WordsAnswer.Names(selected, "shape") || WordsAnswer.Names(selected, "syllables")))
            {
                var graphemes = string.IsNullOrWhiteSpace(request.ProjectPath) ? [] : store.Graphemes(request.ProjectPath);
                var classes = string.IsNullOrWhiteSpace(request.ProjectPath) ? SegmentClasses.Empty : store.SegmentClasses(request.ProjectPath);
                WordsAnswer.AddShape(reshaped, graphemes, classes);
                if (graphemes.Count == 0)
                    AddWarning(reshaped, FormSegmentation.CodePointWarning(["the words"]));
            }
            if (MissingAtWarning(request, selected, group, outcome.Value!) is { } missingAt)
                AddWarning(reshaped, missingAt);
            if (declaredChanges is not null) reshaped["expectations"] = declaredChanges.Judge(ChangedRows(reshaped), LostReadings(declaredChanges, outcome.Value!.Rows));
            var arranged = WordsAnswer.Arrange(reshaped, group, selected, request.Sort, request.Having, withParse);
            if (!arranged.Succeeded) return arranged;
            var answer = arranged.Value!;
            if (presets)
            {
                var joined = JoinAnalyses(answer, request.ProjectPath!, store, chosenPresets, offset, rowsWanted, paged: true);
                if (!joined.Succeeded) return joined;
            }
            return Marked(CommandOutcome<JsonObject>.Success(WordsAnswer.Page(answer, group.Count > 0, offset, limit)), outcome.Value!.PageMark);
        }
        finally
        {
            if (textsFolder is not null && Directory.Exists(textsFolder)) Directory.Delete(textsFolder, true);
        }
    }

    private static CommandOutcome<JsonObject> Marked(CommandOutcome<JsonObject> answered, string? mark)
    {
        if (answered.Succeeded) PageMark.Stamp(answered.Value!, mark);
        return answered;
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>>? LostReadings(DeclaredReadingChanges declared,
        IReadOnlyList<CorpusFormRow> rows)
    {
        // Reading every row again is only worth it for a file that names ids.
        if (!declared.NamesIds) return null;
        var selection = rows as CorpusFormSelection;
        var lost = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = selection is not null ? selection.RowWithoutParse(i) : rows[i];
            if (row.Vs?.LostIdentities is { } ids) lost[row.Form] = ids;
        }
        return lost;
    }

    // Every word of the whole read with its change kind, before --select, --sort and the page cut any of it.
    internal static IEnumerable<(string Form, long Tokens, string Kind)> ChangedRows(JsonObject answer) =>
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
    internal static CommandOutcome<JsonObject> JoinAnalyses(JsonObject answer, string project, WordsStore store, IReadOnlyList<string> wanted, int offset, int count, bool paged)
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

    /// <summary>Appends a warning line to <paramref name="answer"/> without overwriting earlier warnings.</summary>
    internal static void AddWarning(JsonObject answer, string warning)
    {
        if (answer["warnings"] is JsonArray existing) existing.Add(warning);
        else answer["warnings"] = new JsonArray(warning);
    }

    /// <summary>Warns when parse columns are requested without <c>--at</c> (skipping <c>parse.state</c> when the source list already carries it).</summary>
    internal static string? MissingAtWarning(SubjectQueryRequest request, string? selected, IReadOnlyList<string> group, CorpusFormsResponse response)
    {
        if (request.At is not null) return null;
        var sort = request.Sort is null ? null : string.Join(',', SubjectEngine.SplitList(request.Sort)
            .Select(item => item.Replace(":desc", "", StringComparison.Ordinal).Replace(":asc", "", StringComparison.Ordinal)));
        var text = string.Join(',', new[] { selected, sort }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var missing = new List<string>();
        if (WordsAnswer.Names(text, CorpusFormsQuery.ReadingsColumn))
            missing.Add(CorpusFormsQuery.ReadingsColumn);
        var wantsParseState = WordsAnswer.Names(text, CorpusFormsQuery.ParseStateColumn) || group.Contains(CorpusFormsQuery.ParseStateColumn);
        if (wantsParseState && !HasSourceParseState(response, group))
            missing.Add(CorpusFormsQuery.ParseStateColumn);
        foreach (var column in SubjectEngine.SplitList(text).Concat(group))
            if (TwinSet.NeedsParse(column) && !missing.Contains(column, StringComparer.Ordinal))
                missing.Add(column);
        if (missing.Count == 0) return null;
        var verb = missing.Count == 1 ? "needs" : "need";
        return $"{string.Join(", ", missing)} {verb} a grammar state: add --at baseline or --at <proposalId> (values are null without --at).";
    }

    private static bool HasSourceParseState(CorpusFormsResponse response, IReadOnlyList<string> group)
    {
        if (group.Count > 0)
        {
            var index = -1;
            for (var i = 0; i < group.Count; i++)
                if (group[i] == CorpusFormsQuery.ParseStateColumn) { index = i; break; }
            return index >= 0 && (response.Groups?.Groups.Any(item => item.Values[index] != CorpusFormsQuery.NoValue) ?? false);
        }
        return response.Rows is CorpusFormSelection selection
            ? selection.HasAnyParseState
            : response.Rows.Any(row => row.ParseState is not null);
    }

    // True when a parse column is selected or sorted on.
    private static bool NamesParse(SubjectQueryRequest request)
    {
        var sort = request.Sort is null ? null : string.Join(',', SubjectEngine.SplitList(request.Sort)
            .Select(item => item.Replace(":desc", "", StringComparison.Ordinal).Replace(":asc", "", StringComparison.Ordinal)));
        return new[] { request.Select, sort }.Any(text =>
            WordsAnswer.Names(text, CorpusFormsQuery.ParseStateColumn) || WordsAnswer.Names(text, CorpusFormsQuery.ReadingsColumn));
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
    internal sealed record WordSource(string? CorpusPath, string Label, bool Texts, IReadOnlyList<Guid>? TextIds = null, bool Examples = false)
    {
        /// <summary>The <c>max-words</c> the read runs under: the call's own, else <c>all</c> for a <c>file:</c> list the caller named, else the project's.</summary>
        public string? MaxWords(string? requested) =>
            requested ?? (Label.StartsWith("file:", StringComparison.Ordinal) ? SIL.Motif.Contract.Assess.MaxWordsLimit.All.ToArgument() : null);
    }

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
        var fwdata = located.Value!.FullFwDataPath;
        var baseline = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<BaselineRecord?>.Success(null), (database, project) =>
            CommandOutcome<BaselineRecord?>.Success(new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))));
        return ProjectStoreCommand.RunOperation(projectPath, () => ProjectReadCache.ReadCurrent(located.Value!,
            baseline.Succeeded ? baseline.Value : null, File.GetLastWriteTimeUtc(fwdata).Ticks, (cache, savedTicks) =>
        {
            var set = QueryTexts.Resolve(cache, projectPath, saved, named);
            if (!set.Succeeded) return CommandOutcome<TextsRead>.Refused(set.Refusal!);
            var words = CorpusWordReader.ReadCorpus(cache, out _, set.Value!.Ids);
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
