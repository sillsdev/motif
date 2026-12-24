using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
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

public sealed class ParserRateReadTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-parser-rate-");
    private readonly MotifDatabase _database;
    private readonly AssessmentRepository _repository;

    public ParserRateReadTests()
    {
        Directory.CreateDirectory(_root);
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "rate.motif.db"),
            new ProjectLocator(Path.Combine(_root, "rate.fwdata"), "rate"), MotifSchema.CurrentSchema, new Version(1, 0));
        _repository = new AssessmentRepository(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void AStoreWithNoCoverageRunReadsTheTypicalRate()
    {
        Record("correctness-only", "2026-01-01T00:00:00Z", [Word("a", 10, 100)], kind: "Correctness");

        AssertTypical(AssertSameAsFullRead());
    }

    [Fact]
    public void ARunWithNoUsableRowsReadsTheTypicalRate()
    {
        Record("unusable", "2026-01-01T00:00:00Z",
            [Word("a", null, 100), Word("b", 10, null), Word("c", 0, 100), Word("d", 10, 0)]);

        AssertTypical(AssertSameAsFullRead());
    }

    [Fact]
    public void AStandaloneRunSumsOnlyTheRowsWithBothATimeAndWork()
    {
        Record("run", "2026-01-01T00:00:00Z",
            [Word("a", 30, 700), Word("b", 7, 300), Word("c", 1000, null), Word("d", 0, 900), Word("e", 5, 0)]);

        Assert.Equal(37m * ParserWorkLimit.WorkPerAttempt / 1000m, AssertSameAsFullRead().MillisecondsPerAttempt);
    }

    [Fact]
    public void TheNewestCoverageRunIsReadAndEqualSaveTimesGoToTheLaterId()
    {
        Record("z-older", "2026-01-01T00:00:00Z", [Word("a", 1, 100)]);
        Record("b-tied", "2026-01-02T00:00:00Z", [Word("a", 3, 100)]);
        Record("a-tied", "2026-01-02T00:00:00Z", [Word("a", 2, 100)]);
        Record("newer-correctness", "2026-01-03T00:00:00Z", [Word("a", 9, 100)], kind: "Correctness");

        Assert.Equal(3m, AssertSameAsFullRead().MillisecondsPerAttempt);
    }

    [Fact]
    public void WorkBeyondASixtyFourBitTotalIsSummedExactly()
    {
        Record("huge", "2026-01-01T00:00:00Z",
            [Word("a", int.MaxValue, long.MaxValue), Word("b", int.MaxValue, long.MaxValue), Word("c", 3, 5_000_000_001)]);

        Assert.False(AssertSameAsFullRead().IsTypicalMachine);
    }

    [Fact]
    public void ARunSharingItsWordSetWithAnotherKindReadsTheSharedRows()
    {
        IReadOnlyList<AssessedWord> words = [Word("a", 30, 700), Word("b", 7, 300)];
        _repository.RecordBatch(
        [
            New("owner", "2026-01-01T00:00:00Z", words, "Correctness"),
            New("bound", "2026-01-01T00:00:00Z", words),
        ]);
        Assert.Equal(_repository.WordSetOwnerOf("owner"), _repository.WordSetOwnerOf("bound"));

        Assert.False(AssertSameAsFullRead().IsTypicalMachine);
    }

    [Fact]
    public void ADeltaRunAndADeltaOnItReadTheMergedRows()
    {
        var baseWords = Enumerable.Range(0, 30).Select(i => Word($"w{i:D2}", 10 + i, 500 + i)).ToList();
        Record("base", "2026-01-01T00:00:00Z", baseWords);

        // Changed work only, changed time, a removed word and an added one.
        var first = baseWords.Where((_, i) => i != 3).ToList();
        first[0] = first[0] with { ParserWork = 9_000 };
        first[1] = first[1] with { ParserWork = null };
        first[5] = first[5] with { ElapsedMs = 400, ParserWork = 1 };
        first.Add(Word("added", 250, 40));
        Record("delta", "2026-01-02T00:00:00Z", first, baseId: "base");
        Assert.Equal("delta", _repository.ListByKind("Coverage")[^1].AssessmentId);
        Assert.Equal("base", _repository.GetHeader("delta")!.BaseAssessmentId);
        var firstRate = AssertSameAsFullRead();

        var second = first.ToList();
        second[0] = second[0] with { ParserWork = 12_345 };
        second[2] = second[2] with { ElapsedMs = 999 };
        second.RemoveAt(7);
        Record("delta-2", "2026-01-03T00:00:00Z", second, baseId: "delta");
        Assert.Equal("delta", _repository.GetHeader("delta-2")!.BaseAssessmentId);

        Assert.NotEqual(firstRate, AssertSameAsFullRead());
    }

    [Fact]
    public void ADeltaThatKeepsOnlyItsSelectionReadsOnlyThoseRows()
    {
        var baseWords = Enumerable.Range(0, 20).Select(i => Word($"w{i:D2}", 10 + i, 500 + i)).ToList();
        Record("base", "2026-01-01T00:00:00Z", baseWords);
        Record("narrow", "2026-01-02T00:00:00Z", [baseWords[4], baseWords[9] with { ParserWork = 77 }], baseId: "base");
        Assert.Equal("base", _repository.GetHeader("narrow")!.BaseAssessmentId);
        Assert.Equal(2, _repository.Get("narrow").Words!.Count);

        Assert.False(AssertSameAsFullRead().IsTypicalMachine);
    }

    [Fact]
    public void ReadingTheRateDeserializesNoWord()
    {
        var baseWords = Enumerable.Range(0, 30).Select(i => CorrectnessFixture.Word($"w{i:D2}", true) with
        { ElapsedMs = 10, ParserWork = 500 }).ToList();
        Record("base", "2026-01-01T00:00:00Z", baseWords);
        Assert.Equal(0, RecordsDeserializedByReadRate());

        var changed = baseWords.ToList();
        changed[0] = changed[0] with { ParserWork = 900 };
        changed[1] = changed[1] with { ElapsedMs = 90 };
        Record("delta", "2026-01-02T00:00:00Z", changed, baseId: "base");
        Assert.Equal(0, RecordsDeserializedByReadRate());
    }

    private long RecordsDeserializedByReadRate()
    {
        using var reads = RepositoryReadCounters.BeginScope();
        Assert.False(ParseRunLimits.ReadRate(_repository).IsTypicalMachine);
        return reads.Snapshot().RecordsDeserialized;
    }

    private static void AssertTypical(ParserAttemptRate rate) => Assert.Equal(ParserWorkLimitEstimator.TypicalMachineRate, rate);

    // The reference: load the newest Coverage run whole, then sum its rows.
    private ParserAttemptRate AssertSameAsFullRead()
    {
        var latest = _repository.ListByKind("Coverage").LastOrDefault();
        var usable = (latest is null ? null : _repository.Get(latest.AssessmentId).Words!)?
            .Where(word => word.ElapsedMs is > 0 && word.ParserWork is > 0).ToArray() ?? [];
        var work = usable.Sum(word => (decimal)word.ParserWork!.Value);
        var milliseconds = usable.Sum(word => (decimal)word.ElapsedMs!.Value);
        var expected = work > 0
            ? new ParserAttemptRate(milliseconds * ParserWorkLimit.WorkPerAttempt / work, IsTypicalMachine: false)
            : ParserWorkLimitEstimator.TypicalMachineRate;
        var actual = ParseRunLimits.ReadRate(_repository);
        Assert.Equal(expected, actual);
        return actual;
    }

    private static AssessedWord Word(string word, int? elapsedMs, long? parserWork) =>
        new(word, "analysed", [], elapsedMs) { ParserWork = parserWork };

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
