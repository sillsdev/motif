using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Store;

public sealed class RegressionObjectsRefreshTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-objects-" + Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;
    private readonly RegressionSelectionRepository _regression;
    private int _run;

    public RegressionObjectsRefreshTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        _regression = new RegressionSelectionRepository(_database);
        _regression.Create();
        foreach (var word in new[] { "kitabu", "vitabu", "nope" })
            _regression.Add(new RegressionWordRecord(word, "Active", "person", "ana", "2026-01-02T00:00:00Z", "kept", null, null, [], null));
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static ParsedAnalysis Analysis(string category, params string[] morphemes) =>
        new(category, morphemes, 0, "digest:" + string.Join("+", morphemes));

    private static AssessedWord Word(string form, string outcome, params ParsedAnalysis[] analyses) =>
        new(form, outcome, analyses);

    private void Measure(string kind, params AssessedWord[] words) => MeasureFor(kind, null, words);

    private void MeasureFor(string kind, CanonicalId? proposal, params AssessedWord[] words) =>
        new AssessmentRepository(_database).Record(new NewAssessmentRecord(
            "a" + ++_run, proposal, proposal is null ? null : "sha256:intent", "pangloss", kind, "{\"words\":\"all\"}", "sha256:scope",
            new AssessmentSubject.Words(Selection.Create("s", words.Select(word => word.Word).ToArray()), "whitespace", "1"),
            "{}", "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(words, null, null, [])));

    private RegressionWordRecord Stored(string word) => _regression.Get()!.Words.Single(entry => entry.Word == word);

    [Fact]
    public void ABaselineParseRecordsTheObjectsItsAnalysesUsedInAStableOrder()
    {
        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m2", "m1"), Analysis("cat-v", "m3", "m1")));

        var word = Stored("kitabu");
        Assert.Equal(["category:cat-n", "category:cat-v", "morpheme:m1", "morpheme:m2", "morpheme:m3"], word.GrammarObjects);
        Assert.NotNull(word.ResultChangedUtc);
        Assert.NotNull(word.AnalysesDigest);
        Assert.Equal(RegressionParseStates.Parsed, word.ParseState);
    }

    [Fact]
    public void AChangedAnalysisMovesTheMarkerAndAnIdenticalReparseLeavesItAlone()
    {
        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m1", "m2")));
        var first = Stored("kitabu").ResultChangedUtc;
        Thread.Sleep(20);

        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m1", "m2")));
        Assert.Equal(first, Stored("kitabu").ResultChangedUtc);

        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m1", "m9")));
        var changed = Stored("kitabu");
        Assert.NotEqual(first, changed.ResultChangedUtc);
        Assert.Contains("morpheme:m9", changed.GrammarObjects);
        Assert.DoesNotContain("morpheme:m2", changed.GrammarObjects);
    }

    [Fact]
    public void AWordWithNoParseRecordsNoObjectsAndIsToldApartFromAWordNeverMeasured()
    {
        Measure("ParseTime", Word("nope", "no-analysis"));

        var nope = Stored("nope");
        Assert.Empty(nope.GrammarObjects);
        Assert.Equal(RegressionParseStates.NoParse, nope.ParseState);
        Assert.NotNull(nope.AnalysesDigest);
        Assert.Equal(RegressionParseStates.NotMeasured, Stored("vitabu").ParseState);
        Assert.Null(Stored("vitabu").AnalysesDigest);
    }

    [Theory]
    [InlineData("timed-out")]
    [InlineData("capped")]
    [InlineData("memory-capped")]
    [InlineData("skipped")]
    public void AWordTheParserDidNotFinishChangesNothing(string outcome)
    {
        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m1")));
        var before = Stored("kitabu");

        Measure("ParseTime", Word("kitabu", outcome, Analysis("cat-n", "m7")));

        var after = Stored("kitabu");
        Assert.Equal(before.GrammarObjects, after.GrammarObjects);
        Assert.Equal(before.ResultChangedUtc, after.ResultChangedUtc);
        Assert.Equal(before.AnalysesDigest, after.AnalysesDigest);
    }

    [Fact]
    public void AProposalsAfterParseNeverChangesTheRecordOrItsMarker()
    {
        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m1")));
        var before = Stored("kitabu");
        Measure("ParseTime", Word("vitabu", "analysed", Analysis("cat-n", "m1")));
        var vitabuBefore = Stored("vitabu");
        Thread.Sleep(20);
        var proposal = CanonicalId.Mint("p_");
        using (var connection = _database.OpenConnection())
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'open');";
            insert.Parameters.AddWithValue("$id", proposal.Value);
            insert.ExecuteNonQuery();
        }

        MeasureFor("ParseTime", proposal, Word("kitabu", "analysed", Analysis("cat-v", "m9")),
            Word("vitabu", "no-analysis"));

        var after = Stored("kitabu");
        Assert.Equal(before.GrammarObjects, after.GrammarObjects);
        Assert.Equal(before.ResultChangedUtc, after.ResultChangedUtc);
        Assert.Equal(before.AnalysesDigest, after.AnalysesDigest);
        Assert.Equal(vitabuBefore.ParseState, Stored("vitabu").ParseState);
        Assert.Equal(vitabuBefore.ResultChangedUtc, Stored("vitabu").ResultChangedUtc);
    }

    [Fact]
    public void AnAnalysedWordWithNoNamedMorphemesIsStillParsedNotNoParse()
    {
        Measure("ParseTime", Word("kitabu", "analysed", new ParsedAnalysis(null, [], 0, "digest:bare")));

        var word = Stored("kitabu");
        Assert.Empty(word.GrammarObjects);
        Assert.Equal(RegressionParseStates.Parsed, word.ParseState);
    }

    [Fact]
    public void AWordOutsideTheRegressionSelectionIsNotAddedAndOtherKindsDoNotRefresh()
    {
        Measure("ParseTime", Word("stranger", "analysed", Analysis("cat-n", "m1")));
        Measure("Correctness", Word("vitabu", "analysed", Analysis("cat-n", "m1")));

        Assert.DoesNotContain(_regression.Get()!.Words, word => word.Word == "stranger");
        Assert.Null(Stored("vitabu").AnalysesDigest);
    }

    [Fact]
    public void TheKindsTheParserDoesNotEmitAreNamedAndNeverGuessed()
    {
        Assert.Equal(["rule-fired", "slot-filled"], RegressionGrammarObjects.UnavailableKinds);
        Measure("ParseTime", Word("kitabu", "analysed", Analysis("cat-n", "m1")));
        Assert.DoesNotContain(Stored("kitabu").GrammarObjects, item => RegressionGrammarObjects.UnavailableKinds.Any(kind => item.StartsWith(kind + ":", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheMeasuredCostIsTheMeanOfEachActiveWordsLatestTimedMeasurement()
    {
        Assert.Equal(new RegressionMeasuredCost(3, 0, null), _regression.MeasuredCost());

        Measure("ParseTime", new AssessedWord("kitabu", "analysed", [Analysis("cat-n", "m1")], 200), new AssessedWord("vitabu", "analysed", [Analysis("cat-n", "m1")], 400));
        Measure("ParseTime", new AssessedWord("kitabu", "analysed", [Analysis("cat-n", "m1")], 100));
        Measure("ParseTime", new AssessedWord("stranger", "analysed", [Analysis("cat-n", "m1")], 9000), new AssessedWord("nope", "no-analysis", [], null));

        Assert.Equal(new RegressionMeasuredCost(3, 2, 250.0), _regression.MeasuredCost());
    }

    [Fact]
    public void ANonAsciiWordIsTimedWhetherTheAssessedFormIsComposedOrDecomposed()
    {
        var nfd = "cafe\u0301";
        _regression.Add(new RegressionWordRecord(nfd, "Active", "person", "ana", "2026-01-02T00:00:00Z", "kept", null, null, [], null));

        Measure("ParseTime", new AssessedWord("caf\u00e9", "analysed", [Analysis("cat-n", "m1")], 300));

        Assert.Equal(new RegressionMeasuredCost(4, 1, 300.0), _regression.MeasuredCost());
    }
}
