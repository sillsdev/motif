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
using SIL.Motif.Commands.Assess;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Corpus.Ledger;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The stored analyses of the words asked for, each as the compact rows the <c>analyses</c> preset shows, keyed by the word as the rows spell it.</summary>
/// <param name="ByForm">One array per word that has stored analyses.</param>
/// <param name="Note">Why nothing was read, such as no Baseline; null when the read was complete.</param>
internal sealed record WordsStoredAnalyses(IReadOnlyDictionary<string, JsonArray> ByForm, string? Note);

/// <summary>What the words subject reads from the project's stores; a test replaces it.</summary>
/// <param name="Dispositions">The category of every standing disposition of the project, keyed by <c>WordTypeKey.Of</c>.</param>
/// <param name="Analyses">The stored analyses of the given words in the project's current Baseline.</param>
internal sealed record WordsStore(
    Func<string, CommandOutcome<IReadOnlyDictionary<string, string>>> Dispositions,
    Func<string, IReadOnlyList<string>, CommandOutcome<WordsStoredAnalyses>> Analyses)
{
    internal const string NoBaseline = "The project has no Baseline; capture one to read its stored analyses.";

    /// <summary>The project's Motif store and current Baseline.</summary>
    internal static WordsStore Project { get; } = new(ReadDispositions, ReadAnalyses);

    private static CommandOutcome<IReadOnlyDictionary<string, string>> ReadDispositions(string project) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<IReadOnlyDictionary<string, string>>.Success(new Dictionary<string, string>()),
            (database, _) => CommandOutcome<IReadOnlyDictionary<string, string>>.Success(StoreDispositionReader.Read(new WordTypeDispositionRepository(database))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Category, StringComparer.Ordinal)));

    private static CommandOutcome<WordsStoredAnalyses> ReadAnalyses(string project, IReadOnlyList<string> forms) =>
        ProjectStoreCommand.ReadExisting(project, CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), NoBaseline)), (database, located) =>
        {
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(located));
            if (baseline is null) return CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), NoBaseline));
            if (!File.Exists(baseline.FwDataPath))
                return CommandOutcome<WordsStoredAnalyses>.Refused(new Refusal(RefusalCodes.WordsBaselineUnavailable, FailureReason.StoreInconsistent,
                    "The exact Baseline file is unavailable. Capture a new Baseline to read its analyses."));
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var decomposed = forms.ToDictionary(form => form, form => form.Normalize(NormalizationForm.FormD), StringComparer.Ordinal);
            var context = BaselineWordContext.Read(reader.Cache, SavedProjectNavigation.Read(located.FullFwDataPath, baseline.Token.ProjectIdentity),
                [.. decomposed.Values.Distinct(StringComparer.Ordinal)]);
            var byForm = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            foreach (var (form, key) in decomposed)
                if (context.Analyses.TryGetValue(key, out var readings) && readings.Count > 0) byForm[form] = Compact(readings);
            return CommandOutcome<WordsStoredAnalyses>.Success(new(byForm, null));
        });

    /// <summary>The compact form of stored readings: the opinion, the analysis id and each morph's form, gloss and category.</summary>
    internal static JsonArray Compact(IReadOnlyList<ParserReading> readings) => new([.. readings.Select(reading => (JsonNode)new JsonObject
    {
        ["opinion"] = reading.StoredAnalysisOpinion,
        ["id"] = reading.StoredAnalysisId,
        ["morphs"] = new JsonArray([.. reading.Morphs.Select(morph => (JsonNode)new JsonObject
        {
            ["form"] = morph.Form, ["gloss"] = morph.Gloss, ["category"] = morph.Category,
        })]),
    })]);
}

/// <summary>The <c>words</c> subject: one row per word type of a corpus, a word list or the project's Texts, read by the corpus forms engine.</summary>
internal static class WordsSubject
{
    private static readonly string[] Sources = ["corpus", "corpus:<paths>", "file:<words>", "texts"];

