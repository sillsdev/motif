using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class ReviewReportRepositoryTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-review-store-");
    private readonly MotifDatabase _database;
    private readonly ReviewReportRepository _repository;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    public ReviewReportRepositoryTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
        _repository = new ReviewReportRepository(_database);
    }

    [Fact]
    public async Task DecidedTrialKeepsInputsUntilTerminalPublication()
    {
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(),
            proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], []);
        var artifact = new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = new BaselineToken("project", "sha256:" + new string('a', 64), "1",
                "2026-11-07T00:00:00Z", "sha256:" + new string('b', 64))
        };
        var reference = ReviewInputArtifacts.Store(_database, artifact);
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, Words: ["word"], ReviewInputs: reference);
        var jobs = new JobRepository(_database);
        var now = DateTimeOffset.UtcNow.ToString("O");
        jobs.Create("trial", "project", "trial", JsonSerializer.Serialize(input, SIL.Motif.Contract.MotifJson.CreateOptions()), now);
        var claim = new JobClaims(_database).Claim("project", "owner", now, TimeSpan.FromMinutes(5))!;
        new ProposalRepository(_database).SetStatus(_proposal, "rejected", null);
        new AssessmentRepository(_database).RecordBatchForClaim([], claim.JobId, claim.ClaimToken!, "{}");
        TrialScratchRetention.PruneProject(_database, "project", "trial");
        var path = Path.Combine(_database.FullPath + ".review-inputs", reference.Sha256 + ".json");
        Assert.True(File.Exists(path));
        var id = await new TrialReviewPublisher(_database).PublishAsync(
            new ReviewPublishRequest("trial"), new TrialReviewLedger("trial", reference, [], [], []));
        Assert.NotNull(_repository.ReadManifest(id));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task DecidedTrialReleasesBeforeAndLedgerAfterPublication()
    {
        var retainedProposal = CanonicalId.Mint("proposal/");
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId,CurrentIntentDigest,Status) VALUES ($id,'intent','proposed');";
            command.Parameters.AddWithValue("$id", retainedProposal.Value);
            command.ExecuteNonQuery();
        }
        var retainedInputs = new FrozenReviewInputs("project", retainedProposal.Value, "retained", "manifest", null, [], [], []);
        var retainedReference = ReviewInputArtifacts.Store(_database, new(retainedInputs, new Dictionary<string, byte[]>()));
        var retainedBefore = TrialReviewEvidence.StoreBefore(_database, [new TrialReviewObservation("a", "a", "skipped", null)]);
        var retainedReport = Report();
        await _repository.PublishAsync(Publication("retained-a") with { ProposalId = retainedProposal.Value, TrialJobId = "archived-a",
            Summary = retainedReport with { Pins = retainedReport.Pins with { ProposalId = retainedProposal.Value } },
            InputReferences = ["sha256:" + retainedReference.Sha256, "review-before:" + retainedBefore] }, Cases(Case("a")));
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(),
            proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], []);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = new BaselineToken("project", "sha256:" + new string('a', 64), "1",
                "2026-11-07T00:00:00Z", "sha256:" + new string('b', 64))
        });
        var before = TrialReviewEvidence.StoreBefore(_database, []);
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, Words: ["word"], ReviewInputs: reference, ReviewBeforePartial: before);
        var jobs = new JobRepository(_database);
        var now = DateTimeOffset.UtcNow.ToString("O");
        jobs.Create("trial", "project", "trial", JsonSerializer.Serialize(input, SIL.Motif.Contract.MotifJson.CreateOptions()), now);
        var claim = new JobClaims(_database).Claim("project", "owner", now, TimeSpan.FromMinutes(5))!;
        new ProposalRepository(_database).SetStatus(_proposal, "rejected", null);
        new AssessmentRepository(_database).RecordBatchForClaim([], claim.JobId, claim.ClaimToken!, "{}");
        // Seed a legacy sidecar to verify sweep removes pre-existing .review-evidence files.
        var legacyDir = _database.FullPath + ".review-evidence";
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, new string('c', 64) + ".json"), "{}");
        ReviewInputArtifacts.Sweep(_database);
        Assert.Equal(2, Directory.GetFiles(_database.FullPath + ".review-before", "*.json").Length);
        Assert.Empty(Directory.GetFiles(legacyDir, "*.json"));
        await new TrialReviewPublisher(_database).PublishAsync(
            new ReviewPublishRequest("trial"), new TrialReviewLedger("trial", reference, [], [], []));
        jobs.DeleteArchived("trial");
        Assert.Single(Directory.GetFiles(_database.FullPath + ".review-before", "*.json"));
        Assert.True(File.Exists(Path.Combine(_database.FullPath + ".review-inputs", retainedReference.Sha256 + ".json")));
        Assert.False(File.Exists(Path.Combine(_database.FullPath + ".review-inputs", reference.Sha256 + ".json")));
    }

    [Fact]
    public async Task RetainedReportProtectsInputsEvenWhenItsTrialRowIsMissing()
    {
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], []);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()));
        var path = Path.Combine(_database.FullPath + ".review-inputs", reference.Sha256 + ".json");
        await _repository.PublishAsync(Publication("missing-trial") with { InputReferences = ["sha256:" + reference.Sha256] }, Cases(Case("a")), CancellationToken.None);

        ReviewInputArtifacts.Sweep(_database);
        Assert.True(File.Exists(path));
        new ProposalRepository(_database).SetStatus(_proposal, "deferred", null);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task InterruptedPublicationExposesNoPartialReport()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _repository.PublishAsync(Publication("one"), Interrupted(), CancellationToken.None));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ReviewReports;";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task APublicationRefusedAsBusyRollsBackSoItsRetryMakesOneReport()
    {
        await Assert.ThrowsAsync<SqliteException>(() => _repository.PublishAsync(Publication("busy"), BusyAfterOneCase(), CancellationToken.None));
        Assert.Equal(0L, ReportCount());

        var retried = await _repository.PublishAsync(Publication("busy"), Cases(Case("a")), CancellationToken.None);

        Assert.Equal(1L, ReportCount());
        Assert.NotNull(_repository.ReadManifest(retried));
    }

    private long ReportCount()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ReviewReports;";
        return (long)command.ExecuteScalar()!;
    }

    private static async IAsyncEnumerable<ReviewCaseDelta> BusyAfterOneCase()
    {
        yield return Case("a");
        await Task.Yield();
        throw new SqliteException("database is locked", 5);
    }

    [Fact]
    public async Task SameManifestReusesId()
    {
        var first = await _repository.PublishAsync(Publication("same"), Cases(Case("a")), CancellationToken.None);
        var second = await _repository.PublishAsync(Publication("same"), Cases(Case("a")), CancellationToken.None);
        Assert.Equal(first, second);
        Assert.NotNull(_repository.ReadManifest(first));
    }

    [Fact]
    public async Task LaterParsimonyCreatesNewIdWithoutChangingOldSummary()
    {
        var first = await _repository.PublishAsync(Publication("before"), Cases(Case("a")), CancellationToken.None);
        var old = _repository.ReadManifest(first)!;
        var second = await _repository.PublishAsync(Publication("after"), Cases(Case("a")), CancellationToken.None);
        Assert.NotEqual(first, second);
        Assert.Equal(JsonSerializer.Serialize(old.Summary, ReviewJson.Options),
            JsonSerializer.Serialize(_repository.ReadManifest(first)!.Summary, ReviewJson.Options));
    }

    [Fact]
    public async Task OpenProposalInputsAreProtected()
    {
        var assessments = new AssessmentRepository(_database);
        assessments.Record(Assessment("assessment-one"));
        assessments.Record(Assessment("unreferenced"));
        var id = await _repository.PublishAsync(Publication("protected") with { InputReferences = ["assessment-one"] },
            Cases(Case("a")), CancellationToken.None);
        assessments.DeleteByProposal(_proposal, exceptAssessmentId: null);
        Assert.Equal("assessment-one", assessments.Get("assessment-one").AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get("unreferenced"));
        Assert.True(_repository.ReadManifest(id)!.DetailAvailable);
    }

    [Fact]
    public async Task DeferDropsDetailButKeepsSummary()
    {
        var id = await _repository.PublishAsync(Publication("deferred"), Cases(Case("a")), CancellationToken.None);
        var before = _repository.ReadManifest(id)!;
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            ReviewReportRetention.DropDetail(connection, transaction, _proposal.Value, "2026-01-01T00:00:00.0000000Z");
            transaction.Commit();
        }
        var after = _repository.ReadManifest(id)!;
        Assert.False(after.DetailAvailable);
        Assert.Equal(JsonSerializer.Serialize(before.Summary.Summary, ReviewJson.Options),
            JsonSerializer.Serialize(after.Summary.Summary, ReviewJson.Options));
        Assert.Empty(after.InputReferences);
    }

    [Fact]
    public async Task PromotedAssessmentSurvivesCleanup()
    {
        var assessments = new AssessmentRepository(_database);
        assessments.Record(Assessment("current-assessment"));
        var id = await _repository.PublishAsync(Publication("promoted") with { InputReferences = ["current-assessment"] },
            Cases(Case("a")), CancellationToken.None);
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE MotifMetadata SET CurrentAssessmentId = 'current-assessment';";
            command.ExecuteNonQuery();
            ReviewReportRetention.DropDetail(connection, transaction, _proposal.Value, "2026-01-01T00:00:00.0000000Z");
            transaction.Commit();
        }
        assessments.DeleteByProposal(_proposal, exceptAssessmentId: null);
        Assert.Equal("current-assessment", assessments.Get("current-assessment").AssessmentId);
        Assert.NotNull(_repository.ReadManifest(id));
    }

    private string OtherProposal()
    {
        var other = CanonicalId.Mint("proposal/");
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", other.Value);
        command.ExecuteNonQuery();
        return other.Value;
    }

    [Fact]
    public async Task NewestTrialStaysExportableWhenSameProposalIsOverBudget()
    {
        var small = new ReviewReportRepository(_database, detailBudget: 10_000);
        var first = await small.PublishAsync(Publication("first") with { EstimatedDetailBytes = 9_000 }, Cases(Case("a")), CancellationToken.None);
        var second = await small.PublishAsync(Publication("second") with { EstimatedDetailBytes = 9_500 }, Cases(Case("a")), CancellationToken.None);
        Assert.False(small.ReadManifest(first)!.DetailAvailable);
        Assert.Contains(small.ReadManifest(first)!.Summary.Limitations, item => item.Code == ReviewReportRetention.SupersededCode);
        Assert.True(small.ReadManifest(second)!.DetailAvailable);
    }

    [Fact]
    public async Task OnlyTheThreeMostRecentProposalsKeepTheirNewestReport()
    {
        var small = new ReviewReportRepository(_database, detailBudget: 10_000);
        var ids = new List<ReviewReportId>();
        foreach (var (name, proposal) in new[] { ("a", _proposal.Value), ("b", OtherProposal()), ("c", OtherProposal()), ("d", OtherProposal()) })
            ids.Add(await small.PublishAsync(Publication(name) with { ProposalId = proposal, EstimatedDetailBytes = 9_000 },
                Cases(Case("a")), CancellationToken.None));
        var evicted = small.ReadManifest(ids[0])!;
        Assert.False(evicted.DetailAvailable);
        var limitation = Assert.Single(evicted.Summary.Limitations, item => item.Code == "store-budget");
        Assert.Contains("Re-run the Trial", limitation.Text);
        Assert.All(ids.Skip(1), id => Assert.True(small.ReadManifest(id)!.DetailAvailable));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ReviewReportCases WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$id", ids[0].Value);
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task SingleOverBudgetReportStaysAvailableAndSaysSo()
    {
        var small = new ReviewReportRepository(_database, detailBudget: 100);
        var id = await small.PublishAsync(Publication("huge") with { EstimatedDetailBytes = 5_000 }, Cases(Case("a")), CancellationToken.None);
        var stored = small.ReadManifest(id)!;
        Assert.True(stored.DetailAvailable);
        var limitation = Assert.Single(stored.Summary.Limitations, item => item.Code == ReviewReportRetention.OverBudgetCode);
        Assert.Contains("5000 bytes", limitation.Text);
        Assert.Contains("100 bytes", limitation.Text);
        Assert.Contains("older reports' detail is still held", limitation.Text);
        Assert.DoesNotContain("was released", limitation.Text);
        Assert.Contains("Trial result itself is complete", limitation.Text);
        Assert.DoesNotContain("unmeasured", limitation.Text);
    }

    [Fact]
    public async Task LaneScaleReportFarOverBudgetStaysAvailableEvenWhenUnderestimated()
    {
        var id = await _repository.PublishAsync(Publication("lane") with { EstimatedDetailBytes = 1 }, ManyCases(120_000), CancellationToken.None);
        var stored = _repository.ReadManifest(id)!;
        Assert.True(stored.DetailAvailable);
        Assert.Contains(stored.Summary.Limitations, item => item.Code == ReviewReportRetention.OverBudgetCode);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DetailBytes FROM ReviewReports WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$id", id.Value);
        Assert.True((long)command.ExecuteScalar()! > 100_000_000);
    }

    private static async IAsyncEnumerable<ReviewCaseDelta> ManyCases(int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return Case("case-" + i);
            if (i % 1_000 == 0) await Task.Yield();
        }
    }

    private async Task<ReviewReportId[]> PublishSeveralTrials(ReviewReportRepository small)
    {
        var ids = new List<ReviewReportId>();
        foreach (var name in new[] { "t1", "t2", "t3" })
            ids.Add(await small.PublishAsync(Publication(name) with { EstimatedDetailBytes = 500 }, Cases(Case("a")), CancellationToken.None));
        Assert.All(ids, id => Assert.True(small.ReadManifest(id)!.DetailAvailable));
        return [.. ids];
    }

    [Fact]
    public async Task ProposalWithSeveralTrialsKeepsOnlyItsNewestWhenAnotherProposalNeedsSpace()
    {
        var small = new ReviewReportRepository(_database, detailBudget: 10_000);
        var trials = await PublishSeveralTrials(small);
        await small.PublishAsync(Publication("other") with { ProposalId = OtherProposal(), EstimatedDetailBytes = 9_000 },
            Cases(Case("a")), CancellationToken.None);
        Assert.False(small.ReadManifest(trials[0])!.DetailAvailable);
        Assert.False(small.ReadManifest(trials[1])!.DetailAvailable);
        Assert.True(small.ReadManifest(trials[2])!.DetailAvailable);
    }

    [Fact]
    public async Task TiedCreatedUtcKeepsBothNewestReports()
    {
        var small = new ReviewReportRepository(_database, detailBudget: 10_000);
        var trials = await PublishSeveralTrials(small);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ReviewReports SET CreatedUtc=(SELECT CreatedUtc FROM ReviewReports WHERE ReportId=$newest) WHERE ReportId=$tied;";
            command.Parameters.AddWithValue("$newest", trials[2].Value);
            command.Parameters.AddWithValue("$tied", trials[1].Value);
            command.ExecuteNonQuery();
        }
        await small.PublishAsync(Publication("other") with { ProposalId = OtherProposal(), EstimatedDetailBytes = 9_000 },
            Cases(Case("a")), CancellationToken.None);
        Assert.False(small.ReadManifest(trials[0])!.DetailAvailable);
        Assert.True(small.ReadManifest(trials[1])!.DetailAvailable);
        Assert.True(small.ReadManifest(trials[2])!.DetailAvailable);
    }

    [Fact]
    public async Task EvictionClearsInputReferencesSoAssessmentsCanBePruned()
    {
        var small = new ReviewReportRepository(_database, detailBudget: 10_000);
        var old = await small.PublishAsync(Publication("a") with { EstimatedDetailBytes = 9_000, InputReferences = ["input-a"] },
            Cases(Case("a")), CancellationToken.None);
        Assert.Equal(["input-a"], small.ReadManifest(old)!.InputReferences);
        await small.PublishAsync(Publication("b") with { ProposalId = OtherProposal(), EstimatedDetailBytes = 9_000 }, Cases(Case("a")), CancellationToken.None);
        await small.PublishAsync(Publication("c") with { ProposalId = OtherProposal(), EstimatedDetailBytes = 9_000 }, Cases(Case("a")), CancellationToken.None);
        await small.PublishAsync(Publication("d") with { ProposalId = OtherProposal(), EstimatedDetailBytes = 9_000 }, Cases(Case("a")), CancellationToken.None);
        var evicted = small.ReadManifest(old)!;
        Assert.False(evicted.DetailAvailable);
        Assert.Empty(evicted.InputReferences);
    }

    [Fact]
    public async Task BoundedDifferenceRowsRemainUnchanged()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ProposalDifferenceCases;";
        var before = command.ExecuteScalar();
        await _repository.PublishAsync(Publication("independent"), Cases(Case("a")), CancellationToken.None);
        Assert.Equal(before, command.ExecuteScalar());
    }

    [Fact]
    public async Task RemovedArchivedJobStillProtectsOpenReportScratch()
    {
        var jobs = new JobRepository(_database);
        jobs.Create("trial", "project", TrialJobHandler.TrialKind, "{}", DateTimeOffset.UtcNow.ToString("O"));
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc=UpdatedUtc WHERE JobId='trial';";
            command.ExecuteNonQuery();
        }
        var id = await _repository.PublishAsync(Publication("scratch"), Cases(Case("a")), CancellationToken.None);
        jobs.DeleteArchived("trial");
        var root = Path.Combine(_root, "scratch");
        var scratch = Path.Combine(root, Path.GetFileName(TrialScratchPath.ForJob("trial")));
        Directory.CreateDirectory(scratch);
        Directory.SetLastWriteTimeUtc(scratch, DateTime.UtcNow.AddDays(-3));
        TrialScratchRetention.Sweep([(_database, "project")], root);
        Assert.True(_repository.ReadManifest(id)!.DetailAvailable);
        Assert.True(Directory.Exists(scratch));
    }

    [Theory]
    [InlineData("deferred")]
    [InlineData("rejected")]
    public async Task LatePublicationAfterDecisionKeepsOnlySummary(string status)
    {
        new ProposalRepository(_database).SetStatus(_proposal, status, null);
        var id = await _repository.PublishAsync(Publication("late") with { InputReferences = ["input"] },
            Cases(Case("a")), CancellationToken.None);
        var stored = _repository.ReadManifest(id)!;
        Assert.False(stored.DetailAvailable);
        Assert.Empty(stored.InputReferences);
        Assert.Equal(DetailAvailability.Unavailable, stored.Summary.DetailAvailability);
        Assert.Contains(stored.Summary.Limitations, item => item.Code == "detail-released");
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ReviewReportCases;";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task DecisionCleanupDoesNotResignDamagedSummary()
    {
        var id = await _repository.PublishAsync(Publication("damaged"), Cases(Case("a")), CancellationToken.None);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ReviewReports SET SummaryJson=json_set(SummaryJson,'$.summary.wordforms.requested',999);";
            command.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => _repository.ReadManifest(id));
        Assert.Throws<InvalidDataException>(() => new ProposalRepository(_database).SetStatus(_proposal, "deferred", null));
        Assert.Throws<InvalidDataException>(() => _repository.ReadManifest(id));
    }

    private ReviewReportPublication Publication(string digest) =>
        new("project", _proposal.Value, "trial", "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(digest))),
            Report(), [], 1_000_000);

    private NewAssessmentRecord Assessment(string id) => new(
        AssessmentId: id, ProposalId: _proposal, ProposalIntentDigest: "sha256:intent", Assessor: "pangloss",
        Kind: "Correctness", ScopeJson: "{}", ScopeDigest: "sha256:scope",
        Subject: new AssessmentSubject.Words(Selection.Create("selection", ["sample"]), "whitespace", "1"),
        BaselineToken: "{}", OutcomeDigest: "sha256:outcome", SemanticDigest: "sha256:semantic",
        GrammarSourceSha256: "sha256:grammar", ModelFingerprint: "fingerprint", Pipeline: "pipeline",
        DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words([]), SavedUtc: null);

    [Fact]
    public async Task EveryStoppedCaseIsStreamedFromTheRetainedCasesAndPinsReadWithoutTheSummary()
    {
        const int stopped = 300;
        var stoppedCases = Enumerable.Range(0, stopped).Select(number => Case("s" + number.ToString("D4")) with
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete, Parsed = true },
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["time-limit"], StopDetails = ["slow"] },
        });
        var id = await _repository.PublishAsync(Publication("stopped"), Cases([Case("fine"), .. stoppedCases]), CancellationToken.None);
        var streamed = _repository.StreamStoppedCases("project", id).ToArray();
        Assert.Equal(stopped, streamed.Length);
        Assert.All(streamed, row => { Assert.Equal(Side.After, row.Side); Assert.Equal(["time-limit"], row.Reasons); Assert.Equal(["slow"], row.Details); });
        Assert.Equal(streamed.Select(row => row.CaseKey).Order(StringComparer.Ordinal), streamed.Select(row => row.CaseKey));
        Assert.Equal(JsonSerializer.Serialize(_repository.ReadManifest(id)!.Summary.Pins, ReviewJson.Options), JsonSerializer.Serialize(_repository.ReadPins(id), ReviewJson.Options));
        Assert.Null(_repository.ReadPins(new ReviewReportId("review-report/absent")));
    }

    [Fact]
    public async Task StreamStoppedCasesDeduplicatesSameWordOnSameSideAcrossCaseKeys()
    {
        var corpus = new ReviewCaseDelta("sha256:ff", "wk", "saat", "ws", false, false, false, [], [], [], [])
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Unavailable, Parsed = null, StopReasons = ["invalid-evidence"] },
        };
        var gold = new ReviewCaseDelta("sha256:0d", "wk", "saat", "ws", false, false, false, [], [], [], [])
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Unavailable, Parsed = null, StopReasons = ["invalid-evidence"] },
        };
        var after = new ReviewCaseDelta("sha256:ff", "wk", "saat", "ws", false, false, false, [], [], [], [])
        {
            After = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["time-limit"] },
        };
        var id = await _repository.PublishAsync(Publication("stopped-dedup"), Cases(corpus, gold), CancellationToken.None);
        var streamed = _repository.StreamStoppedCases("project", id).ToArray();
        var row = Assert.Single(streamed);
        Assert.Equal("sha256:0d", row.CaseKey);
        Assert.Equal("saat", row.Word);
        Assert.Equal(Side.Before, row.Side);

        var id2 = await _repository.PublishAsync(Publication("stopped-both-sides"), Cases(after, gold), CancellationToken.None);
        var both = _repository.StreamStoppedCases("project", id2).ToArray();
        Assert.Equal(2, both.Length);
        Assert.Contains(both, item => item.Side == Side.Before && item.Word == "saat");
        Assert.Contains(both, item => item.Side == Side.After && item.Word == "saat");
    }

    [Fact]
    public async Task StreamStoppedCasesKeepsSharedSpellingInDifferentWritingSystems()
    {
        var ws1 = new ReviewCaseDelta("sha256:01", "wk", "saat", "ws1", false, false, false, [], [], [], [])
        {
            Before = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Stopped, Parsed = false, StopReasons = ["time-limit"] },
        };
        var ws1Dup = ws1 with { CaseKey = "sha256:03" };
        var ws2 = ws1 with { CaseKey = "sha256:02", WritingSystemId = "ws2" };
        var id = await _repository.PublishAsync(Publication("stopped-multi-ws"), Cases(ws1, ws1Dup, ws2), CancellationToken.None);
        var streamed = _repository.StreamStoppedCases("project", id).ToArray();
        Assert.Equal(["sha256:01", "sha256:02"], streamed.Select(item => item.CaseKey));
    }

    private static ReviewCaseDelta Case(string key) => new(key, key, key, "ws", false, false, false, [], [], [], []);
    private static async IAsyncEnumerable<ReviewCaseDelta> Cases(params ReviewCaseDelta[] cases)
    {
        foreach (var item in cases) { yield return item; await Task.Yield(); }
    }
    private static async IAsyncEnumerable<ReviewCaseDelta> Interrupted()
    {
        yield return Case("a");
        await Task.Yield();
        throw new InvalidOperationException("interrupted");
    }

    private ReportView Report()
    {
        var report = (ReportView)Create(typeof(ReportView));
        return report with
        {
            Schema = "motif.proposal-review-report", SchemaVersion = 1,
            Pins = report.Pins with { ProjectKey = "project", ProposalId = _proposal.Value, TrialJobId = "trial" },
            Summary = report.Summary with
            {
                Notice = "No red flags means only 'not bad', never 'good'.",
                Incomplete = report.Summary.Incomplete with { Label = "Incomplete" },
            },
            FlagEvidence = Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Unavailable, [], 0)).ToArray(),
        };
    }
    private static object Create(Type type)
    {
        if (type == typeof(BaselineToken)) return new BaselineToken("project", "sha256:" + new string('a', 64), "v1",
            "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        if (type == typeof(string)) return "test";
        if (type == typeof(long)) return 1L;
        if (type == typeof(int)) return 1;
        if (type == typeof(double)) return 1d;
        if (type == typeof(bool)) return false;
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0)!;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        if (type == typeof(ReadTarget)) return new ReadTarget(TargetKind.Resource, "test", "motif://test", null, null);
        if (type == typeof(EvidencePin)) return Create(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts) || type == typeof(ParserWorkChange)) return new ParserWorkChange();
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(parameter =>
            Nullable.GetUnderlyingType(parameter.ParameterType) is not null ||
            new NullabilityInfoContext().Create(parameter).ReadState == NullabilityState.Nullable
                ? null : Create(parameter.ParameterType)).ToArray());
    }
    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
