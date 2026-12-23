using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class BaselineRepositoryTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.BaselineRepositoryTests", Guid.NewGuid().ToString("N"));

    public BaselineRepositoryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ApplyMakesThePreviousBaselineUnavailableUntilAFreshCaptureWithoutDeletingItsRows()
    {
        using var database = OpenDatabase("drift");
        var repository = new BaselineRepository(database);
        repository.Record("workspace", Publication("old", "sha256:" + new string('a', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ('proposal', 'applied'); " +
                "INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) " +
                "VALUES ('receipt', 'proposal', 'digest', '{}', '2026-08-23T13:00:00Z');";
            command.ExecuteNonQuery();
        }
        Assert.Null(repository.GetCurrent("workspace"));
        Assert.Null(repository.GetCurrentEvidence("workspace"));
        Assert.Null(repository.GetCurrentTextWords("workspace", []));
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM Baselines;";
            Assert.Equal(1L, command.ExecuteScalar());
        }
        var fresh = Publication("fresh", "sha256:" + new string('b', 64));
        fresh = fresh with { Token = new BaselineToken(fresh.Token.ProjectIdentity, fresh.Token.SemanticSnapshotDigest,
            fresh.Token.ProjectionVersion, "2026-08-23T14:00:00Z", fresh.Token.BundleDigest) };
        repository.Record("workspace", fresh,
            DateTimeOffset.Parse("2026-08-23T14:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T13:30:00Z"), TestTextWords.Empty, Summary());
        Assert.NotNull(repository.GetCurrentEvidence("workspace"));
        Assert.True(repository.IsCurrentEvidence("workspace", fresh.Token));
        Assert.False(repository.IsCurrentEvidence("workspace", Publication("old", "sha256:" + new string('a', 64)).Token));
    }

    [Fact]
    public void RecapturingIdenticalBytesAfterAnApplyMakesTheBaselineCurrentAgain()
    {
        using var database = OpenDatabase("same-bytes-drift");
        var repository = new BaselineRepository(database);
        var publication = Publication("same", "sha256:" + new string('a', 64));
        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ('proposal', 'applied'); " +
                "INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) " +
                "VALUES ('receipt', 'proposal', 'digest', '{}', '2026-08-23T13:00:00Z');";
            command.ExecuteNonQuery();
        }

        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T14:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());

        Assert.Equal(DateTimeOffset.Parse("2026-08-23T14:00:00Z"), repository.GetCurrent("workspace")!.PublishedUtc);
    }

    [Fact]
    public void ABaselineWhosePublishedFileIsGoneIsNotAvailableToReadersThatOpenIt()
    {
        using var database = OpenDatabase("moved-root");
        var repository = new BaselineRepository(database);
        var publication = Publication("moved", "sha256:" + new string('a', 64));
        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        Directory.Delete(publication.RootDirectory, recursive: true);
        Assert.Null(repository.GetCurrentPublished("workspace"));
        Assert.NotNull(repository.GetCurrentEvidence("workspace"));

        Directory.CreateDirectory(publication.RootDirectory);
        File.WriteAllText(publication.FwDataPath, "");
        Assert.NotNull(repository.GetCurrentPublished("workspace"));
    }

    [Fact]
    public void RecapturingTheSameSemanticStateAfterApplyDoesNotReviveEarlierEvidence()
    {
        using var database = OpenDatabase("same-state-drift");
        var repository = new BaselineRepository(database);
        var old = Publication("old", "sha256:" + new string('a', 64));
        repository.Record("workspace", old, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ('proposal', 'applied'); " +
                "INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) " +
                "VALUES ('receipt', 'proposal', 'digest', '{}', '2026-08-23T13:00:00Z');";
            command.ExecuteNonQuery();
        }
        var fresh = old with { Token = new BaselineToken(old.Token.ProjectIdentity, old.Token.SemanticSnapshotDigest,
            old.Token.ProjectionVersion, "2026-08-23T14:00:00Z", old.Token.BundleDigest) };
        repository.Record("workspace", fresh, DateTimeOffset.Parse("2026-08-23T14:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T13:30:00Z"), TestTextWords.Empty, Summary());

        Assert.True(old.Token.HasSameSemanticIdentity(fresh.Token));
        Assert.False(repository.IsCurrentEvidence("workspace", old.Token));
        Assert.True(repository.IsCurrentEvidence("workspace", fresh.Token));
    }

    [Fact]
    public void Record_RoundTripsThroughTheOwnedMotifDatabase()
    {
        var project = Project("roundtrip");
        var path = Path.Combine(_root, "roundtrip.motif.db");
        var sourceLastWriteUtc = DateTimeOffset.Parse("2026-08-23T11:30:00Z");
        using (var database = MotifDatabase.OpenOwned(
                   path, project, MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            var repository = new BaselineRepository(database);
            repository.Record("workspace", Publication("a", "sha256:" + new string('a', 64)),
                DateTimeOffset.Parse("2026-08-23T12:00:00Z"), sourceLastWriteUtc, TestTextWords.Empty);
        }

        using var reopened = MotifDatabase.OpenOwned(
            path, project, MotifSchema.CurrentSchema, new Version(1, 0));
        var record = new BaselineRepository(reopened).GetCurrent("workspace");

        Assert.NotNull(record);
        Assert.Equal("workspace", record.ProjectKey);
        Assert.Equal("sha256:" + new string('a', 64), record.Token.BundleDigest);
        Assert.Equal(Path.Combine(_root, "a", "project.fwdata"), record.FwDataPath);
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T12:00:00Z"), record.PublishedUtc);
        Assert.Equal(sourceLastWriteUtc, record.SourceLastWriteUtc);
        Assert.Equal(TimeSpan.Zero, record.SourceLastWriteUtc.Offset);
        // The source last-write and capture-digest times measure different events, so pin they diverge.
        Assert.NotEqual(DateTimeOffset.Parse(record.Token.CapturedUtc), record.SourceLastWriteUtc);
        Assert.NotEqual(record.PublishedUtc, record.SourceLastWriteUtc);
    }

    [Fact]
    public void Record_ReplacesCurrentRowButSameDigestIsIdempotent()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "replace.motif.db"), Project("replace"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new BaselineRepository(database);
        var first = Publication("first", "sha256:" + new string('a', 64));
        var second = Publication("second", "sha256:" + new string('b', 64));
        repository.Record("workspace", first, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty);
        repository.Record("workspace", first, DateTimeOffset.Parse("2026-08-23T13:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty);

        Assert.Equal(DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            repository.GetCurrent("workspace")!.PublishedUtc);

        repository.Record("workspace", second, DateTimeOffset.Parse("2026-08-23T14:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T13:30:00Z"), TestTextWords.Empty);

        var replaced = repository.GetCurrent("workspace")!;
        Assert.Equal(second.Token, replaced.Token);
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T13:30:00Z"), replaced.SourceLastWriteUtc);
    }

    [Fact]
    public void ARecaptureOfIdenticalBytesSavedAgainRecordsTheNewSaveTimeAndKeepsTheRest()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "resave.motif.db"), Project("resave"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new BaselineRepository(database);
        var publication = Publication("resave", "sha256:" + new string('a', 64));
        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty);

        var recorded = repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T13:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T12:30:00Z"), TestTextWords.Empty);

        var current = repository.GetCurrent("workspace")!;
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T12:30:00Z"), current.SourceLastWriteUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T12:30:00Z"), recorded.SourceLastWriteUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-08-23T12:00:00Z"), current.PublishedUtc);
        Assert.Equal(publication.Token, current.Token);
    }

    [Fact]
    public void ARecaptureOfIdenticalBytesWithAnOlderSaveTimeKeepsTheNewerStamp()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "older.motif.db"), Project("older"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new BaselineRepository(database);
        var publication = Publication("older", "sha256:" + new string('a', 64));
        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty);

        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T13:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T10:00:00Z"), TestTextWords.Empty);

        Assert.Equal(DateTimeOffset.Parse("2026-08-23T11:00:00Z"),
            repository.GetCurrent("workspace")!.SourceLastWriteUtc);
    }

    [Fact]
    public void ARecaptureOfARestoredFileRecordsItsOlderSaveTime()
    {
        var project = Project("restored");
        var restored = DateTimeOffset.Parse("2026-08-23T10:00:00Z");
        File.WriteAllText(project.FullFwDataPath, "model");
        File.SetLastWriteTimeUtc(project.FullFwDataPath, restored.UtcDateTime);
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "restored.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new BaselineRepository(database);
        var publication = Publication("restored", "sha256:" + new string('a', 64));
        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty);

        repository.Record("workspace", publication, DateTimeOffset.Parse("2026-08-23T13:00:00Z"), restored,
            TestTextWords.Empty);

        Assert.Equal(restored, repository.GetCurrent("workspace")!.SourceLastWriteUtc);
    }

    [Fact]
    public void ARestampForBytesTheRowNoLongerNamesChangesNothing()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "restamp.motif.db"), Project("restamp"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new BaselineRepository(database);
        var saved = DateTimeOffset.Parse("2026-08-23T11:00:00Z");
        repository.Record("workspace", Publication("newer", "sha256:" + new string('b', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"), saved, TestTextWords.Empty);

        var restamped = repository.RestampSave("workspace", "sha256:" + new string('a', 64), saved.AddHours(-1), []);

        Assert.False(restamped);
        Assert.Equal(saved, repository.GetCurrent("workspace")!.SourceLastWriteUtc);
    }

    [Fact]
    public void GetCurrentEvidenceReturnsTheCurrentBaselineAndStoredSummary()
    {
        using var database = OpenDatabase("evidence");
        var repository = new BaselineRepository(database);
        repository.Record("workspace", Publication("evidence", "sha256:" + new string('a', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());

        var evidence = repository.GetCurrentEvidence("workspace");

        Assert.NotNull(evidence);
        Assert.Equal("workspace", evidence.Baseline.ProjectKey);
        Assert.Equal(2, evidence.Summary.WordCount);
        Assert.Equal(3, evidence.Summary.OccurrenceCount);
        Assert.Equal(["motifa", "motifb"], evidence.Summary.Wordforms);
        Assert.Equal(2, evidence.Summary.Texts.Count);
    }

    [Fact]
    public void GetCurrentEvidenceReturnsNullWithoutACurrentBaseline()
    {
        using var database = OpenDatabase("empty-evidence");

        var evidence = new BaselineRepository(database).GetCurrentEvidence("workspace");

        Assert.Null(evidence);
    }

    [Fact]
    public void GetCurrentEvidenceRejectsAMissingProjectSummary()
    {
        using var database = OpenDatabase("missing-summary");
        var repository = new BaselineRepository(database);
        repository.Record("workspace", Publication("missing-summary", "sha256:" + new string('a', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        Execute(database, "DELETE FROM BaselineSummaries WHERE ProjectKey = $project;", "workspace", null);

        var exception = Assert.Throws<BaselineSummaryMissingException>(() => repository.GetCurrentEvidence("workspace"));

        Assert.Contains("no stored project summary", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"WordCount\":-1,\"OccurrenceCount\":0,\"WordformCount\":0,\"RuleCount\":0,\"LexemeCount\":0,\"Wordforms\":[],\"Texts\":[]}")]
    public void GetCurrentEvidenceRejectsMalformedOrInvalidSummaryJson(string summaryJson)
    {
        using var database = OpenDatabase("malformed-summary");
        var repository = new BaselineRepository(database);
        repository.Record("workspace", Publication("malformed-summary", "sha256:" + new string('a', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        Execute(database, "UPDATE BaselineSummaries SET SummaryJson = $summary WHERE ProjectKey = $project;",
            "workspace", summaryJson);

        var exception = Assert.Throws<InvalidDataException>(() => repository.GetCurrentEvidence("workspace"));

        Assert.Contains("project summary is malformed", exception.Message, StringComparison.Ordinal);
        Assert.IsType<System.Text.Json.JsonException>(exception.InnerException);
    }

    [Theory]
    [InlineData(nameof(ProjectTextSummary.DigitOccurrenceCount))]
    [InlineData(nameof(ProjectTextSummary.OtherWritingSystemOccurrenceCount))]
    public void GetCurrentEvidenceRejectsNegativeTextCoverageCounts(string countName)
    {
        using var database = OpenDatabase("negative-text-coverage-count");
        var repository = new BaselineRepository(database);
        repository.Record("workspace", Publication("negative-text-coverage-count", "sha256:" + new string('a', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            DateTimeOffset.Parse("2026-08-23T11:00:00Z"), TestTextWords.Empty, Summary());
        var summaryJson = JsonNode.Parse(JsonSerializer.Serialize(Summary(), MotifJson.CreateOptions()))!.AsObject();
        summaryJson["Texts"]!.AsArray()[0]!.AsObject()[countName] = -1;
        Execute(database, "UPDATE BaselineSummaries SET SummaryJson = $summary WHERE ProjectKey = $project;",
            "workspace", summaryJson.ToJsonString());

        var exception = Assert.Throws<InvalidDataException>(() => repository.GetCurrentEvidence("workspace"));

        Assert.Contains("invalid counts", exception.InnerException!.Message, StringComparison.Ordinal);
        Assert.IsType<JsonException>(exception.InnerException);
    }

    [Fact]
    public void Record_RejectsANonUtcSourceLastWriteOffset()
    {
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "offset.motif.db"), Project("offset"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new BaselineRepository(database);

        Assert.Throws<ArgumentException>(() => repository.Record("workspace",
            Publication("offset", "sha256:" + new string('a', 64)),
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"),
            new DateTimeOffset(2026, 8, 23, 11, 0, 0, TimeSpan.FromHours(1)), TestTextWords.Empty));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private ProjectLocator Project(string name) => new(Path.Combine(_root, name + ".fwdata"), name);

    private BaselinePublication Publication(string folder, string digest)
    {
        var root = Path.Combine(_root, folder);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "project.fwdata"), "");
        return new BaselinePublication(root, Path.Combine(root, "project.fwdata"),
            new BaselineToken("project-id", "sha256:" + new string('1', 64), "projection-v1",
                "2026-08-23T00:00:00Z", digest));
    }

    private MotifDatabase OpenDatabase(string name) => MotifDatabase.OpenOwned(
        Path.Combine(_root, name + ".motif.db"), Project(name), MotifSchema.CurrentSchema, new Version(1, 0));

    private static ProjectSummarySnapshot Summary() => new(2, 3, 4, 6, ["motifa", "motifb"],
        [new ProjectTextSummary(Guid.NewGuid(), "Genesis", 2, 3,
            new Dictionary<string, int>(StringComparer.Ordinal) { ["motifa"] = 2, ["motifb"] = 1 }),
         new ProjectTextSummary(Guid.NewGuid(), "Exodus", 1, 0, new Dictionary<string, int>())]);

    private static void Execute(MotifDatabase database, string sql, string project, string? summary)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$project", project);
        if (summary is not null) command.Parameters.AddWithValue("$summary", summary);
        command.ExecuteNonQuery();
    }
}
