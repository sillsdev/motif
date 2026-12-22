using System.Collections.Concurrent;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A command that reads a large stored Assessment keeps SQLite's temporary data off the disk.</summary>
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

    [Fact]
    public async Task ReportingOnALargeAssessmentCreatesNoTemporaryFile()
    {
        Directory.CreateDirectory(_root);
        string project;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            project = cache.ProjectId.Path;
        }
        SeededAssessment.Record(project, LargeAssessment(), "assessment/large", scopeJson:
            """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""");

        var temporary = Directory.CreateDirectory(Path.Combine(_root, "sqlite-temp")).FullName;
        var created = new ConcurrentQueue<string>();
        const string sentinel = "etilqs_sentinel";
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
            "report", "--project", project, "--assessment", "assessment/large", "--kind", "coverage", "--json",
            "--out", Path.Combine(_root, "report.json"));
        // Events arrive in order, so seeing the sentinel means every earlier creation has been reported.
        File.WriteAllText(Path.Combine(temporary, sentinel), "");

        Assert.True(result.ExitCode == 0, result.FailureDetails);
        Wait.Bound(seen, "the folder watcher to report the sentinel");
        Assert.Empty(created);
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
