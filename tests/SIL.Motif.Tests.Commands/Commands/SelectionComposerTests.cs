using SIL.Motif.Host.Assess;
using SIL.LCModel;
using System.Text.Json;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="SelectionComposer"/> against each of the four agreed sources (design decision 4) in
/// isolation, their union, and both of its Refusal codes.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SelectionComposerTests : IDisposable
{
    private static readonly SelectionRequest NoSources = new(false, [], [], false, null);

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-selection-composer-" + Guid.NewGuid().ToString("N"));
    private readonly LcmCache _cache;
    private readonly SeededText _text;
    private readonly List<MotifDatabase> _databases = [];

    public SelectionComposerTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        _cache = pristine.NewScratch();
        _text = SeededProject.SeedText(_cache, pristine.Seed);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
        // An open store keeps its pooled database handles, which Windows will not let a delete pass.
        foreach (var database in _databases) database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void ATextTheRequestExcludesContributesNoWordsAndIsNamedInTheDescriptor()
    {
        // The request the grammar check and an Assess of the default Selection both build from the saved Selection.
        var extra = SeededProject.SeedExtraText(_cache, "Extra Text", "mobilesandy");

        var outcome = SelectionComposer.Compose(_cache,
            NoSources with { ExcludedTextIds = [extra] }, NewRepository());

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.DoesNotContain("mobilesandy", outcome.Value!.Selection.Words);
        Assert.Contains(SeededProject.AnalysedWordForm, outcome.Value.Selection.Words);
        Assert.Equal([_text.TextId], outcome.Value.Descriptor.TextIds);
        Assert.Equal([extra], outcome.Value.Descriptor.ExcludedTextIds);
        var withExtra = SelectionComposer.Compose(_cache, NoSources with { TextIds = [extra] }, NewRepository());
        Assert.Contains("mobilesandy", withExtra.Value!.Selection.Words);
    }

    [Fact]
    public void SelectingARepeatedWordDoesNotBuildItsMorphologyAtEveryOccurrence()
    {
        var segment = _cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(_text.FirstSegmentId);
        var analysis = segment.AnalysesRS[0];
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            segment.AnalysesRS.Clear();
            for (var index = 0; index < 2000; index++) segment.AnalysesRS.Add(analysis);
        });
        var request = NoSources with { TextIds = [_text.TextId] };
        var repository = NewRepository();
        Assert.True(SelectionComposer.Compose(_cache, request, repository).Succeeded);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var outcome = SelectionComposer.Compose(_cache, request, repository);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(outcome.Succeeded);
        Assert.Equal(SeededWordsOrdinal, outcome.Value!.Selection.Words);
        Assert.Equal(2001, Assert.Single(outcome.Value.Projection.Provenance).Count);
        Assert.True(allocated < 1048576, $"Selecting 2,001 occurrences allocated {allocated / 1048576d:F2} MiB");
        before = GC.GetAllocatedBytesForCurrentThread();
        var counts = SIL.Motif.Host.Texts.TextOccurrenceReader.Read(_cache, [_text.TextId]);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(2001, counts.TotalOccurrences);
        Assert.Equal(2000, counts.InterlinearizedOccurrences);
        Assert.True(allocated < 1048576, $"Counting 2,001 occurrences allocated {allocated / 1048576d:F2} MiB");
    }

    [Fact]
    public void AllWordformsSourceContributesEveryProjectWordform()
    {
        var outcome = SelectionComposer.Compose(_cache, NoSources with { AllWordforms = true }, NewRepository());

        Assert.True(outcome.Succeeded);
        Assert.Equal(SeededWordsOrdinal, outcome.Value!.Selection.Words);
        var entry = Assert.Single(outcome.Value.Projection.Provenance);
        Assert.Equal(new SelectionProvenanceEntry("all-wordforms", 2), entry);
    }

    [Fact]
    public void AllWordformsMeasuresTheInventoryEvenWhenTextsUseFewerWordforms()
    {
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var factory = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
            foreach (var form in new[] { "unusedone", "unusedtwo", "unusedthree" })
                factory.Create(SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, _cache.DefaultVernWs));
        });
        var inventory = WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, _cache);

        var fromTexts = SelectionComposer.Compose(_cache, NoSources with { TextIds = [_text.TextId] }, NewRepository());
        var all = SelectionComposer.Compose(_cache, NoSources with { AllWordforms = true }, NewRepository());

        Assert.True(fromTexts.Succeeded && all.Succeeded);
        Assert.True(fromTexts.Value!.Selection.Words.Count < all.Value!.Selection.Words.Count);
        Assert.Equal(inventory.Count, all.Value.Selection.Words.Count);
        var population = WordPopulation.ForAssess(null, all.Value.Selection.Words.Count, all.Value.Projection.Provenance);
        Assert.Equal(new WordPopulation("all wordforms", inventory.Count, population.Source), population);
        Assert.Contains("wordform inventory", population.Source);
    }

    [Fact]
    public void ForTrialReportsNoCountUntilTheTrialHasMeasuredItsWords()
    {
        var queued = WordPopulation.ForTrial(TrialWordScope.AllWords, false, WordPopulation.MeasuredUnion(false, [["a", "b"]]));
        Assert.Null(queued.Count);
        Assert.Equal("pending", queued.State);
        Assert.Equal("all wordforms", queued.Name);

        var done = WordPopulation.ForTrial(TrialWordScope.ChosenWords, false, WordPopulation.MeasuredUnion(true, [["a", "b"]]));
        Assert.Equal(2, done.Count);
        Assert.Equal("measured", done.State);
        Assert.Equal("Trial sample", done.Name);
        Assert.Equal("working set", WordPopulation.ForTrial(TrialWordScope.ChosenWords, true, 3).Name);
        Assert.Equal("default Selection", WordPopulation.ForTrial(TrialWordScope.DefaultSelection, false, 3).Name);
    }

    [Fact]
    public void ForTrialCountsThePartitionUnionOnceNotTheirSum()
    {
        IReadOnlyList<string>[] partitions = [["a", "b", "c"], ["c", "d"], ["a"]];

        Assert.Equal(4, WordPopulation.MeasuredUnion(true, partitions));
        Assert.Null(WordPopulation.MeasuredUnion(true, []));
    }

    [Fact]
    public void SelectionCreateDeduplicatesSoTheComposedCountIsDistinct()
    {
        var selection = Selection.Create("x", ["b", "a", "b", "a"]);

        Assert.Equal(["a", "b"], selection.Words);
    }

    [Fact]
    public void TextsSourceContributesOnlyTheChosenTextsWordforms()
    {
        var outcome = SelectionComposer.Compose(
            _cache, NoSources with { TextIds = [_text.TextId] }, NewRepository());

        Assert.True(outcome.Succeeded);
        Assert.Equal(SeededWordsOrdinal, outcome.Value!.Selection.Words);
        var entry = Assert.Single(outcome.Value.Projection.Provenance);
        Assert.Equal(new SelectionProvenanceEntry("texts", 2), entry);
    }

    [Fact]
    public void UnknownTextIdIsRefused()
    {
        var missing = Guid.NewGuid();
        var outcome = SelectionComposer.Compose(_cache, NoSources with { TextIds = [missing] }, NewRepository());

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.text-not-found", outcome.Refusal!.Code);
        Assert.Equal(missing.ToString("D"), outcome.Refusal.Facts["textId"]);
    }

    [Fact]
    public void PastedWordsSourceTrimsDropsBlankLinesAndNormalizesToNfd()
    {
        const string precomposed = "café"; // one precomposed code point (U+00E9)
        const string decomposed = "café"; // "e" + COMBINING ACUTE ACCENT: the NFD form
        var request = NoSources with { Words = ["  " + precomposed + "  ", "", "   ", "word"] };

        var outcome = SelectionComposer.Compose(_cache, request, NewRepository());

        Assert.True(outcome.Succeeded);
        Assert.Contains(decomposed, outcome.Value!.Selection.Words);
        Assert.DoesNotContain(precomposed, outcome.Value.Selection.Words);
        var entry = Assert.Single(outcome.Value.Projection.Provenance);
        Assert.Equal(new SelectionProvenanceEntry("pasted-words", 2), entry);
    }

    [Fact]
    public void CombiningAllWordformsAndTextsDeduplicatesTheOverlapOrdinally()
    {
        var request = NoSources with { AllWordforms = true, TextIds = [_text.TextId] };

        var outcome = SelectionComposer.Compose(_cache, request, NewRepository());

        Assert.True(outcome.Succeeded);
        // Both sources see the same two project wordforms; the final list still has only two entries.
        Assert.Equal(SeededWordsOrdinal, outcome.Value!.Selection.Words);
        Assert.Equal(2, outcome.Value.Projection.Provenance.Count);
        Assert.All(outcome.Value.Projection.Provenance, entry => Assert.Equal(2, entry.Count));
    }

    [Fact]
    public void RetryFailedSourceContributesTheNewestRunsNoAnalysisAndSkippedWords()
    {
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "run-older", "2020-01-01T00:00:00Z", CurrentBaselineToken,
            ("stale-failure", WordOutcome.NoAnalysis, 0));
        RecordParseTimeRunWithBaseline(repository, "run-newest", "2020-01-02T00:00:00Z", CurrentBaselineToken,
            ("ok", WordOutcome.Analysed, 0), ("bad", WordOutcome.NoAnalysis, 0),
            ("gone", WordOutcome.Skipped, 0), ("slow", WordOutcome.TimedOut, 5000));

        var outcome = SelectionComposer.Compose(_cache,
            NoSources with { RetryFailed = true, RetrySourceAssessmentId = "run-newest" }, repository,
            CurrentBaselineToken);

        Assert.True(outcome.Succeeded);
        Assert.Equal(["bad", "gone"], outcome.Value!.Selection.Words);
        var entry = Assert.Single(outcome.Value.Projection.Provenance);
        Assert.Equal(new SelectionProvenanceEntry("retry-failed", 2), entry);
    }

    [Fact]
    public void RetryWorkOverSourceContributesWordsStrictlyAboveTheThreshold()
    {
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "run-1", "2020-01-01T00:00:00Z", CurrentBaselineToken,
            ("ok", WordOutcome.Analysed, 50), ("bad", WordOutcome.NoAnalysis, 0),
            ("slow", WordOutcome.TimedOut, 5000));

        var outcome = SelectionComposer.Compose(
            _cache, NoSources with { RetryWorkOver = 500, RetrySourceAssessmentId = "run-1" },
            repository, CurrentBaselineToken);

        Assert.True(outcome.Succeeded);
        Assert.Equal(["slow"], outcome.Value!.Selection.Words);
        var entry = Assert.Single(outcome.Value.Projection.Provenance);
        Assert.Equal(new SelectionProvenanceEntry("retry-work-over", 1), entry);
    }

    [Fact]
    public void RetryWorkUsesStepsRatherThanElapsedTimeAndIgnoresMissingCounts()
    {
        var repository = NewRepository();
        var words = new[]
        {
            new AssessedWord("quick", "analysed", [], 1) { ParserWork = 501 },
            new AssessedWord("slow", "analysed", [], 9000) { ParserWork = 2 },
            new AssessedWord("equal", "analysed", [], 8000) { ParserWork = 500 },
            new AssessedWord("unknown", "analysed", [], 9000),
        };
        repository.Record(new NewAssessmentRecord("work", null, null, "test", "ParseTime", "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("run", words.Select(word => word.Word)), "none", "1"),
            CurrentBaselineToken, "outcome", "semantic", "grammar", "model", "pipeline", 0,
            new AssessmentRecordMaterial.Words(words, null, null, [])));

        var result = SelectionComposer.Compose(_cache,
            NoSources with { RetryWorkOver = 500, RetrySourceAssessmentId = "work" }, repository, CurrentBaselineToken);
        Assert.True(result.Succeeded);
        Assert.Equal(["quick"], result.Value!.Selection.Words);
        var invalid = SelectionComposer.Compose(_cache,
            NoSources with { RetryWorkOver = -1, RetrySourceAssessmentId = "work" }, repository, CurrentBaselineToken);
        Assert.False(invalid.Succeeded);
        Assert.Equal("selection.retry-work-invalid", invalid.Refusal!.Code);
    }

    [Fact]
    public void RetrySourceMustMatchTheBaselineBeingMeasured()
    {
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "source", "2020-01-01T00:00:00Z", OtherBaselineToken,
            ("retry", WordOutcome.NoAnalysis, 0));

        var outcome = SelectionComposer.Compose(_cache,
            NoSources with { RetryFailed = true, RetrySourceAssessmentId = "source" }, repository, CurrentBaselineToken);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.retry-source-mismatch", outcome.Refusal!.Code);
    }

    [Fact]
    public void RetrySourceMustBeBaselineParseTimeWithoutProposal()
    {
        using var database = NewDatabase();
        var repository = new AssessmentRepository(database);
        var proposalId = CanonicalId.Mint("proposal/");
        new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(
            proposalId, "sha256:" + new string('2', 64), "{}", "proposed", null, null, null));
        RecordRetryCandidate(repository, "wrong-kind", "2020-01-01T00:00:00Z", CurrentBaselineToken,
            "ObjectTiming", null, ("word", WordOutcome.NoAnalysis, 0));
        RecordRetryCandidate(repository, "proposal", "2020-01-02T00:00:00Z", CurrentBaselineToken,
            "ParseTime", proposalId, ("word", WordOutcome.NoAnalysis, 0));

        var wrongKind = SelectionComposer.Compose(_cache,
            NoSources with { RetryFailed = true, RetrySourceAssessmentId = "wrong-kind" }, repository,
            CurrentBaselineToken);
        var proposal = SelectionComposer.Compose(_cache,
            NoSources with { RetryFailed = true, RetrySourceAssessmentId = "proposal" }, repository,
            CurrentBaselineToken);

        Assert.False(wrongKind.Succeeded);
        Assert.Equal("selection.retry-source-invalid", wrongKind.Refusal!.Code);
        Assert.False(proposal.Succeeded);
        Assert.Equal("selection.retry-source-invalid", proposal.Refusal!.Code);
    }

    [Fact]
    public void RetryProjectIdentityCanonicalizesTheLoadedProjectsGuid()
    {
        var token = CurrentBaselineToken.Replace(_cache.LangProject.Guid.ToString("D"),
            "{" + _cache.LangProject.Guid.ToString("D").ToUpperInvariant() + "}", StringComparison.Ordinal);
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "same-project", "2020-01-01T00:00:00Z", token,
            ("word", WordOutcome.NoAnalysis, 0));
        var outcome = SelectionComposer.Compose(_cache,
            NoSources with { RetryFailed = true, RetrySourceAssessmentId = "same-project" }, repository, token);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["word"], outcome.Value!.Selection.Words);
    }

    [Fact]
    public void RetrySourceProjectMustMatchTheLoadedProject()
    {
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "foreign-project", "2020-01-01T00:00:00Z",
            ForeignProjectBaselineToken, ("word", WordOutcome.NoAnalysis, 0));

        var outcome = SelectionComposer.Compose(_cache,
            NoSources with { RetryFailed = true, RetrySourceAssessmentId = "foreign-project" }, repository,
            ForeignProjectBaselineToken);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.retry-source-project-mismatch", outcome.Refusal!.Code);
    }

    [Fact]
    public void RetryRequiresAnExplicitSourceAssessment()
    {
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "matching", "2020-01-01T00:00:00Z", CurrentBaselineToken,
            ("matching-word", WordOutcome.NoAnalysis, 0));
        RecordParseTimeRunWithBaseline(repository, "stale", "2020-01-02T00:00:00Z", OtherBaselineToken,
            ("stale-word", WordOutcome.NoAnalysis, 0));

        var outcome = SelectionComposer.Compose(_cache, NoSources with { RetryFailed = true }, repository,
            CurrentBaselineToken);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.retry-source-required", outcome.Refusal!.Code);
    }

    // The point: the number, not just its presence, decides which words come back (see the plan's problem 1).
    [Fact]
    public void TwoDifferentThresholdsSelectDifferentWords()
    {
        var repository = NewRepository();
        RecordParseTimeRunWithBaseline(repository, "run-1", "2020-01-01T00:00:00Z", CurrentBaselineToken,
            ("fast", WordOutcome.Analysed, 50), ("medium", WordOutcome.Analysed, 600),
            ("slow", WordOutcome.TimedOut, 5000));

        var lowThreshold = SelectionComposer.Compose(
            _cache, NoSources with { RetryWorkOver = 500, RetrySourceAssessmentId = "run-1" },
            repository, CurrentBaselineToken);
        var highThreshold = SelectionComposer.Compose(
            _cache, NoSources with { RetryWorkOver = 1000, RetrySourceAssessmentId = "run-1" },
            repository, CurrentBaselineToken);

        Assert.True(lowThreshold.Succeeded);
        Assert.True(highThreshold.Succeeded);
        Assert.Equal(["medium", "slow"], lowThreshold.Value!.Selection.Words);
        Assert.Equal(["slow"], highThreshold.Value!.Selection.Words);
    }

    [Fact]
    public void EmptySelectionIsRefused()
    {
        var outcome = SelectionComposer.Compose(_cache, NoSources, NewRepository());

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.empty", outcome.Refusal!.Code);
    }

    [Fact]
    public void ExtraRetrySourceWithoutRetryIsRefused()
    {
        var outcome = SelectionComposer.Compose(_cache,
            NoSources with { Words = ["word"], RetrySourceAssessmentId = "source" }, NewRepository(),
            CurrentBaselineToken);

        Assert.False(outcome.Succeeded);
        Assert.Equal("selection.retry-source-without-retry", outcome.Refusal!.Code);
    }

    [Fact]
    public void CanonicalEquivalentRequestsShareDescriptorDigest()
    {
        var first = SelectionComposer.Compose(_cache,
            NoSources with { TextIds = [_text.TextId, _text.TextId], Words = [" café ", "word"] },
            NewRepository());
        var second = SelectionComposer.Compose(_cache,
            NoSources with { TextIds = [_text.TextId], Words = ["café", " word "] },
            NewRepository());

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.Equal(first.Value!.Descriptor.DescriptorSha256, second.Value!.Descriptor.DescriptorSha256);
        Assert.Equal(first.Value.Descriptor.PastedWords, second.Value.Descriptor.PastedWords);
    }

    private static string[] SeededWordsOrdinal =>
        new[] { SeededProject.AnalysedWordForm, SeededProject.UnanalysedWordForm }
            .OrderBy(word => word, StringComparer.Ordinal)
            .ToArray();

    private IAssessmentRepository NewRepository()
    {
        return new AssessmentRepository(NewDatabase());
    }

    private MotifDatabase NewDatabase()
    {
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        var database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _databases.Add(database);
        return database;
    }

    private string CurrentBaselineToken => JsonSerializer.Serialize(
        new BaselineToken(_cache.LangProject.Guid.ToString("D"),
            "sha256:" + new string('a', 64), "projection-1", "2020-01-01T00:00:00Z",
            "sha256:" + new string('b', 64)), MotifJson.CreateOptions());

    private string OtherBaselineToken => JsonSerializer.Serialize(
        new BaselineToken(Guid.NewGuid().ToString("D"),
            "sha256:" + new string('a', 64), "projection-1", "2020-01-01T00:00:00Z",
            "sha256:" + new string('c', 64)), MotifJson.CreateOptions());

    private string ForeignProjectBaselineToken => JsonSerializer.Serialize(
        new BaselineToken("00000000-0000-0000-0000-000000000001",
            "sha256:" + new string('a', 64), "projection-1", "2020-01-01T00:00:00Z",
            "sha256:" + new string('b', 64)), MotifJson.CreateOptions());

    private static void RecordParseTimeRunWithBaseline(
        IAssessmentRepository repository, string assessmentId, string savedUtc, string baselineToken,
        params (string Word, WordOutcome Outcome, int ElapsedMs)[] words)
        => RecordRetryCandidate(repository, assessmentId, savedUtc, baselineToken, "ParseTime", null, words);

    private static void RecordRetryCandidate(
        IAssessmentRepository repository, string assessmentId, string savedUtc, string baselineToken,
        string kind, CanonicalId? proposalId, params (string Word, WordOutcome Outcome, int ElapsedMs)[] words)
    {
        var assessedWords = words
            .Select(w => new AssessedWord(w.Word, w.Outcome.ToStoredOutcome(), Array.Empty<ParsedAnalysis>(), w.ElapsedMs) { ParserWork = w.ElapsedMs })
            .ToList();

        repository.Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: proposalId,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: kind,
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("run", words.Select(w => w.Word)), "whitespace-and-punctuation", "1"),
            BaselineToken: baselineToken,
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(assessedWords, null, null, []),
            SavedUtc: savedUtc
        ));
    }
}
