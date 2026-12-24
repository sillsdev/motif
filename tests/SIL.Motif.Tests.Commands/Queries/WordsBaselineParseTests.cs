using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>A parse column read at the Baseline is built when no parse was measured, and a null cell means only that the word has no analysis.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class WordsBaselineParseTests(PristineProjectFixture pristine, ITestOutputHelper output)
    : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.WordsBaselineParseTests", Guid.NewGuid().ToString("N"));

    private sealed class OneMorphParse : IRealizesIndexBuilder
    {
        public string Identity => "baseline-parse-0001";

        public int Builds { get; private set; }

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Builds++;
            var path = Path.Combine(Directory.CreateTempSubdirectory("baseline-parse").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select((word, index) =>
                "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":" + index + ",\"word\":\"" + word + "\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false," +
                "\"analyses\":[{\"morphs\":[{\"form\":\"573d0f58-2271-409c-ba66-dac1d356373a\",\"msa\":\"568c4482-a8ab-46c5-8434-beadf5fcd625\",\"inflType\":null,\"guessedString\":null}]," +
                "\"morphSpans\":{\"morphemes\":[{\"item\":0,\"reason\":null,\"rule\":null,\"spans\":[{\"offsets\":[0," + word.Length + "],\"segments\":[0," + word.Length + "],\"text\":\"" + word + "\"}]}]," +
                "\"segmentCount\":" + word.Length + ",\"surface\":\"" + word + "\",\"unattributed\":[]}}],\"unavailable\":[]}"));
            return path;
        }
    }

    private JsonObject Read(string at, string select, IRealizesIndexBuilder? builder = null)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var record = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        var source = GroupCorpusFixture.Create(pristine);
        Directory.CreateDirectory(Path.GetDirectoryName(record.FwDataPath)!);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(Path.GetDirectoryName(record.FwDataPath)!, Path.GetRelativePath(Path.GetDirectoryName(source)!, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        var copied = Path.Combine(Path.GetDirectoryName(record.FwDataPath)!, Path.GetFileName(source));
        if (copied != record.FwDataPath) File.Move(copied, record.FwDataPath, true);
        var words = Path.Combine(_root, "w.tsv");
        File.WriteAllText(words, "kaonan\t3\nkaon\t2\n");
        var request = new SubjectQueryRequest(fixture.Project.FullFwDataPath, "words", At: at == "file" ? "file:" + record.FwDataPath : at, Select: select, In: "file:" + words);
        var outcome = WordsSubject.Run(request, null, TestActors.Person, default,
            forms => CorpusQueryCommand.Forms(forms, TestActors.Person, null, default, builder ?? new OneMorphParse(), Path.Combine(_root, "cache")));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("file")]
    public void AStateWithNoStoredParseBuildsItAndSaysSo(string at)
    {
        var answer = Read(at, "form,parse.state,readings");
        var rows = answer["rows"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.NotNull(row!["parseState"]));
        var note = Assert.Single(answer["states"]!.AsArray())!.AsObject();
        Assert.Contains("corpus parse index is built", (string?)note["note"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("file")]
    public void AReadThatSelectsNoParseColumnSaysNothingAboutAParseIndex(string at)
    {
        var answer = Read(at, "form,tokens");
        var note = Assert.Single(answer["states"]!.AsArray())!.AsObject();
        Assert.Null(note["note"]);
    }

    // The real builder over a parser script, so the query's own imports are counted.
    [RequiresNonWindowsFact]
    public async Task TheFirstQueryOfAGrammarStatePrintsItsCost()
    {
        Directory.CreateDirectory(_root);
        var parser = Path.Combine(_root, "fake-pangloss.sh");
        File.WriteAllText(parser, "#!/bin/sh\nif [ \"$1\" = --version ]; then echo 'pangloss 0.50.0'; exit 0; fi\n" +
            "if [ \"$1\" = import ]; then echo '{\"grammarDigest\":\"sha256:" + new string('a', 64) +
            "\",\"grammarDigestSemantics\":\"snapshot-grammar-sha256-v1\",\"complete\":true}'; exit 0; fi\n" +
            "while [ $# -gt 0 ]; do case \"$1\" in --analyses) out=\"$2\";; esac; shift; done\n: > \"$out\"\n");
        if (!HostPlatform.IsWindows) File.SetUnixFileMode(parser, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var builder = new PanGlossIndexBuilder(parser, new ParseLimitsUsed(ParserWorkLimit.Default, 180_000, "test"));

        var (_, cost) = await CommandCost.OfAsync(() => Task.FromResult(Read("baseline", "form,parse.state,readings", builder)),
            () => [_root]);

        output.WriteLine(cost.Line("firstQuery"));
        Assert.Equal(0, cost.GrammarExports);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
