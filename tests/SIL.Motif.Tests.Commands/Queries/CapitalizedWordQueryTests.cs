using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Regression tests for #2619: capitalized words in <c>query words</c> fall back to their lowercase parse.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class CapitalizedWordQueryTests : IDisposable
{
    private const string RootForm = "00000000-0000-0000-0000-000000000011";
    private const string RootMsa = "00000000-0000-0000-0000-000000000012";
    private readonly string _folder = Directory.CreateTempSubdirectory("capital-query").FullName;
    private readonly List<string> _batchDirs = [];

    public void Dispose()
    {
        foreach (var dir in _batchDirs)
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private sealed class ScriptedBuilder(string identity, List<string> batchDirs, Func<string, int, string> lineFor) : IRealizesIndexBuilder
    {
        public string Identity { get; } = identity;
        public List<string> ReceivedWords { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            ReceivedWords.AddRange(words);
            var batchDir = Directory.CreateTempSubdirectory("capital-query-batch").FullName;
            batchDirs.Add(batchDir);
            var path = Path.Combine(batchDir, "analyses.jsonl");
            File.WriteAllText(path, string.Join("\n", words.Select(lineFor)) + "\n");
            return path;
        }
    }

    private static string Row(int index, string word, bool invalidShape = false, bool capped = false, bool parsed = false) =>
        $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":{{index}},"word":"{{word}}","elapsedMs":0,"capped":{{(capped ? "true" : "false")}},"timedOut":false,"invalidShape":{{(invalidShape ? "true" : "false")}},"analyses":[{{(parsed ? $$"""{"morphs":[{"form":"{{RootForm}}","msa":"{{RootMsa}}","inflType":null,"guessedString":null}]}""" : "")}}],"unavailable":[]}""";

    private static MorphCatalog Catalog() => MorphCatalog.From(new (string, string, string, string?)[]
    {
        (RootMsa, "00000000-0000-0000-0000-000000000010", MorphKinds.Stem, "root"),
    });

    [Fact]
    public void QueryWordsFallsBackToLowercaseWhenCapitalizedFormIsUnsegmentable()
    {
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "{}");
        var wordsFile = Path.Combine(_folder, "words.txt");
        File.WriteAllText(wordsFile, "wanaccm\nwanaCCM\nwanaYanga\nYanga\nCCM\n");
        var builder = new ScriptedBuilder("lowercase-only-1", _batchDirs, (word, index) =>
            word.Any(char.IsUpper) ? Row(index, word, invalidShape: true)
            : word is "wanaccm" or "wanayanga" ? Row(index, word, parsed: true)
            : Row(index, word));
        var catalog = Catalog();

        var formsResult = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(wordsFile, Where: "parse.state = parsed or parse.state = none or parse.state = unsegmentable",
                GrammarPath: grammar, ProjectPath: "p.fwdata"),
            TestActors.Person, null, default, builder, Path.Combine(_folder, "forms-cache"), catalog: catalog);

        Assert.True(formsResult.Succeeded, formsResult.Refusal?.Message);
        Assert.NotNull(formsResult.Value!.ReadingsInfo);
        Assert.Equal(0, formsResult.Value.ReadingsInfo!.Unsegmentable);
        Assert.True(formsResult.Value.ReadingsInfo.Complete);

        var request = new SubjectQueryRequest("p.fwdata", "words", "file:" + grammar, null, "form,+parse", Limit: 50, In: "file:" + wordsFile);
        var result = WordsSubject.Run(request, null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammar, ProjectPath = "p.fwdata" },
                TestActors.Person, null, default, builder, Path.Combine(_folder, "cache"), catalog: catalog));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var byForm = result.Value!["rows"]!.AsArray().ToDictionary(
            row => row!["form"]!.GetValue<string>(),
            row => row!["parse"]!.AsObject(),
            StringComparer.Ordinal);
        Assert.Equal(5, byForm.Count);
        Assert.All(byForm.Values, parse => Assert.True(parse["complete"]!.GetValue<bool>()));
        Assert.Equal(("parsed", "wanaccm", 1),
            (byForm["wanaccm"]["state"]!.GetValue<string>(), byForm["wanaccm"]["surface"]!.GetValue<string>(), byForm["wanaccm"]["readings"]!.AsArray().Count));
        Assert.Equal(("parsed", "wanaccm", 1),
            (byForm["wanaCCM"]["state"]!.GetValue<string>(), byForm["wanaCCM"]["surface"]!.GetValue<string>(), byForm["wanaCCM"]["readings"]!.AsArray().Count));
        Assert.Equal(("parsed", "wanayanga", 1),
            (byForm["wanaYanga"]["state"]!.GetValue<string>(), byForm["wanaYanga"]["surface"]!.GetValue<string>(), byForm["wanaYanga"]["readings"]!.AsArray().Count));
        Assert.Equal(("none", "yanga", 0),
            (byForm["Yanga"]["state"]!.GetValue<string>(), byForm["Yanga"]["surface"]!.GetValue<string>(), byForm["Yanga"]["readings"]!.AsArray().Count));
        Assert.Equal(("none", "ccm", 0),
            (byForm["CCM"]["state"]!.GetValue<string>(), byForm["CCM"]["surface"]!.GetValue<string>(), byForm["CCM"]["readings"]!.AsArray().Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadingsReportMarksIncompleteLowercaseFallbackAsIncomplete(bool rawUnsegmentable)
    {
        var grammar = Path.Combine(_folder, $"grammar-{rawUnsegmentable}.json");
        File.WriteAllText(grammar, "{}");
        var wordsFile = Path.Combine(_folder, $"words-{rawUnsegmentable}.txt");
        File.WriteAllText(wordsFile, "WanaStop\n");
        var builder = new ScriptedBuilder($"lowercase-stop-{rawUnsegmentable}", _batchDirs, (word, index) =>
            word.Any(char.IsUpper) ? Row(index, word, invalidShape: rawUnsegmentable)
            : Row(index, word, capped: true));

        var result = CorpusQueryCommand.Forms(
            new CorpusFormsRequest(wordsFile, Where: "parse.state = capped or parse.state = unsegmentable or parse.state = none",
                GrammarPath: grammar, ProjectPath: "p.fwdata"),
            TestActors.Person, null, default, builder, Path.Combine(_folder, $"cache-{rawUnsegmentable}"), catalog: Catalog());

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var info = result.Value!.ReadingsInfo!;
        Assert.False(info.Complete);
        Assert.Equal(1, info.Capped);
        Assert.Equal(0, info.Unsegmentable);
    }
}
