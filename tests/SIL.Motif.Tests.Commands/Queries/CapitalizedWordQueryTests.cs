using System.Text.Json.Nodes;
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

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class LowercaseOnlyInventoryBuilder : IRealizesIndexBuilder
    {
        public string Identity => "lowercase-only-1";
        public List<string> ReceivedWords { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            ReceivedWords.AddRange(words);
            var path = Path.Combine(Directory.CreateTempSubdirectory("capital-query-batch").FullName, "analyses.jsonl");
            var lines = words.Select((word, index) =>
            {
                if (word.Any(char.IsUpper))
                    return $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":{{index}},"word":"{{word}}","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":true,"analyses":[],"unavailable":[]}""";
                if (word is "wanaccm" or "wanayanga")
                    return $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":{{index}},"word":"{{word}}","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{"form":"{{RootForm}}","msa":"{{RootMsa}}","inflType":null,"guessedString":null}]}],"unavailable":[]}""";
                return $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":{{index}},"word":"{{word}}","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[],"unavailable":[]}""";
            });
            File.WriteAllText(path, string.Join("\n", lines) + "\n");
            return path;
        }
    }

    [Fact]
    public void QueryWordsFallsBackToLowercaseWhenCapitalizedFormIsUnsegmentable()
    {
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "{}");
        var wordsFile = Path.Combine(_folder, "words.txt");
        File.WriteAllText(wordsFile, "wanaccm\nwanaCCM\nwanaYanga\nYanga\nCCM\n");
        var builder = new LowercaseOnlyInventoryBuilder();
        var catalog = MorphCatalog.From(new (string, string, string, string?)[]
        {
            (RootMsa, "00000000-0000-0000-0000-000000000010", MorphKinds.Stem, "root"),
        });
        var request = new SubjectQueryRequest("p.fwdata", "words", "file:" + grammar, null, "form,+parse", Limit: 50, In: "file:" + wordsFile);

        var result = WordsSubject.Run(request, null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms with { At = null, GrammarPath = grammar, ProjectPath = "p.fwdata" },
                TestActors.Person, null, default, builder, Path.Combine(_folder, "cache"), catalog: catalog));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var byForm = result.Value!["rows"]!.AsArray().ToDictionary(
            row => row!["form"]!.GetValue<string>(),
            row => row!["parse"]!.AsObject(),
            StringComparer.Ordinal);
        Assert.All(byForm.Values, parse => Assert.True(parse["complete"]!.GetValue<bool>()));
        Assert.Equal(5, byForm.Count);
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
}
