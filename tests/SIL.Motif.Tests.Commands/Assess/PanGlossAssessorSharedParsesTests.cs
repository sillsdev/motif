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
        _paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker")),
            Path.Combine(_root, "project.motif.db"));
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
        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => new LowercasePassLookup.Resolved(_casing));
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
        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => new LowercasePassLookup.Resolved(_casing));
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

    [Fact]
    public async Task ASharedOnlySecondPartitionDoesNotDoubleCountResumedWords()
    {
        // Seed a parse-resume row for "balay" so partition 1 resumes 1 word.
        var fwPath = Path.Combine(_candidate, "project.fwdata");
        var sourceSha = BatchInvocationEvidence.DigestFile(fwPath);
        var execSha = BatchInvocationEvidence.DigestFile(_parser);
        var resumeKey = ParseResumeStore.Key(sourceSha, execSha,
            new PanGlossRequest.Batch(fwPath, ["balay"], TimeSpan.FromMilliseconds(700), new SIL.Motif.Contract.Assess.ParserWorkLimit(123))
            { ScreenFirst = true });
        var scratchDir = Path.Combine(_root, "resume-seed");
        Directory.CreateDirectory(scratchDir);
        var analysis = System.Text.Json.JsonSerializer.Serialize(new
        {
            schema = "pangloss.parse-analysis",
            schemaVersion = 1,
            index = 0,
            word = "balay",
            elapsedMs = 3,
            capped = false,
            timedOut = false,
            invalidShape = false,
            analyses = Array.Empty<object>(),
            unavailable = Array.Empty<string>(),
        });
        File.WriteAllText(Path.Combine(scratchDir, "out.tsv"), "0\tbalay\t3\tok\t-\t42\n");
        File.WriteAllText(Path.Combine(scratchDir, "analyses.jsonl"), analysis + "\n");
        ParseResumeStore.Keep(_paths.ParseResumeDirectory!, resumeKey, scratchDir, ["balay"],
            preferExisting: true, executableVersion: "fake", executablePath: _parser, warningsKnown: true);

        using var shared = SharedParses.Begin();
        var first = await RunAsync(123, "balay", "dula");
        Assert.Equal(1, first.Evidence.ResumedWords);

        var second = await RunAsync(123, "balay", "dula");
        Assert.NotEqual(first.Evidence.InvocationId, second.Evidence.InvocationId);
        Assert.Equal(0, second.Evidence.ResumedWords);
    }

    [Fact]
    public async Task ResumedWordsFromFirstPassSurviveStoredSampleRejectionSecondPass()
    {
        var fwPath = Path.Combine(_candidate, "project.fwdata");
        var sourceSha = BatchInvocationEvidence.DigestFile(fwPath);
        var execSha = BatchInvocationEvidence.DigestFile(_parser);
        var resumeKey = ParseResumeStore.Key(sourceSha, execSha,
            new PanGlossRequest.Batch(fwPath, ["balay", "dula"], TimeSpan.FromMilliseconds(700), new SIL.Motif.Contract.Assess.ParserWorkLimit(123))
            { ScreenFirst = true });
        var scratchDir = Path.Combine(_root, "resume-seed-rej");
        Directory.CreateDirectory(scratchDir);
        var analysis = System.Text.Json.JsonSerializer.Serialize(new
        {
            schema = "pangloss.parse-analysis",
            schemaVersion = 1,
            index = 0,
            word = "balay",
            elapsedMs = 3,
            capped = false,
            timedOut = false,
            invalidShape = false,
            analyses = Array.Empty<object>(),
            unavailable = Array.Empty<string>(),
        });
        File.WriteAllText(Path.Combine(scratchDir, "out.tsv"), "0\tbalay\t3\tok\t-\t42\n");
        File.WriteAllText(Path.Combine(scratchDir, "analyses.jsonl"), analysis + "\n");
        ParseResumeStore.Keep(_paths.ParseResumeDirectory!, resumeKey, scratchDir, ["balay"],
            executableVersion: "fake", executablePath: _parser, warningsKnown: true);

        // Offer "dula" and "kaon" from a prior Trial whose reading for "dula" disagrees with the fresh parse.
        var badMorph = new SIL.Motif.Contract.Responses.ParseWordEvidence(
            "pangloss.parse-analysis", 1, "dula", 3, false, false, false, [], []);
        var priorRun = new BatchInvocationEvidence("prior", fwPath, sourceSha, execSha,
            fwPath, sourceSha, fwPath, sourceSha, fwPath, sourceSha, 700,
            new SIL.Motif.Contract.Assess.ParserWorkLimit(123), 1)
        { GrammarExportFormat = GrammarExportFormats.ForPath(fwPath), ExecutableVersion = "fake" };
        var stored = new StoredParses("digest", "job/prior",
        [
            (new AssessedWord("dula", "no-analysis", []) { Morphology = badMorph, ParserWork = 10 }, priorRun),
            (new AssessedWord("kaon", "no-analysis", []) { Morphology = badMorph with { Word = "kaon" }, ParserWork = 10 }, priorRun),
        ]);

        var assessor = new PanGlossAssessor(_paths, _invoker, BatchInvocationEvidence.DigestFile, (_, _) => new LowercasePassLookup.Resolved(_casing));
        var produced = await assessor.ProduceAsync(new AssessmentScope.Words(["balay", "dula", "kaon"], [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(700), 123), _candidate, null, null, CancellationToken.None,
            null, null, null, stored);
        var coverage = produced.Single(item => item.Kind == AssessmentKind.Coverage);
        coverage.ArtifactLease?.Dispose();

        Assert.True(stored.Rejected);
        Assert.Equal(1, coverage.Invocation!.ResumedWords);
    }
}
