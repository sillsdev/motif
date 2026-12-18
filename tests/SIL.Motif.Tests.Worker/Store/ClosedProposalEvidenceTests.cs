using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>Closed Proposals lose their Trial evidence; live Proposals and the last applied keep theirs.</summary>
public sealed class ClosedProposalEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-closed-evidence-" + Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;
    private readonly AssessmentRepository _repository;
    private int _next;

    public ClosedProposalEvidenceTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "closed.fwdata"), "closed");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "closed.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _repository = new AssessmentRepository(_database);
    }

    [Theory]
    [InlineData("proposed")]
    [InlineData("deferred")]
    public void ALiveProposalKeepsEveryPieceOfItsTrialEvidence(string status)
    {
        var live = Seed(status);

        var eviction = Evict(fullPass: true);
        ClosedProposalEvidence.SweepFiles(_database);

        Assert.Equal(0, eviction.Proposals);
        Assert.True(live.Survives(this));
    }

    [Fact]
    public void ADraftKeepsItsEvidenceEvenWhenItsStatusIsTerminal()
    {
        var draft = Seed("rejected");
        Execute($"UPDATE Proposals SET DraftName = 'd' WHERE ProposalId = '{draft.Proposal.Value}';");

        Evict(fullPass: true);
        ClosedProposalEvidence.SweepFiles(_database);

        Assert.True(draft.Survives(this));
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    [InlineData("superseded")]
    public void ASetAsideProposalLosesItsJobsAssessmentsReportsAndFiles(string status)
    {
        var closed = Seed(status);
        var live = Seed("proposed");

        var eviction = Evict();
        ClosedProposalEvidence.SweepFiles(_database);

        Assert.Equal(1, eviction.Proposals);
        Assert.Equal(1, eviction.Jobs);
        Assert.Equal(2, eviction.Assessments);
        Assert.True(closed.Gone(this));
        Assert.Equal("1", Scalar($"SELECT COUNT(*) FROM Proposals WHERE ProposalId = '{closed.Proposal.Value}';"));
        Assert.True(live.Survives(this));
    }

    [Fact]
    public void AnAppliedProposalLosesItsEvidenceAtOnce()
    {
        var applied = Enumerable.Range(0, 3).Select(index =>
        {
            var seeded = Seed("applied");
            Execute($"INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES " +
                $"('receipt-{index}', '{seeded.Proposal.Value}', 'x', '{{}}', '2026-01-0{index + 1}T00:00:00Z');");
            return seeded;
        }).ToArray();

        var eviction = Evict();
        ClosedProposalEvidence.SweepFiles(_database);

        Assert.Equal(3, eviction.Proposals);
        Assert.All(applied, proposal => Assert.True(proposal.Gone(this)));
    }

    [Fact]
    public void ATrialStillRunningForAClosedProposalKeepsItsJob()
    {
        var closed = Seed("withdrawn");
        Execute($"UPDATE Jobs SET Status = 'running' WHERE JobId = '{closed.Job}';");

        Evict();

        Assert.Equal("1", Scalar($"SELECT COUNT(*) FROM Jobs WHERE JobId = '{closed.Job}';"));
    }

    [Fact]
    public void AnAssessmentAPinOrAReportStillNeedsOutlivesItsClosedProposal()
    {
        var closed = Seed("rejected");
        Execute($"INSERT INTO AssessmentPins VALUES ('{closed.Before}', 'person', '2026-01-01T00:00:00Z');");

        Evict();

        Assert.Equal([closed.Before], Ids("SELECT AssessmentId FROM Assessments;"));
    }

    [Fact]
    public void AnExportNoBindingNamesGoesOnceItIsAnHourOldAndABoundOneStays()
    {
        var live = Seed("proposed");
        var directory = MotifDatabase.TrialExportDirectory(_database.FullPath);
        var old = Path.Combine(directory, new string('a', 64) + "." + new string('b', 64) + ".json");
        var fresh = Path.Combine(directory, new string('c', 64) + "." + new string('d', 64) + ".json");
        File.WriteAllText(old, "{}");
        File.WriteAllText(fresh, "{}");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));

        var sweep = ClosedProposalEvidence.SweepFiles(_database);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(live.Export));
        Assert.True(sweep.BytesRemoved >= 2);
    }

    [Fact]
    public void ASidecarSweepIsOverBudgetOnlyAboveTheTargetAndNeverEvictsLiveFiles()
    {
        var live = Seed("proposed");

        var sweep = ClosedProposalEvidence.SweepFiles(_database);

        Assert.False(sweep.OverBudget);
        Assert.True(sweep.BytesKept > 0);
        Assert.True(live.Survives(this));
        Assert.False(new SidecarSweep(0, ClosedProposalEvidence.SidecarBudgetBytes).OverBudget);
        Assert.True(new SidecarSweep(0, ClosedProposalEvidence.SidecarBudgetBytes + 1).OverBudget);
    }

    [Fact]
    public void ASecondPassOverAnEvictedStoreFindsNothingAndRemovesNothing()
    {
        Seed("withdrawn");
        Evict();
        ClosedProposalEvidence.SweepFiles(_database);

        var again = Evict();
        var sweep = ClosedProposalEvidence.SweepFiles(_database);

        Assert.Equal((0, 0, 0), (again.Proposals, again.Jobs, again.Assessments));
        Assert.Equal(0, sweep.BytesRemoved);
    }

    [Fact]
    public void AClosedAssessmentACitedLiveTrialInputNeedsStays()
    {
        var closed = Seed("rejected");
        var live = Seed("proposed");
        var proposalJson = System.Text.Json.JsonSerializer.Serialize(new { proposalId = live.Proposal.Value });
        var input = System.Text.Json.JsonSerializer.Serialize(new { proposalJson, baselineAssessmentIds = new[] { closed.Before } });
        new JobRepository(_database).Create("live-second", "project", "trial", input, "2026-01-02T00:00:00Z");

        Evict();

        Assert.Contains(closed.Before, Ids("SELECT AssessmentId FROM Assessments;"));
        Assert.DoesNotContain(closed.After, Ids("SELECT AssessmentId FROM Assessments;"));
    }

    [Fact]
    public void AClosedAssessmentALiveReviewReportCitesStays()
    {
        var closed = Seed("rejected");
        var live = Seed("proposed");
        Execute($"UPDATE ReviewReports SET InputReferencesJson = '[\"{closed.Before}\"]' WHERE ProposalId = '{live.Proposal.Value}';");

        Evict();

        Assert.Contains(closed.Before, Ids("SELECT AssessmentId FROM Assessments;"));
    }

    [Fact]
    public void AClosedAssessmentAReceiptNamesStays()
    {
        var closed = Seed("withdrawn");
        Execute($"INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES " +
            $"('r', '{closed.Proposal.Value}', 'x', '{{\"assessmentIds\":[\"{closed.Before}\"]}}', '2026-01-01T00:00:00Z');");

        Evict();

        Assert.Equal([closed.Before], Ids("SELECT AssessmentId FROM Assessments;"));
    }

    [Fact]
    public void AnOrdinaryPassLeavesAnAssessmentAPinReleasedLaterToTheFullPass()
    {
        var closed = Seed("rejected");
        Execute($"INSERT INTO AssessmentPins VALUES ('{closed.Before}', 'person', '2026-01-01T00:00:00Z');");
        Evict();
        Execute("DELETE FROM AssessmentPins;");

        var ordinary = Evict();
        var full = Evict(fullPass: true);

        Assert.Equal(0, ordinary.Assessments);
        Assert.Equal(1, full.Assessments);
        Assert.Equal(1, full.Proposals);
        Assert.Empty(Ids("SELECT AssessmentId FROM Assessments;"));
    }

    [Fact]
    public void AnActiveTrialsReviewReportIsNotRemoved()
    {
        var closed = Seed("withdrawn");
        Execute($"UPDATE Jobs SET Status = 'running' WHERE JobId = '{closed.Job}';");

        Evict();

        Assert.Equal(1, Count("ReviewReports", "ProposalId", closed.Proposal.Value));
    }

    [Fact]
    public void ACompletedTrialReleasesClosedEvidenceThroughTheTrialRetention()
    {
        var closed = Seed("rejected");
        var live = Seed("proposed");
        using var lease = ProjectParseLease.TryAcquire(_database)!;

        var released = SupersededTrialRetention.Run(_database, lease, Path.Combine(_root, "worker-root"));

        Assert.Equal(2, released.Assessments);
        Assert.True(closed.Gone(this));
        Assert.True(live.Survives(this));
    }

    [Fact]
    public void ARetentionPassWithNothingToReleaseReportsZero()
    {
        Seed("proposed");
        using var lease = ProjectParseLease.TryAcquire(_database)!;

        Assert.Equal((0, 0), SupersededTrialRetention.Run(_database, lease, Path.Combine(_root, "worker-root")));
    }

    [Fact]
    public void ClosedProposalEvictionSweepsReviewReadingsAndJobInputsAndIncludesThemInSidecarSize()
    {
        var closed = Seed("withdrawn");
        var live = Seed("proposed");
        Execute($"UPDATE ReviewReports SET DetailAvailable = 1 WHERE ProposalId = '{live.Proposal.Value}';");

        var closedReadingsDir = ReviewRowArtifacts.DirectoryFor(_database, $"review-{closed.Job.Split('-')[1]}");
        var liveReadingsDir = ReviewRowArtifacts.DirectoryFor(_database, $"review-{live.Job.Split('-')[1]}");
        Directory.CreateDirectory(closedReadingsDir);
        Directory.CreateDirectory(liveReadingsDir);
        File.WriteAllBytes(Path.Combine(closedReadingsDir, new string('a', 64) + ".json"), new byte[120]);
        File.WriteAllBytes(Path.Combine(liveReadingsDir, new string('b', 64) + ".json"), new byte[150]);

        var closedWordList = JobWordLists.Store(_database, ["closedword"]);
        var liveWordList = JobWordLists.Store(_database, ["liveword"]);
        var jobInputsDir = SIL.Motif.Host.MotifDataPaths.JobInputs(_database.FullPath);
        var closedJobInputPath = Path.Combine(jobInputsDir, closedWordList.Sha256 + ".words.json");
        var liveJobInputPath = Path.Combine(jobInputsDir, liveWordList.Sha256 + ".words.json");
        var aged = DateTime.UtcNow - JobWordLists.UnreferencedGrace - TimeSpan.FromMinutes(10);
        File.SetLastWriteTimeUtc(closedJobInputPath, aged);
        File.SetLastWriteTimeUtc(liveJobInputPath, aged);
        var liveProposalJson = System.Text.Json.JsonSerializer.Serialize(new { proposalId = live.Proposal.Value });
        var liveInputJson = System.Text.Json.JsonSerializer.Serialize(new { proposalJson = liveProposalJson, wordList = liveWordList });
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE JobPayloads SET InputJson = $input WHERE JobId = $job;";
            command.Parameters.AddWithValue("$input", liveInputJson);
            command.Parameters.AddWithValue("$job", live.Job);
            command.ExecuteNonQuery();
        }

        var sizeBefore = ClosedProposalEvidence.Size(_database);
        Assert.True(sizeBefore >= 120 + 150 + new FileInfo(closedJobInputPath).Length + new FileInfo(liveJobInputPath).Length);

        var eviction = Evict();
        var sweep = ClosedProposalEvidence.SweepFiles(_database, evictedReviewReportIds: eviction.EvictedReviewReportIds);

        Assert.False(Directory.Exists(closedReadingsDir));
        Assert.True(Directory.Exists(liveReadingsDir));
        Assert.False(File.Exists(closedJobInputPath));
        Assert.True(File.Exists(liveJobInputPath));
        Assert.True(sweep.BytesRemoved > 0);
        Assert.True(sweep.BytesKept < sizeBefore);
    }

    private ClosedEvidenceEviction Evict(bool fullPass = false)
    {
        using var lease = ProjectParseLease.TryAcquire(_database)!;
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var eviction = ClosedProposalEvidence.Evict(connection, transaction, lease, [], fullPass);
        transaction.Commit();
        return eviction;
    }

    private Seeded Seed(string status)
    {
        var number = ++_next;
        var proposal = CanonicalId.Mint("proposal/");
        Execute($"INSERT INTO Proposals (ProposalId, Status) VALUES ('{proposal.Value}', '{status}');");
        var before = $"before-{number}";
        var after = $"after-{number}";
        Record(before, proposal, number);
        Record(after, proposal, number);
        var job = $"job-{number}";
        var proposalJson = System.Text.Json.JsonSerializer.Serialize(new { proposalId = proposal.Value });
        var input = System.Text.Json.JsonSerializer.Serialize(new { proposalJson, baselineAssessmentIds = new[] { before } });
        new JobRepository(_database).Create(job, "project", "trial", input, "2026-01-01T00:00:00Z");
        Execute($"UPDATE Jobs SET Status = 'completed', ResultJson = '{{\"assessmentIds\":[\"{after}\"]}}' WHERE JobId = '{job}';");
        var key = ClosedProposalEvidence.KeyOf(job);
        Execute($"INSERT INTO Reports (ReportId, ReportJson, CreatedUtc, Kind) VALUES ('trial-export/{key}', " +
            $"'{{\"proposalId\":\"{proposal.Value}\"}}', '2026-01-01T00:00:00Z', 'trial-export-binding');");
        Execute($"INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, " +
            $"SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) VALUES ('review-{number}', 'k', " +
            $"'{proposal.Value}', '{job}', 'm{number}', '{{}}', 's', '[]', 0, 0, '2026-01-01T00:00:00Z');");
        var directory = MotifDatabase.TrialExportDirectory(_database.FullPath);
        Directory.CreateDirectory(directory);
        var export = Path.Combine(directory, key + "." + new string('e', 64) + ".json");
        File.WriteAllText(export, "{}");
        File.SetLastWriteTimeUtc(export, DateTime.UtcNow.AddDays(-2));
        return new Seeded(proposal, job, before, after, key, export);
    }

    private void Record(string id, CanonicalId proposal, int run)
    {
        var scopeWords = "\"a\",\"b\"";
        var words = Enumerable.Range(0, 5)
            .Select(index => SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word($"w{run:D2}-{index:D3}", true)).ToArray();
        _repository.Record(new NewAssessmentRecord(
            AssessmentId: id, ProposalId: proposal, ProposalIntentDigest: "sha256:intent",
            Assessor: "pangloss", Kind: "Correctness", ScopeJson: $"{{\"words\":[{scopeWords}]}}", ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("selection-1", ["bo", "za"]), "whitespace", "1"),
            BaselineToken: "{\"baseline\":true}", OutcomeDigest: "sha256:outcome", SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar", ModelFingerprint: "fingerprint", Pipeline: "pipeline",
            DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words(words),
            SavedUtc: DateTimeOffset.UtcNow.AddMinutes(run - 30).ToString("O")));
    }

    private sealed record Seeded(CanonicalId Proposal, string Job, string Before, string After, string Key, string Export)
    {
        internal bool Survives(ClosedProposalEvidenceTests test) =>
            test.Count("Jobs", "JobId", Job) == 1 && test.Count("Assessments", "AssessmentId", Before) == 1 &&
            test.Count("Assessments", "AssessmentId", After) == 1 && test.Count("Reports", "ReportId", "trial-export/" + Key) == 1 &&
            test.Count("ReviewReports", "ProposalId", Proposal.Value) == 1 && File.Exists(Export);

        internal bool Gone(ClosedProposalEvidenceTests test) =>
            test.Count("Jobs", "JobId", Job) == 0 && test.Count("Assessments", "ProposalId", Proposal.Value) == 0 &&
            test.Count("Reports", "ReportId", "trial-export/" + Key) == 0 &&
            test.Count("ReviewReports", "ProposalId", Proposal.Value) == 0 && !File.Exists(Export);
    }

    private int Count(string table, string column, string value) =>
        int.Parse(Scalar($"SELECT COUNT(*) FROM {table} WHERE {column} = '{value}';"), System.Globalization.CultureInfo.InvariantCulture);

    private void Execute(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string Scalar(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    private List<string> Ids(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return values;
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