    /// <summary>Reads the subject; <paramref name="engine"/> replaces the corpus forms engine in a test.</summary>
    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectOut? output, CancellationToken cancellationToken,
        Func<CorpusFormsRequest, CommandOutcome<CorpusFormsResponse>>? engine = null, WordsStore? store = null)
    {
        store ??= WordsStore.Project;
        var subject = ReadSubjects.Words;
        var next = subject.Example;
        if (request.Limit is < 1 or > ResultPaging.MaxLimit)
            return Refuse($"--limit is a whole number from 1 to {ResultPaging.MaxLimit}; to read every row, write them with --out rows.tsv.", "limit", [], next + " --out words.txt --format words");
        if (!ResultPaging.TryOffset(request.Cursor, out var offset))
            return Refuse("--cursor must be the nextCursor a previous page returned.", "cursor", [], next);
        if (request.Examples != 0)
            return Refuse("words groups do not list examples; read the rows of a group with --where.", "examples", [], next + " --group parse.state");
        var group = SubjectEngine.SplitList(request.Group);
        if (group.Count > 2 || group.Distinct(StringComparer.Ordinal).Count() != group.Count ||
            group.FirstOrDefault(column => !CorpusFormsQuery.IsGroupColumn(WordsAnswer.EngineColumn(column))) is { } unknown)
            return Refuse(group.Count > 2 || group.Distinct(StringComparer.Ordinal).Count() != group.Count
                ? "--group names one or two different columns."
                : $"{group.First(column => !CorpusFormsQuery.IsGroupColumn(WordsAnswer.EngineColumn(column)))} is not a column words can group by.", "group",
                [.. subject.Columns.Where(column => CorpusFormsQuery.IsGroupColumn(WordsAnswer.EngineColumn(column.Name)) || column.Name is "initial:n" or "final:n").Select(column => column.Name)],
                next + " --group parse.state");
        var presets = SplitPresets(request.Select, out var plainSelect, out var badPreset);
        if (badPreset is not null)
            return Refuse($"{badPreset} is not a preset of words; the preset is +{WordsAnswer.AnalysesPreset}.", "select", ["+" + WordsAnswer.AnalysesPreset], next + " --select form,tokens,+" + WordsAnswer.AnalysesPreset);
        if (presets)
        {
            if (string.IsNullOrWhiteSpace(request.ProjectPath))
                return Refuse("+analyses reads the project's stored analyses: give --project <fwdata>.", "project", [], next + " --project <fwdata> --select +analyses");
            if (group.Count > 0)
                return Refuse("+analyses is a column of rows; drop --group, or read the groups without it.", "select", [], next + " --select form,tokens,+analyses");
            if (SubjectEngine.SplitList(plainSelect) is { Count: > 0 } chosen && !chosen.Contains("form"))
                return Refuse("+analyses joins each row to its stored analyses by form: add form to --select.", "select", [], next + " --select form,tokens,+analyses");
        }
        var wantsDisposition = new[] { request.Where, request.Select, request.Group, request.Sort, request.Having }.Any(text => WordsAnswer.Names(text, "disposition"));
        if (wantsDisposition && string.IsNullOrWhiteSpace(request.ProjectPath))
            return Refuse("disposition reads the project's standing word type dispositions: give --project <fwdata>.", "project", [], next + " --project <fwdata> --where 'disposition exists'");
        if (output is not null)
        {
            if (group.Count > 0) return Refuse("--out writes rows, never groups; drop --group, or read the groups without --out.", "out", [], next + " --out words.txt --format words");
            if (output.Format is not ("tsv" or "jsonl" or "words"))
                return Refuse($"--format is tsv, jsonl or words, not {output.Format}.", "format", ["tsv", "jsonl", "words"], next + " --out words.txt --format words");
            if (File.Exists(output.Path) && !output.Force)
                return Refuse($"{output.Path} exists; add --force to replace it.", "out", [], next + $" --out {output.Path} --force");
        }
        if (!string.IsNullOrWhiteSpace(request.Where) && WordsAnswer.EngineSpellings(request.Where) is { Count: > 0 } spelled)
            return Refuse($"--where names {string.Join(", ", spelled.Select(pair => pair.Old).Distinct())}; words spells it {string.Join(", ", spelled.Select(pair => pair.New).Distinct())}.", "where",
                [.. spelled.Select(pair => pair.New).Distinct()], next + " --where 'signatures ~ \"x\"'");
        if (!TrySample(request.Sample, out var sample, out var seed))
            return Refuse("--sample is n or n:seed, whole numbers; n is at least 1.", "sample", [], next + " --sample 20:7");
        var source = Source(request);
        if (!source.Succeeded) return CommandOutcome<JsonObject>.Refused(source.Refusal!);
        var (corpusPath, label, needsTexts) = source.Value!;
        var estimate = request.At?.StartsWith("retire:", StringComparison.Ordinal) == true || request.At?.StartsWith("draft:", StringComparison.Ordinal) == true;
        var all = output is not null || estimate || request.Vs?.StartsWith("approved:", StringComparison.Ordinal) == true ||
            !string.IsNullOrWhiteSpace(request.Sort) && group.Count == 0;
        // One row more than the page ends at, so the page knows another follows and names its cursor.
        var wanted = request.Limit + offset;
        string? textsFolder = null;
        try
        {
            if (needsTexts)
            {
                var read = ReadTexts(request.ProjectPath!, out textsFolder);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                corpusPath = read.Value!;
            }
            IReadOnlyDictionary<string, string>? dispositions = null;
            if (wantsDisposition)
            {
                var read = store.Dispositions(request.ProjectPath!);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                dispositions = read.Value!;
            }
            var forms = new CorpusFormsRequest(corpusPath, string.IsNullOrWhiteSpace(request.Where) ? null : WordsAnswer.EngineWhere(request.Where),
                FoldCase: request.FoldCase, Limit: all || group.Count > 0 ? int.MaxValue : Math.Max(1, wanted) + 1, ProjectPath: request.ProjectPath,
                GroupBy: group.Count == 0 ? null : string.Join(',', group.Select(WordsAnswer.EngineColumn)), Sum: "tokens", Sample: sample, Seed: seed,
                Twin: request.Twin is { Count: > 0 } ? request.Twin : null, NoWait: request.NoWait, At: request.At, Vs: request.Vs)
            { ApprovedVs = true, ReadParse = request.At is not null && NamesParse(request), Dispositions = dispositions };
            var outcome = engine is null
                ? CorpusQueryCommand.Forms(forms, JobRunnerLaunchOptions.ResolveParserPath(), cancellationToken, (Action<string>?)null)
                : engine(forms);
            if (!outcome.Succeeded) return CommandOutcome<JsonObject>.Refused(outcome.Refusal!);
            var response = ProjectionJson.ToNode(outcome.Value!)!.AsObject();
            if (needsTexts && response["corpus"] is JsonObject corpus) corpus["source"] = "texts";
            var header = new JsonObject { ["subject"] = subject.Name, ["in"] = label };
            if (request.At is not null) header["at"] = request.At;
            if (request.Vs is not null) header["vs"] = request.Vs;
            var selected = presets && string.IsNullOrWhiteSpace(plainSelect) ? "form,tokens" : plainSelect;
            var arranged = WordsAnswer.Arrange(WordsAnswer.Reshape(response, group, header), group, selected, request.Sort, request.Having);
            if (!arranged.Succeeded) return arranged;
            var answer = arranged.Value!;
            if (presets)
            {
                var joined = JoinAnalyses(answer, request.ProjectPath!, store, output is null ? offset : 0, output is null ? request.Limit : int.MaxValue);
                if (!joined.Succeeded) return joined;
            }
            return output is null ? CommandOutcome<JsonObject>.Success(WordsAnswer.Page(answer, group.Count > 0, offset, request.Limit)) : WriteOut(answer, request, output);
        }
        finally
        {
            if (textsFolder is not null && Directory.Exists(textsFolder)) Directory.Delete(textsFolder, true);
        }
    }

    // True when --select names +analyses; plain is the rest of --select; bad is a + token that is no preset.
    private static bool SplitPresets(string? select, out string? plain, out string? bad)
    {
        bad = null;
        var tokens = SubjectEngine.SplitList(select);
        var presets = tokens.Where(token => token.StartsWith('+')).ToList();
        bad = presets.FirstOrDefault(token => token != "+" + WordsAnswer.AnalysesPreset);
        plain = tokens.Count == 0 ? null : string.Join(',', tokens.Where(token => !token.StartsWith('+')));
        return presets.Count > 0;
    }

    // Adds stored analyses to the rows of the page only.
    private static CommandOutcome<JsonObject> JoinAnalyses(JsonObject answer, string project, WordsStore store, int offset, int count)
    {
        var rows = ((JsonArray)answer["rows"]!).Skip(offset).Take(count).Select(row => row!.AsObject()).ToList();
        var forms = rows.Select(row => row["form"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToList();
        var read = forms.Count == 0 ? CommandOutcome<WordsStoredAnalyses>.Success(new(new Dictionary<string, JsonArray>(), null)) : store.Analyses(project, forms);
        if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
        foreach (var row in rows)
            row[WordsAnswer.AnalysesPreset] = read.Value!.ByForm.TryGetValue(row["form"]!.GetValue<string>(), out var found) ? found.DeepClone() : read.Value.Note is null ? new JsonArray() : null;
        if (read.Value!.Note is { } note) answer["analysesNote"] = note;
        return CommandOutcome<JsonObject>.Success(answer);
    }

    // True when a parse column is selected or sorted on.
    private static bool NamesParse(SubjectQueryRequest request) =>
        new[] { request.Select, request.Sort }.Any(text => !string.IsNullOrWhiteSpace(text) &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![\w.-])(parse\.state|readings|signatures)(?![\w-])", System.Text.RegularExpressions.RegexOptions.CultureInvariant));

    // The rows written one line each in the requested format, then the answer without them and with the receipt.
    private static CommandOutcome<JsonObject> WriteOut(JsonObject answer, SubjectQueryRequest request, SubjectOut output)
    {
        var rows = ((JsonArray)answer["rows"]!).Select(row => row!.AsObject()).ToList();
        var columns = rows.Count > 0 ? rows[0].Select(pair => pair.Key).ToList()
            : [.. (SubjectEngine.SplitList(request.Select) is { Count: > 0 } chosen ? chosen.Select(SubjectNaming.CamelCase) : ["form", "tokens"])];
        var text = new StringBuilder();
        if (output.Format == "tsv") text.Append(string.Join('\t', columns)).Append('\n');
        foreach (var row in rows)
        {
            if (output.Format == "jsonl") text.Append(SubjectRunner.RawJson(row)).Append('\n');
            else text.Append(string.Join('\t', columns.Select(column => SubjectRunner.Cell(row[column], output.Format == "words" ? ',' : ';')))).Append('\n');
        }
        var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
        if (!SubjectFiles.TryWrite(output.Path, bytes, out var error)) return Refuse(error, "out", [], ReadSubjects.Words.Example);
        answer.Remove("rows");
        answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, rows.Count, bytes);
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

    private sealed record WordSource(string? CorpusPath, string Label, bool Texts);

    private static CommandOutcome<WordSource> Source(SubjectQueryRequest request)
    {
        var next = ReadSubjects.Words.Example;
        var given = request.In?.Trim();
        var project = request.ProjectPath;
        if (string.IsNullOrEmpty(given))
        {
            if (string.IsNullOrWhiteSpace(project))
                return Fail("words reads a source: give --in corpus:<paths>, file:<words> or texts.", "in", next);
            given = ProjectSources.Declares(project) ? "corpus" : "texts";
        }
        if (given == "texts")
            return string.IsNullOrWhiteSpace(project)
                ? Fail("--in texts reads the project's Texts: give --project <fwdata>.", "project", next)
                : CommandOutcome<WordSource>.Success(new WordSource(null, given, true));
        if (given == "corpus") return CommandOutcome<WordSource>.Success(new WordSource(null, given, false));
        if (given.StartsWith("corpus:", StringComparison.Ordinal) && given.Length > 7) return CommandOutcome<WordSource>.Success(new WordSource(given[7..], given, false));
        if (given.StartsWith("file:", StringComparison.Ordinal) && given.Length > 5) return CommandOutcome<WordSource>.Success(new WordSource(given[5..], given, false));
        return Fail($"--in names a word source ({string.Join(", ", Sources)}); '{given}' is none of them.", "in", next);

        static CommandOutcome<WordSource> Fail(string message, string argument, string next) =>
            CommandOutcome<WordSource>.Refused(SubjectEngine.RefusalFor(ReadSubjects.Words, message, argument, Sources, next));
    }

    // The word types of the project's Texts with their token counts, as a word list the engine reads.
    private static CommandOutcome<string> ReadTexts(string projectPath, out string folder)
    {
        folder = Path.Combine(Path.GetTempPath(), "motif-words-" + Guid.NewGuid().ToString("N"));
        var located = ProjectStoreCommand.LocateProject(projectPath);
        if (!located.Succeeded) return CommandOutcome<string>.Refused(located.Refusal!);
        var made = folder;
        return ProjectStoreCommand.RunOperation(projectPath, () => ProjectReadCache.ReadSaved(located.Value!, (copy, cache) =>
        {
            var words = GroupQueryCommand.ReadCorpus(cache, out _);
            Directory.CreateDirectory(made);
            var path = Path.Combine(made, "texts.tsv");
            File.WriteAllText(path, string.Concat(words.GroupBy(word => word.Form, StringComparer.Ordinal).OrderBy(word => word.Key, StringComparer.Ordinal)
                .Select(word => word.Key + "\t" + word.Sum(item => item.Tokens).ToString(CultureInfo.InvariantCulture) + "\n")), new UTF8Encoding(false));
            return CommandOutcome<string>.Success(path);
        }));
    }

    private static CommandOutcome<JsonObject> Refuse(string message, string argument, IReadOnlyList<string> allowed, string next) =>
        SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, message, argument, allowed, next);
}
