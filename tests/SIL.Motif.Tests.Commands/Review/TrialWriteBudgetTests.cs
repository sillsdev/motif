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
    private const long WriteBudgetBytes = 10L * 1024 * 1024;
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
    public async Task HundredThousandWordTrialWritesUnderTenMegabytesWithFullReaderAndCompactionParity()
    {
        const int wordCount = 100_000;
        const string jobId = "job/budget-100k";
        var projectPath = CreateSyntheticProject();
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var words = Enumerable.Range(0, wordCount).Select(i => $"w{i:D5}").ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence("inv/100k", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);

        var baseWords = words.Select((w, i) => Word(w, parsed: i % 2 == 0, work: 100 + (i % 7))).ToArray();
        var afterWords = baseWords.Select((bw, i) =>
        {
            // 1,500 changed/work-updated words (1.5% delta): 500 lost, 500 gained, 500 work-changed, 1 stopped.
            if (i < 500) return Word(bw.Word, parsed: false, work: 250, stopped: i == 0);
            if (i < 1000) return Word(bw.Word, parsed: true, work: 250);
            if (i < 1500) return bw with { ParserWork = 250, ElapsedMs = 15 };
            return bw with { ElapsedMs = 12 };
        }).ToArray();

        // Build catalog-eligible cases sorted strictly by CaseKey to match production Trial capture.
        var planned = words.Select((w, i) =>
        {
            var wfGuid = new Guid(i + 1, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);
            var wfId = CanonicalId.FromGuid(wfGuid).Value;
            var wordKey = ReviewInputCatalog.IdentityWordKey("en", wfId);
            var caseKey = ReviewInputCatalog.OrdinaryCaseKey(wordKey);
            return new ReviewPlannedCase(caseKey, wordKey, w, "en", wfId, [], []);
        })
        .OrderBy(c => c.CaseKey, StringComparer.Ordinal)
        .ToArray();

        string proposalId = CanonicalId.Mint("proposal/").Value;
        string proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var caseKeys = planned.Select(p => p.CaseKey).ToArray();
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
            assessments.Record(NewAssessment("b-100k", null, baselineJson, scope, selection, invocation, baseWords));
            beforeTotalBytes = MeasureDbAndAllSidecars(database);

            var inputs = new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned)
            {
                ParserDigest = parserSha,
            };
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
            {
                Baseline = baseline,
            });

            assessments.Record(NewAssessment("after-100k", "b-100k", baselineJson, scope, selection,
                invocation with { InvocationId = "inv/100k-after" }, afterWords) with
            {
                ProposalId = CanonicalId.Parse(proposalId),
                ProposalIntentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson)),
            });

            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["b-100k"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["b-100k"])],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "after-100k" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["after-100k"]) },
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

            var preSidecars = DirectorySize(MotifDataPaths.ReviewInputs(database.FullPath));
            var afterDbWal = CheckpointAndMeasureDbAndWal(database);
            afterTotalBytes = afterDbWal + preSidecars + SidecarDeadDirsSize(database);
            dbDeltaBytes = Math.Max(0, afterDbWal - beforeTotalBytes);
            sidecarDeltaBytes = preSidecars + SidecarDeadDirsSize(database);

            Assert.Equal(0L, SidecarDeadDirsSize(database));
            Assert.False(Directory.Exists(MotifDataPaths.ReviewEvidence(database.FullPath)));
            Assert.False(Directory.Exists(MotifDataPaths.ReviewReadings(database.FullPath)));
            Assert.False(Directory.Exists(MotifDataPaths.TrialExports(database.FullPath)));
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var totalTrialBytes = dbDeltaBytes + sidecarDeltaBytes;
        _output.WriteLine(
            $"100k Trial (1.5% delta): DB+WAL growth={dbDeltaBytes:N0} B, ReviewInputs={sidecarDeltaBytes:N0} B, " +
            $"Total={totalTrialBytes:N0} B ({totalTrialBytes / (1024.0 * 1024.0):F2} MB)");
        Assert.True(totalTrialBytes < WriteBudgetBytes,
            $"100k-word Trial wrote {totalTrialBytes:N0} bytes (>= {WriteBudgetBytes:N0} budget).");

        // Verify streaming witness rows (100k) vs stopped-only export skipping witnesses.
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

        // Verify query readings --in trial:<id> reads only delta rows, preserving 99,999 Measured denominator.
        using (var reads = RepositoryReadCounters.BeginScope())
        {
            var deltaOutcome = TrialReadingDelta.Read(new ReadTrialDeltaRequest(projectPath, JobId: jobId));
            Assert.True(deltaOutcome.Succeeded, deltaOutcome.Refusal?.Message);
            Assert.Equal(249, deltaOutcome.Value!.Counts.Lost);
            Assert.Equal(250, deltaOutcome.Value.Counts.Gained);
            Assert.Equal(99_999, deltaOutcome.Value.Counts.Measured);
            var deserialized = reads.Snapshot().RecordsDeserialized;
            Assert.True(deserialized <= 3_500, $"Expected delta-only read, deserialized {deserialized}.");
        }

        // Verify consecutive Trial promotion compaction (depth 8), ancestor pruning, and GDR reads.
        VerifyTenConsecutivePromotionsAndGdr(projectPath, parserSha, baselineJson, invocation);
    }

    private static void VerifyTenConsecutivePromotionsAndGdr(
        string projectPath, string parserSha, string baselineJson, BatchInvocationEvidence invocation)
    {
        var chainWords = Enumerable.Range(0, 200).Select(i => $"c{i:D4}").ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", chainWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", chainWords);

        var result = ProjectStoreCommand.Run<string>(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repo = new AssessmentRepository(database);
            var previousId = "chain-0";
            var b0Words = chainWords.Select(w => Word(w, parsed: true, work: 100)).ToArray();
            repo.Record(NewAssessment(previousId, null, baselineJson, scope, selection,
                invocation with { InvocationId = "inv/chain-0" }, b0Words));
            repo.PromoteToCurrent(previousId);

            for (var step = 1; step <= 10; step++)
            {
                var nextId = $"chain-{step}";
                var stepWords = chainWords.Select((w, idx) =>
                    idx <= step ? Word(w, parsed: false, work: 150) : b0Words[idx]).ToArray();
                repo.Record(NewAssessment(nextId, previousId, baselineJson, scope, selection,
                    invocation with { InvocationId = $"inv/chain-{step}" }, stepWords,
                    savedUtc: $"2026-02-{step + 1:D2}T00:00:00Z"));
                repo.PromoteToCurrent(nextId);
                previousId = nextId;
            }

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
        CheckpointAndMeasureDbAndWal(database) +
        DirectorySize(MotifDataPaths.ReviewInputs(database.FullPath)) +
        DirectorySize(MotifDataPaths.ReviewBefore(database.FullPath)) +
        SidecarDeadDirsSize(database);

    private static long SidecarDeadDirsSize(MotifDatabase database) =>
        DirectorySize(MotifDataPaths.ReviewEvidence(database.FullPath)) +
        DirectorySize(MotifDataPaths.ReviewReadings(database.FullPath)) +
        DirectorySize(MotifDataPaths.TrialExports(database.FullPath));

    private static long CheckpointAndMeasureDbAndWal(MotifDatabase database)
    {
        using (var conn = database.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        var dbPath = database.FullPath;
        var walPath = dbPath + "-wal";
        return (File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0L) +
            (File.Exists(walPath) ? new FileInfo(walPath).Length : 0L);
    }

    private static long DirectorySize(string path) =>
        Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
            : 0L;

    private static AssessedWord Word(string form, bool parsed, long work, bool stopped = false)
    {
        var morph = new ParseMorph("11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222", null, null);
        ParseAnalysis[] analyses = parsed && !stopped
            ? [new ParseAnalysis([morph]) { Signature = SampleSignature, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] }]
            : [];
        var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, ParseMorphEvidence.SchemaVersion,
            form, 1, stopped, false, false, analyses, []);
        ParsedAnalysis[] storedAnalyses = parsed && !stopped
            ? [new ParsedAnalysis("cat", ["11111111-1111-1111-1111-111111111111"], 0, SampleSignature.Id ?? "sig")]
            : [];
        return new AssessedWord(form, stopped ? "capped" : parsed ? "analysed" : "no-analysis", storedAnalyses, 1)
        {
            Morphology = evidence,
            ParserWork = work,
            IsIncomplete = stopped,
        };
    }

    private static NewAssessmentRecord NewAssessment(
        string assessmentId, string? baseId, string baselineJson, string scopeJson,
        Selection selection, BatchInvocationEvidence invocation, IReadOnlyList<AssessedWord> words,
        string savedUtc = "2026-01-01T00:00:00Z") =>
        new(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "pangloss",
            Kind: AssessmentKinds.Coverage,
            ScopeJson: scopeJson,
            ScopeDigest: "scope-digest",
            Subject: new AssessmentSubject.Words(selection, "whitespace", "1"),
            BaselineToken: baselineJson,
            OutcomeDigest: "sha256:" + assessmentId,
            SemanticDigest: "sha256:" + assessmentId,
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words) { Invocation = invocation },
            SavedUtc: savedUtc)
        {
            BaseAssessmentId = baseId,
        };
}
