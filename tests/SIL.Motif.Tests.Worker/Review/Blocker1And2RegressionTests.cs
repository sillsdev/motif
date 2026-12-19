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

    [Fact]
    public async Task StolenLeaseStillWarnsAndCancelsJobInRunnerLoop()
    {
        var claims = new JobClaims(_database, parserKey: "test-parser");
        var jobs = new JobRepository(_database);
        jobs.Create("job/hb-stolen", "project", TrialJobHandler.TrialKind, "{}", "2026-01-01T00:00:00Z");
        var lane = new ManualWatchLane();
        var stderr = new StringWriter();
        using var scope = SIL.Motif.Host.Output.InvocationOutput.Begin(stderr, SIL.Motif.Host.Output.NoticeMode.Text);
        var cancelledDuringTick = false;
        var loop = new JobRunnerLoop(claims, "project", "owner", TimeSpan.FromSeconds(5), TimeSpan.Zero,
            new Dictionary<string, JobRunnerLoop.Handler>
            {
                [TrialJobHandler.TrialKind] = (_, token) =>
                {
                    Execute("UPDATE Jobs SET ClaimToken = 'other-owner' WHERE JobId = 'job/hb-stolen';");
                    Assert.False(lane.TickNow());
                    cancelledDuringTick = token.IsCancellationRequested;
                    return Task.FromResult<JobOutcome?>(null);
                },
            }, lane);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        Assert.True(cancelledDuringTick);
        Assert.Contains("lease is no longer held", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RestrictToSelectionNeverLeaksMissingSelectedBaseWordAndCompactsMultiHopChains()
    {
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('b', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var sig = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:words", null, "sha256:rows", null, "sha256:stderr", 500, 5000, 1);

        var baseWords = new[] { "leak", "keep1", "keep2", "Leak", "extra" }
            .Concat(Enumerable.Range(0, 40).Select(i => $"drop{i:D3}"))
            .ToArray();
        var baseRows = baseWords.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 50,
            signature: sig, lowercaseOf: w == "leak" ? "Leak" : null)).ToArray();

        // "leak" stays absent from child rows while "extra" survives via KeptExtras.
        var t1Selection = new[] { "leak", "keep1", "keep2", "Leak" };
        var t1Rows = new[]
        {
            ProposalCompareExports.SyntheticWord("keep1", parsed: true, work: 50, signature: sig),
            ProposalCompareExports.SyntheticWord("keep2", parsed: false, work: 60, signature: sig),
            ProposalCompareExports.SyntheticWord("Leak", parsed: true, work: 50, signature: sig),
            ProposalCompareExports.SyntheticWord("extra", parsed: true, work: 50, signature: sig),
        };

        var repo = new AssessmentRepository(_database);
        var fullScope = ScopeCodec.Write(new StoredScope.Trial("all", baseWords, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var t1Scope = ScopeCodec.Write(new StoredScope.Trial("t1", t1Selection, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        repo.Record(ProposalCompareExports.NewTestAssessment("r-base", null, baselineJson, fullScope,
            Selection.Create("all", baseWords), invocation, baseRows));
        repo.Record(ProposalCompareExports.NewTestAssessment("r-t1", "r-base", baselineJson, t1Scope,
            Selection.Create("t1", t1Selection), invocation with { InvocationId = "inv/t1" }, t1Rows,
            proposalId: _proposal, intentDigest: "sha256:intent"));

        var deltaBytes = ScalarBlob(
            "SELECT p.Payload FROM Assessments a JOIN AssessmentWordPayloads p ON p.Hash = a.WorkDeltaPayload WHERE a.AssessmentId = 'r-t1';");
        Assert.NotNull(deltaBytes);
        using (var doc = JsonDocument.Parse(StoredPayload.DecompressBytes(deltaBytes!)))
        {
            Assert.True(doc.RootElement.GetProperty("RestrictToSelection").GetBoolean());
            Assert.Equal(new[] { "leak" }, doc.RootElement.GetProperty("RemovedWords").EnumerateArray().Select(e => e.GetString()).ToArray());
            Assert.Equal(new[] { "extra" }, doc.RootElement.GetProperty("KeptExtras").EnumerateArray().Select(e => e.GetString()).ToArray());
        }

        Assert.Equal(["keep1", "keep2", "Leak", "extra"], repo.Get("r-t1").Words!.Select(w => w.Word).ToArray());
        Assert.Equal(["keep1", "extra"], repo.ReadWords("r-t1", new HashSet<string>(["leak", "keep1", "extra"], StringComparer.Ordinal))
            .Select(w => w.Word).ToArray());
        var own = repo.ReadOwnDeltaWords("r-t1");
        Assert.Contains("leak", own.RemovedWords);
        Assert.Contains("drop000", own.RemovedWords);
        Assert.DoesNotContain("extra", own.RemovedWords);
        Assert.DoesNotContain("keep1", own.RemovedWords);
        var lowercase = repo.ReadLowercaseMappingsByPartition([(null, ["r-t1"])]);
        Assert.Empty(lowercase);
        var parsedMap = repo.ReadWordParsedMapByPartition([(null, ["r-t1"])])!;
        Assert.False(parsedMap.ContainsKey((null, "leak")));
        Assert.True(parsedMap[(null, "extra")]);
        var gdr = new GdrExampleEvidenceRepository(_database).Read(["leak", "keep1", "extra"]);
        Assert.True(gdr["keep1"].Parsed);
        Assert.True(gdr["extra"].Parsed);
        // "leak" is absent from r-t1, so GDR falls through to r-base rather than misreading r-t1.
        Assert.Equal("r-base", gdr["leak"].AssessmentId);

        // Multi-hop chain r-base -> r-t1 -> ... -> r-t8 forces compaction in PromoteToCurrent.
        var prevId = "r-t1";
        var currentSelection = new[] { "keep1", "keep2", "Leak", "extra" };
        var hopScope = ScopeCodec.Write(new StoredScope.Trial("hop", currentSelection, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        for (var hop = 2; hop <= AssessmentRepository.MaxDeltaDepth; hop++)
        {
            var hopId = $"r-t{hop}";
            var hopRows = new[]
            {
                ProposalCompareExports.SyntheticWord("keep1", parsed: hop % 2 == 0, work: 50 + hop, signature: sig),
                ProposalCompareExports.SyntheticWord("keep2", parsed: false, work: 60, signature: sig),
                ProposalCompareExports.SyntheticWord("Leak", parsed: true, work: 50, signature: sig),
                ProposalCompareExports.SyntheticWord("extra", parsed: true, work: 50, signature: sig),
            };
            repo.Record(ProposalCompareExports.NewTestAssessment(hopId, prevId, baselineJson, hopScope,
                Selection.Create("hop", currentSelection), invocation with { InvocationId = $"inv/{hopId}" }, hopRows,
                proposalId: _proposal, intentDigest: "sha256:intent"));
            prevId = hopId;
        }
        repo.PromoteToCurrent(prevId);
        var compacted = repo.Get(prevId);
        Assert.Equal(["keep1", "keep2", "Leak", "extra"], compacted.Words!.Select(w => w.Word).ToArray());
        Assert.DoesNotContain(compacted.Words!, w => w.Word == "leak");
        Assert.Equal("analysed", compacted.Words!.Single(w => w.Word == "keep1").Outcome);
        Assert.Equal("no-analysis", compacted.Words!.Single(w => w.Word == "keep2").Outcome);
    }

    [Fact]
    public async Task UnchangedFailingRegressionWordIsRetainedAndReturnedByFilterReview()
    {
        var sigWrong = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var sigExpected = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(9), null, true, null, [])]);
        var gateMorph = new ApprovedMorphology([new ApprovedMorph(
            "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, [])]);
        var wrongExpectedMorph = new ApprovedMorphology([new ApprovedMorph(
            "33333333-3333-3333-3333-333333333333", "44444444-4444-4444-4444-444444444444", null, [])]);
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('e', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('e', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var words = new[] { "reg-wrong", "reg-ok" };
        var scope = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord("reg-wrong", parsed: true, work: 50, signature: sigWrong),
            ProposalCompareExports.SyntheticWord("reg-ok", parsed: true, work: 50, signature: sigExpected),
        };
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord("reg-wrong", parsed: true, work: 50, signature: sigWrong),
            ProposalCompareExports.SyntheticWord("reg-ok", parsed: true, work: 50, signature: sigExpected),
        };

        var assessments = new AssessmentRepository(_database);
        assessments.Record(ProposalCompareExports.NewTestAssessment("reg-before", null, baselineJson, scope,
            Selection.Create("all", words), invocation, baseRows));
        assessments.Record(ProposalCompareExports.NewTestAssessment("reg-after", "reg-before", baselineJson, scope,
            Selection.Create("all", words), invocation with { InvocationId = "inv/a" }, afterRows,
            proposalId: _proposal, intentDigest: "sha256:intent"));

        var assertionWrong = new ReviewAssertion("exp-wrong", sigExpected.Id!, wrongExpectedMorph, ReferenceAuthority.Human,
            "rev", "r1", true, false, true, []);
        var assertionOk = new ReviewAssertion("exp-ok", sigExpected.Id!, gateMorph, ReferenceAuthority.Human,
            "rev", "r1", true, false, true, []);
        var planned = new[]
        {
            new ReviewPlannedCase("case-wrong", "wk-wrong", "reg-wrong", "en", null,
                [new ReviewMembership("set-reg", "m-wrong", "regression", 1, null, null, ["exp-wrong"])], [assertionWrong]),
            new ReviewPlannedCase("case-ok", "wk-ok", "reg-ok", "en", null,
                [new ReviewMembership("set-reg", "m-ok", "regression", 1, null, null, ["exp-ok"])], [assertionOk]),
        };
        var sets = new[] { new ReviewSetBinding("set-reg", "Regression", "regression", "m", "e", "s", []) };
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, sets, [], planned)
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
            BaselineAssessmentIds = ["reg-before"],
            ReviewCounterSemantics = 1,
            ReviewBaselines = [new ReviewBaselinePartition("en", [], ["reg-before"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "reg-after" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition("en", [], ["reg-after"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create("job/reg-unchanged", "project", TrialJobHandler.TrialKind,
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId='job/reg-unchanged';",
            ("$p", _proposal.Value), ("$r", resultJson));

        var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
        var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
        var reportId = await new TrialReviewPublisher(_database).PublishAsync(
            new ReviewPublishRequest("job/reg-unchanged"),
            new TrialReviewLedger("job/reg-unchanged", reference, beforeObs, afterObs, []));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ReviewReportCases WHERE CaseKey = 'case-wrong';"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ReviewReportCases WHERE CaseKey = 'case-ok';"));

        var reviews = new ReviewReportRepository(_database);
        var controls = reviews.ReadPage(new ReviewPageRequest("project", reportId, "controls", Filter: "review", Limit: 20));
        var wordforms = reviews.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Filter: "review", Limit: 20));
        Assert.Equal(["reg-wrong"], controls.Items.Select(r => Assert.IsType<SIL.Motif.Contract.Review.WordRow>(r).Word).ToArray());
        Assert.Equal(["reg-wrong"], wordforms.Items.Select(r => Assert.IsType<SIL.Motif.Contract.Review.WordRow>(r).Word).ToArray());
        var expectations = reviews.ReadChildren(new ReviewChildPageRequest("project", reportId, "expectations", "case-wrong", Limit: 10));
        Assert.Single(expectations.Items);
    }

    [Fact]
    public void BoundedDecompressionAndMissingSelectionPayloadFailClosed()
    {
        var raw = new byte[4096];
        Array.Fill(raw, (byte)'a');
        var compressed = StoredPayload.CompressBytes(raw);
        Assert.Throws<InvalidDataException>(() => StoredPayload.DecompressBytes(compressed, maxBytes: 1024));

        using var gzBuffer = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(gzBuffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw);
        gzBuffer.Position = 0;
        using var reader = new System.IO.Compression.GZipStream(gzBuffer, System.IO.Compression.CompressionMode.Decompress);
        Assert.Throws<InvalidDataException>(() => StoredPayload.DecompressBounded(reader, maxBytes: 1024));

        // Verify GdrExampleEvidenceRepository throws when SelectionWordsPayload is missing on RestrictToSelection.
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('c', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('c', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var allWords = Enumerable.Range(0, 60).Select(i => $"w{i:D3}").ToArray();
        var selWords = allWords.Take(2).ToArray();
        var repo = new AssessmentRepository(_database);
        repo.Record(ProposalCompareExports.NewTestAssessment("gdr-base", null, baselineJson,
            ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
            Selection.Create("all", allWords), invocation,
            allWords.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 10)).ToArray()));
        repo.Record(ProposalCompareExports.NewTestAssessment("gdr-t1", "gdr-base", baselineJson,
            ScopeCodec.Write(new StoredScope.Trial("sel", selWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
            Selection.Create("sel", selWords), invocation with { InvocationId = "inv/t1" },
            [ProposalCompareExports.SyntheticWord("w000", parsed: false, work: 10), ProposalCompareExports.SyntheticWord("w001", parsed: true, work: 10)],
            proposalId: _proposal, intentDigest: "sha256:intent"));
        Execute("UPDATE Assessments SET SelectionWordsJson = NULL WHERE AssessmentId = 'gdr-t1';");
        Execute("PRAGMA foreign_keys = OFF; DELETE FROM AssessmentWordPayloads WHERE Hash = (SELECT SelectionWordsPayload FROM Assessments WHERE AssessmentId = 'gdr-t1'); PRAGMA foreign_keys = ON;");
        Assert.Throws<InvalidDataException>(() => new GdrExampleEvidenceRepository(_database).Read(["w050"]));
    }

    [Fact]
    public async Task ReviewReportEmitsStoreOverBudgetWhenActualSparseDetailExceedsBudget()
    {
        var repository = new ReviewReportRepository(_database, detailBudget: 64);
        var template = (ReportView)CreateSample(typeof(ReportView));
        var summary = template with
        {
            Schema = "motif.proposal-review-report",
            SchemaVersion = 1,
            Pins = template.Pins with { ProjectKey = "project", ProposalId = _proposal.Value, TrialJobId = "job/over" },
            Summary = template.Summary with
            {
                Notice = "No red flags means only 'not bad', never 'good'.",
                Incomplete = template.Summary.Incomplete with { Label = "Incomplete" },
            },
            FlagEvidence = Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Unavailable, [], 0)).ToArray(),
        };
        var delta = new ReviewCaseDelta("case-0", "wk-0", "alpha", "en", true, false, false, [], [], [], [])
        {
            Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, false, [], [], [], []),
            Changed = true,
        };
        var publication = new ReviewReportPublication(
            "project", _proposal.Value, "job/over", "sha256:" + new string('9', 64),
            summary, [], EstimatedDetailBytes: 256)
        { IsDeltaIndexed = true };
        var id = await repository.PublishAsync(publication, Async([delta]), CancellationToken.None);
        var manifest = repository.ReadManifest(id);
        Assert.NotNull(manifest);
        Assert.Contains(manifest!.Summary.Limitations, l => l.Code == ReviewReportRetention.OverBudgetCode);
    }

    [Fact]
    public void WorkDeltaEntryPreservesAttemptsChangesClearsAndLegacyEntriesAcrossCompaction()
    {
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('b', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var sig = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var invocation = new BatchInvocationEvidence("inv/att", null, "sha256:src", parserSha,
            null, "sha256:words", null, "sha256:rows", null, "sha256:stderr", 500, 5000, 1);
        var words = new[] { "bump", "attemptsOnly", "clear", "fill", "legacy" };
        AssessedWord Make(string w, long work, int? attempts)
        {
            var row = ProposalCompareExports.SyntheticWord(w, parsed: true, work: work, signature: sig);
            return row with { Attempts = attempts, Morphology = row.Morphology! with { Attempts = attempts } };
        }
        var baseRows = new[]
        {
            Make("bump", 100, 10),
            Make("attemptsOnly", 100, 5),
            Make("clear", 100, 7),
            Make("fill", 100, null),
            Make("legacy", 100, 3),
        };
        var hopRows = new[]
        {
            Make("bump", 105, 12),
            Make("attemptsOnly", 100, 9),
            Make("clear", 101, null),
            Make("fill", 102, 4),
            Make("legacy", 100, 3),
        };
        var scope = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var repo = new AssessmentRepository(_database);
        repo.Record(ProposalCompareExports.NewTestAssessment("att-base", null, baselineJson, scope,
            Selection.Create("all", words), invocation, baseRows));
        repo.Record(ProposalCompareExports.NewTestAssessment("att-t1", "att-base", baselineJson, scope,
            Selection.Create("all", words), invocation with { InvocationId = "inv/att1" }, hopRows,
            proposalId: _proposal, intentDigest: "sha256:intent"));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId = 'att-t1';"));
        var restored = repo.Get("att-t1").Words!.ToDictionary(w => w.Word, StringComparer.Ordinal);
        Assert.Equal((105L, (int?)12, (int?)12), (restored["bump"].ParserWork, restored["bump"].Attempts, restored["bump"].Morphology!.Attempts));
        Assert.Equal((100L, (int?)9, (int?)9), (restored["attemptsOnly"].ParserWork, restored["attemptsOnly"].Attempts, restored["attemptsOnly"].Morphology!.Attempts));
        Assert.Equal((101L, (int?)null, (int?)null), (restored["clear"].ParserWork, restored["clear"].Attempts, restored["clear"].Morphology!.Attempts));
        Assert.Equal((102L, (int?)4, (int?)4), (restored["fill"].ParserWork, restored["fill"].Attempts, restored["fill"].Morphology!.Attempts));
        Assert.Equal((100L, (int?)3, (int?)3), (restored["legacy"].ParserWork, restored["legacy"].Attempts, restored["legacy"].Morphology!.Attempts));

        // Simulate a legacy WorkDeltaEntry payload lacking Attempts / AttemptsChanged.
        var legacyPayload = StoredPayload.CompressBytes(Encoding.UTF8.GetBytes("""{"WorkUpdates":[{"Word":"legacy","ParserWork":222}]}"""));
        var legacyHash = SHA256.HashData(legacyPayload);
        repo.Record(ProposalCompareExports.NewTestAssessment("att-legacy", "att-base", baselineJson, scope,
            Selection.Create("all", words), invocation with { InvocationId = "inv/att-legacy" }, baseRows,
            proposalId: _proposal, intentDigest: "sha256:intent"));
        Execute("INSERT OR IGNORE INTO AssessmentWordPayloads (Hash, Payload) VALUES ($h, $p);", ("$h", legacyHash), ("$p", legacyPayload));
        Execute("UPDATE Assessments SET WorkDeltaPayload = $h WHERE AssessmentId = 'att-legacy';", ("$h", legacyHash));
        var legacyWord = repo.ReadWords("att-legacy", new HashSet<string>(["legacy"], StringComparer.Ordinal)).Single();
        Assert.Equal((222L, (int?)3, (int?)3), (legacyWord.ParserWork, legacyWord.Attempts, legacyWord.Morphology!.Attempts));

        // Verify compaction preserves all Attempts values identically.
        var prev = "att-t1";
        for (var i = 2; i <= AssessmentRepository.MaxDeltaDepth + 1; i++)
        {
            var id = $"att-t{i}";
            repo.Record(ProposalCompareExports.NewTestAssessment(id, prev, baselineJson, scope,
                Selection.Create("all", words), invocation with { InvocationId = $"inv/att{i}" }, hopRows,
                proposalId: _proposal, intentDigest: "sha256:intent"));
            prev = id;
        }
        repo.PromoteToCurrent(prev);
        Assert.Null(repo.GetHeader(prev)!.BaseAssessmentId);
        var compacted = repo.Get(prev).Words!.ToDictionary(w => w.Word, StringComparer.Ordinal);
        Assert.Equal((105L, (int?)12, (int?)12), (compacted["bump"].ParserWork, compacted["bump"].Attempts, compacted["bump"].Morphology!.Attempts));
        Assert.Equal((101L, (int?)null, (int?)null), (compacted["clear"].ParserWork, compacted["clear"].Attempts, compacted["clear"].Morphology!.Attempts));
        Assert.Equal((102L, (int?)4, (int?)4), (compacted["fill"].ParserWork, compacted["fill"].Attempts, compacted["fill"].Morphology!.Attempts));
    }

    private static object CreateSample(Type type)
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
        if (type == typeof(EvidencePin)) return CreateSample(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts) || type == typeof(WorkChange)) return new WorkChange(null, 0, "test", WorkComparison.NotComparable, []);
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(parameter =>
            Nullable.GetUnderlyingType(parameter.ParameterType) is not null ||
            new System.Reflection.NullabilityInfoContext().Create(parameter).ReadState == System.Reflection.NullabilityState.Nullable
                ? null : CreateSample(parameter.ParameterType)).ToArray());
    }

    private static async IAsyncEnumerable<T> Async<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.CompletedTask;
        }
    }

    [Fact]
    public void ReadLowercaseMappingsDropsInheritedPairWhenOriginalIsExcluded()
    {
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baseline = new BaselineToken("project", "sha256:" + new string('b', 64), "v1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var sig = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:words", null, "sha256:rows", null, "sha256:stderr", 500, 5000, 1);

        var baseWords = new[] { "SME", "sme", "BAD", "bad", "KEEP", "keep" }
            .Concat(Enumerable.Range(0, 40).Select(i => $"drop{i:D3}"))
            .ToArray();
        var baseRows = baseWords.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 50,
            signature: sig, lowercaseOf: w == "sme" ? "SME" : w == "keep" ? "KEEP" : null)).ToArray();

        // RestrictToSelection keeps "sme", "bad" (LowercaseOf="BAD"), "KEEP", "keep"; omits "SME", "BAD".
        var restrictedSelection = new[] { "sme", "bad", "KEEP", "keep" };
        var restrictedRows = new[]
        {
            ProposalCompareExports.SyntheticWord("sme", parsed: true, work: 50, signature: sig, lowercaseOf: "SME"),
            ProposalCompareExports.SyntheticWord("bad", parsed: false, work: 50, signature: sig, lowercaseOf: "BAD"),
            ProposalCompareExports.SyntheticWord("KEEP", parsed: true, work: 50, signature: sig),
            ProposalCompareExports.SyntheticWord("keep", parsed: true, work: 50, signature: sig, lowercaseOf: "KEEP"),
        };

        // RemovedWords drops "SME", "BAD" while keeping "sme", "bad" (LowercaseOf="BAD"), "KEEP", "keep".
        var removedSelection = baseWords.Where(w => w is not ("SME" or "BAD")).ToArray();
        var removedRows = baseRows.Where(w => w.Word is not ("SME" or "BAD"))
            .Select(w => w.Word == "bad"
                ? ProposalCompareExports.SyntheticWord("bad", parsed: false, work: 50, signature: sig, lowercaseOf: "BAD")
                : w)
            .ToArray();

        var repo = new AssessmentRepository(_database);
        repo.Record(ProposalCompareExports.NewTestAssessment("lc-orig-base", null, baselineJson,
            ScopeCodec.Write(new StoredScope.Trial("all", baseWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
            Selection.Create("all", baseWords), invocation, baseRows));
        repo.Record(ProposalCompareExports.NewTestAssessment("lc-orig-restricted", "lc-orig-base", baselineJson,
            ScopeCodec.Write(new StoredScope.Trial("r", restrictedSelection, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
            Selection.Create("r", restrictedSelection), invocation with { InvocationId = "inv/r" }, restrictedRows,
            proposalId: _proposal, intentDigest: "sha256:intent"));
        repo.Record(ProposalCompareExports.NewTestAssessment("lc-orig-removed", "lc-orig-base", baselineJson,
            ScopeCodec.Write(new StoredScope.Trial("m", removedSelection, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
            Selection.Create("m", removedSelection), invocation with { InvocationId = "inv/m" }, removedRows,
            proposalId: _proposal, intentDigest: "sha256:intent"));

        var restrictedMap = repo.ReadLowercaseMappingsByPartition([(null, ["lc-orig-restricted"])]);
        Assert.False(restrictedMap.ContainsKey((null, "SME")));
        Assert.False(restrictedMap.ContainsKey((null, "BAD")));
        Assert.Equal(["keep"], restrictedMap[(null, "KEEP")]);

        var removedMap = repo.ReadLowercaseMappingsByPartition([(null, ["lc-orig-removed"])]);
        Assert.False(removedMap.ContainsKey((null, "SME")));
        Assert.False(removedMap.ContainsKey((null, "BAD")));
        Assert.Equal(["keep"], removedMap[(null, "KEEP")]);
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
