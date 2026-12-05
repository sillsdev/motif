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
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The <c>words</c> subject: one row per word type of a corpus, a word list or the project's Texts, read by the corpus forms engine.</summary>
internal static class WordsSubject
{
    private static readonly string[] Sources = ["corpus", "corpus:<paths>", "file:<words>", "texts"];

    /// <summary>Reads the subject; <paramref name="engine"/> replaces the corpus forms engine in a test.</summary>
    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectOut? output, CancellationToken cancellationToken,
        Func<CorpusFormsRequest, CommandOutcome<CorpusFormsResponse>>? engine = null)
    {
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
            var forms = new CorpusFormsRequest(corpusPath, string.IsNullOrWhiteSpace(request.Where) ? null : WordsAnswer.EngineWhere(request.Where),
                FoldCase: request.FoldCase, Limit: all || group.Count > 0 ? int.MaxValue : Math.Max(1, wanted) + 1, ProjectPath: request.ProjectPath,
                GroupBy: group.Count == 0 ? null : string.Join(',', group.Select(WordsAnswer.EngineColumn)), Sum: "tokens", Sample: sample, Seed: seed,
                Twin: request.Twin is { Count: > 0 } ? request.Twin : null, NoWait: request.NoWait, At: request.At, Vs: request.Vs)
            { ApprovedVs = true, ReadParse = request.At is not null && NamesParse(request) };
            var outcome = engine is null
                ? CorpusQueryCommand.Forms(forms, JobRunnerLaunchOptions.ResolveParserPath(), cancellationToken, (Action<string>?)null)
                : engine(forms);
            if (!outcome.Succeeded) return CommandOutcome<JsonObject>.Refused(outcome.Refusal!);
            var response = ProjectionJson.ToNode(outcome.Value!)!.AsObject();
            if (needsTexts && response["corpus"] is JsonObject corpus) corpus["source"] = "texts";
            var header = new JsonObject { ["subject"] = subject.Name, ["in"] = label };
            if (request.At is not null) header["at"] = request.At;
            if (request.Vs is not null) header["vs"] = request.Vs;
            var arranged = WordsAnswer.Arrange(WordsAnswer.Reshape(response, group, header), group, request.Select, request.Sort, request.Having);
            if (!arranged.Succeeded) return arranged;
            var answer = arranged.Value!;
            return output is null ? CommandOutcome<JsonObject>.Success(WordsAnswer.Page(answer, group.Count > 0, offset, request.Limit)) : WriteOut(answer, request, output);
        }
        finally
        {
            if (textsFolder is not null && Directory.Exists(textsFolder)) Directory.Delete(textsFolder, true);
        }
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
