using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>
/// <c>query words --pair suffix|prefix</c>: the pairs of source words that differ only by an affix,
/// a base and base+X (or X+base). It reads the word source only (no grammar, no parse), and
/// answers per X (<c>--group x</c>) or per base (<c>--group base</c>).
/// </summary>
internal static class WordsPairs
{
    internal static readonly string[] PairFlags = ["pair", "x", "with", "max-x", "segments", "split-hyphens"];

    /// <summary>
    /// Reads the pairs of the words' source and pages the groups; <paramref name="offset"/> and <paramref
    /// name="limit"/> are the page.
    /// </summary>
    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectOut? output, int offset, int? limit, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var next = "motif query words --in file:<words.tsv> --pair suffix --examples 5";
        var differ = request.Pair?.Trim().ToLowerInvariant() switch { "suffix" => PairsDiffer.Suffix, "prefix" => PairsDiffer.Prefix, _ => (PairsDiffer?)null };
        if (differ is null) return Refuse("--pair is suffix or prefix.", "pair", ["suffix", "prefix"], next);
        foreach (var (argument, given) in new (string, bool)[]
        {
            ("at", request.At is not null), ("vs", request.Vs is not null), ("twin", request.Twin is { Count: > 0 }), ("sample", request.Sample is not null),
            ("no-wait", request.NoWait), ("no-parse", request.NoParse), ("dictionary", request.Dictionary is not null), ("where", !string.IsNullOrWhiteSpace(request.Where)), ("select", !string.IsNullOrWhiteSpace(request.Select)),
            ("sort", !string.IsNullOrWhiteSpace(request.Sort)), ("having", !string.IsNullOrWhiteSpace(request.Having)),
        })
            if (given)
                return Refuse($"--pair reads the pairs of a word source with no grammar: --{argument} does not apply; narrow the differing part with --x and --with.", argument, [], next);
        var group = SubjectEngine.SplitList(request.Group);
        if (group.Count > 1 || group.Count == 1 && group[0] is not ("x" or "base"))
            return Refuse("with --pair, --group is x (per differing part, the default) or base (per base).", "group", ["x", "base"], next + " --group base");
        var perBase = group.Count == 1 && group[0] == "base";
        if (request.Examples is < 0 or > 100) return Refuse("--examples is 0 to 100.", "examples", [], next);
        if (request.MaxX is < 1 or > PairsOptions.XLengthLimit) return Refuse($"--max-x is 1 to {PairsOptions.XLengthLimit}.", "max-x", [], next + " --max-x 3");
        if (output is not null && output.Format is not ("tsv" or "jsonl"))
            return Refuse($"With --pair, --format is tsv or jsonl, not {output.Format}.", "format", ["tsv", "jsonl"], next + " --out pairs.tsv");
        if (output is not null && File.Exists(output.Path) && !output.Force)
            return Refuse($"{output.Path} exists; add --force to replace it.", "out", [], next + $" --out {output.Path} --force");
        if (output is not null && SubjectFiles.Guard(output.Path, output.Force, request.ProjectPath, actor) is { } confined) return CommandOutcome<JsonObject>.Refused(confined);
        if (request.SplitHyphens && !string.IsNullOrWhiteSpace(request.ProjectPath))
            return Refuse("--split-hyphens does not apply with --project: the words are split as FieldWorks splits them, where a hyphen joins only when the writing system's Valid Characters declare it.",
                "split-hyphens", [], next);
        var source = WordsSubject.Source(request);
        if (!source.Succeeded) return CommandOutcome<JsonObject>.Refused(source.Refusal!);
        var (corpusPath, label, needsTexts, textIds, examples) = source.Value!;
        string? textsFolder = null;
        try
        {
            if (needsTexts)
            {
                var read = WordsSubject.ReadProjectWords(request.ProjectPath!, textIds, examples, out textsFolder);
                if (!read.Succeeded) return CommandOutcome<JsonObject>.Refused(read.Refusal!);
                corpusPath = read.Value!.Path;
            }
            var resolved = ProjectSources.Resolve(corpusPath, request.ProjectPath, "--in");
            if (!resolved.Succeeded) return CommandOutcome<JsonObject>.Refused(resolved.Refusal!);
            CorpusWordList corpus;
            IReadOnlyList<CorpusSourceInfo> counted;
            try
            {
                var segments = request.Segments is { Length: > 0 } path ? CorpusSegments.Load(path) : CorpusSegments.None;
                corpus = CorpusWordList.LoadMany(CorpusWordList.SplitSources(resolved.Value!.Path),
                    FieldWorksWordSplitter.For(request.ProjectPath, new CorpusOptions(request.FoldCase, segments, request.SplitHyphens)), out counted);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
            {
                return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument, exception.Message));
            }
            var with = SubjectEngine.SplitList(request.With);
            PairsResult result;
            try { result = PairsAnalysis.Run(corpus, new PairsOptions(differ.Value, request.X, with, request.MaxX ?? 4, request.Examples)); }
            catch (QueryRefusalException refused) { return CommandOutcome<JsonObject>.Refused(refused.Refusal); }
            catch (ArgumentException exception) { return Refuse(exception.Message, "pair", [], next); }
            var summary = new CorpusSummary(resolved.Value!.Path, corpus.TypeCount, corpus.TokenCount, corpus.SegmentationLabel, request.FoldCase, Origin: resolved.Value.Origin,
                Splitting: corpus.Options.Splitter is null && counted.Any(one => one.Kind == "texts") ? CorpusWordList.ApproximateSplitting
                    : corpus.Warnings.Count > 0 ? string.Join(" ", corpus.Warnings) : null,
                WritingSystemSource: corpus.WritingSystemSource);
            var groups = perBase ? BaseGroups(result) : XGroups(result);
            var answer = new JsonObject
            {
                ["subject"] = ReadSubjects.Words.Name,
                ["in"] = label,
                ["pair"] = new JsonObject
                {
                    ["differ"] = differ == PairsDiffer.Suffix ? "suffix" : "prefix", ["group"] = perBase ? "base" : "x", ["x"] = result.XPattern,
                    ["with"] = new JsonArray([.. result.Having.Select(item => (JsonNode)item)]), ["maxX"] = result.MaxXLength, ["pairs"] = result.PairCount,
                },
                ["corpus"] = ProjectionJson.ToNode(summary),
                ["total"] = groups.Count,
                ["groups"] = new JsonArray([.. groups]),
            };
            if (corpus.Warnings.Count > 0)
                foreach (var warning in corpus.Warnings) WordsRowPipeline.AddWarning(answer, warning);
            else if (summary.Splitting is { } splitting)
                WordsRowPipeline.AddWarning(answer, splitting);
            return output is null ? Paged(answer, groups, offset, limit, next) : WriteOut(answer, groups, output, offset, next, request.ProjectPath, actor);
        }
        finally
        {
            if (textsFolder is not null && Directory.Exists(textsFolder)) Directory.Delete(textsFolder, true);
        }
    }

    // A page that does not fit the read budget is refused, never cut: a caller reads the rows it asked for.
    private static CommandOutcome<JsonObject> Paged(JsonObject answer, List<JsonNode> groups, int offset, int? limit, string next)
    {
        if (limit is null) return CommandOutcome<JsonObject>.Success(WordsAnswer.Page(answer, true, offset, null));
        var window = groups.Skip(offset).Take(limit.Value).Select(item => item.DeepClone()).ToList();
        var header = (JsonObject)answer.DeepClone();
        header.Remove("groups");
        if (SIL.Motif.Contract.Query.Subjects.ReadBudget.FitEmitted(header, "groups", [.. window], offset, offset + window.Count) >= window.Count) return CommandOutcome<JsonObject>.Success(WordsAnswer.Page(answer, true, offset, limit));
        var bytes = System.Text.Encoding.UTF8.GetByteCount(header.ToJsonString()) +
            window.Sum(item => System.Text.Encoding.UTF8.GetByteCount(item.ToJsonString()) + 1);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bytes"] = bytes.ToString(CultureInfo.InvariantCulture),
            ["budgetBytes"] = SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes.ToString(CultureInfo.InvariantCulture),
            ["groups"] = window.Count.ToString(CultureInfo.InvariantCulture),
            ["next"] = next + " --limit 5",
        };
        return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.WordsPairsOverBudget, FailureReason.Refused,
            $"The {window.Count} groups of this page take {bytes} bytes, over the {facts["budgetBytes"]}-byte reply budget. " +
            "Lower --limit, drop --examples, or write every group with --out <file>.", facts));
    }

    // Per X: the bases that take it, the tokens of the derived forms and of the bases, and the example pairs.
    private static List<JsonNode> XGroups(PairsResult result) =>
    [
        .. result.Xs.Select(row =>
        {
            var item = new JsonObject { ["x"] = row.X, ["count"] = row.Bases, ["tokens"] = row.Tokens, ["baseTokens"] = row.BaseTokens };
            if (row.Examples.Count > 0)
                item["examples"] = new JsonArray([.. row.Examples.Select(example => (JsonNode)new JsonObject
                {
                    ["base"] = example.Base, ["derived"] = example.Derived, ["baseTokens"] = example.BaseTokens, ["derivedTokens"] = example.DerivedTokens,
                })]);
            return (JsonNode)item;
        }),
    ];

    // Per base: the Xs it takes (count) and its own tokens.
    private static List<JsonNode> BaseGroups(PairsResult result) =>
    [
        .. result.Bases.Select(row => (JsonNode)new JsonObject
        {
            ["base"] = row.Base, ["count"] = row.Xs.Count, ["tokens"] = row.Tokens, ["xs"] = new JsonArray([.. row.Xs.Select(x => (JsonNode)x)]),
        }),
    ];

    private static CommandOutcome<JsonObject> WriteOut(JsonObject answer, List<JsonNode> groups, SubjectOut output, int offset, string next, string? project, Actor actor)
    {
        var rows = groups.Skip(offset).Take(output.Limit ?? int.MaxValue).Select(item => item.AsObject()).ToList();
        var text = new StringBuilder();
        if (output.Format == "tsv" && rows.Count > 0) text.Append(string.Join('\t', rows[0].Select(pair => pair.Key))).Append('\n');
        foreach (var row in rows)
            text.Append(output.Format == "jsonl" ? SubjectRunner.RawJson(row) : string.Join('\t', row.Select(pair => SubjectRunner.Cell(pair.Value)))).Append('\n');
        var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
        if (!SubjectFiles.TryWrite(output.Path, output.Force, project, actor, bytes, out var error)) return Refuse(error, "out", [], next);
        answer.Remove("groups");
        answer["out"] = SubjectFiles.Receipt(output.Path, output.Format, rows.Count, bytes);
        if (offset + rows.Count < groups.Count) answer["nextCursor"] = ResultPaging.Cursor(offset + rows.Count);
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static CommandOutcome<JsonObject> Refuse(string message, string argument, IReadOnlyList<string> allowed, string next) =>
        SubjectEngine.Refuse<JsonObject>(ReadSubjects.Words, message, argument, allowed, next);
}
