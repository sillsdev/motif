using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class SparseTrialDeltaStorageTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = MachineScope.UniqueScratch("motif-sparse-trial-");
    private readonly MotifDatabase _database;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    public SparseTrialDeltaStorageTests(ITestOutputHelper output)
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

    [Fact]
    public async Task SparseReviewReportHasFullReaderParityWithoutSidecarReadings()
    {
        const string jobId = "job/sparse-parity";
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var words = new[] { "alpha", "beta", "gamma", "delta", "epsilon", "zeta" };
        var planned = words.Select((w, i) => new ReviewPlannedCase(
            $"case-{i:D2}", $"wordkey-{i:D2}", w, "en", null,
            w == "epsilon" ? [new ReviewMembership("refset", $"member-{i}", "reference", 1, null, null, [])] : [], []))
            .ToArray();
        var sets = new[] { new ReviewSetBinding("refset", "Reference set", "reference", "m", "e", "s", []) };
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, sets, [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
        });

        var beforeWords = new[]
        {
            Word("alpha", parsed: true, work: 100),
            Word("beta", parsed: false, work: 50),
            Word("gamma", parsed: true, work: 100),
            Word("delta", parsed: true, work: 100),
            Word("epsilon", parsed: true, work: 100),
            Word("zeta", parsed: true, work: 100),
        };
        var afterWords = new[]
        {
            Word("alpha", parsed: true, work: 100),
            Word("beta", parsed: false, work: 50),
            Word("gamma", parsed: false, work: 200),
            Word("delta", parsed: true, work: 60),
            Word("epsilon", parsed: true, work: 100),
            Word("zeta", parsed: false, work: 300, stopped: true),
        };

        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence("inv/1", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);

        var assessments = new AssessmentRepository(_database);
        assessments.Record(NewAssessment("before-0", null, baselineJson, scope, selection, invocation, beforeWords));
        assessments.Record(NewAssessment("after-1", "before-0", baselineJson, scope, selection, invocation with { InvocationId = "inv/2" }, afterWords) with
        {
            ProposalId = _proposal,
            ProposalIntentDigest = "sha256:intent",
        });

        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string>(),
            proposalId = _proposal.Value,
            operations = Array.Empty<object>(),
        });
        var caseKeys = planned.Select(p => p.CaseKey).ToArray();
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            BaselineAssessmentIds = ["before-0"],
            ReviewCounterSemantics = 1,
            ReviewBaselines = [new ReviewBaselinePartition("en", caseKeys, ["before-0"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "after-1" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition("en", caseKeys, ["after-1"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create(jobId, "project", "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
            ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));

        var beforeObs = beforeWords.Select((w, i) => new TrialReviewObservation($"case-{i:D2}", w.Word, w.Outcome, w.Morphology)).ToArray();
        var afterObs = afterWords.Select((w, i) => new TrialReviewObservation($"case-{i:D2}", w.Word, w.Outcome, w.Morphology)).ToArray();
        var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);

        var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
        var repo = new ReviewReportRepository(_database);

        Assert.False(Directory.Exists(MotifDataPaths.ReviewReadings(_database.FullPath)));
        Assert.Equal(1L, Scalar("SELECT IsDeltaIndexed FROM ReviewReports WHERE ReportId=$r;", ("$r", reportId.Value)));
        var manifest = repo.ReadManifest(reportId)!;
        Assert.NotNull(manifest.Provenance);
        Assert.Equal(6, manifest.Provenance!.TotalSubmitted);
        Assert.Equal(["before-0"], manifest.Provenance.BeforeAssessmentIds);
        Assert.Equal(["after-1"], manifest.Provenance.AfterAssessmentIds);

        // Only gamma (changed), epsilon (set-member), and zeta (stopped) are stored.
        var storedCases = ScalarList("SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$r ORDER BY CaseKey;", ("$r", reportId.Value));
        Assert.Equal(["case-02", "case-04", "case-05"], storedCases);

        // Unchanged set-member (case-04) omits reading events; changed case-02 keeps them.
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId=$r AND CaseKey='case-04' AND json_extract(FactsJson,'$.kind')='reading';",
            ("$r", reportId.Value)));
        Assert.True(Scalar("SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId=$r AND CaseKey='case-02' AND json_extract(FactsJson,'$.kind')='reading';",
            ("$r", reportId.Value)) > 0);

        // FindCases covers both stored and omitted cases.
        Assert.Equal(["case-00"], repo.FindCases("project", reportId, "alpha", null));
        Assert.Equal(["case-01"], repo.FindCases("project", reportId, null, "case-01"));
        Assert.Equal(["case-02"], repo.FindCases("project", reportId, "gamma", null));

        // ReadWord and ReadChildren hydrate omitted ordinary and unchanged set-member cases cleanly.
        var omittedWord = repo.ReadWord("project", reportId, "case-00");
        Assert.Equal("alpha", omittedWord.Row.Word);
        Assert.Equal(1L, omittedWord.Row.Before.ObservedReadingCount);
        Assert.Equal(1L, omittedWord.Row.After.ObservedReadingCount);
        Assert.Equal(2, omittedWord.Readings.Items.Count);
        Assert.Equal(2, repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "case-00")).Items.Count);
        Assert.Single(repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "case-00") { Side = Side.After }).Items);

        var setMemberWord = repo.ReadWord("project", reportId, "case-04");
        Assert.Equal("epsilon", setMemberWord.Row.Word);
        Assert.Equal(2, setMemberWord.Readings.Items.Count);
        Assert.Equal(1L, setMemberWord.Row.MembershipsTotal);

        // Full unfiltered wordforms paging merges stored and omitted cases in WordSort order across cursors.
        var allPaged = new List<ReviewWordRow>();
        string? cursor = null;
        do
        {
            var page = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Cursor: cursor, Limit: 2));
            Assert.Equal(6L, page.TotalInSection);
            Assert.Equal(6L, page.TotalMatching);
            allPaged.AddRange(page.Items.Cast<ReviewWordRow>());
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(["alpha", "beta", "delta", "epsilon", "gamma", "zeta"], allPaged.Select(r => r.Word).ToArray());

        // Filters match omitted unchanged words accurately.
        var unchanged = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Filter: "unchanged", Limit: 50));
        Assert.Equal(["alpha", "beta", "delta", "epsilon"], unchanged.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());
        var review = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Filter: "review", Limit: 50));
        Assert.Equal(["beta", "gamma", "zeta"], review.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());
        var noParse = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Outcome: "no-parse", Limit: 50));
        Assert.Equal(["beta", "gamma"], noParse.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());
        var parsed = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Outcome: "parsed", Limit: 50));
        Assert.Equal(["alpha", "delta", "epsilon"], parsed.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());

        // parser-work omits work-unchanged in SQLite and hydrates on unfiltered/unchanged reads.
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId=$r AND CaseKey=$k AND Ordinal>=0;",
            ("$r", reportId.Value), ("$k", "\u001fsection:parser-work")));
        var allWork = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Limit: 50));
        Assert.Equal(6L, allWork.TotalInSection);
        Assert.Equal(6L, allWork.TotalMatching);
        Assert.Equal(6, allWork.Items.Count);
        var onlyUnchangedOutcome = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Outcome: "work-unchanged", Limit: 50));
        Assert.Equal(3L, onlyUnchangedOutcome.TotalMatching);
        Assert.Equal(["alpha", "beta", "epsilon"],
            onlyUnchangedOutcome.Items.Cast<ReviewWordRow>().Select(r => r.Word).Order(StringComparer.Ordinal).ToArray());
        var onlyUnchangedWork = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Filter: "unchanged", Limit: 50));
        Assert.Equal(4L, onlyUnchangedWork.TotalMatching);
        Assert.Equal(["alpha", "beta", "epsilon", "zeta"],
            onlyUnchangedWork.Items.Cast<ReviewWordRow>().Select(r => r.Word).Order(StringComparer.Ordinal).ToArray());

        // StreamStoppedCases reads stopped cases cleanly.
        var stopped = repo.StreamStoppedCases("project", reportId).ToArray();
        var stoppedWord = Assert.Single(stopped);
        Assert.Equal("zeta", stoppedWord.Word);
        Assert.Equal(Side.After, stoppedWord.Side);
    }

    [Fact]
    public async Task SyntheticTwentyThousandWordTrialWithSmallDeltaFitsInsideBudget()
    {
        const int wordCount = 20_000;
        const string jobId = "job/scale-20k";
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('b', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var words = Enumerable.Range(0, wordCount).Select(i => $"w{i:D5}").ToArray();
        var planned = words.Select((w, i) => new ReviewPlannedCase($"c-{i:D5}", $"k-{i:D5}", w, "en", null, [], [])).ToArray();
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
        });

        var baseWords = words.Select((w, i) => Word(w, parsed: i % 5 != 0, work: 100 + (i % 7))).ToArray();
        var afterWords = baseWords.Select((bw, i) =>
        {
            if (i < 150) return Word(bw.Word, parsed: !(bw.Morphology?.Analyses.Any() ?? false), work: 250);
            if (i < 300) return bw with { ParserWork = 250, ElapsedMs = 15 };
            return bw with { ElapsedMs = 12 };
        }).ToArray();

        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence("inv/20k", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);

        var assessments = new AssessmentRepository(_database);
        assessments.Record(NewAssessment("base-20k", null, baselineJson, scope, selection, invocation, baseWords));
        var beforeDbBytes = CheckpointAndMeasureDbAndWal();

        assessments.Record(NewAssessment("after-20k", "base-20k", baselineJson, scope, selection, invocation with { InvocationId = "inv/20k-after" }, afterWords) with
        {
            ProposalId = _proposal,
            ProposalIntentDigest = "sha256:intent",
        });

        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string>(),
            proposalId = _proposal.Value,
            operations = Array.Empty<object>(),
        });
        var caseKeys20k = planned.Select(p => p.CaseKey).ToArray();
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            BaselineAssessmentIds = ["base-20k"],
            ReviewCounterSemantics = 1,
            ReviewBaselines = [new ReviewBaselinePartition("en", caseKeys20k, ["base-20k"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "after-20k" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition("en", caseKeys20k, ["after-20k"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create(jobId, "project", "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
            ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));

        var beforeObs = baseWords.Select((w, i) => new TrialReviewObservation($"c-{i:D5}", w.Word, w.Outcome, w.Morphology)).ToArray();
        var afterObs = afterWords.Select((w, i) => new TrialReviewObservation($"c-{i:D5}", w.Word, w.Outcome, w.Morphology)).ToArray();
        var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);

        var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
        var repo = new ReviewReportRepository(_database);

        using (var counterScope = RepositoryReadCounters.BeginScope())
        {
            var pagedWork = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Limit: 5));
            Assert.Equal(5, pagedWork.Items.Count);
            var deserialized = counterScope.Snapshot().RecordsDeserialized;
            Assert.True(deserialized <= 25,
                $"Expected bounded parser-work read, deserialized {deserialized}.");
        }
        using (var counterScope = RepositoryReadCounters.BeginScope())
        {
            var pagedWords = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Limit: 5));
            Assert.Equal(5, pagedWords.Items.Count);
            var deserialized = counterScope.Snapshot().RecordsDeserialized;
            Assert.True(deserialized <= 25,
                $"Expected bounded wordforms read, deserialized {deserialized}.");
        }

        var afterDbBytes = CheckpointAndMeasureDbAndWal();
        var deltaBytes = Math.Max(0, afterDbBytes - beforeDbBytes);

        var assessedDeltaRows = Scalar("SELECT COUNT(*) FROM AssessedWords WHERE AssessmentId='after-20k';");
        var reportCasesRows = Scalar("SELECT COUNT(*) FROM ReviewReportCases WHERE ReportId=$r;", ("$r", reportId.Value));
        var reportReadingEvents = Scalar("SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId=$r AND json_extract(FactsJson,'$.kind')='reading';",
            ("$r", reportId.Value));

        _output.WriteLine(
            $"20k Trial (1.5% delta): Base DB={beforeDbBytes / (1024.0 * 1024.0):F2} MB, " +
            $"After DB+WAL={afterDbBytes / (1024.0 * 1024.0):F2} MB, " +
            $"Trial Delta Growth={deltaBytes / (1024.0 * 1024.0):F2} MB ({deltaBytes:N0} B), " +
            $"AssessedWords={assessedDeltaRows}, ReviewReportCases={reportCasesRows}, ReadingEvents={reportReadingEvents}");

        Assert.Equal(150L, assessedDeltaRows);
        Assert.Equal(150L, reportCasesRows);
        Assert.True(reportReadingEvents <= 300L);
        Assert.False(Directory.Exists(MotifDataPaths.ReviewReadings(_database.FullPath)));
        Assert.True(deltaBytes < 10L * 1024 * 1024, $"Expected < 10 MB delta DB+WAL growth, measured {deltaBytes} bytes.");
    }

    [Fact]
    public async Task SliceBNeonReviewRegressionChecks()
    {
        const string jobId = "job/neon-regressions";
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('c', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var set = new ReviewSetBinding("refset", "Reference set", "reference", "m", "e", "s", []);
        var planned = new[]
        {
            new ReviewPlannedCase("dup-a", "wk-dup", "alpha", "en", null, [], []),
            new ReviewPlannedCase("dup-b", "wk-dup", "alpha", "en", null, [], []),
            new ReviewPlannedCase("omitted-ordinary", "wk-ord", "beta", "en", null, [], []),
            new ReviewPlannedCase("unchanged-set", "wk-set", "epsilon", "en", null,
                [new ReviewMembership("refset", "m-set", "reference", 1, null, null, [])], []),
            new ReviewPlannedCase("fr-alpha", "wk-fr", "alpha", "fr", null, [], []),
        };
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [set], [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
        });

        var enBefore = new[] { Word("alpha", parsed: true, work: 100), Word("beta", parsed: false, work: 50), Word("epsilon", parsed: true, work: 100) };
        var enAfter = new[] { Word("alpha", parsed: true, work: 100), Word("beta", parsed: false, work: 50), Word("epsilon", parsed: true, work: 100) };
        var frBefore = new[] { Word("alpha", parsed: false, work: 40) };
        var frAfter = new[] { Word("alpha", parsed: false, work: 40) };

        var enScope = ScopeCodec.Write(new StoredScope.Trial("all", ["alpha", "beta", "epsilon"],
            [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var frScope = ScopeCodec.Write(new StoredScope.Trial("all", ["alpha"],
            [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var inv = new BatchInvocationEvidence("inv/neon", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);

        var assessments = new AssessmentRepository(_database);
        assessments.Record(NewAssessment("b-en", null, baselineJson, enScope, Selection.Create("en", ["alpha", "beta", "epsilon"]), inv, enBefore));
        assessments.Record(NewAssessment("a-en", "b-en", baselineJson, enScope, Selection.Create("en", ["alpha", "beta", "epsilon"]), inv with { InvocationId = "inv/neon-a-en" }, enAfter) with
        {
            ProposalId = _proposal,
            ProposalIntentDigest = "sha256:intent",
        });
        assessments.Record(NewAssessment("b-fr", null, baselineJson, frScope, Selection.Create("fr", ["alpha"]), inv with { InvocationId = "inv/neon-b-fr" }, frBefore));
        assessments.Record(NewAssessment("a-fr", "b-fr", baselineJson, frScope, Selection.Create("fr", ["alpha"]), inv with { InvocationId = "inv/neon-a-fr" }, frAfter) with
        {
            ProposalId = _proposal,
            ProposalIntentDigest = "sha256:intent",
        });

        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            ReviewCounterSemantics = 1,
            ReviewBaselines =
            [
                new ReviewBaselinePartition("en", ["dup-a", "dup-b", "omitted-ordinary", "unchanged-set"], ["b-en"]),
                new ReviewBaselinePartition("fr", ["fr-alpha"], ["b-fr"]),
            ],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "a-en", "a-fr" },
            reviewCounterSemantics = 1,
            reviewAfter = new[]
            {
                new ReviewAfterPartition("en", ["dup-a", "dup-b", "omitted-ordinary", "unchanged-set"], ["a-en"]),
                new ReviewAfterPartition("fr", ["fr-alpha"], ["a-fr"]),
            },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create(jobId, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
            ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));

        var mergeStep = new EntryMergeStep("entry/1", "entry/2",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["m1"] = "m2" },
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal));
        var beforeObs = planned.Select(c =>
        {
            var w = c.WritingSystemId == "fr" ? frBefore[0] : enBefore.First(item => item.Word == c.Word);
            return new TrialReviewObservation(c.CaseKey, c.Word, w.Outcome, w.Morphology);
        }).ToArray();
        var afterObs = planned.Select(c =>
        {
            var w = c.WritingSystemId == "fr" ? frAfter[0] : enAfter.First(item => item.Word == c.Word);
            return new TrialReviewObservation(c.CaseKey, c.Word, w.Outcome, w.Morphology);
        }).ToArray();
        var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []) { EntryMerges = [mergeStep] };

        var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
        var repo = new ReviewReportRepository(_database);

        // P1-2: EntryMerges and denominator fields round-trip cleanly in ProvenanceJson.
        var manifest = repo.ReadManifest(reportId)!;
        var prov = manifest.Provenance!;
        Assert.Equal("entry/2", Assert.Single(prov.EntryMerges!).Into);
        Assert.Equal(5, prov.ExpandedCount);
        Assert.Equal(5, prov.FinishedCount);
        Assert.True(prov.ComparisonComplete);

        // P2-1: Duplicate (WS, Word) cases are deduplicated in parser-work (4 distinct pairs).
        var workPage = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Limit: 50));
        var workSection = Assert.Single(manifest.Summary.Summary.SectionCounts, s => s.Section == "parser-work");
        Assert.Equal(workSection.Total, workPage.TotalMatching);
        Assert.Equal(4L, workPage.TotalMatching);

        // P2-2: Writing systems sharing a surface form remain isolated in hydration and parsed map.
        Assert.Equal(0L, repo.ReadWord("project", reportId, "fr-alpha").Row.Before.ObservedReadingCount);
        Assert.Equal(1L, repo.ReadWord("project", reportId, "dup-a").Row.Before.ObservedReadingCount);
        var parsedMap = assessments.ReadWordParsedMapByPartition([("en", ["a-en"]), ("fr", ["a-fr"])])!;
        Assert.True(parsedMap[("en", "alpha")]);
        Assert.False(parsedMap[("fr", "alpha")]);

        // P3-6: Omitted case sources read Unavailable instead of Complete(0).
        Assert.Equal(ListAvailability.Unavailable,
            repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "sources", "omitted-ordinary")).ListAvailability);

        // P2-5: All AssessmentWordPayloads rows key Hash by SHA256(compressed Payload).
        using (var conn = _database.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Hash, Payload FROM AssessmentWordPayloads WHERE Payload IS NOT NULL;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                Assert.Equal((byte[])reader.GetValue(0), SHA256.HashData((byte[])reader.GetValue(1)));
        }

        // P1-1 & P2-4: Missing Assessments return Unavailable readings and Completion.NotMeasured.
        Execute("PRAGMA foreign_keys=OFF; DELETE FROM AssessedWords WHERE AssessmentId IN ('b-en', 'a-en'); DELETE FROM Assessments WHERE AssessmentId IN ('a-en', 'b-en'); PRAGMA foreign_keys=ON;");
        Assert.Equal(ListAvailability.Unavailable,
            repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "omitted-ordinary")).ListAvailability);
        Assert.Equal(ListAvailability.Unavailable,
            repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "unchanged-set")).ListAvailability);
        var unmeasured = repo.ReadWord("project", reportId, "omitted-ordinary").Row;
        Assert.Equal(Completion.NotMeasured, unmeasured.Before.Completion);
        Assert.Equal(Completion.NotMeasured, unmeasured.After.Completion);

        // P2-4: Missing base chain returns null from ReadWordParsedMapByPartition instead of throwing.
        Execute("PRAGMA foreign_keys=OFF; DELETE FROM AssessedWords WHERE AssessmentId='b-fr'; DELETE FROM Assessments WHERE AssessmentId='b-fr'; PRAGMA foreign_keys=ON;");
        Assert.Null(assessments.ReadWordParsedMapByPartition([("fr", ["a-fr"])]));
    }

    private long CheckpointAndMeasureDbAndWal()
    {
        using (var connection = _database.OpenConnection())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        var dbPath = _database.FullPath;
        var walPath = dbPath + "-wal";
        return (File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0L) +
            (File.Exists(walPath) ? new FileInfo(walPath).Length : 0L);
    }

    private static readonly ReadingSignature SampleSignature = new([new ReadingMorpheme(
        ReadingSignatureFixture.StemEntryId, null, [], ReadingSenseStatus.Unresolved,
        ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);

    private static AssessedWord Word(string form, bool parsed, long work, bool stopped = false)
    {
        var morph = new ParseMorph("11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222", null, null);
        ParseAnalysis[] analyses = parsed && !stopped
            ? [new ParseAnalysis([morph]) { Signature = SampleSignature }]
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
        Selection selection, BatchInvocationEvidence invocation, IReadOnlyList<AssessedWord> words) =>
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
            SavedUtc: "2026-01-01T00:00:00Z")
        {
            BaseAssessmentId = baseId,
        };

    private long Scalar(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string[] ScalarList(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var items = new List<string>();
        while (reader.Read()) items.Add(reader.GetString(0));
        return [.. items];
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
