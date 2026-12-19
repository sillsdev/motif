using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialWriteBudgetTests : IDisposable
{
    private const long TenThousandWriteBudgetBytes = 1L * 1024 * 1024;
    private const long HundredThousandWriteBudgetBytes = 10L * 1024 * 1024;
    private static readonly ReadingSignature SampleSignature = new([new ReadingMorpheme(
        ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
        ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);

    private readonly ITestOutputHelper _output;
    private readonly string _root = MachineScope.UniqueScratch("motif-write-budget-");

    public TrialWriteBudgetTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public Task TenThousandWordTrialWritesUnderOneMegabyteWithFullReaderAndCompactionParity() =>
        RunTrialWriteBudgetAsync(10_000, "10k", TenThousandWriteBudgetBytes);

    [Fact]
    public async Task TenThousandWordWholeCorpusTrialWithEveryWordWorkAndAttemptsChangedStaysTinyWithoutOverBudget()
    {
        const int wordCount = 10_000;
        const long dbGrowthBudgetBytes = 1_200_000;
        var projectPath = CreateSyntheticProject();
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var words = Enumerable.Range(0, wordCount).Select(i => $"w{i:D5}").ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence("inv/wc-b", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);

        var baseWords = words.Select((w, i) =>
        {
            var baseAttempts = 10 + (i % 7);
            var word = ProposalCompareExports.SyntheticWord(w, parsed: i % 2 == 0, work: 100 + (i % 11), signature: SampleSignature);
            return word with
            {
                Attempts = baseAttempts,
                Morphology = word.Morphology is null ? null : word.Morphology with { Attempts = baseAttempts },
            };
        }).ToArray();

        // Simulate Tamil modal1 whole-corpus fallback: every word's ParserWork and Attempts drift by +1..+5.
        var afterWords = baseWords.Select((bw, i) =>
        {
            var delta = 1 + (i % 5);
            var newAttempts = bw.Attempts!.Value + delta;
            return bw with
            {
                ParserWork = bw.ParserWork!.Value + delta,
                Attempts = newAttempts,
                ElapsedMs = 15,
                Morphology = bw.Morphology is null ? null : bw.Morphology with { Attempts = newAttempts, ElapsedMs = 15 },
            };
        }).ToArray();

        var planned = words.Select((w, i) =>
        {
            var wfGuid = new Guid(i + 1, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);
            var wfId = CanonicalId.FromGuid(wfGuid).Value;
            var wordKey = ReviewInputCatalog.IdentityWordKey("en", wfId);
            return new ReviewPlannedCase(ReviewInputCatalog.OrdinaryCaseKey(wordKey), wordKey, w, "en", wfId, [], []);
        })
        .OrderBy(c => c.CaseKey, StringComparer.Ordinal)
        .ToArray();

        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        const string jobId = "job/wc-work-drift";

        var outcome = ProjectStoreCommand.Run<string>(projectPath, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var baseline = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());

            var assessments = new AssessmentRepository(database);
            assessments.Record(ProposalCompareExports.NewTestAssessment("wc-before", null, baselineJson, scope, selection, invocation, baseWords));
            var beforeDbWal = ProposalCompareExports.CheckpointDbAndWalBytes(database);

            var inputs = new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned)
            {
                ParserDigest = parserSha,
            };
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
            {
                Baseline = baseline,
            });
            assessments.Record(ProposalCompareExports.NewTestAssessment("wc-after", "wc-before", baselineJson, scope, selection,
                invocation with { InvocationId = "inv/wc-a" }, afterWords,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["wc-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["wc-before"])],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "wc-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["wc-after"]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }

            var beforeObs = planned.Select(c =>
            {
                var i = int.Parse(c.Word.AsSpan(1), CultureInfo.InvariantCulture);
                return new TrialReviewObservation(c.CaseKey, baseWords[i].Word, baseWords[i].Outcome, baseWords[i].Morphology);
            }).ToArray();
            var afterObs = planned.Select(c =>
            {
                var i = int.Parse(c.Word.AsSpan(1), CultureInfo.InvariantCulture);
                return new TrialReviewObservation(c.CaseKey, afterWords[i].Word, afterWords[i].Outcome, afterWords[i].Morphology);
            }).ToArray();
            var reportId = new TrialReviewPublisher(database)
                .PublishAsync(new ReviewPublishRequest(jobId), new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []))
                .GetAwaiter().GetResult();

            var afterDbWal = ProposalCompareExports.CheckpointDbAndWalBytes(database);
            var dbDelta = afterDbWal - beforeDbWal;
            _output.WriteLine($"10k whole-corpus work+attempts drift Trial #2: DB+WAL growth={dbDelta:N0} B ({dbDelta / (1024.0 * 1024.0):F3} MB)");

            using (var checkConn = database.OpenConnection())
            using (var checkCmd = checkConn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId = 'wc-after';";
                Assert.Equal(0L, Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture));
                checkCmd.CommandText = "SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId = $r AND CaseKey = $k AND Ordinal >= 0;";
                checkCmd.Parameters.AddWithValue("$r", reportId.Value);
                checkCmd.Parameters.AddWithValue("$k", "\u001fsection:parser-work");
                Assert.Equal(0L, Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture));
            }
            Assert.True(dbDelta < dbGrowthBudgetBytes,
                $"Expected 10k whole-corpus work+attempts drift DB+WAL growth < {dbGrowthBudgetBytes:N0} B, got {dbDelta:N0} B.");

            var reportRepo = new ReviewReportRepository(database);
            var manifest = reportRepo.ReadManifest(reportId)!;
            Assert.DoesNotContain(manifest.Summary.Limitations, item => item.Code == ReviewReportRetention.OverBudgetCode);

            // Verify parser-work pages match sort order, counts, and work percentages.
            var firstPage = reportRepo.ReadPage(new ReviewPageRequest(projectKey, reportId, "parser-work", Limit: 5));
            Assert.Equal(wordCount, firstPage.TotalInSection);
            Assert.Equal(wordCount, firstPage.TotalMatching);
            Assert.Equal(5, firstPage.Items.Count);
            var percents = firstPage.Items.Cast<SIL.Motif.Contract.Review.WordRow>().Select(r => r.Work.PercentChange!.Value).ToArray();
            Assert.True(percents.Zip(percents.Skip(1)).All(pair => pair.First >= pair.Second));
            Assert.Equal(100.0 * 5 / 100, percents[0], 6);
            Assert.NotNull(firstPage.NextCursor);
            var secondPage = reportRepo.ReadPage(new ReviewPageRequest(projectKey, reportId, "parser-work", Cursor: firstPage.NextCursor, Limit: 5));
            Assert.Equal(5, secondPage.Items.Count);
            Assert.Empty(firstPage.Items.Cast<SIL.Motif.Contract.Review.WordRow>().Select(r => r.CaseKey)
                .Intersect(secondPage.Items.Cast<SIL.Motif.Contract.Review.WordRow>().Select(r => r.CaseKey)));
            Assert.Equal(wordCount, reportRepo.ReadPage(new ReviewPageRequest(projectKey, reportId, "parser-work", Outcome: "work-increase", Limit: 5)).TotalMatching);
            Assert.Equal(0L, reportRepo.ReadPage(new ReviewPageRequest(projectKey, reportId, "parser-work", Outcome: "work-decrease", Limit: 5)).TotalMatching);
            Assert.Equal(wordCount, reportRepo.ReadPage(new ReviewPageRequest(projectKey, reportId, "parser-work", Filter: "changed", Limit: 5)).TotalMatching);

            // Verify Attempts and Morphology.Attempts round-trip identically from delta overlay.
            var readBack = assessments.Get("wc-after").Words!;
            Assert.Equal(wordCount, readBack.Count);
            for (var i = 0; i < wordCount; i += 997)
            {
                Assert.Equal(afterWords[i].ParserWork, readBack[i].ParserWork);
                Assert.Equal(afterWords[i].Attempts, readBack[i].Attempts);
                Assert.Equal(afterWords[i].Morphology!.Attempts, readBack[i].Morphology!.Attempts);
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public Task HundredThousandWordTrialWritesUnderTenMegabytesWithFullReaderAndCompactionParity() =>
        RunTrialWriteBudgetAsync(100_000, "100k", HundredThousandWriteBudgetBytes);

    private async Task RunTrialWriteBudgetAsync(int wordCount, string label, long writeBudgetBytes)
    {
        var deltaSlice = wordCount / 200;
        var jobId = $"job/budget-{label}";
        var baseAssessmentId = $"b-{label}";
        var afterAssessmentId = $"after-{label}";
        var projectPath = CreateSyntheticProject();
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var words = Enumerable.Range(0, wordCount).Select(i => $"w{i:D5}").ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence($"inv/{label}", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);

        var baseWords = words.Select((w, i) =>
        {
            var word = ProposalCompareExports.SyntheticWord(w, parsed: i % 2 == 0, work: 100 + (i % 7), signature: SampleSignature);
            // Populate all 5 AssessCommand-only enrichment fields so real Baseline delta parity is tested.
            return word with
            {
                ProjectStanding = ProjectStanding.Approved,
                OccurrenceCount = 3 + (i % 5),
                ReadingGrades = [ReadingGrade.Approved],
                AnalysisComparison = new WordAnalysisComparison([], [], []),
                MissedApprovedCount = 1,
                MissedApproved = [new ParserReading([])],
            };
        }).ToArray();
        var afterWords = baseWords.Select((bw, i) =>
        {
            // 1.5% changed/work-updated (3 * deltaSlice); omit enrichments like TrialJobHandler.PrepareAll.
            if (i < deltaSlice)
                return ProposalCompareExports.SyntheticWord(bw.Word, parsed: false, work: 250, stopped: i == 0, signature: SampleSignature)
                    with { ProjectStanding = ProjectStanding.Approved };
            if (i < deltaSlice * 2)
                return ProposalCompareExports.SyntheticWord(bw.Word, parsed: true, work: 250, signature: SampleSignature)
                    with { ProjectStanding = ProjectStanding.Approved };
            if (i < deltaSlice * 3)
                return bw with { ParserWork = 250, ElapsedMs = 15, OccurrenceCount = null, ReadingGrades = null, AnalysisComparison = null, MissedApprovedCount = null, MissedApproved = null };
            return bw with { ElapsedMs = 12, OccurrenceCount = null, ReadingGrades = null, AnalysisComparison = null, MissedApprovedCount = null, MissedApproved = null };
        }).ToArray();

        // Include 1,000 unchanged gateWords (plus changed words) with memberships and assertions.
        var gateSet = new ReviewSetBinding("gate-set", "Gate", "regression", "m", "e", "s", []);
        var gateMemberCount = Math.Min(wordCount, 1_000 + deltaSlice * 3);
        var gateMorph = new ApprovedMorphology([new ApprovedMorph(
            "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, [])]);
        var planned = words.Select((w, i) =>
        {
            var wfGuid = new Guid(i + 1, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);
            var wfId = CanonicalId.FromGuid(wfGuid).Value;
            var wordKey = ReviewInputCatalog.IdentityWordKey("en", wfId);
            var caseKey = ReviewInputCatalog.OrdinaryCaseKey(wordKey);
            var isGate = i >= deltaSlice * 3 && i < gateMemberCount;
            ReviewMembership[] memberships = isGate
                ? [new ReviewMembership("gate-set", $"gm-{i}", "regression", 1, null, null, [$"exp-{i}"])]
                : [];
            ReviewAssertion[] assertions = isGate
                ? [new ReviewAssertion($"exp-{i}", SampleSignature.Id!, gateMorph, ReferenceAuthority.Human, "actor", "rev", true, false, true, [])]
                : [];
            return new ReviewPlannedCase(caseKey, wordKey, w, "en", wfId, memberships, assertions);
        })
        .OrderBy(c => c.CaseKey, StringComparer.Ordinal)
        .ToArray();

        string proposalId = CanonicalId.Mint("proposal/").Value;
        string proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        ReviewReportId? reportId = null;

        long beforeTotalBytes = 0;
        long afterTotalBytes = 0;
        long dbDeltaBytes = 0;
        long sidecarDeltaBytes = 0;

        var setup = ProjectStoreCommand.Run<string>(projectPath, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var storedBaseline = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            baseline = storedBaseline;
            baselineJson = JsonSerializer.Serialize(storedBaseline, MotifJson.CreateOptions());

            var assessments = new AssessmentRepository(database);
            assessments.Record(ProposalCompareExports.NewTestAssessment(baseAssessmentId, null, baselineJson, scope, selection, invocation, baseWords));
            beforeTotalBytes = MeasureDbAndAllSidecars(database);

            var inputs = new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [gateSet], [], planned)
            {
                ParserDigest = parserSha,
            };
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
            {
                Baseline = baseline,
            });

            assessments.Record(ProposalCompareExports.NewTestAssessment(afterAssessmentId, baseAssessmentId, baselineJson, scope, selection,
                invocation with { InvocationId = $"inv/{label}-after" }, afterWords,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = [baseAssessmentId],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], [baseAssessmentId])],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { afterAssessmentId },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], [afterAssessmentId]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }

            var beforeObs = planned.Select((c, idx) =>
            {
                var i = int.Parse(c.Word.AsSpan(1), CultureInfo.InvariantCulture);
                var w = baseWords[i];
                return new TrialReviewObservation(c.CaseKey, w.Word, w.Outcome, w.Morphology);
            }).ToArray();
            var afterObs = planned.Select((c, idx) =>
            {
                var i = int.Parse(c.Word.AsSpan(1), CultureInfo.InvariantCulture);
                var w = afterWords[i];
                return new TrialReviewObservation(c.CaseKey, w.Word, w.Outcome, w.Morphology);
            }).ToArray();
            var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);

            reportId = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger).GetAwaiter().GetResult();

            var preSidecars = DirectorySize(MotifDataPaths.ReviewInputs(database.FullPath)) +
                DirectorySize(MotifDataPaths.JobInputs(database.FullPath)) +
                DirectorySize(MotifDataPaths.ReviewBefore(database.FullPath));
            var afterDbWal = ProposalCompareExports.CheckpointDbAndWalBytes(database);
            afterTotalBytes = afterDbWal + preSidecars + SidecarDeadDirsSize(database);
            dbDeltaBytes = Math.Max(0, afterDbWal - beforeTotalBytes);
            sidecarDeltaBytes = preSidecars + SidecarDeadDirsSize(database);

            // Confirm unchanged gateWords did not bloat ReviewReportCases or AssessedWords.
            using (var checkConn = database.OpenConnection())
            using (var checkCmd = checkConn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT COUNT(*) FROM ReviewReportCases WHERE ReportId = $r;";
                checkCmd.Parameters.AddWithValue("$r", reportId!.Value.Value);
                var materialRows = Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                Assert.True(materialRows <= deltaSlice * 3 + 5,
                    $"Expected unchanged gateWords omitted from ReviewReportCases, got {materialRows} rows.");
                checkCmd.CommandText = "SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId = $a;";
                checkCmd.Parameters.AddWithValue("$a", afterAssessmentId);
                var deltaWordRows = Convert.ToInt64(checkCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                Assert.True(deltaWordRows <= deltaSlice * 2 + 5,
                    $"Expected unchanged enriched Baseline words omitted from AssessedWords, got {deltaWordRows} rows.");
            }

            Assert.Equal(0L, SidecarDeadDirsSize(database));
            Assert.False(Directory.Exists(MotifDataPaths.ReviewEvidence(database.FullPath)));
            Assert.False(Directory.Exists(MotifDataPaths.ReviewReadings(database.FullPath)));
            Assert.False(Directory.Exists(MotifDataPaths.TrialExports(database.FullPath)));

            var reportRepo = new ReviewReportRepository(database);
            var manifest = reportRepo.ReadManifest(reportId!.Value)!;
            Assert.DoesNotContain(manifest.Summary.Limitations, item => item.Code == "store-over-budget");
            foreach (var section in new[] { "parser-work", "wordforms", "controls" })
            {
                using var counterScope = RepositoryReadCounters.BeginScope();
                Assert.Equal(5, reportRepo.ReadPage(new ReviewPageRequest(projectKey, reportId!.Value, section, Limit: 5)).Items.Count);
                Assert.True(counterScope.Snapshot().RecordsDeserialized <= 25);
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var totalTrialBytes = dbDeltaBytes + sidecarDeltaBytes;
        var wrTotalBytes = await MeasureCandidateWorkerRootBytesAsync(projectPath);
        Assert.Equal(0L, wrTotalBytes);
        _output.WriteLine(
            $"{label} Trial (1.5% delta, enriched baseline, 1k unchanged gateWords): DB+WAL growth={dbDeltaBytes:N0} B, " +
            $"Sidecars={sidecarDeltaBytes:N0} B, wr/={wrTotalBytes:N0} B, " +
            $"Total={totalTrialBytes + wrTotalBytes:N0} B ({(totalTrialBytes + wrTotalBytes) / (1024.0 * 1024.0):F2} MB)");
        Assert.True(totalTrialBytes + wrTotalBytes < writeBudgetBytes,
            $"{label}-word Trial wrote {totalTrialBytes + wrTotalBytes:N0} bytes (>= {writeBudgetBytes:N0} budget).");

        // Verify streaming witness rows vs stopped-only export skipping witnesses.
        var outAllPath = Path.Combine(_root, "out-rows.jsonl");
        var rowsOutcome = TrialReportRowsExport.Write(
            projectPath, new ReviewReadRequest("", proposalId, ReportId: reportId?.Value),
            outAllPath, new TrialRowsSelection(Report: true, Rows: true), TestActors.Person);
        Assert.True(rowsOutcome.Succeeded, rowsOutcome.Refusal?.Message);
        Assert.Equal(wordCount, rowsOutcome.Value!.WitnessRows);
        Assert.Equal(1, rowsOutcome.Value.StoppedRows);

        var outStoppedPath = Path.Combine(_root, "out-stopped.jsonl");
        var stoppedOutcome = TrialReportRowsExport.Write(
            projectPath, new ReviewReadRequest("", proposalId, ReportId: reportId?.Value),
            outStoppedPath, new TrialRowsSelection(Report: true, Rows: false, Stopped: true), TestActors.Person);
        Assert.True(stoppedOutcome.Succeeded, stoppedOutcome.Refusal?.Message);
        Assert.Equal(0, stoppedOutcome.Value!.WitnessRows);
        Assert.Equal(1, stoppedOutcome.Value.StoppedRows);

        // Verify query readings --in trial:<id> reads only delta rows, preserving (wordCount - 1) Measured denominator.
        using (var reads = RepositoryReadCounters.BeginScope())
        {
            var deltaOutcome = TrialReadingDelta.Read(new ReadTrialDeltaRequest(projectPath, JobId: jobId));
            Assert.True(deltaOutcome.Succeeded, deltaOutcome.Refusal?.Message);
            Assert.Equal((deltaSlice / 2) - 1, deltaOutcome.Value!.Counts.Lost);
            Assert.Equal(deltaSlice / 2, deltaOutcome.Value.Counts.Gained);
            Assert.Equal(wordCount - 1, deltaOutcome.Value.Counts.Measured);
            var deserialized = reads.Snapshot().RecordsDeserialized;
            var maxDeserialized = Math.Max(400, deltaSlice * 7);
            Assert.True(deserialized <= maxDeserialized, $"Expected delta-only read, deserialized {deserialized}.");
        }

        // Verify consecutive Trial promotion compaction (depth 8), ancestor pruning, and GDR reads.
        VerifyTenConsecutivePromotionsAndGdr(projectPath, parserSha, baselineJson, invocation);
    }

    private static void VerifyTenConsecutivePromotionsAndGdr(
        string projectPath, string parserSha, string baselineJson, BatchInvocationEvidence invocation)
    {
        var result = ProjectStoreCommand.Run<string>(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repo = new AssessmentRepository(database);
            ProposalCompareExports.RunPromotionChain(repo, "chain-", 200, baselineJson, parserSha, null);

            // Depth 8 triggers compaction at chain-8, resetting its BaseAssessmentId to null.
            Assert.Null(repo.GetHeader("chain-8")!.BaseAssessmentId);
            Assert.Equal("chain-8", repo.GetHeader("chain-9")!.BaseAssessmentId);
            Assert.Equal(200, repo.Get("chain-10").Words!.Count);

            using var lease = ProjectParseLease.TryAcquire(database)!;
            int swept;
            using (var conn = database.OpenConnection())
            {
                using (var meta = conn.CreateCommand())
                {
                    meta.CommandText = "SELECT CurrentAssessmentId FROM MotifMetadata WHERE Id = 1;";
                    Assert.Equal("chain-10", meta.ExecuteScalar() as string);
                }
                using var tx = conn.BeginTransaction();
                swept = AssessmentRetention.SweepStandalone(conn, tx, lease, 0, ["chain-10"]);
                tx.Commit();
            }
            Assert.True(swept > 0);
            Assert.Null(repo.GetHeader("chain-0"));
            Assert.Null(repo.GetHeader("chain-7"));
            Assert.NotNull(repo.GetHeader("chain-8"));
            Assert.Equal(200, repo.Get("chain-10").Words!.Count);

            // GdrExampleEvidenceRepository resolves compacted (c0001, c0150), mid-hop (c0009), and tip (c0010).
            var gdr = new GdrExampleEvidenceRepository(database).Read(["c0001", "c0009", "c0010", "c0150"]);
            Assert.False(gdr["c0001"].Parsed);
            Assert.False(gdr["c0009"].Parsed);
            Assert.False(gdr["c0010"].Parsed);
            Assert.True(gdr["c0150"].Parsed);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    private async Task<long> MeasureCandidateWorkerRootBytesAsync(string projectPath)
    {
        // Verify uncached after-grammar (with 2 MB .bak), screen cache, and candidate assessor leave 0 B.
        var backupFile = Path.ChangeExtension(projectPath, ".bak");
        File.WriteAllBytes(backupFile, new byte[2 * 1024 * 1024]);
        var wrRoot = Path.Combine(_root, "wr-check");
        var ownership = SIL.Motif.Worker.Store.WorkspaceOwnership.Bootstrap(wrRoot);
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(projectPath, "budget"));
        var runStore = new SIL.Motif.Worker.Assess.AssessmentRunStore(ownership, storePath);

        var cacheCheck = ProjectStoreCommand.Run<string>(projectPath, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!;
            var emptyProposalId = CanonicalId.Mint("proposal/").Value;
            var emptyProposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string>(),
                proposalId = emptyProposalId,
                operations = Array.Empty<object>(),
            });
            ProposalCompareExports.SaveProposal(database, emptyProposalId, emptyProposalJson);
            var realBaseline = stored with { RootDirectory = wrRoot, FwDataPath = projectPath };
            var resolved = SIL.Motif.Commands.Queries.ProposalAfterGrammar.Resolve(
                database, locator, realBaseline, emptyProposalId, CancellationToken.None, useCache: false);
            Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
            using (var after = resolved.Value!)
            {
                Assert.False(File.Exists(Path.ChangeExtension(after.FwDataPath, ".bak")));
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(cacheCheck.Succeeded, cacheCheck.Refusal?.Message);
        Assert.True(File.Exists(backupFile));
        Assert.Equal(2L * 1024 * 1024, new FileInfo(backupFile).Length);
        Assert.Equal(0L, DirectorySize(Path.Combine(wrRoot, "after-grammars")));

        // Verify MarkedScreenSource passes CacheDir only for the Baseline (before) side, never candidate (after).
        SIL.Motif.Commands.Affected.AffectedMarks marks;
        using (var loaded = new ScratchCacheFactory(new FwDataProjectLoader()).CreateFromFileCopy(projectPath, Path.Combine(_root, "mark-copy")))
        {
            var entry = loaded.LangProject.LexDbOA.Entries.First();
            marks = SIL.Motif.Commands.Affected.AffectedMarks.Compute(
                [new SIL.Motif.Contract.Model.OperationEnvelope(CanonicalId.Mint("op/"), "grammar/moForm/setForm",
                    target: CanonicalId.FromGuid(entry.LexemeFormOA.Guid),
                    after: JsonSerializer.SerializeToElement(new { ws = "en", text = "changed" }))],
                loaded, loaded);
        }
        var screenInvoker = new RecordingScreenInvoker();
        var screenSource = new SIL.Motif.Commands.Affected.MarkedScreenSource(screenInvoker);
        _ = screenSource.Screen(new SIL.Motif.Commands.Affected.MarkedScreenInput(projectPath, projectPath, marks, ["w0"], projectPath),
            _ => { }, CancellationToken.None);
        Assert.Equal(2, screenInvoker.CacheDirs.Count);
        Assert.NotNull(screenInvoker.CacheDirs[0]);
        Assert.Null(screenInvoker.CacheDirs[1]);

        // Verify candidate assessor + ephemeral snapshot leave 0 B in wr/ after lease disposal.
        var snapshotPath = Path.Combine(_root, "ephemeral-snapshot.json");
        File.WriteAllText(snapshotPath, "{\"snapshot\":true}");
        var snapshot = PanGlossImportedSnapshot.Capture(projectPath, snapshotPath) with { Ephemeral = true, TransferOwnership = false };
        var invoker = new PanGlossInvoker(FakeParser.ExecutablePath);
        var assessor = new PanGlossAssessor(runStore, invoker, retainArtifacts: false);
        var produced = await assessor.ProduceAsync(
            new AssessmentScope.Words(["w0"], [AssessmentKind.Coverage], TimeSpan.FromSeconds(10), ParserWorkLimit.Default),
            Path.GetDirectoryName(projectPath)!, null, null, CancellationToken.None, snapshot);
        var ev = Assert.IsType<BatchInvocationEvidence>(produced.Single().Invocation);
        Assert.Null(ev.SourcePath);
        Assert.Null(ev.WordsPath);
        Assert.Null(ev.TsvPath);
        Assert.Null(ev.StandardErrorPath);
        Assert.Null(ev.AnalysesPath);
        Assert.Null(ev.ImportedSnapshotPath);
        Assert.Null(ev.ImportedSnapshotSha256);
        foreach (var lease in produced.Select(p => p.ArtifactLease).OfType<AssessmentArtifactLease>())
            lease.Dispose();

        return DirectorySize(Path.Combine(wrRoot, "assessment-sources")) +
            DirectorySize(Path.Combine(wrRoot, "after-grammars")) +
            DirectorySize(Path.Combine(wrRoot, "assessment-runs")) +
            DirectorySize(Path.Combine(wrRoot, "scratch", "affected-screen-cache"));
    }

    private sealed class RecordingScreenInvoker : IPanGlossInvoker
    {
        public List<string?> CacheDirs { get; } = [];
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string operation, CancellationToken cancellationToken,
            TimeSpan? wallClockOverride = null)
        {
            if (request is PanGlossRequest.Screen screen)
            {
                CacheDirs.Add(screen.CacheDir);
                File.WriteAllText(screen.RowsPath, "");
                var queryNames = JsonDocument.Parse(File.ReadAllText(screen.QueriesPath!)).RootElement
                    .GetProperty("queries").EnumerateArray()
                    .Select(q => q.GetProperty("name").GetString()!).ToArray();
                File.WriteAllText(screen.SummaryPath, JsonSerializer.Serialize(new
                {
                    queries = queryNames.ToDictionary(n => n, _ => new { status = "ok" }),
                }));
            }
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Completed("", "", TimeSpan.Zero));
        }
    }

    private string CreateSyntheticProject()
    {
        Directory.CreateDirectory(_root);
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            SeededProject.Seed(cache);
            new FwDataProjectLoader().SavePrivate(cache);
        }
        return NewLangProjFixture.FwDataPath(_root);
    }

    private static long MeasureDbAndAllSidecars(MotifDatabase database) =>
        ProposalCompareExports.CheckpointDbAndWalBytes(database) +
        DirectorySize(MotifDataPaths.ReviewInputs(database.FullPath)) +
        DirectorySize(MotifDataPaths.ReviewBefore(database.FullPath)) +
        SidecarDeadDirsSize(database);

    private static long SidecarDeadDirsSize(MotifDatabase database) =>
        DirectorySize(MotifDataPaths.ReviewEvidence(database.FullPath)) +
        DirectorySize(MotifDataPaths.ReviewReadings(database.FullPath)) +
        DirectorySize(MotifDataPaths.TrialExports(database.FullPath));

    private static long DirectorySize(string path) =>
        Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
            : 0L;
}
