using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The words subject answers every corpus forms case the goldens recorded, once each golden path is mapped to its new key. The map is
/// <see cref="Map"/>: it only renames keys, moves blocks and drops the keys it lists; a value is never changed.
/// </summary>
public sealed class WordsParityTests
{
    private static byte[] Golden(string name)
    {
        using var stream = typeof(WordsParityTests).Assembly.GetManifestResourceStream("CorpusParity." + name) ?? throw new FileNotFoundException(name);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private sealed record Case(Func<CorpusParityFixture, SubjectQueryRequest> Request, string[]? Columns = null, string? OutGolden = null);

    private static SubjectQueryRequest Words(CorpusParityFixture f, string? at = null, string? where = null, string? group = null, string? select = null,
        string? vs = null, int limit = 20, string? out_ = null, string? format = null, bool force = false, string? sample = null, string[]? twin = null) =>
        new(null, "words", at, where, select, group, null, 0, null, limit, null, out_, format, force, false, "corpus:" + f.Corpus(), vs, twin, false, sample);

    private static string Now(CorpusParityFixture f) => "file:" + f.Grammar("now");

    private static string Base(CorpusParityFixture f) => "file:" + f.Grammar("base");

    private static readonly Dictionary<string, Case> Cases = new(StringComparer.Ordinal)
    {
        ["rows-corpus"] = new(f => Words(f, where: "tokens > 5")),
        ["rows-grammar"] = new(f => Words(f, Now(f), "readings > 0")),
        ["write-words"] = new(f => Words(f, where: "tokens > 5", out_: Path.Combine(f.Folder, "words.out"), format: "words", select: "form", force: true), OutGolden: "write-words.words.out"),
        ["write-words-counts"] = new(f => Words(f, Now(f), "tokens > 5", out_: Path.Combine(f.Folder, "counts.out"), format: "words", select: "form,tokens"), OutGolden: "write-words-counts.counts.out"),
        ["sample"] = new(f => Words(f, where: "tokens > 2", sample: "4:7", out_: Path.Combine(f.Folder, "sample.out"), format: "words", select: "form,tokens"), OutGolden: "sample.sample.out"),
        ["vs-write-words"] = new(f => Words(f, Now(f), "change.kind is \"gained\" or change.kind is \"lost\"", vs: Base(f), out_: Path.Combine(f.Folder, "vs.out"), format: "words",
            select: "form,tokens", force: true), OutGolden: "vs-write-words.vs.out"),
        ["vs-rows"] = new(f => Words(f, Now(f), "change.kind not \"same\"", vs: Base(f))),
        ["vs-group-change"] = new(f => Words(f, Now(f), group: "change.kind", vs: Base(f)), ["changeKind"]),
        ["vs-group-readings"] = new(f => Words(f, Now(f), group: "readings", vs: Base(f)), ["readings"]),
        ["group-readings"] = new(f => Words(f, Now(f), group: "readings"), ["readings"]),
        ["group-parse-state"] = new(f => Words(f, Now(f), group: "parse.state"), ["parseState"]),
        ["group-readings-morph"] = new(f => Words(f, Now(f), "morph(msa:" + CorpusParityFixture.Sm + ")", group: "readings"), ["readings"]),
        ["group-readings-seq"] = new(f => Words(f, Now(f), "seq(msa:" + CorpusParityFixture.Root + ", msa:" + CorpusParityFixture.Sm + ", adjacent=true)", group: "readings"), ["readings"]),
        ["group-two"] = new(f => Words(f, Now(f), group: "parse.state,readings"), ["parseState", "readings"]),
        ["twin"] = new(f => Words(f, Now(f), CorpusParityFixture.Suffix, twin: ["$1il"])),
        ["what-if-retire"] = new(f => Words(f, "retire:" + CorpusParityFixture.Sm)),
        ["what-if-draft"] = new(f => Words(f, "draft:" + CorpusParityFixture.DraftName, out_: Path.Combine(f.Folder, "draft.out"), format: "words",
            select: "outcome,form,tokens,operations", force: true), OutGolden: "what-if-draft.draft.out"),
        ["approved"] = new(f => Words(f, Now(f), vs: "approved:" + f.Approved())),
    };

    public static TheoryData<string> Names() => new([.. Cases.Keys]);

    // A state that needs the project is rewritten to the file-based request the engine takes.
    private static Func<CorpusFormsRequest, SIL.Motif.Contract.Commands.CommandOutcome<CorpusFormsResponse>> Engine(CorpusParityFixture f) => request =>
    {
        if (request.At?.StartsWith("retire:", StringComparison.Ordinal) == true)
            return f.Forms(request with { At = null, GrammarPath = f.Grammar("now"), WhatIfRetire = [request.At[7..]], ProjectPath = "p.fwdata" });
        if (request.At?.StartsWith("draft:", StringComparison.Ordinal) == true)
            return f.Forms(request with { At = null, GrammarPath = f.Grammar("now"), WhatIfDraft = request.At[6..], ProjectPath = "p.fwdata" });
        if (request.Vs?.StartsWith("approved:", StringComparison.Ordinal) == true)
            return f.Forms(request with { At = null, Vs = null, GrammarPath = QueryState.FilePathOf(request.At), Approved = request.Vs[9..], ProjectPath = "p.fwdata" });
        return f.Forms(request with
        {
            At = null, Vs = null, GrammarPath = QueryState.FilePathOf(request.At), BaselineGrammarPath = QueryState.FilePathOf(request.Vs),
        });
    };

    [Fact]
    public void SortingByTheRemovedChangeNameIsRefusedAndListsChangeKind()
    {
        using var fixture = new CorpusParityFixture();
        var request = Words(fixture, Now(fixture), vs: Base(fixture)) with { Sort = "change" };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, Engine(fixture));
        Assert.Contains("change.kind", outcome.Refusal!.Message);
        Assert.Contains("change.kind", outcome.Refusal.Facts["next"]);
    }

