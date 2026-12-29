using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>Words offered from an earlier run are taken, sampled or parsed, and the rows say what a parse would.</summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class PanGlossAssessorStoredParsesTests : IDisposable
{
    private static readonly string Digest = "sha256:" + new string('a', 64);
    private static readonly string[] Stored = [.. Enumerable.Range(0, 25).Select(index => $"word{index:00}")];
    private static readonly string[] All = [.. Stored, "extra"];
    private readonly string _root = MachineScope.UniqueScratch("motif-stored-parses-");
    private readonly string _candidate;
    private readonly string _parser;
    private readonly AssessmentRunStore _paths;
    private readonly PanGlossInvoker _invoker;
    private readonly LowercasePass _casing = LowercasePass.For(new CoreWritingSystemDefinition("ceb"));

    public PanGlossAssessorStoredParsesTests()
    {
        _candidate = Path.Combine(_root, "candidate");
        Directory.CreateDirectory(_candidate);
        File.WriteAllText(Path.Combine(_candidate, "project.fwdata"), "fake grammar bytes");
        _paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker")));
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser"));
        FakeParser.BehaveBesideExecutable(_parser, new { words = Array.Empty<object>() });
        _invoker = new PanGlossInvoker(_parser,
            new MachinePanGlossQueue(["Local\\MotifStoredParsesTests-" + Guid.NewGuid().ToString("N")]));
    }

    public void Dispose()
    {
        _invoker.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private int Batches => FakeParser.Invocations(_parser).Count(command => command == "batch");

    private async Task<(WordAnalysis[] Rows, BatchInvocationEvidence Evidence)> RunAsync(
        IReadOnlyList<string> words, StoredParses? stored = null, List<TrialWordProgress>? progress = null)
    {
        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => _casing);
        var produced = await assessor.ProduceAsync(new AssessmentScope.Words(words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(700), 123), _candidate,
            progress is null ? null : report => { lock (progress) progress.Add(report); },
            null, CancellationToken.None, null, stored: stored);
        var coverage = produced.Single(item => item.Kind == AssessmentKind.Coverage);
        var rows = Assert.IsType<AssessmentRaw.Batch>(coverage.Raw).Analysis.Words.ToArray();
        coverage.ArtifactLease?.Dispose();
        return (rows, coverage.Invocation!);
    }

    private async Task<StoredParses> StoredFromARunAsync()
    {
        var (rows, evidence) = await RunAsync(Stored);
        return new StoredParses(Digest, rows.Select(row => (new AssessedWord(row.Word, "no-analysis", [], row.ElapsedMs)
            { Morphology = row.Morphology, ParserWork = row.ParserWork }, evidence)));
    }

    private static object[] Answered(IEnumerable<WordAnalysis> rows) =>
        [.. rows.Select(row => (object)(row.Index, row.Word, row.Outcome, row.Morphology!.Analyses.Count))];

    [Fact]
    public async Task ADifferenceAfterWordsWereTakenParsesThemTooAndReportsProgressOverEveryWord()
    {
        var stored = await StoredFromARunAsync();
        var odd = stored.Sample(Stored)[0];
        FakeParser.BehaveBesideExecutable(_parser, new { words = new[] { new { word = odd, outcome = "complete" } } });
        var full = await RunAsync(All);
        var batches = Batches;
        var progress = new List<TrialWordProgress>();

        var second = await RunAsync(All, stored, progress);

        Assert.Equal((0, StoredParses.SampleSize, 1), (stored.Taken, stored.Compared, stored.Differences));
        Assert.Equal(batches + 2, Batches);
        Assert.Equal(Answered(full.Rows), Answered(second.Rows));
        Assert.All(progress, report => Assert.Equal(All.Length, report.Total));
        Assert.All(progress, report => Assert.InRange(report.Completed, 0, All.Length));
        Assert.Equal(All.Length, progress[^1].Completed);
    }
}
