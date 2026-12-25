using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Queries;

public sealed class AssessmentAggregateReadTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-agg-read-");
    private readonly MotifDatabase _database;
    private readonly AssessmentRepository _repository;
    private readonly string _fwDataPath;

    public AssessmentAggregateReadTests()
    {
        Directory.CreateDirectory(_root);
        _fwDataPath = Path.Combine(_root, "agg.fwdata");
        var project = new ProjectLocator(_fwDataPath, "agg");
        _database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project),
            project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        _repository = new AssessmentRepository(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void EstimateMatchesFullReadWithNoCoverageOrUnusableTimes()
    {
        Record("correctness-only", "2026-01-01T00:00:00Z", [Word("a", 15, 100)], kind: "Correctness");
        AssertEstimateParity(10, expectZeroDeserialized: true);

        Record("unusable", "2026-01-02T00:00:00Z",
            [Word("a", null, 100), Word("b", 0, 100), Word("c", 0, null)]);
        var estimate = AssertEstimateParity(10, expectZeroDeserialized: true);
        Assert.Equal("no stored parse time", estimate["basis"]!.GetValue<string>());
    }

    [Fact]
    public void EstimateCountsEveryWordWithPositiveTimeRegardlessOfParserWork()
    {
        Record("standalone", "2026-01-01T00:00:00Z",
        [
            Word("a", 10, 500),
            Word("b", 20, null),
            Word("c", 30, 0),
            Word("d", 0, 900),
            Word("e", null, 900),
        ]);

        var estimate = AssertEstimateParity(100, expectZeroDeserialized: true);
        Assert.Equal("baseline parse time", estimate["basis"]!.GetValue<string>());
        Assert.Equal(20d, estimate["msPerWord"]!.GetValue<double>());
        Assert.Equal(2d, estimate["seconds"]!.GetValue<double>());
    }

    [Fact]
    public void EstimateHandlesSharedWordSetAndDeltaChainsAndDeserializesNoWord()
    {
        var sharedWords = new[]
        {
            Word("s1", 12, 100),
            Word("s2", 18, null),
        };
        _repository.RecordBatch(
        [
            New("shared-correctness", "2026-01-01T00:00:00Z", sharedWords, "Correctness"),
            New("shared-coverage", "2026-01-01T00:00:00Z", sharedWords),
        ]);
        Assert.Equal(_repository.WordSetOwnerOf("shared-correctness"), _repository.WordSetOwnerOf("shared-coverage"));
        AssertEstimateParity(50, expectZeroDeserialized: true);

        // Delta inheriting base words with all times recorded uses RunElapsedMs / count.
        var baseWords = Enumerable.Range(0, 30)
            .Select(i => CorrectnessFixture.Word($"w{i:D2}", true) with { ElapsedMs = 10 + i, ParserWork = 500 + i })
            .ToList();
        Record("base", "2026-01-02T00:00:00Z", baseWords);
        AssertEstimateParity(25, expectZeroDeserialized: true);

        var delta1 = baseWords.ToList();
        delta1[0] = delta1[0] with { ElapsedMs = 100, ParserWork = 900 };
        delta1[1] = delta1[1] with { ElapsedMs = 200, ParserWork = null };
        Record("delta-1", "2026-01-03T00:00:00Z", delta1, baseId: "base");
        Assert.Equal("base", _repository.GetHeader("delta-1")!.BaseAssessmentId);
        Assert.Contains(_repository.Get("delta-1").Words!, w => w.TimeNotKept);
        AssertEstimateParity(25, expectZeroDeserialized: true);

        // Second delta in chain with an untimed word yields null mean (RunElapsedMs is null).
        var delta2 = delta1.ToList();
        delta2[2] = delta2[2] with { ElapsedMs = null, ParserWork = 777 };
        Record("delta-2", "2026-01-04T00:00:00Z", delta2, baseId: "delta-1");
        Assert.Equal("delta-1", _repository.GetHeader("delta-2")!.BaseAssessmentId);
        var untimedEstimate = AssertEstimateParity(25, expectZeroDeserialized: true);
        Assert.Equal("no stored parse time", untimedEstimate["basis"]!.GetValue<string>());

        // Delta where every base word is overridden (TimeNotKept is false for every word) averages ElapsedMs > 0.
        var fullOverride = baseWords.Select((w, i) => w with
        {
            ElapsedMs = 50 + i,
            ParserWork = i % 2 == 0 ? 1000 : null,
        }).ToList();
        fullOverride.Add(Word("extra", 90, null));
        Record("delta-all-changed", "2026-01-05T00:00:00Z", fullOverride, baseId: "base");
        Assert.Equal("base", _repository.GetHeader("delta-all-changed")!.BaseAssessmentId);
        Assert.DoesNotContain(_repository.Get("delta-all-changed").Words!, w => w.TimeNotKept);
        var overrideEstimate = AssertEstimateParity(25, expectZeroDeserialized: true);
        Assert.Equal("baseline parse time", overrideEstimate["basis"]!.GetValue<string>());
    }

    [Fact]
    public void BaselineOutcomeSummariesMatchFullReadAcrossStandaloneSharedAndDeltaChains()
    {
        // Empty store.
        AssertOutcomeSummariesParity();

        var standalone = new[]
        {
            Word("a", 10, 100, WordOutcome.Analysed),
            Word("b", 10, 100, WordOutcome.NoAnalysis),
            Word("c", 10, 100, WordOutcome.TimedOut),
            Word("d", 10, 100, WordOutcome.Capped),
            Word("e", 10, 100, WordOutcome.MemoryCapped),
            Word("f", 10, 100, WordOutcome.Skipped),
        };
        Record("standalone", "2026-01-01T00:00:00.0000000Z", standalone);

        // Shared word set between Correctness and Coverage.
        var shared = new[]
        {
            Word("s1", 5, 50, WordOutcome.Analysed),
            Word("s2", 5, 50, WordOutcome.TimedOut),
            Word("s3", 5, 50, WordOutcome.Skipped),
        };
        _repository.RecordBatch(
        [
            New("shared-correctness", "2026-01-02T00:00:00.0000000Z", shared, "Correctness"),
            New("shared-coverage", "2026-01-02T00:00:00.0000000Z", shared),
        ]);

        // Multi-layer delta chain changing outcomes and adding/removing words.
        var baseWords = Enumerable.Range(0, 30)
            .Select(i => Word($"w{i:D2}", 10, 100, (i % 6) switch
            {
                0 => WordOutcome.Analysed,
                1 => WordOutcome.NoAnalysis,
                2 => WordOutcome.TimedOut,
                3 => WordOutcome.Capped,
                4 => WordOutcome.MemoryCapped,
                _ => WordOutcome.Skipped,
            }))
            .ToList();
        Record("base", "2026-01-03T00:00:00.0000000Z", baseWords);

        var delta1 = baseWords.ToList();
        delta1[0] = delta1[0] with { Outcome = WordOutcome.TimedOut.ToStoredOutcome() };
        delta1[2] = delta1[2] with { Outcome = WordOutcome.Analysed.ToStoredOutcome() };
        delta1[3] = delta1[3] with { Outcome = WordOutcome.Skipped.ToStoredOutcome() };
        delta1.Add(Word("added-1", 12, 200, WordOutcome.MemoryCapped));
        Record("delta-1", "2026-01-04T00:00:00.0000000Z", delta1, baseId: "base");
        Assert.Equal("base", _repository.GetHeader("delta-1")!.BaseAssessmentId);

        var delta2 = delta1.ToList();
        delta2[5] = delta2[5] with { Outcome = WordOutcome.NoAnalysis.ToStoredOutcome() };
        delta2[0] = delta2[0] with { Outcome = WordOutcome.Skipped.ToStoredOutcome() };
        delta2.Add(Word("added-2", 8, 120, WordOutcome.Analysed));
        Record("delta-2", "2026-01-05T00:00:00.0000000Z", delta2, baseId: "delta-1");
        Assert.Equal("delta-1", _repository.GetHeader("delta-2")!.BaseAssessmentId);

        // A proposal Assessment must be excluded from Baseline summaries.
        var proposal = CanonicalId.Mint("proposal/");
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
            command.Parameters.AddWithValue("$id", proposal.Value);
            command.ExecuteNonQuery();
        }
        _repository.Record(New("proposal-cov", "2026-01-06T00:00:00.0000000Z", [Word("p", 1, 1)], "Coverage") with
        {
            ProposalId = proposal,
            ProposalIntentDigest = "sha256:intent",
        });

        AssertOutcomeSummariesParity();

        // ProjectHistoryQuery itself must deserialize zero words and match full-read summaries.
        File.WriteAllText(_fwDataPath, "");
        using var reads = RepositoryReadCounters.BeginScope();
        var history = ProjectHistoryQuery.Query(new ProjectHistoryRequest(_fwDataPath));
        Assert.True(history.Succeeded, history.Refusal?.Message);
        Assert.Equal(0, reads.Snapshot().RecordsDeserialized);

        var fullRead = _repository.ListBaselineAssessments(AssessmentKind.Coverage.ToStoredKind());
        var expectedSummaries = fullRead
            .OrderByDescending(r => DateTimeOffset.ParseExact(r.SavedUtc, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind))
            .Select(r =>
            {
                var (c, i, s) = ClassifyFull(r.Words!);
                return AssessmentWordRows.CompletionSummary(c, i, s);
            })
            .ToArray();
        Assert.Equal(expectedSummaries, history.Value!.Entries.Select(e => e.Summary).ToArray());
    }

    private void AssertOutcomeSummariesParity()
    {
        var kind = AssessmentKind.Coverage.ToStoredKind();
        var expected = _repository.ListBaselineAssessments(kind)
            .Select(run =>
            {
                var (complete, incomplete, skipped) = ClassifyFull(run.Words ?? []);
                return new AssessmentRepository.BaselineOutcomeSummary(
                    run.AssessmentId, run.SavedUtc, complete, incomplete, skipped);
            })
            .ToList();

        using var reads = RepositoryReadCounters.BeginScope();
        var actual = _repository.ListBaselineOutcomeSummaries(kind);
        Assert.Equal(0, reads.Snapshot().RecordsDeserialized);
        Assert.Equal(expected, actual);
    }

    private static (int Complete, int Incomplete, int Skipped) ClassifyFull(IReadOnlyList<AssessedWord> words)
    {
        var complete = 0;
        var incomplete = 0;
        var skipped = 0;
        foreach (var word in words)
        {
            if (!word.Outcome.TryParseStoredOutcome(out var outcome)) continue;
            if (outcome is WordOutcome.Capped or WordOutcome.MemoryCapped or WordOutcome.TimedOut) incomplete++;
            else if (outcome == WordOutcome.Skipped) skipped++;
            else complete++;
        }
        return (complete, incomplete, skipped);
    }

    private JsonObject AssertEstimateParity(int affected, bool expectZeroDeserialized)
    {
        var latest = _repository.ListByKind(AssessmentKind.Coverage.ToStoredKind()).LastOrDefault();
        var run = latest is null ? null : _repository.Get(latest.AssessmentId);
        decimal? perWord = null;
        var timed = run?.Words?.Where(word => word.ElapsedMs is > 0).ToArray();
        if (run?.Words is { } all && all.Any(word => word.TimeNotKept))
            perWord = run.RunElapsedMs is { } total ? (decimal)total / all.Count : null;
        else if (timed is { Length: > 0 })
            perWord = timed.Average(word => (decimal)word.ElapsedMs!.Value);

        var expected = new JsonObject
        {
            ["affectedWords"] = affected,
            ["basis"] = perWord is null ? "no stored parse time" : "baseline parse time",
        };
        if (perWord is { } each)
        {
            expected["msPerWord"] = Math.Round((double)each, 3);
            expected["seconds"] = Math.Round((double)(each * affected / 1000m), 1);
        }

        JsonObject actual;
        using (var reads = RepositoryReadCounters.BeginScope())
        {
            actual = AffectedSubject.Estimate(_database, affected);
            if (expectZeroDeserialized) Assert.Equal(0, reads.Snapshot().RecordsDeserialized);
        }

        Assert.Equal(expected.ToJsonString(), actual.ToJsonString());
        return actual;
    }

    private static AssessedWord Word(string word, int? elapsedMs, long? parserWork = null,
        WordOutcome outcome = WordOutcome.Analysed) =>
        new(word, outcome.ToStoredOutcome(), [], elapsedMs) { ParserWork = parserWork };

    private void Record(string id, string savedUtc, IReadOnlyList<AssessedWord> words, string kind = "Coverage",
        string? baseId = null) => _repository.Record(New(id, savedUtc, words, kind) with { BaseAssessmentId = baseId });

    private static NewAssessmentRecord New(string id, string savedUtc, IReadOnlyList<AssessedWord> words,
        string kind = "Coverage") => new(
        AssessmentId: id,
        ProposalId: null,
        ProposalIntentDigest: null,
        Assessor: "pangloss",
        Kind: kind,
        ScopeJson: "{\"words\":\"all\"}",
        ScopeDigest: "sha256:scope",
        Subject: new AssessmentSubject.Words(Selection.Create("selection", words.Select(word => word.Word).ToArray()),
            "whitespace", "1"),
        BaselineToken: "{\"baseline\":true}",
        OutcomeDigest: "sha256:outcome",
        SemanticDigest: "sha256:semantic",
        GrammarSourceSha256: "sha256:grammar",
        ModelFingerprint: "fingerprint",
        Pipeline: "pipeline",
        DiagnosticCount: 0,
        Material: new AssessmentRecordMaterial.Words(words),
        SavedUtc: savedUtc);
}