    // A golden recorded once from the old verb, read by key.
    private static Dictionary<string, string> Recorded(string name) =>
        System.Text.Encoding.UTF8.GetString(Golden(name + ".flat.txt")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t', 2))
            .ToDictionary(parts => parts[0], parts => JsonNode.Parse(parts[1])!.ToString(), StringComparer.Ordinal);

    private static JsonNode Answer(CorpusParityFixture fixture, SubjectQueryRequest request)
    {
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, Engine(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static List<(string Key, string Types, string Tokens)> NewGroups(JsonNode answer, string column) =>
        [.. answer["groups"]!.AsArray().Select(group => (group![column]?.ToString() ?? "(none)", group["types"]!.ToString(), group["tokens"]!.ToString()))];

    [Fact]
    public void GroupCauseCountsTheCausesTheOldVerbRecorded()
    {
        using var fixture = new CorpusParityFixture();
        var old = Recorded("group-cause");
        var answer = Answer(fixture, Words(fixture, Now(fixture), "readings > 1", group: "cause,cause.detail") with { ProjectPath = "p.fwdata" });
        var expected = Enumerable.Range(0, 99).TakeWhile(index => old.ContainsKey($"causes.groups[{index}].cause"))
            .Select(index => (old[$"causes.groups[{index}].cause"], old[$"causes.groups[{index}].words"], old[$"causes.groups[{index}].tokens"])).ToList();
        Assert.Equal(4, expected.Count);
        Assert.Equal(expected, NewGroups(answer, "cause"));
        Assert.Equal(old["causes.words"], answer["total"]!.ToString());
        Assert.Equal(old["causes.tokens"], answer["totals"]!["tokens"]!.ToString());
    }

    [Fact]
    public void GroupAmbiguityCountsDoublesBySignatureAndWhereAndSelectReadIt()
    {
        using var fixture = new CorpusParityFixture();
        var grouped = Answer(fixture, Words(fixture, Now(fixture), "readings > 1", group: "ambiguity") with { ProjectPath = "p.fwdata", Limit = 200 });
        var groups = NewGroups(grouped, "ambiguity");
        Assert.Equal(4, groups.Sum(group => int.Parse(group.Types)));
        Assert.All(groups, group => Assert.Contains(" | ", group.Key));
        var key = groups[0].Key;
        var rows = Answer(fixture, Words(fixture, Now(fixture), "ambiguity = \"" + key + "\"", select: "form,ambiguity,ambiguity.ids") with { ProjectPath = "p.fwdata", Limit = 200 })["rows"]!.AsArray();
        Assert.Equal(groups[0].Types, rows.Count.ToString());
        Assert.All(rows, row => { Assert.Equal(key, row!["ambiguity"]!.ToString()); Assert.NotEmpty(row["ambiguityIds"]!.AsArray()); });
    }

    [Theory]
    [InlineData("morph-seq", "readings > 0", null)]
    [InlineData("morph-seq-where", "readings > 0 and tokens > 5", null)]
    [InlineData("morph-seq-retire", "readings > 0", "retire")]
    [InlineData("morph-seq-seq", "seq", null)]
    [InlineData("morph-seq-morph", "morph", null)]
    public void GroupMorphSeqCountsTheSequencesTheOldVerbRecorded(string name, string where, string? state)
    {
        where = where switch
        {
            "seq" => "seq(msa:" + CorpusParityFixture.Root + ", msa:" + CorpusParityFixture.Sm + ", adjacent=true)",
            "morph" => "morph(msa:" + CorpusParityFixture.Sm + ")",
            _ => where,
        };
        using var fixture = new CorpusParityFixture();
        var old = Recorded(name);
        var answer = Answer(fixture, Words(fixture, state == "retire" ? "retire:" + CorpusParityFixture.Sm : Now(fixture), where, group: "morph-seq") with { ProjectPath = "p.fwdata", Limit = 200 });
        var expected = Enumerable.Range(0, 99).TakeWhile(index => old.ContainsKey($"morphSeqs.sequences[{index}].types"))
            .Select(index => (string.Join(" + ", Enumerable.Range(0, 99).TakeWhile(part => old.ContainsKey($"morphSeqs.sequences[{index}].seq[{part}]"))
                .Select(part => old[$"morphSeqs.sequences[{index}].seq[{part}]"])), old[$"morphSeqs.sequences[{index}].types"], old[$"morphSeqs.sequences[{index}].tokens"])).ToList();
        Assert.Equal(int.Parse(old["morphSeqs.distinct"]), expected.Count);
        Assert.Equal(expected, NewGroups(answer, "morphSeq"));
        Assert.Equal(old["morphSeqs.words"], answer["total"]!.ToString());
        Assert.Equal(old["morphSeqs.tokens"], answer["totals"]!["tokens"]!.ToString());
    }

    [Fact]
    public void GroupRealizesCountsTheMorphemeTheOldVerbRecorded()
    {
        using var fixture = new CorpusParityFixture();
        var old = Recorded("by-morph");
        var answer = Answer(fixture, Words(fixture, Now(fixture), "realizes(" + CorpusParityFixture.Sm + ", attested)", group: "realizes"));
        var group = Assert.Single(answer["groups"]!.AsArray())!;
        Assert.Equal(old["byMorph[0].morpheme"], group["realizes"]!.ToString());
        // The old surface regex also matched kadilirunthu; words keeps only words a reading explains.
        var oldRows = Enumerable.Range(0, 99).TakeWhile(index => old.ContainsKey($"rows[{index}].form")).Select(index => old[$"rows[{index}].form"]).ToList();
        var newRows = Answer(fixture, Words(fixture, Now(fixture), "realizes(" + CorpusParityFixture.Sm + ", attested)", limit: 200))["rows"]!.AsArray().Select(row => row!["form"]!.ToString()).ToList();
        Assert.Equal(["kadilirunthu"], oldRows.Except(newRows));
        Assert.Empty(newRows.Except(oldRows));
        Assert.Equal((int.Parse(old["byMorph[0].types"]) - 1, long.Parse(old["byMorph[0].tokens"]) - 4, int.Parse(old["matched"]) - 1),
            (int.Parse(group["types"]!.ToString()), long.Parse(group["tokens"]!.ToString()), answer["total"]!.GetValue<int>()));
        var oldForms = Enumerable.Range(0, 99).TakeWhile(index => old.ContainsKey($"realizes[0].forms[{index}].form"))
            .Select(index => (old[$"realizes[0].forms[{index}].form"], old[$"realizes[0].forms[{index}].words"])).ToList();
        var newForms = answer["realizes"]![0]!["forms"]!.AsArray().Select(form => (form!["form"]!.ToString(), form["words"]!.ToString())).ToList();
        Assert.Equal(oldForms, newForms);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void AnswersTheRecordedCaseThroughTheKeyMap(string name)
    {
        using var fixture = new CorpusParityFixture();
        var item = Cases[name];
        var request = item.Request(fixture);
        var output = request.Out is null ? null : new SubjectOut(request.Out, request.Format ?? "tsv", request.Force);
        var outcome = WordsSubject.Run(request, output, TestActors.Person, default, Engine(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var answer = JsonNode.Parse(CorpusFamilyParityCapture.Scrub(outcome.Value!.ToJsonString(), fixture.Folder))!;
        var actual = CorpusParityFlat.Lines(answer).ToDictionary(line => line.Path, line => line.Value, StringComparer.Ordinal);

        var golden = System.Text.Encoding.UTF8.GetString(Golden(name + ".flat.txt")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t', 2)).ToList();
        Assert.NotEmpty(golden);
        var estimate = name is "what-if-retire" or "what-if-draft";
        var missing = new List<string>();
        // An approved comparison parses only the approved words, unlike the old verb.
        var narrowed = name == "approved";
        if (narrowed)
            Assert.Equal(("3", "true", "true"), (actual["readingsInfo.types"], actual["readingsInfo.complete"], actual["approved.complete"]));
        foreach (var (path, value) in golden.Select(parts => (parts[0], parts[1]))
            .Where(line => !narrowed || line.Item1 != "approved.complete" && !line.Item1.StartsWith("readingsInfo.", StringComparison.Ordinal)))
            foreach (var (mapped, expected) in Map(path, value, item.Columns ?? [], estimate || item.OutGolden is not null))
                if (!actual.TryGetValue(mapped, out var found) || found != expected) missing.Add($"{path} -> {mapped}: expected {expected}, got {(actual.TryGetValue(mapped, out var got) ? got : "(absent)")}");
        if (name == "what-if-retire") missing.AddRange(RetireRowsDifferences(golden.Select(parts => (parts[0], parts[1])).ToList(), actual));
        Assert.True(missing.Count == 0, name + ":\n" + string.Join("\n", missing.Take(15)));

        if (item.OutGolden is not null)
        {
            Assert.Equal(Golden(item.OutGolden), File.ReadAllBytes(request.Out!));
            Assert.Equal(answer["out"]!["rows"]!.GetValue<int>(), File.ReadAllLines(request.Out!).Length);
            Assert.StartsWith("sha256:", answer["out"]!["sha256"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Null(answer["rows"]);
        }
    }

    // The new path and value of one golden line; an empty list drops it.
    private static IEnumerable<(string Path, string Value)> Map(string path, string value, string[] columns, bool estimate)
    {
        // An aggregate count cannot tell the two stops apart, so each note names both.
        if (path.EndsWith("Info.note", StringComparison.Ordinal))
            value = value.Replace("work limit, ", "work limit or compound depth, ", StringComparison.Ordinal);
        if (path is "schema" or "where" || path.StartsWith("written.", StringComparison.Ordinal) || path.StartsWith("whatIfDraft.written.", StringComparison.Ordinal)) yield break;
        if (estimate && (path.StartsWith("rows[", StringComparison.Ordinal) || path.StartsWith("whatIfDraft.words[", StringComparison.Ordinal))) yield break;
        if (path == "matched") { yield return ("total", value); yield break; }
        if (path.StartsWith("baselineInfo.", StringComparison.Ordinal)) { yield return ("vsInfo." + path["baselineInfo.".Length..], value); yield break; }
        if (path == "rows") yield break;
        if (Regex.Match(path, @"^groups\.columns\[\d+\]$").Success || Regex.IsMatch(path, @"^groups\.groups\[\d+\]\.key$")) yield break;
        if (Regex.Match(path, @"^groups\.groups\[(\d+)\]\.values\[(\d+)\]$") is { Success: true } cell)
        {
            var key = columns[int.Parse(cell.Groups[2].Value)];
            yield return ($"groups[{cell.Groups[1].Value}].{key}", value == "\"(none)\"" ? "null" : key == "readings" ? value.Trim('"') : value);
            yield break;
        }
        if (Regex.Match(path, @"^groups\.groups\[(\d+)\]\.(types|tokens)$") is { Success: true } count)
        {
            yield return ($"groups[{count.Groups[1].Value}].{count.Groups[2].Value}", value);
            if (count.Groups[2].Value == "types") yield return ($"groups[{count.Groups[1].Value}].count", value);
            yield break;
        }
        if (Regex.Match(path, @"^rows\[(\d+)\]\.twins\[0\]\.(.+)$") is { Success: true } twin)
        {
            if (twin.Groups[2].Value != "label") yield return ($"rows[{twin.Groups[1].Value}].twin.{twin.Groups[2].Value}", value);
            yield break;
        }
        if (Regex.Match(path, @"^rows\[(\d+)\]\.signature$") is { Success: true } signature) { yield break; }
        if (Regex.Match(path, @"^rows\[(\d+)\]\.vs\.change$") is { Success: true } change) { yield return ($"rows[{change.Groups[1].Value}].changeKind", value); yield break; }
        if (Regex.Match(path, @"^rows\[(\d+)\]\.vs\.signature$") is { Success: true } vs) { yield break; }
        if (Regex.Match(path, @"^(whatIfDraft|approved)\.words\[(\d+)\]\.(.+)$") is { Success: true } word)
        {
            var rest = word.Groups[3].Value;
            yield return ($"rows[{word.Groups[2].Value}].{(rest == "word" ? "form" : rest)}", value);
            yield break;
        }
        if (path.StartsWith("whatIf.words[", StringComparison.Ordinal)) yield break;
        yield return (path, value);
    }

    // Each golden word is one merged actual row found by form.
    private static List<string> RetireRowsDifferences(List<(string Path, string Value)> golden, Dictionary<string, string> actual)
    {
        var fields = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var formOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, value) in golden)
        {
            if (Regex.Match(path, @"^rows\[(\d+)\]\.form$") is { Success: true } rowForm) formOf["rows" + rowForm.Groups[1].Value] = value;
            else if (Regex.Match(path, @"^whatIf\.words\[(\d+)\]\.word$") is { Success: true } wordForm) formOf["words" + wordForm.Groups[1].Value] = value;
        }
        foreach (var (path, value) in golden)
        {
            if (Regex.Match(path, @"^(rows|whatIf\.words)\[(\d+)\]\.(.+)$") is not { Success: true } match) continue;
            var key = (match.Groups[1].Value == "rows" ? "rows" : "words") + match.Groups[2].Value;
            var field = match.Groups[3].Value;
            if (field is "word" or "form") continue;
            if (!fields.TryGetValue(formOf[key], out var map)) fields[formOf[key]] = map = new Dictionary<string, string>(StringComparer.Ordinal);
            map[field] = value;
        }
        var differences = new List<string>();
        foreach (var (form, map) in fields)
        {
            var index = actual.FirstOrDefault(pair => Regex.IsMatch(pair.Key, @"^rows\[\d+\]\.form$") && pair.Value == form).Key;
            if (index is null) { differences.Add($"{form}: no merged row"); continue; }
            var prefix = index[..^"form".Length];
            var outcome = map.GetValueOrDefault("lost") == "true" ? "\"lost\"" : map.GetValueOrDefault("reduced") == "true" ? "\"reduced\"" : map.GetValueOrDefault("mayHaveMore") == "true" ? "\"capped\"" : map.ContainsKey("lost") ? null : map.GetValueOrDefault("parseState") is "\"failed\"" or "\"capped\"" ? map["parseState"] : null;
            var shown = actual.GetValueOrDefault(prefix + "outcome") ?? "null";
            if (shown != (outcome ?? "null")) differences.Add($"{form}: outcome {shown}, expected {outcome ?? "null"}");
            foreach (var (field, value) in map.Where(pair => pair.Key is not ("lost" or "reduced" or "mayHaveMore")))
                if (actual.GetValueOrDefault(prefix + field) != value) differences.Add($"{form}.{field}: expected {value}, got {actual.GetValueOrDefault(prefix + field) ?? "(absent)"}");
        }
        if (fields.Count != golden.Count(line => Regex.IsMatch(line.Path, @"^rows\[\d+\]\.form$"))) differences.Add($"expected {golden.Count(line => Regex.IsMatch(line.Path, @"^rows\[\d+\]\.form$"))} words, golden merged {fields.Count}");
        return differences;
    }

    [Theory]
    [InlineData("jsonl")]
    [InlineData("tsv")]
    [InlineData("words")]
    public void OutWritesNonAsciiFormsAsWrittenNeverAsUnicodeEscapes(string format)
    {
        using var fixture = new CorpusParityFixture();
        var corpus = Path.Combine(fixture.Folder, "tamil.tsv");
        File.WriteAllText(corpus, "தமிழ்\t4\nkaon\t2\n", new System.Text.UTF8Encoding(false));
        var path = Path.Combine(fixture.Folder, "rows." + format);
        var request = Words(fixture, out_: path, format: format) with { In = "corpus:" + corpus };
        var outcome = WordsSubject.Run(request, new SubjectOut(path, format, false), TestActors.Person, default, Engine(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var text = File.ReadAllText(path, System.Text.Encoding.UTF8);
        Assert.Contains("தமிழ்", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", text, StringComparison.Ordinal);
    }

    [Fact]
    public void WhereRefusesTheEngineSpellingsAndNamesTheWordsOnes()
    {
        using var fixture = new CorpusParityFixture();
        foreach (var (old, spelling) in new[] { ("twin.inCorpus is true", "twin.in-corpus") })
        {
            var outcome = WordsSubject.Run(Words(fixture, Now(fixture), old, twin: ["$1x"]), null, TestActors.Person, default, _ => throw new InvalidOperationException("the engine must not run"));
            Assert.False(outcome.Succeeded);
            Assert.Contains(spelling, outcome.Refusal!.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("where", "signatures ~ \"x\"", "signatures")]
    [InlineData("where", "vs.signatures ~ \"x\"", "vs.signatures")]
    [InlineData("where", "signature ~ \"x\"", "signature")]
    [InlineData("select", "form,signatures", "signatures")]
    [InlineData("group", "signatures", "signatures")]
    [InlineData("sort", "signatures", "signatures")]
    public void TheRetiredSignaturesColumnIsRefusedAndPlusParsesIsNamed(string argument, string text, string named)
    {
        using var fixture = new CorpusParityFixture();
        var request = Words(fixture, Now(fixture)) with
        {
            Where = argument == "where" ? text : null, Select = argument == "select" ? text : null,
            Group = argument == "group" ? text : null, Sort = argument == "sort" ? text : null,
        };
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, _ => throw new InvalidOperationException("the engine must not run"));
        Assert.False(outcome.Succeeded);
        Assert.Contains(named + " is retired", outcome.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("+parse", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStringLiteralNamingSignaturesIsNotTheRetiredColumn()
    {
        Assert.Null(SIL.Motif.Contract.Query.Subjects.WordsAnswer.RetiredSignatures("form ~ \"signatures\""));
    }

    [Fact]
    public void ARetireEstimateMergesItsWordsIntoRowsOrderedByOutcome()
    {
        using var fixture = new CorpusParityFixture();
        var request = Words(fixture, "retire:" + CorpusParityFixture.Sm);
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default, Engine(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!["whatIf"]!["words"]);
        var rows = outcome.Value["rows"]!.AsArray();
        Assert.Equal("lost", rows[0]!["outcome"]!.GetValue<string>());
        var solo = rows.Single(row => row!["form"]!.GetValue<string>() == "solo")!;
        Assert.Equal("lost", solo["outcome"]!.GetValue<string>());
        Assert.NotNull(solo["readingsVia"]);
        var order = rows.Select(row => row!["outcome"]?.GetValue<string>()).ToList();
        Assert.Equal(order.OrderBy(item => Array.IndexOf(["lost", "reduced", "capped", "failed", null], item)).ToList(), order);
    }

    [Fact]
    public void AGroupNamesItsColumnsAndCountsTypes()
    {
        using var fixture = new CorpusParityFixture();
        var outcome = WordsSubject.Run(Words(fixture, Now(fixture), group: "parse.state", select: null), null, TestActors.Person, default, Engine(fixture));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var first = outcome.Value!["groups"]![0]!.AsObject();
        Assert.Equal(["parseState", "count", "types", "tokens"], first.Select(pair => pair.Key));
        Assert.Equal(first["types"]!.GetValue<int>(), first["count"]!.GetValue<int>());
        Assert.Equal(outcome.Value["groups"]!.AsArray().Count, outcome.Value["groupCount"]!.GetValue<int>());
        Assert.Null(outcome.Value["rows"]);
    }

    [Fact]
    public void SelectSortHavingAndCursorShapeTheRows()
    {
        using var fixture = new CorpusParityFixture();
        var request = Words(fixture, where: "tokens > 5", select: "tokens,form", limit: 3) with { Sort = "form" };
        var first = WordsSubject.Run(request, null, TestActors.Person, default, Engine(fixture)).Value!;
        var firstForms = first["rows"]!.AsArray().Select(row => row!["form"]!.GetValue<string>()).ToList();
        Assert.Equal(["cappedw", "dupe", "kulishana"], firstForms);
        Assert.Equal(["tokens", "form"], first["rows"]![0]!.AsObject().Select(pair => pair.Key));
        var second = WordsSubject.Run(request with { Cursor = first["nextCursor"]!.GetValue<string>() }, null, TestActors.Person, default, Engine(fixture)).Value!;
        var secondForms = second["rows"]!.AsArray().Select(row => row!["form"]!.GetValue<string>()).ToList();
        Assert.True(string.CompareOrdinal(firstForms[^1], secondForms[0]) < 0);
        Assert.Equal(secondForms.Order(StringComparer.Ordinal), secondForms);
        var having = WordsSubject.Run(Words(fixture, Now(fixture), group: "readings") with { Having = "count > 4" }, null, TestActors.Person, default, Engine(fixture)).Value!;
        Assert.All(having["groups"]!.AsArray(), item => Assert.True(item!["count"]!.GetValue<int>() > 4));
    }

    [Fact]
    public void ShapeAndSyllablesAreSelectableAndMatchWhatWhereAndGroupCompute()
    {
        using var fixture = new CorpusParityFixture();
        var rows = WordsSubject.Run(Words(fixture, where: "tokens > 5", select: "form,shape,syllables", limit: 10) with { Sort = "form" }, null, TestActors.Person, default, Engine(fixture)).Value!["rows"]!.AsArray();
        Assert.Equal(["form", "shape", "syllables"], rows[0]!.AsObject().Select(pair => pair.Key));
        Assert.All(rows, row =>
        {
            var shape = row!["shape"]!.GetValue<string>();
            Assert.Equal(row["form"]!.GetValue<string>().Length, shape.Length);
            Assert.Equal(shape.Count(c => c == 'V'), row["syllables"]!.GetValue<long>());
        });
        Assert.Equal("CVCVCCVCV", rows.Single(row => row!["form"]!.GetValue<string>() == "kulishana")!["shape"]!.GetValue<string>());
        var shapes = rows.Select(row => row!["shape"]!.GetValue<string>()).Distinct().ToList();
        var byShape = WordsSubject.Run(Words(fixture, where: "tokens > 5", group: "shape"), null, TestActors.Person, default, Engine(fixture)).Value!["groups"]!.AsArray();
        Assert.Equal(shapes.Order(StringComparer.Ordinal), byShape.Select(group => group!["shape"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RefusalsNameTheFlagAndAWorkedCall()
    {
        using var fixture = new CorpusParityFixture();
        string Message(SubjectQueryRequest request)
        {
            var outcome = WordsSubject.Run(request, null, TestActors.Person, default, Engine(fixture));
            Assert.False(outcome.Succeeded);
            Assert.Contains("next", outcome.Refusal!.Facts!.Keys);
            return outcome.Refusal.Message;
        }
        Assert.Contains("--select reads", Message(Words(fixture, select: "fold")));
        Assert.Contains("--limit", Message(Words(fixture, limit: 500)));
        Assert.Contains("--in names", Message(Words(fixture) with { In = "trial:abc" }));
        Assert.Contains("give --in", Message(Words(fixture) with { In = null }));
        Assert.Contains("--having filters groups", Message(Words(fixture) with { Having = "count > 1" }));
        Assert.Contains("--sample", Message(Words(fixture, sample: "0")));
        Assert.Contains("not a column", Message(Words(fixture, group: "nonsense")));
    }

    [Fact]
    public void AnExistingOutFileIsRefusedBeforeTheParseAndForceReplacesIt()
    {
        using var fixture = new CorpusParityFixture();
        var path = Path.Combine(fixture.Folder, "kept.txt");
        File.WriteAllText(path, "keep");
        var request = Words(fixture, out_: path, format: "words");
        var refused = WordsSubject.Run(request, new SubjectOut(path, "words", false), TestActors.Person, default, _ => throw new InvalidOperationException("the engine must not run"));
        Assert.False(refused.Succeeded);
        Assert.Equal("keep", File.ReadAllText(path));
        Assert.True(WordsSubject.Run(request, new SubjectOut(path, "words", true), TestActors.Person, default, Engine(fixture)).Succeeded);
        Assert.StartsWith("tofauti", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void AnApprovedFileComparesOnlyInVsAndOnlyWhenTheCallerAllowsIt()
    {
        using var fixture = new CorpusParityFixture();
        var request = new CorpusFormsRequest(fixture.Corpus(), At: "file:" + fixture.Grammar("now"), Vs: "approved:" + fixture.Approved());
        var refused = CorpusStates.Resolve(request, default);
        Assert.False(refused.Succeeded);
        Assert.DoesNotContain("approved:", refused.Refusal!.Facts!["allowed"], StringComparison.Ordinal);
        using var allowed = CorpusStates.Resolve(request with { ApprovedVs = true }, default).Value!;
        Assert.Equal(fixture.Approved(), allowed.Request.Approved);
        Assert.Equal(fixture.Grammar("now"), allowed.Request.GrammarPath);
        Assert.Null(allowed.Request.BaselineGrammarPath);
        Assert.False(QueryState.TryParse("at", "approved:" + fixture.Approved(), [QueryStateKind.Baseline], "next", out _, out var atRefusal));
        Assert.Equal("query.state-invalid", atRefusal!.Code);
    }

    [Fact]
    public void EngineNamesAreWrittenOnceAndStringLiteralsAreKept()
    {
        Assert.Equal("twin.inCorpus is \"in-corpus\" and form ~ \"in-corpus\"",
            SIL.Motif.Contract.Query.Subjects.WordsAnswer.EngineWhere("twin.in-corpus is \"in-corpus\" and form ~ \"in-corpus\""));
        Assert.Equal("vs.inCorpus", SIL.Motif.Contract.Query.Subjects.WordsAnswer.EngineColumn("vs.in-corpus"));
    }

    [Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
    public sealed class TextsSource(PristineProjectFixture pristine)
    {
        [Fact]
        public void InTextsReadsTheWordTypesOfTheProjectsTextsWithTheirTokens()
        {
            var project = GroupCorpusFixture.Create(pristine);
            var outcome = WordsSubject.Run(new SubjectQueryRequest(project, "words", In: "texts", Limit: 20), null, TestActors.Person, default);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Equal("texts", outcome.Value!["in"]!.GetValue<string>());
            Assert.Equal("texts", outcome.Value["corpus"]!["source"]!.GetValue<string>());
            var rows = outcome.Value["rows"]!.AsArray().ToDictionary(row => row!["form"]!.GetValue<string>(), row => row!["tokens"]!.GetValue<long>());
            Assert.Equal(3, rows["kaonan"]);
            Assert.Equal(2, rows["bahaan"]);
            Assert.Equal(1, rows["baha"]);
            Assert.Equal(5, outcome.Value["total"]!.GetValue<int>());
            Assert.Equal(8, outcome.Value["totals"]!["tokens"]!.GetValue<long>());
        }
    }
}
