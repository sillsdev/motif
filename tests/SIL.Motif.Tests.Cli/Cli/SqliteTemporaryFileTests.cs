using System.Collections.Concurrent;
using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Reading a large stored Assessment keeps SQLite's temporary data off the disk, as does removing one.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SqliteTemporaryFileTests(PristineProjectFixture pristine) : IDisposable
{
    // SQLite spills a sort past its 2 MB page cache, and these words' stored payloads are several times that.
    private const int WordCount = 30_000;

    private readonly string _root = MachineScope.UniqueScratch("motif-sqlite-temp-");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("report")]
    [InlineData("overview")]
    public async Task ReadingALargeAssessmentCreatesNoTemporaryFile(string command)
    {
        var project = SeedProject("assessment/large");
        string[] arguments = command == "report"
            ? ["report", "--project", project, "--assessment", "assessment/large", "--kind", "coverage", "--json",
                "--out", Path.Combine(_root, "report.json")]
            : ["overview", "--project", project, "--json"];

        var created = await TemporaryFilesOf(arguments);

        Assert.Empty(created.Files);
    }

    [Fact]
    public async Task PruningAnAssessmentBelowTheLimitCreatesNoTemporaryFile()
    {
        var project = SeedProject("assessment/older", "assessment/newer");
        var plan = await TemporaryFilesOf(["store", "prune", "--project", project, "--json"]);
        using var planned = JsonDocument.Parse(plan.Output);

        var applied = await TemporaryFilesOf(["store", "prune", "--project", project, "--apply",
            "--plan", planned.RootElement.GetProperty("planId").GetString()!, "--json"]);

        using var response = JsonDocument.Parse(applied.Output);
        Assert.Equal(1, response.RootElement.GetProperty("assessmentsRemoved").GetInt32());
        Assert.Empty(applied.Files);
    }

    private string SeedProject(params string[] assessments)
    {
        Directory.CreateDirectory(_root);
        string project;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            project = cache.ProjectId.Path;
        }
        foreach (var id in assessments)
            SeededAssessment.Record(project, LargeAssessment(), id, scopeJson:
                """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""");
        return project;
    }

    private async Task<(IReadOnlyCollection<string> Files, string Output)> TemporaryFilesOf(string[] arguments)
    {
        var temporary = Directory.CreateDirectory(Path.Combine(_root, "sqlite-temp")).FullName;
        var created = new ConcurrentQueue<string>();
        const string sentinel = "etilqs_sentinel";
        File.Delete(Path.Combine(temporary, sentinel));
        using var seen = new ManualResetEventSlim();
        using var watcher = new FileSystemWatcher(temporary, "etilqs_*");
        watcher.Created += (_, file) =>
        {
            if (file.Name == sentinel) seen.Set();
            else created.Enqueue(file.Name!);
        };
        watcher.EnableRaisingEvents = true;

        // SQLite reads SQLITE_TMPDIR on Unix and the Windows temporary folder variables on Windows.
        var result = await CliProcess.RunWithEnvironmentAsync(_root,
            new Dictionary<string, string> { ["SQLITE_TMPDIR"] = temporary, ["TMP"] = temporary, ["TEMP"] = temporary },
            arguments);
        // Events arrive in order, so seeing the sentinel means every earlier creation has been reported.
        File.WriteAllText(Path.Combine(temporary, sentinel), "");

        Assert.True(result.ExitCode == 0, result.FailureDetails);
        Wait.Bound(seen, "the folder watcher to report the sentinel");
        return (created.ToArray(), result.Output);
    }

    private static StoredAssessment LargeAssessment()
    {
        var words = Enumerable.Range(0, WordCount).Select(index => new AssessedWord("w" + index, "analysed", [], index)
        {
            Morphology = new ParseWordEvidence("s", index, "w" + index, index, false, false, false,
                [new ParseAnalysis([new ParseMorph("form-" + index * 7919, null, null, null)])], []),
        }).ToArray();
        var report = new AssessReport(words, "sha256:outcome", "sha256:semantic", "sha256:grammar", "model", "pipeline", 0);
        return new StoredAssessment(report, Selection.Create("all", words.Select(word => word.Word).ToArray()));
    }
}
