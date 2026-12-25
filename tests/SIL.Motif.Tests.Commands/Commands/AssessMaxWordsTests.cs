using System.Text.Json;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AssessMaxWordsTests : IClassFixture<DeterministicAssessCommandTests.SeededTemplate>, IDisposable
{
    private readonly DeterministicAssessCommandTests.SeededTemplate _template;
    private readonly string _managedRoot = MachineScope.Scratch("SIL.Motif.AssessMaxWordsTests", Guid.NewGuid().ToString("N"));
    private readonly List<string> _dirs = [];

    public AssessMaxWordsTests(DeterministicAssessCommandTests.SeededTemplate template) => _template = template;

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, true); }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { }
        }
        try { Directory.Delete(_managedRoot, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private string CopyProject()
    {
        var copy = Directory.CreateTempSubdirectory("motif-assess-maxwords-").FullName;
        _dirs.Add(copy);
        CopyDirectory(_template.SourceDir, copy);
        return Path.Combine(copy, _template.FwDataFileName);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var sub in Directory.EnumerateDirectories(source))
            CopyDirectory(sub, Path.Combine(destination, Path.GetFileName(sub)));
    }

    private static FakeAssessor MakeAssessor(List<IReadOnlyList<string>> calls) =>
        new("fake", [AssessmentKind.Coverage], rawForScope: (scope, _, _) =>
        {
            calls.Add([.. scope.WordForms]);
            return new AssessmentRaw.WordMeasurements(
                scope.WordForms.Select(w => new AssessedWord(w, "analysed", [], 1)).ToArray());
        })
        {
            CaptureEvidence = (scope, _) => new BatchInvocationEvidence(
                CanonicalId.Mint("invocation/").Value, null,
                "sha256:" + new string('a', 64), "sha256:" + new string('b', 64),
                null, "sha256:" + new string('c', 64),
                null, "sha256:" + new string('d', 64),
                null, "sha256:" + new string('e', 64),
                null, scope.PerWordParserWorkLimit, 1),
        };

    private sealed class FakeInvoker : IPanGlossInvoker
    {
        public bool ExecutableMissing => false;

        public Task<PanGlossOutcome> RunAsync(
            PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null) =>
            Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Completed(string.Empty, string.Empty, TimeSpan.Zero));
    }

    [Fact]
    public void FullCoverageAssessmentSurvivesLaterLimitedRunAndCountsNotParsedSeparately()
    {
        var fwDataPath = CopyProject();
        var managedRoot = Path.Combine(_managedRoot, Guid.NewGuid().ToString("N"));
        var calls = new List<IReadOnlyList<string>>();
        var assessor = MakeAssessor(calls);
        var allSelection = new SelectionRequest(AllWordforms: true, [], [], false, null);

        // First run: full Coverage Assessment (all wordforms).
        var full = AssessCommand.Run(
            new AssessRequest(fwDataPath, allSelection, MaxWords: "all"),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.True(full.Succeeded, full.Refusal?.Message);
        var fullId = Assert.Single(full.Value!.AssessmentIds);
        var fullWordCount = full.Value.Words.Count;
        Assert.True(fullWordCount >= 2, $"Expected at least 2 wordforms, found {fullWordCount}.");

        // Second run: limited run with max-words = 1.
        var limited = AssessCommand.Run(
            new AssessRequest(fwDataPath, allSelection, MaxWords: "1", Seed: 5),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.True(limited.Succeeded, limited.Refusal?.Message);
        Assert.Empty(limited.Value!.AssessmentIds);
        Assert.Empty(limited.Value.Measurements);
        Assert.NotNull(limited.Value.ParseLimit);
        Assert.True(limited.Value.ParseLimit!.Limited);
        Assert.False(limited.Value.ParseLimit.Saved);
        Assert.Equal(fullWordCount - 1, limited.Value.Counts.NotParsed);
        Assert.Equal(fullWordCount, limited.Value.Counts.Words);
        Assert.Equal(limited.Value.Selection.Words.Count, limited.Value.SelectionDescriptor!.ResolvedWords.Count);
        Assert.Contains("not parsed", limited.Value.CompletionSummary, StringComparison.Ordinal);

        var notParsedRows = limited.Value.Words.Where(w => w.Outcome == ReadingStates.NotParsed).ToList();
        Assert.Equal(fullWordCount - 1, notParsedRows.Count);
        Assert.All(notParsedRows, row => Assert.False(row.IsIncomplete));

        // Verify the full Coverage Assessment survived untouched and is still the latest Baseline Assessment.
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var repo = new AssessmentRepository(database);
        var baselineTokenJson = JsonSerializer.Serialize(full.Value.Baseline.Token, MotifJson.CreateOptions());
        var latest = repo.ReadLatestBaselineAssessment(AssessmentKind.Coverage.ToStoredKind(), baselineTokenJson);
        Assert.NotNull(latest);
        Assert.Equal(fullId, latest!.AssessmentId);
        Assert.Equal(fullWordCount, latest.Words!.Count);
    }

    [Fact]
    public void LimitedRunRefusesToReplaceFullAssessment()
    {
        var fwDataPath = CopyProject();
        var managedRoot = Path.Combine(_managedRoot, Guid.NewGuid().ToString("N"));
        var calls = new List<IReadOnlyList<string>>();
        var assessor = MakeAssessor(calls);
        var allSelection = new SelectionRequest(AllWordforms: true, [], [], false, null);

        var full = AssessCommand.Run(
            new AssessRequest(fwDataPath, allSelection, MaxWords: "all"),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.True(full.Succeeded, full.Refusal?.Message);
        var fullId = Assert.Single(full.Value!.AssessmentIds);

        var replaced = AssessCommand.Run(
            new AssessRequest(fwDataPath, allSelection, ReplaceAssessmentId: fullId, MaxWords: "1"),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.False(replaced.Succeeded);
        Assert.Equal("assess.invalid-replacement", replaced.Refusal!.Code);
    }

    [Fact]
    public void LimitBelowExplicitWordsStillParsesAllExplicitWords()
    {
        var fwDataPath = CopyProject();
        var managedRoot = Path.Combine(_managedRoot, Guid.NewGuid().ToString("N"));
        var calls = new List<IReadOnlyList<string>>();
        var assessor = MakeAssessor(calls);
        var explicitWords = new[] { "alpha", "beta", "gamma", "delta" };

        var outcome = AssessCommand.Run(
            new AssessRequest(fwDataPath, new SelectionRequest(false, [], explicitWords, false, null), MaxWords: "2"),
            managedRoot, assessor, new FakeInvoker(), null, CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var called = Assert.Single(calls);
        foreach (var word in explicitWords)
            Assert.Contains(word, called);
        Assert.Equal(0, outcome.Value!.Counts.NotParsed);
    }

    [Fact]
    public void NotParsedIsCountedSeparatelyInAssessmentCountsAndSummary()
    {
        var rows = new[]
        {
            new AssessmentWordResult("w1", "analysed", false, "Search completed", 1),
            new AssessmentWordResult("w2", "no-analysis", false, "Search completed", 1),
            new AssessmentWordResult("w3", ReadingStates.NotParsed, false, "Not parsed (max-words limit)", null),
            new AssessmentWordResult("w4", ReadingStates.NotParsed, false, "Not parsed (max-words limit)", null),
        };

        var counts = AssessmentCounts.Of(rows);
        Assert.Equal(new AssessmentCounts(4, 1, 1, 0, 0, 0, Accepted: 0, GuessOnly: 1, NotParsed: 2), counts);
        Assert.Contains("2 not parsed.", AssessmentWordRows.CompletionSummary(rows), StringComparison.Ordinal);
    }
}
