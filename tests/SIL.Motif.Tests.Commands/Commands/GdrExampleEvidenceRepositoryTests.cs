using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The GDR sync check reads example words from stored Assessment rows and never parses (ADR 0005).</summary>
public sealed class GdrExampleEvidenceRepositoryTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-gdr-evidence", Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;
    private static readonly BaselineToken Measured =
        new("project", "sha256:" + new string('a', 64), "1", "2026-08-29T00:00:00Z", "sha256:" + new string('b', 64));

    public GdrExampleEvidenceRepositoryTests()
    {
        Directory.CreateDirectory(_root);
        var project = Path.Combine(_root, "evidence.fwdata");
        File.WriteAllText(project, "placeholder");
        _database = ProjectMotifDatabase.Open(project);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void Assessment(string id, string saved, IReadOnlyList<AssessedWord> words, string kind = "Coverage",
        string? baseId = null, BaselineToken? token = null, string? parserKey = null)
    {
        string? invocationId = null;
        if (parserKey is not null)
        {
            invocationId = "inv-" + id;
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ($inv, $json);";
            command.Parameters.AddWithValue("$inv", invocationId);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(new { ExecutableBytesSha256 = parserKey }));
            command.ExecuteNonQuery();
        }
        new AssessmentRepository(_database).Record(new NewAssessmentRecord(
            id, null, null, "test", kind, "{}", "d",
            new AssessmentSubject.Words(Selection.Create("sel", [.. words.Select(word => word.Word)]), "t", "1"),
            JsonSerializer.Serialize(token ?? Measured, MotifJson.CreateOptions()), "o", "s", "g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(words))
        { BaseAssessmentId = baseId });
        if (invocationId is not null)
        {
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Assessments SET InvocationId = $inv WHERE AssessmentId = $id;";
            command.Parameters.AddWithValue("$inv", invocationId);
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Saved(id, saved);
    }

    private void Saved(string id, string saved)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Assessments SET SavedUtc = $saved WHERE AssessmentId = $id;";
        command.Parameters.AddWithValue("$saved", saved);
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private static AssessedWord Word(string word, string outcome) => new(word, outcome, []);

    [Fact]
    public void TheNewestConclusiveRowWinsAndAnInconclusiveOneFallsThroughToAnOlderAssessment()
    {
        Assessment("old", "2026-11-01T00:00:00Z", [Word("palit", "analysed"), Word("isda", "analysed")]);
        Assessment("new", "2026-11-02T00:00:00Z", [Word("palit", "no-analysis"), Word("isda", "timed-out")]);

        var found = new GdrExampleEvidenceRepository(_database, Measured).Read(["palit", "isda", "lupad"]);

        Assert.False(found["palit"].Parsed);
        Assert.Equal("new", found["palit"].AssessmentId);
        Assert.True(found["isda"].Parsed);
        Assert.Equal("old", found["isda"].AssessmentId);
        Assert.DoesNotContain("lupad", found.Keys);
    }

    [Fact]
    public void AnAssessmentSharingAnothersWordsIsReadAndOtherKindsAreIgnored()
    {
        Assessment("owner", "2026-11-01T00:00:00Z", [Word("palit", "analysed")]);
        Assessment("bound", "2026-11-03T00:00:00Z", [Word("palit", "analysed")]);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Assessments SET LayerId = " +
                "(SELECT LayerId FROM Assessments WHERE AssessmentId = 'owner') WHERE AssessmentId = 'bound';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assessment("diff", "2026-11-04T00:00:00Z", [Word("palit", "no-analysis")], kind: "Difference");

        var found = new GdrExampleEvidenceRepository(_database, Measured).Read(["palit"]);

        Assert.True(found["palit"].Parsed);
        Assert.Equal("bound", found["palit"].AssessmentId);
    }

    [Fact]
    public void AnEmptyStoreAnswersNothing()
    {
        Assert.Empty(new GdrExampleEvidenceRepository(_database, Measured).Read(["palit"]));
    }

    [Fact]
    public void AnAssessmentOnABaseAnswersItsChangedAndItsInheritedWords()
    {
        Assessment("base", "2026-11-01T00:00:00Z",
            [Word("palit", "analysed"), Word("isda", "analysed"), Word("removed", "analysed")]);
        Assessment("subset", "2026-11-02T00:00:00Z", [Word("palit", "no-analysis"), Word("isda", "analysed")],
            baseId: "base");
        Assessment("full", "2026-11-03T00:00:00Z",
            [Word("palit", "analysed"), Word("isda", "analysed"), Word("removed", "no-analysis")], baseId: "base");
        Assessment("partial", "2026-11-04T00:00:00Z", [Word("isda", "no-analysis")], baseId: "base");

        var found = new GdrExampleEvidenceRepository(_database, Measured).Read(["palit", "isda", "removed"]);

        Assert.True(found["palit"].Parsed);
        Assert.Equal("full", found["palit"].AssessmentId);
        Assert.False(found["isda"].Parsed);
        Assert.Equal("partial", found["isda"].AssessmentId);
        // A word the newest run did not list is not that run's answer.
        Assert.False(found["removed"].Parsed);
        Assert.Equal("full", found["removed"].AssessmentId);
    }

    [Fact]
    public void StoredReadingsSupplyMorphemeAndSignatureGuids()
    {
        var allomorph = Guid.NewGuid();
        var msa = Guid.NewGuid();
        var entry = Guid.NewGuid();
        var sense = Guid.NewGuid();
        var rawAllomorph = Guid.NewGuid();
        var rawMsa = Guid.NewGuid();
        var withSignature = new SIL.Motif.Contract.Responses.ParseAnalysis(
            [new SIL.Motif.Contract.Responses.ParseMorph(allomorph.ToString("D"), msa.ToString("D"), null, null)])
        {
            Signature = new SIL.Motif.Contract.HandAnalysis.ReadingSignature([
                new SIL.Motif.Contract.HandAnalysis.ReadingMorpheme(
                    SIL.Motif.Contract.Ids.CanonicalId.FromGuid(entry).Value,
                    SIL.Motif.Contract.Ids.CanonicalId.FromGuid(sense).Value,
                    [],
                    SIL.Motif.Contract.HandAnalysis.ReadingSenseStatus.Resolved,
                    SIL.Motif.Contract.Ids.CanonicalId.FromGuid(msa).Value,
                    SIL.Motif.Contract.Ids.CanonicalId.FromGuid(allomorph).Value,
                    null,
                    true,
                    null,
                    []),
            ]),
        };
        var withoutSignature = new SIL.Motif.Contract.Responses.ParseAnalysis(
            [new SIL.Motif.Contract.Responses.ParseMorph(rawAllomorph.ToString("D"), rawMsa.ToString("D"), null, null)]);

        var analysedWithSig = new AssessedWord("mamalit", "analysed", [])
        {
            Morphology = new SIL.Motif.Contract.Responses.ParseWordEvidence(
                ParseMorphEvidence.Schema, 0, "mamalit", 0, false, false, false, [withSignature], []),
        };
        var analysedRaw = new AssessedWord("palit", "analysed", [])
        {
            Morphology = new SIL.Motif.Contract.Responses.ParseWordEvidence(
                ParseMorphEvidence.Schema, 1, "palit", 0, false, false, false, [withoutSignature], []),
        };

        Assessment("sig", "2026-11-05T00:00:00Z", [analysedWithSig, analysedRaw]);

        var found = new GdrExampleEvidenceRepository(_database, Measured).Read(["mamalit", "palit"]);

        Assert.True(found["mamalit"].Parsed);
        var sigIds = Assert.Single(found["mamalit"].Analyses);
        Assert.Contains(allomorph, sigIds);
        Assert.Contains(msa, sigIds);
        Assert.Contains(entry, sigIds);
        Assert.Contains(sense, sigIds);

        Assert.True(found["palit"].Parsed);
        var rawIds = Assert.Single(found["palit"].Analyses);
        Assert.Contains(rawAllomorph, rawIds);
        Assert.Contains(rawMsa, rawIds);
    }

    [Fact]
    public void OlderFullRunSurvivesPastAssessmentCapWhenSmallerNewerRunsFollow()
    {
        var allWords = Enumerable.Range(0, 30).Select(i => Word($"w{i:D2}", "analysed")).ToArray();
        Assessment("full", "2026-11-01T00:00:00Z", allWords);
        for (var i = 0; i < GdrExampleEvidenceRepository.AssessmentCap + 3; i++)
            Assessment($"small-{i:D2}", $"2026-11-02T00:{i:D2}:00Z", [Word($"other-{i}", "analysed")]);

        var found = new GdrExampleEvidenceRepository(_database, Measured)
            .Read([.. allWords.Select(word => word.Word)]);

        Assert.Equal(allWords.Length, found.Count);
        Assert.All(found.Values, reading => Assert.Equal("full", reading.AssessmentId));
    }

    [Fact]
    public void RunsWithSameSemanticSnapshotDigestAndDifferentBundleDigestAreReused()
    {
        var oldToken = new BaselineToken("project", Measured.SemanticSnapshotDigest, "1",
            "2026-11-01T00:00:00Z", "sha256:" + new string('c', 64));
        var newToken = new BaselineToken("project", Measured.SemanticSnapshotDigest, "1",
            "2026-11-02T00:00:00Z", "sha256:" + new string('d', 64));
        Assessment("before-guide-apply", "2026-11-01T00:00:00Z", [Word("alpha", "analysed"), Word("beta", "analysed")],
            token: oldToken);

        var found = new GdrExampleEvidenceRepository(_database, newToken).Read(["alpha", "beta"]);

        Assert.Equal(2, found.Count);
        Assert.All(found.Values, reading => Assert.Equal("before-guide-apply", reading.AssessmentId));
    }

    [Fact]
    public void StaleParserKeyRunIsSkippedWhenEffectiveParserKeyIsSupplied()
    {
        var currentParser = EffectiveParserKey.FromDigest("sha256:" + new string('1', 64), false);
        var oldParser = EffectiveParserKey.FromDigest("sha256:" + new string('2', 64), false);
        Assessment("old-parser", "2026-11-02T00:00:00Z", [Word("alpha", "no-analysis")], parserKey: oldParser.Value);
        Assessment("current-parser", "2026-11-01T00:00:00Z", [Word("alpha", "analysed")], parserKey: currentParser.Value);

        var found = new GdrExampleEvidenceRepository(_database, Measured, currentParser).Read(["alpha"]);

        Assert.True(found["alpha"].Parsed);
        Assert.Equal("current-parser", found["alpha"].AssessmentId);
    }
}
