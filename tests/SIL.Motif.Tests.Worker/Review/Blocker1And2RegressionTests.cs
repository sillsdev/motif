using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class Blocker1And2RegressionTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = MachineScope.UniqueScratch("motif-b12-reg-");
    private readonly MotifDatabase _database;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    public Blocker1And2RegressionTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(
            Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HashingCountingStreamMatchesSerializeToUtf8BytesDigestAndLength(bool withDeclaredLosses)
    {
        var payload = new
        {
            input = "sha256:" + new string('a', 64),
            jobId = "job/parity",
            items = Enumerable.Range(0, 2000).Select(i => new { Word = $"w{i:D5}", Count = i, Ok = i % 2 == 0 }).ToArray(),
        };
        var options = MotifJson.CreateOptions();
        var raw = JsonSerializer.SerializeToUtf8Bytes(payload, options);
        var declared = withDeclaredLosses ? new[] { "alpha", "beta\tanalysis-1" } : [];
        var combined = declared.Length == 0 ? raw
            : [.. raw, .. Encoding.UTF8.GetBytes("\nexpected-losses:" + string.Join('\n', declared))];
        var expectedDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(combined));

        using var hashing = new HashingCountingStream();
        JsonSerializer.Serialize(hashing, payload, options);
        var actualLength = hashing.BytesWritten;
        if (declared.Length > 0)
            hashing.Write(Encoding.UTF8.GetBytes("\nexpected-losses:" + string.Join('\n', declared)));
        var actualDigest = "sha256:" + Convert.ToHexStringLower(hashing.GetHashAndReset());

        Assert.Equal(raw.Length, actualLength);
        Assert.Equal(expectedDigest, actualDigest);
    }

    [Fact]
    public void RealBaselineEnrichmentMatchesTrialOverlayWithoutRewritingUnchangedWordsAndUsesRestrictToSelection()
    {
        const int baselineCount = 2000;
        const int screenedCount = 22;
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('b', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var allWords = Enumerable.Range(0, baselineCount).Select(i => $"w{i:D5}").ToArray();
        var screenedWords = allWords.Take(screenedCount).ToArray();
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:words", null, "sha256:rows", null, "sha256:stderr", 500, 5000, 1);

        var sig = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);

        // Populate all 5 AssessCommand-only enrichment fields on Baseline rows.
        var baseRows = allWords.Select((w, i) =>
        {
            var baseWord = ProposalCompareExports.SyntheticWord(w, parsed: i % 2 == 0, work: 100, signature: sig);
            return baseWord with
            {
                ProjectStanding = ProjectStanding.Approved,
                OccurrenceCount = 5 + (i % 3),
                ReadingGrades = [ReadingGrade.Approved],
                AnalysisComparison = new WordAnalysisComparison([], [], []),
                MissedApprovedCount = 1,
                MissedApproved = [new ParserReading([])],
            };
        }).ToArray();

        // Trial rows omit all 5 enrichment fields, with only 2 words actually changed.
        var afterRows = screenedWords.Select((w, i) =>
        {
            var word = ProposalCompareExports.SyntheticWord(w, parsed: i < 2 ? !(i % 2 == 0) : i % 2 == 0, work: 100, signature: sig);
            return word with { ProjectStanding = ProjectStanding.Approved };
        }).ToArray();

        var repo = new AssessmentRepository(_database);
        var fullScope = ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var screenScope = ScopeCodec.Write(new StoredScope.Trial("screen", screenedWords, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        repo.Record(ProposalCompareExports.NewTestAssessment("base-real", null, baselineJson, fullScope,
            Selection.Create("all", allWords), invocation, baseRows));
        repo.Record(ProposalCompareExports.NewTestAssessment("after-screen", "base-real", baselineJson, screenScope,
            Selection.Create("screen", screenedWords), invocation with { InvocationId = "inv/a" }, afterRows,
            proposalId: _proposal, intentDigest: "sha256:intent"));

        var deltaRows = Scalar("SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId = 'after-screen';");
        Assert.Equal(2L, deltaRows);

        var deltaManifestBytes = ScalarBlob("SELECT p.Payload FROM Assessments a JOIN AssessmentWordPayloads p ON p.Hash = a.WorkDeltaPayload WHERE a.AssessmentId = 'after-screen';");
        Assert.NotNull(deltaManifestBytes);
        var deltaJson = Encoding.UTF8.GetString(StoredPayload.DecompressBytes(deltaManifestBytes!));
        using var deltaDoc = JsonDocument.Parse(deltaJson);
        Assert.True(deltaDoc.RootElement.GetProperty("RestrictToSelection").GetBoolean());
        Assert.False(deltaDoc.RootElement.TryGetProperty("RemovedWords", out _));

        // Read-back preserves exact screened membership and changed rows.
        var readBack = repo.Get("after-screen");
        Assert.Equal(screenedCount, readBack.Words!.Count);
        Assert.Equal(screenedWords, readBack.Words.Select(w => w.Word).ToArray());
        Assert.Equal(afterRows[0].Outcome, readBack.Words[0].Outcome);
        Assert.Equal(afterRows[1].Outcome, readBack.Words[1].Outcome);
    }

    [Fact]
    public void RetainedInvocationsCompressLargeSelectionAndScopePayloadsAndRoundTripExactly()
    {
        var words = Enumerable.Range(0, 1000).Select(i => $"தமிழ்{i:D5}".Normalize(NormalizationForm.FormD)).ToArray();
        var selection = Selection.Create("all", words);
        var descriptor = new SelectionDescriptor([], [], false, false, null, null, words, selection.Sha256, []);
        descriptor = descriptor with { DescriptorSha256 = SelectionDescriptorDigest.Compute(descriptor) };
        var scopeJson = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var scopeDigest = AssessmentMaterial.Digest(scopeJson);
        var baseline = new BaselineToken("project", "sha256:" + new string('d', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('d', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var invocation = new BatchInvocationEvidence("inv/ret", "/tmp/src.fwdata", "sha256:" + new string('1', 64),
            "sha256:" + parserSha, "/tmp/w.txt", "sha256:" + new string('2', 64), "/tmp/o.tsv",
            "sha256:" + new string('3', 64), "/tmp/e.txt", "sha256:" + new string('4', 64), 500, 5000, 1);
        var assessed = words.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 10)).ToArray();
        var record = new NewAssessmentRecord("ret-cov", null, null, "pangloss", AssessmentKinds.Coverage,
            scopeJson, scopeDigest, new AssessmentSubject.Words(selection, "none", "1"), baselineJson,
            "sha256:" + new string('5', 64), "sha256:" + new string('6', 64), invocation.SourceBytesSha256,
            "fp", "pipe", 0, new AssessmentRecordMaterial.Words(assessed) { Invocation = invocation }, "2026-01-01T00:00:00Z");
        var retained = new RetainedInvocationRecord("inv/ret", "project", baseline, "/tmp/root", "/tmp/src.fwdata",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, descriptor, "pangloss",
            scopeJson, scopeDigest, "inv/ret", [new RetainedInvocationMember(AssessmentKinds.Coverage, "ret-cov")]);

        new RetainedInvocationRepository(_database).Record(retained, [record]);

        var selectionColumnLen = Scalar("SELECT LENGTH(SelectionDescriptorJson) FROM RetainedInvocations WHERE InvocationId = 'inv/ret';");
        var scopeColumnLen = Scalar("SELECT LENGTH(ScopeJson) FROM RetainedInvocations WHERE InvocationId = 'inv/ret';");
        Assert.True(selectionColumnLen < 1024, $"Expected compact SelectionDescriptorJson, got {selectionColumnLen} bytes.");
        Assert.True(scopeColumnLen < 512, $"Expected compact ScopeJson, got {scopeColumnLen} bytes.");

        var loaded = new RetainedInvocationRepository(_database).Get("inv/ret");
        Assert.NotNull(loaded);
        Assert.Equal(words, loaded!.Selection.ResolvedWords);
        Assert.Equal(scopeJson, loaded.ScopeJson);
    }

    [Fact]
    public async Task StreamingPublishHandlesLargeLedgerUnderHardMemoryLimitWithoutOom()
    {
        const int wordCount = 40_000;
        var sig = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var words = Enumerable.Range(0, wordCount).Select(i => $"w{i:D5}").ToArray();
        var baseWords = words.Select((w, i) => ProposalCompareExports.SyntheticWord(w, parsed: i % 2 == 0, work: 100, signature: sig)).ToArray();
        var afterWords = baseWords.Select((bw, i) => i < 10 ? ProposalCompareExports.SyntheticWord(bw.Word, parsed: false, work: 200, signature: sig) : bw).ToArray();
        var planned = words.Select((w, i) => new ReviewPlannedCase(
            $"case-{i:D5}", $"wk-{i:D5}", w, "en", null, [], [])).ToArray();

        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('e', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('e', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var scope = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence("inv/m-b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);

        var assessments = new AssessmentRepository(_database);
        assessments.Record(ProposalCompareExports.NewTestAssessment("m-before", null, baselineJson, scope, selection, invocation, baseWords));
        assessments.Record(ProposalCompareExports.NewTestAssessment("m-after", "m-before", baselineJson, scope, selection,
            invocation with { InvocationId = "inv/m-a" }, afterWords, proposalId: _proposal, intentDigest: "sha256:intent"));

        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
        });
        var proposalJson = ProposalCompareExports.OtherProposalJson(_proposal.Value);
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            BaselineAssessmentIds = ["m-before"],
            ReviewCounterSemantics = 1,
            ReviewBaselines = [new ReviewBaselinePartition("en", [], ["m-before"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "m-after" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition("en", [], ["m-after"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create("job/oom-check", "project", "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId='job/oom-check';",
            ("$p", _proposal.Value), ("$r", resultJson));

        var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseWords[i].Word, baseWords[i].Outcome, baseWords[i].Morphology)).ToArray();
        var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterWords[i].Word, afterWords[i].Outcome, afterWords[i].Morphology)).ToArray();
        var ledger = new TrialReviewLedger("job/oom-check", reference, beforeObs, afterObs, []);

        var previousLimit = AppContext.GetData("GCHeapHardLimit");
        try
        {
            MemoryBudget.SetHardLimitForTest(1167L << 20);
            var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest("job/oom-check"), ledger);
            Assert.NotNull(reportId.Value);
            var peakMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            _output.WriteLine($"40k Trial publish succeeded under 1167 MiB cap; managed heap={peakMb:F1} MiB");
        }
        finally
        {
            if (previousLimit is ulong prev) AppContext.SetData("GCHeapHardLimit", prev);
        }
    }

    [Fact]
    public async Task HeartbeatDoesNotWarnAfterJobCommitsCompletedInsideHandler()
    {
        var claims = new JobClaims(_database, parserKey: "test-parser");
        var jobs = new JobRepository(_database);
        jobs.Create("job/hb-complete", "project", TrialJobHandler.TrialKind, "{}", "2026-01-01T00:00:00Z");
        var lane = new ManualWatchLane();
        var stderr = new StringWriter();
        using var scope = SIL.Motif.Host.Output.InvocationOutput.Begin(stderr, SIL.Motif.Host.Output.NoticeMode.Text);
        var loop = new JobRunnerLoop(claims, "project", "owner", TimeSpan.FromSeconds(5), TimeSpan.Zero,
            new Dictionary<string, JobRunnerLoop.Handler>
            {
                [TrialJobHandler.TrialKind] = async (claimed, _) =>
                {
                    using (var conn = _database.OpenConnection())
                    using (var tx = conn.BeginTransaction())
                    {
                        jobs.CompleteTrialForClaim(conn, tx, claimed.JobId, claimed.CapturedClaimToken!, "{\"ok\":true}");
                        tx.Commit();
                    }
                    // Simulate a heartbeat tick landing after commit before StopHeartbeatAsync fires.
                    Assert.False(lane.TickNow());
                    if (claimed.StopHeartbeatAsync is { } stop) await stop();
                    Assert.True(lane.Stopped);
                    return null;
                },
            }, lane);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        Assert.DoesNotContain("lease is no longer held", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ManualWatchLane : ITimingLane
    {
        private Func<bool>? _tick;
        private CancellationToken _stop;
        public bool Stopped => _stop.IsCancellationRequested;
        public TimeProvider Clock => TimeProvider.System;
        public bool TickNow() => _tick?.Invoke() ?? false;

        public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true, Action? last = null)
        {
            _tick = tick;
            _stop = stop;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stop.Register(() =>
            {
                last?.Invoke();
                done.TrySetResult();
            });
            return done.Task;
        }

        public Task<T> Block<T>(string name, Func<T> call) => Task.FromResult(call());
        public IDisposable After(TimeSpan delay, Action fire) => NoTimer.Instance;
    }

    private long Scalar(string sql)
    {
        using var conn = _database.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private byte[]? ScalarBlob(string sql)
    {
        using var conn = _database.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as byte[];
    }

    private void Execute(string sql, params (string Name, object Value)[] args)
    {
        using var conn = _database.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}
