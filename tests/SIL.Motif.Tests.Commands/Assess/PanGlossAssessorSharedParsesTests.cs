using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>Two writing systems' lists on one side of a Trial share a spelling's parse, not its rows.</summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class PanGlossAssessorSharedParsesTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-shared-parses-");
    private readonly string _candidate;
    private readonly string _parser;
    private readonly AssessmentRunStore _paths;
    private readonly PanGlossInvoker _invoker;
    private readonly LowercasePass _casing = LowercasePass.For(new CoreWritingSystemDefinition("ceb"));

    public PanGlossAssessorSharedParsesTests()
    {
        _candidate = Path.Combine(_root, "candidate");
        Directory.CreateDirectory(_candidate);
        File.WriteAllText(Path.Combine(_candidate, "project.fwdata"), "fake grammar bytes");
        _paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker")));
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser"));
        FakeParser.BehaveBesideExecutable(_parser, new
        {
            words = new[] { "balay", "dula" }.Select(word => new { word, outcome = "complete" }).ToArray(),
        });
        _invoker = new PanGlossInvoker(_parser,
            new MachinePanGlossQueue(["Local\\MotifSharedParsesTests-" + Guid.NewGuid().ToString("N")]));
    }

    public void Dispose()
    {
        _invoker.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private int Batches => FakeParser.Invocations(_parser).Count(command => command == "batch");

    private async Task<(WordAnalysis[] Rows, BatchInvocationEvidence Evidence)> RunAsync(int workLimit, params string[] words)
    {
        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => _casing);
        var produced = await assessor.ProduceAsync(new AssessmentScope.Words(words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(700), workLimit), _candidate, CancellationToken.None);
        var coverage = produced.Single(item => item.Kind == AssessmentKind.Coverage);
        var rows = Assert.IsType<AssessmentRaw.Batch>(coverage.Raw).Analysis.Words.ToArray();
        coverage.ArtifactLease?.Retain();
        SharedParses.Current?.Commit();
        return (rows, coverage.Invocation!);
    }

    private static object[] Judged(IEnumerable<WordAnalysis> rows) =>
        [.. rows.Select(row => (object)(row.Index, row.Word, row.Outcome, row.LowercaseOf, row.Morphology!.Analyses.Count))];

    [Fact]
    public async Task ASpellingAnEarlierListParsedIsNotSentAgainAndItsRowIsTheSame()
    {
        var alone = await RunAsync(123, "Balay", "dula", "kaon");
        using var shared = SharedParses.Begin();
        await RunAsync(123, "balay", "dula");

        var second = await RunAsync(123, "Balay", "dula", "kaon");

        // Its words evidence names its whole list, as grammar coverage requires; only the new spellings were sent.
        Assert.Equal(["Balay", "dula", "kaon", "balay"], BatchInvocationEvidence.ReadVerifiedWords(second.Evidence));
        Assert.Equal(Judged(alone.Rows), Judged(second.Rows));
        Assert.Equal(2, shared.SharedWords);
    }

    [Fact]
    public async Task AListWithNothingLeftToParseRunsNoBatchAndKeepsAnInvocationOfItsOwn()
    {
        using var shared = SharedParses.Begin();
        var first = await RunAsync(123, "Balay", "dula");
        var batches = Batches;

        var second = await RunAsync(123, "balay", "dula");

        Assert.Equal(batches, Batches);
        Assert.NotEqual(first.Evidence.InvocationId, second.Evidence.InvocationId);
        Assert.Equal(["balay", "dula"], second.Rows.Select(row => row.Word));
        Assert.All(second.Rows, row => Assert.Null(row.LowercaseOf));
        Assert.All(second.Rows, row => Assert.Equal(WordOutcome.Analysed, row.Outcome));
    }

    [Fact]
    public async Task AParseIsNotOfferedBeforeItsCallerCommitsIt()
    {
        using var shared = SharedParses.Begin();
        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => _casing);
        var scope = new AssessmentScope.Words(["balay"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(700), 123);
        (await assessor.ProduceAsync(scope, _candidate, CancellationToken.None))[0].ArtifactLease!.Dispose();

        await RunAsync(123, "balay");

        Assert.Equal(2, Batches);
        Assert.Equal(0, shared.SharedWords);
    }

    [Fact]
    public async Task AParseUnderOtherLimitsIsNotShared()
    {
        using var shared = SharedParses.Begin();
        await RunAsync(123, "balay");

        var second = await RunAsync(456, "balay");

        Assert.Equal(["balay"], BatchInvocationEvidence.ReadVerifiedWords(second.Evidence));
        Assert.Equal(0, shared.SharedWords);
    }
}
