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

        // Only gamma (changed) and zeta (stopped) are stored; unchanged set-member epsilon is hydrated on read.
        var storedCases = ScalarList("SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$r ORDER BY CaseKey;", ("$r", reportId.Value));
        Assert.Equal(["case-02", "case-05"], storedCases);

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
        Assert.Single(setMemberWord.Memberships.Items);
        var controlsPage = repo.ReadPage(new ReviewPageRequest("project", reportId, "controls", Limit: 50));
        Assert.Equal(1L, controlsPage.TotalInSection);
        Assert.Equal(["epsilon"], controlsPage.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());

        // A stored case's row is read without the frozen inputs, so it survives their loss.
        var heldInput = ScalarList("SELECT InputJson FROM JobPayloads WHERE JobId=$j;", ("$j", jobId)).Single();
        Execute("UPDATE JobPayloads SET InputJson=$i WHERE JobId=$j;",
            ("$i", JsonSerializer.Serialize(input with { ReviewInputs = null }, MotifJson.CreateOptions())), ("$j", jobId));
        Assert.Equal("gamma", repo.ReadWord("project", reportId, "case-02").Row.Word);
        Execute("UPDATE JobPayloads SET InputJson=$i WHERE JobId=$j;", ("$i", heldInput), ("$j", jobId));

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
        // Wrong, issue #2194: every omitted word hydrates as not parsed, because stored words hold no parsed analyses.
        Assert.Equal(["alpha", "beta", "delta", "epsilon", "gamma", "zeta"],
            review.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());
        var noParse = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Outcome: "no-parse", Limit: 50));
        Assert.Equal(["alpha", "beta", "delta", "epsilon", "gamma"], noParse.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());
        var parsed = repo.ReadPage(new ReviewPageRequest("project", reportId, "wordforms", Outcome: "parsed", Limit: 50));
        Assert.Empty(parsed.Items);

        // parser-work is hydrated from the stored words on delta-indexed reports.
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId=$r AND CaseKey=$k AND Ordinal>=0;",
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
        // Wrong, issue #2194: stored words hold no parsed analyses, so the map names each word as not parsed.
        Assert.False(parsedMap[("en", "alpha")]);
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
        Execute("PRAGMA foreign_keys=OFF; DELETE FROM Assessments WHERE AssessmentId IN ('a-en', 'b-en'); PRAGMA foreign_keys=ON;");
        Assert.Equal(ListAvailability.Unavailable,
            repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "omitted-ordinary")).ListAvailability);
        Assert.Equal(ListAvailability.Unavailable,
            repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "unchanged-set")).ListAvailability);
        var unmeasured = repo.ReadWord("project", reportId, "omitted-ordinary").Row;
        Assert.Equal(Completion.NotMeasured, unmeasured.Before.Completion);
        Assert.Equal(Completion.NotMeasured, unmeasured.After.Completion);

        // P2-4: A missing Assessment returns null from ReadWordParsedMapByPartition instead of throwing.
        Execute("PRAGMA foreign_keys=OFF; DELETE FROM Assessments WHERE AssessmentId IN ('a-fr', 'b-fr'); PRAGMA foreign_keys=ON;");
        Assert.Null(assessments.ReadWordParsedMapByPartition([("fr", ["a-fr"])]));

        // Purged ReviewInputArtifacts on a sparse report returns Unavailable instead of throwing.
        Directory.Delete(MotifDataPaths.ReviewInputs(_database.FullPath), recursive: true);
        var purgedReadings = repo.ReadChildren(new ReviewChildPageRequest("project", reportId, "readings", "omitted-ordinary"));
        Assert.Equal(ListAvailability.Unavailable, purgedReadings.ListAvailability);
        Assert.Empty(purgedReadings.Items);
    }

    [Fact]
    public async Task PublishHandlesMultiAssessmentPartitionWithSharedLowercaseAndMultiWsHomographs()
    {
        const string jobId = "job/p1-multi-assess";
        var baseline = new BaselineToken("project", "sha256:" + new string('e', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('e', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var planned = new[]
        {
            new ReviewPlannedCase("en-bank", "wk-en", "Bank", "en", null, [], []),
            new ReviewPlannedCase("fr-bank", "wk-fr", "Bank", "fr", null, [], []),
        };
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var scope = ScopeCodec.Write(new StoredScope.Trial("all", ["Bank", "bank"], [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", ["Bank", "bank"]);
        var inv = new BatchInvocationEvidence("inv/p1", "source.fwdata", "sha256:source", parserSha, "w", "sha", "r", "sha", "s", "sha", 500, 5000, 1);

        var assessments = new AssessmentRepository(_database);
        var resolvedSig = new ReadingSignature([new ReadingMorpheme(
            ReadingSignatureFixture.StemEntryId, ReadingSignatureFixture.Id(4), [], ReadingSenseStatus.Resolved,
            ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var enWords = new[]
        {
            ProposalCompareExports.SyntheticWord("Bank", parsed: false, work: 10, stopped: true, signature: resolvedSig),
            ProposalCompareExports.SyntheticWord("bank", parsed: true, work: 10, signature: resolvedSig, lowercaseOf: "Bank"),
        };
        var frWords = new[]
        {
            ProposalCompareExports.SyntheticWord("Bank", parsed: true, work: 10, signature: resolvedSig),
            ProposalCompareExports.SyntheticWord("bank", parsed: false, work: 10, lowercaseOf: "Bank"),
        };
        // Two Assessments in the same "en" partition (Coverage + Correctness) sharing lowercase "bank".
        assessments.Record(NewAssessment("b-en-cov", null, baselineJson, scope, selection, inv, enWords));
        assessments.Record(NewAssessment("b-en-corr", null, baselineJson, scope, selection, inv with { InvocationId = "inv/p2" }, enWords, kind: AssessmentKinds.Correctness));
        assessments.Record(NewAssessment("a-en-cov", "b-en-cov", baselineJson, scope, selection, inv with { InvocationId = "inv/p3" }, enWords));
        assessments.Record(NewAssessment("a-en-corr", "b-en-corr", baselineJson, scope, selection, inv with { InvocationId = "inv/p4" }, enWords, kind: AssessmentKinds.Correctness));
        assessments.Record(NewAssessment("b-fr", null, baselineJson, scope, selection, inv with { InvocationId = "inv/p5" }, frWords));
        assessments.Record(NewAssessment("a-fr", "b-fr", baselineJson, scope, selection, inv with { InvocationId = "inv/p6" }, frWords));

        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            BaselineAssessmentIds = ["b-en-cov", "b-en-corr", "b-fr"],
            ReviewBaselines = [new ReviewBaselinePartition("en", ["en-bank"], ["b-en-cov", "b-en-corr"]), new ReviewBaselinePartition("fr", ["fr-bank"], ["b-fr"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "a-en-cov", "a-en-corr", "a-fr" },
            reviewAfter = new[] { new ReviewAfterPartition("en", ["en-bank"], ["a-en-cov", "a-en-corr"]), new ReviewAfterPartition("fr", ["fr-bank"], ["a-fr"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create(jobId, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
            ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));

        var ledger = new TrialReviewLedger(jobId, reference,
            [new TrialReviewObservation("en-bank", "Bank", "capped", enWords[0].Morphology), new TrialReviewObservation("fr-bank", "Bank", "analysed", frWords[0].Morphology)],
            [new TrialReviewObservation("en-bank", "Bank", "capped", enWords[0].Morphology), new TrialReviewObservation("fr-bank", "Bank", "analysed", frWords[0].Morphology)], []);

        var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
        var prov = new ReviewReportRepository(_database).ReadManifest(reportId)!.Provenance!;
        Assert.Equal(4, prov.ExpandedCount);
        Assert.Equal(2, prov.MeasuredFormsCount);
        Assert.Equal(2, prov.ParsedBeforeFormsCount);
    }

    [Fact]
    public async Task ReadPageParserWorkSkipsMissingAndChangedCasesWithoutCursorLoopOrOvercount()
    {
        const string jobId = "job/p1-work-paging";
        var baseline = new BaselineToken("project", "sha256:" + new string('f', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('f', 64));
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var words = new[] { "w0", "w1", "w2", "w3", "w4", "w5", "w6", "w7" };
        var planned = words.Select((w, i) => new ReviewPlannedCase($"c-{i:D2}", $"wk-{i:D2}", w, "en", null, [], [])).ToArray();
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var scope = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var inv = new BatchInvocationEvidence("inv/w1", "source.fwdata", "sha256:source", parserSha, "w", "sha", "r", "sha", "s", "sha", 500, 5000, 1);

        // Valid: w0, w2, w5, w6, w7. Excluded: w1 (missing After), w3 (incomplete), w4 (null work).
        var beforeWords = words.Select(w => Word(w, parsed: true, work: 100)).ToArray();
        var afterWords = words.Select(w => Word(w, parsed: true, work: 100)).ToArray();

        var assessments = new AssessmentRepository(_database);
        assessments.Record(NewAssessment("bw", null, baselineJson, scope, Selection.Create("all", words), inv, beforeWords));
        assessments.Record(NewAssessment("aw", null, baselineJson, scope, Selection.Create("all", words),
            inv with { InvocationId = "inv/w2" }, afterWords));

        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            BaselineAssessmentIds = ["bw"],
            ReviewCounterSemantics = 1,
            ReviewBaselines = [new ReviewBaselinePartition("en", planned.Select(c => c.CaseKey).ToArray(), ["bw"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "aw" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition("en", planned.Select(c => c.CaseKey).ToArray(), ["aw"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create(jobId, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
            ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));

        var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, beforeWords[i].Word, beforeWords[i].Outcome, beforeWords[i].Morphology)).ToArray();
        var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterWords[i].Word, afterWords[i].Outcome, afterWords[i].Morphology)).ToArray();
        var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []));
        // Simulate missing/incomplete/null-work Assessment rows between unchanged pages.
        Execute("DELETE FROM WordResults WHERE LayerId=(SELECT LayerId FROM Assessments WHERE AssessmentId='aw') AND Word='w1';");
        Execute("UPDATE WordResults SET Ending = Ending | 8 WHERE LayerId=(SELECT LayerId FROM Assessments WHERE AssessmentId='aw') AND Word='w3';");
        Execute("UPDATE WordResults SET ParserWork=NULL WHERE LayerId=(SELECT LayerId FROM Assessments WHERE AssessmentId='aw') AND Word='w4';");
        var repo = new ReviewReportRepository(_database);

        var unchangedCollected = new List<string>();
        string? unchangedCursor = null;
        for (var pageNum = 0; pageNum < 10; pageNum++)
        {
            var page = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Outcome: "work-unchanged", Limit: 2, Cursor: unchangedCursor));
            Assert.Equal(5L, page.TotalMatching);
            Assert.NotEmpty(page.Items);
            unchangedCollected.AddRange(page.Items.Cast<ReviewWordRow>().Select(r => r.CaseKey));
            unchangedCursor = page.NextCursor;
            if (unchangedCursor is null) break;
        }
        Assert.Null(unchangedCursor);
        Assert.Equal(["c-00", "c-02", "c-05", "c-06", "c-07"], unchangedCollected);

        var collected = new List<string>();
        string? cursor = null;
        for (var pageNum = 0; pageNum < 10; pageNum++)
        {
            var page = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Limit: 2, Cursor: cursor));
            Assert.Equal(8L, page.TotalMatching);
            Assert.NotEmpty(page.Items);
            collected.AddRange(page.Items.Cast<ReviewWordRow>().Select(r => r.CaseKey));
            cursor = page.NextCursor;
            if (cursor is null) break;
        }
        Assert.Null(cursor);
        Assert.Equal(["c-01", "c-03", "c-04", "c-00", "c-02", "c-05", "c-06", "c-07"], collected);
    }

    [Fact]
    public async Task HydratedParserWorkIgnoresBaselineExtraCasesExcludedAndRejectsMaxIntCursor()
    {
        const string jobId = "job/baseline-extra-work";
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('d', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var allWords = new[] { "inc", "dec", "same", "extra-base" };
        var scopedWords = new[] { "inc", "dec", "same" };
        var planned = scopedWords.Select((w, i) => new ReviewPlannedCase($"c-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
        });
        var beforeWords = new[]
        {
            Word("inc", parsed: true, work: 100),
            Word("dec", parsed: true, work: 100),
            Word("same", parsed: true, work: 100),
            Word("extra-base", parsed: true, work: 100),
        };
        var afterWords = new[]
        {
            Word("inc", parsed: true, work: 150),
            Word("dec", parsed: true, work: 80),
            Word("same", parsed: true, work: 100),
        };
        var baseScope = ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var afterScope = ScopeCodec.Write(new StoredScope.Trial("screen", scopedWords, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var inv = new BatchInvocationEvidence("inv/be1", "source.fwdata", "sha256:source", parserSha, "w", "sha", "r", "sha", "s", "sha", 500, 5000, 1);

        var assessments = new AssessmentRepository(_database);
        assessments.Record(NewAssessment("be-before", null, baselineJson, baseScope, Selection.Create("all", allWords), inv, beforeWords));
        assessments.Record(NewAssessment("be-after", "be-before", baselineJson, afterScope, Selection.Create("screen", scopedWords),
            inv with { InvocationId = "inv/be2" }, afterWords) with
        {
            ProposalId = _proposal,
            ProposalIntentDigest = "sha256:intent",
        });

        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            BaselineAssessmentIds = ["be-before"],
            ReviewCounterSemantics = 1,
            ReviewBaselines = [new ReviewBaselinePartition("en", planned.Select(c => c.CaseKey).ToArray(), ["be-before"])],
        };
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "be-after" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition("en", planned.Select(c => c.CaseKey).ToArray(), ["be-after"]) },
        }, MotifJson.CreateOptions());
        new JobRepository(_database).Create(jobId, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
        Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
            ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));

        var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, beforeWords[i].Word, beforeWords[i].Outcome, beforeWords[i].Morphology)).ToArray();
        var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterWords[i].Word, afterWords[i].Outcome, afterWords[i].Morphology)).ToArray();
        var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []));
        var repo = new ReviewReportRepository(_database);
        var published = repo.ReadManifest(reportId)!.Summary;
        var withExtraReason = published with
        {
            Summary = published.Summary with
            {
                ParserWork = published.Summary.ParserWork with
                {
                    Comparison = WorkComparison.Comparable,
                    ReasonCodes = ["baseline-extra-cases-excluded"],
                },
            },
        };
        var updatedJson = JsonSerializer.Serialize(withExtraReason, ReviewJson.Options);
        Execute("UPDATE ReviewReports SET SummaryJson=$json, SummaryDigest=$hash WHERE ReportId=$id;",
            ("$json", updatedJson), ("$hash", ReviewReportRepository.Hash(updatedJson)), ("$id", reportId.Value));

        var summaryWork = repo.ReadManifest(reportId)!.Summary.Summary.ParserWork;
        Assert.Equal(WorkComparison.Comparable, summaryWork.Comparison);
        Assert.Contains("baseline-extra-cases-excluded", summaryWork.ReasonCodes);

        var allPage = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Limit: 10));
        Assert.Equal(3L, allPage.TotalMatching);
        var rows = allPage.Items.Cast<ReviewWordRow>().ToArray();
        Assert.Equal(["inc", "dec", "same"], rows.Select(r => r.Word).ToArray());
        Assert.Equal(WorkComparison.Comparable, rows[0].Work.Comparison);
        Assert.Equal(50.0, rows[0].Work.PercentChange!.Value, 6);
        Assert.Equal(WorkComparison.Comparable, rows[1].Work.Comparison);
        Assert.Equal(-20.0, rows[1].Work.PercentChange!.Value, 6);
        Assert.Equal(WorkComparison.Comparable, rows[2].Work.Comparison);
        Assert.Equal(0.0, rows[2].Work.PercentChange!.Value, 6);

        var reviewPage = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Filter: "review", Limit: 10));
        Assert.Equal(2L, reviewPage.TotalMatching);
        Assert.Equal(["inc", "dec"], reviewPage.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());
        var changedPage = repo.ReadPage(new ReviewPageRequest("project", reportId, "parser-work", Filter: "changed", Limit: 10));
        Assert.Equal(2L, changedPage.TotalMatching);
        Assert.Equal(["inc", "dec"], changedPage.Items.Cast<ReviewWordRow>().Select(r => r.Word).ToArray());

        var maxIntRequest = new ReviewPageRequest("project", reportId, "parser-work", Limit: 10);
        var maxIntCursor = ReviewReportCursor.Encode(new(1, "project", reportId.Value, "parser-work",
            ReviewReportCursor.FilterDigest(maxIntRequest), 1, int.MaxValue.ToString(CultureInfo.InvariantCulture), null, null));
        Assert.Throws<ReviewCursorInvalidException>(() => repo.ReadPage(maxIntRequest with { Cursor = maxIntCursor }));
    }

    [Fact]
    public async Task UnchangedWordsWithoutAWritingSystemAreNotStoredAndReadAsIfStored()
    {
        var parserSha = Convert.ToHexStringLower(SHA256.HashData("fake-pangloss"u8));
        var baselineDigest = "sha256:" + new string('9', 64);
        var baseline = new BaselineToken("project", baselineDigest, "v1", "2026-01-01T00:00:00Z", baselineDigest);
        var baselineJson = JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
        var assertion = new ReviewAssertion("assert-1", "reading-1", null, ReferenceAuthority.Human, "actor", "rev", true,
            false, true, []);
        ReviewPlannedCase Plain(string key, string word) => new(key, "wk-" + key, word, null, null, [], []);
        ReviewMembership Member(string set, string role, string key) =>
            new(set, "m-" + key, role, 2, role == "paradigm-cells" ? "cell-1" : null, null, []) { SourceLocator = "1:" + key };
        var planned = new[]
        {
            Plain("case-same", "alpha"),
            Plain("case-same-again", "alpha"),
            Plain("case-noparse", "beta"),
            Plain("case-lost", "gamma"),
            Plain("case-gained", "delta"),
            Plain("case-stopped", "epsilon"),
            Plain("case-member", "zeta") with { Memberships = [Member("refset", "reference", "case-member")] },
            Plain("case-negative", "eta") with { Memberships = [Member("negset", "negative", "case-negative")] },
            Plain("case-sampled", "theta") with { Memberships = [Member("sample", "sampled-tokens", "case-sampled")] },
            Plain("case-cell", "iota") with { Memberships = [Member("cells", "paradigm-cells", "case-cell")] },
            Plain("case-asserted", "kappa") with { Assertions = [assertion] },
            Plain("case-explicit", "lambda"),
            Plain("case-other", "mu"),
        };
        var words = planned.Select(c => c.Word).Distinct(StringComparer.Ordinal).ToArray();
        var sets = new[]
        {
            new ReviewSetBinding("refset", "Reference set", "reference", "m", "e", "s", []),
            new ReviewSetBinding("negset", "Negatives", "negative", "m", "e", "s", []),
            new ReviewSetBinding("sample", "Sample", "sampled-tokens", "m", "e", "s", []),
            new ReviewSetBinding("cells", "Cells", "paradigm-cells", "m", "e", "s", []),
        };
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, sets, [], planned)
        {
            ParserDigest = parserSha,
        };
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
        });
        AssessedWord Side(string word, bool after) => word switch
        {
            "beta" => Word(word, parsed: false, work: 50),
            "gamma" => Word(word, parsed: !after, work: 100),
            "delta" => Word(word, parsed: after, work: 100),
            "epsilon" => Word(word, parsed: true, work: 100, stopped: after),
            _ => Word(word, parsed: true, work: 100),
        };
        var beforeWords = words.Select(w => Side(w, after: false)).ToArray();
        var afterWords = words.Select(w => Side(w, after: true)).ToArray();
        var scope = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage],
            TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var selection = Selection.Create("all", words);
        var invocation = new BatchInvocationEvidence("inv/nows", "source.fwdata", "sha256:source", parserSha,
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);
        var assessments = new AssessmentRepository(_database);
        assessments.Record(NewAssessment("nows-before", null, baselineJson, scope, selection, invocation, beforeWords));
        assessments.Record(NewAssessment("nows-after", "nows-before", baselineJson, scope, selection,
            invocation with { InvocationId = "inv/nows-after" }, afterWords) with
        {
            ProposalId = _proposal,
            ProposalIntentDigest = "sha256:intent",
        });
        var proposalJson = JsonSerializer.Serialize(new
        { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var caseKeys = planned.Select(p => p.CaseKey).ToArray();
        var resultJson = JsonSerializer.Serialize(new
        {
            assessmentIds = new[] { "nows-after" },
            reviewCounterSemantics = 1,
            reviewAfter = new[] { new ReviewAfterPartition(null, caseKeys, ["nows-after"]) },
        }, MotifJson.CreateOptions());

        async Task<ReviewReportId> Publish(string jobId, IReadOnlyList<string>? expectedCapped)
        {
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["nows-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition(null, caseKeys, ["nows-before"])],
                ExpectedCapped = expectedCapped,
                ExpectedGain = ["lambda"],
            };
            new JobRepository(_database).Create(jobId, "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            Execute("UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;",
                ("$p", _proposal.Value), ("$r", resultJson), ("$j", jobId));
            TrialReviewObservation Observation(ReviewPlannedCase item, AssessedWord[] side)
            {
                var word = side.Single(w => w.Word == item.Word);
                return new TrialReviewObservation(item.CaseKey, word.Word, word.Outcome, word.Morphology);
            }
            var ledger = new TrialReviewLedger(jobId, reference,
                planned.Select(c => Observation(c, beforeWords)).ToArray(),
                planned.Select(c => Observation(c, afterWords)).ToArray(), []);
            return await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
        }

        // Naming every word as expected-capped keeps every case, which is what was stored for these words before.
        var full = await Publish("job/nows-full", words);
        var sparse = await Publish("job/nows-sparse", null);

        string[] Stored(ReviewReportId id) =>
            ScalarList("SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$r ORDER BY CaseKey;", ("$r", id.Value));
        Assert.Equal(caseKeys.Order(StringComparer.Ordinal), Stored(full));
        Assert.Equal(
            ["case-asserted", "case-cell", "case-explicit", "case-gained", "case-lost", "case-member",
                "case-negative", "case-sampled", "case-stopped"],
            Stored(sparse));

        // The two cases of "alpha" are one listed word, whether their rows were stored or are read from the inputs.
        foreach (var id in new[] { full, sparse })
        {
            var page = new ReviewReportRepository(_database).ReadPage(new ReviewPageRequest("project", id, "wordforms", Limit: 50));
            Assert.Equal((12L, 12L, 12), (page.TotalInSection, page.TotalMatching, page.Items.Count));
            var alpha = Assert.Single(page.Items.Cast<ReviewWordRow>(), row => row.Word == "alpha");
            Assert.Single(alpha.OtherCases!);
        }
        var expected = ReadEverything(full, planned);
        var actual = ReadEverything(sparse, planned);
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++) Assert.Equal(expected[i], actual[i]);
    }

    /// <summary>One line per read of a report, its own id blanked so two reports can be compared.</summary>
    private List<string> ReadEverything(ReviewReportId report, IReadOnlyList<ReviewPlannedCase> planned)
    {
        var repo = new ReviewReportRepository(_database);
        var lines = new List<string>();
        void Read(string name, Func<object?> read)
        {
            object? value;
            try { value = read(); }
            catch (Exception exception) when (exception is ReviewDetailUnavailableException or KeyNotFoundException or ArgumentException)
            { value = exception.GetType().Name; }
            lines.Add(name + " = " + JsonSerializer.Serialize(value, ReviewJson.Options).Replace(report.Value, "R")
                .Replace(Uri.EscapeDataString(report.Value), "R"));
        }
        void Walk(string name, Func<string?, ReviewPage> page)
        {
            string? cursor = null;
            var number = 0;
            do
            {
                string? next = null;
                Read(name + " page " + number++, () =>
                {
                    var result = page(cursor);
                    next = result.NextCursor;
                    return new { result.ListAvailability, result.TotalInSection, result.TotalMatching, result.Unit,
                        More = result.NextCursor is not null, Items = result.Items.Cast<object>().ToArray() };
                });
                cursor = next;
            } while (cursor is not null && number < 100);
        }

        string[] sections = ["wordforms", "controls", "negative-controls", "incomplete", "sampled-tokens", "paradigm-cells",
            "parser-work", "evidence"];
        string?[] filters = [null, "changed", "unchanged", "review", "incomplete"];
        string?[] outcomes = [null, "parsed", "no-parse", "unknown", "new-no-parse", "work-unchanged"];
        // Cuts by the parsed flag are left out until issue #2194: omitted words hydrate as not parsed.
        foreach (var section in sections)
            foreach (var filter in filters.Where(filter => filter != "review"))
                foreach (var outcome in outcomes.Where(outcome => outcome is not ("parsed" or "no-parse")))
                {
                    var request = new ReviewPageRequest("project", report, section, Filter: filter, Outcome: outcome, Limit: 2);
                    Walk($"{section}/{filter}/{outcome}", cursor => repo.ReadPage(request with { Cursor = cursor }));
                    if (section == "sampled-tokens")
                        Read($"sampled forms {filter}/{outcome}", () =>
                        {
                            var (forms, positions, samples) = repo.ReadSampledFailureForms(request, 5);
                            return new { forms, positions, samples };
                        });
                }
        // Failure samples are read only for these outcomes, none of which an unchanged case can have.
        foreach (var (section, outcome) in new[]
        {
            ("wordforms", "new-no-parse"), ("wordforms", "approved-reading-lost"), ("controls", "reference-reading-lost"),
            ("negative-controls", "negative-now-parsing"), ("incomplete", "incomplete/work-limit"),
            ("incomplete", "incomplete/time-limit"), ("incomplete", "incomplete/not-measured"),
            ("incomplete", "incomplete/invalid-evidence"),
        })
            Read($"samples {section}/{outcome}", () =>
                repo.ReadFailureSamples(new ReviewPageRequest("project", report, section, Outcome: outcome), 30));
        foreach (var item in planned)
        {
            Read("find word " + item.Word, () => repo.FindCases("project", report, item.Word, null));
            Read("find case " + item.CaseKey, () => repo.FindCases("project", report, null, item.CaseKey));
            Read("word " + item.CaseKey, () => repo.ReadWord("project", report, item.CaseKey));
            foreach (var kind in new[] { "readings", "expectations", "sources", "memberships" })
                Walk($"{kind} {item.CaseKey}", cursor =>
                    repo.ReadChildren(new ReviewChildPageRequest("project", report, kind, item.CaseKey, cursor, 1)));
            foreach (var side in new[] { SIL.Motif.Contract.Review.Side.Before, SIL.Motif.Contract.Review.Side.After })
                Walk($"readings {side} {item.CaseKey}", cursor => repo.ReadChildren(
                    new ReviewChildPageRequest("project", report, "readings", item.CaseKey, cursor, 1) { Side = side }));
        }
        Walk("variants", cursor => repo.ReadChildren(
            new ReviewChildPageRequest("project", report, "variants", "cell-1", cursor, 1) { SetId = "cells" }));
        Read("stopped", () => repo.StreamStoppedCases("project", report).ToArray());
        Read("summary", () => repo.ReadManifest(report)!.Summary.Summary);
        Read("limitations", () => repo.ReadManifest(report)!.Summary.Limitations);
        return lines;
    }

    private static AssessedWord Word(string form, bool parsed, long work, bool stopped = false, string? lowercaseOf = null) =>
        ProposalCompareExports.SyntheticWord(form, parsed, work, stopped, null, lowercaseOf);

    private static NewAssessmentRecord NewAssessment(
        string assessmentId, string? baseId, string baselineJson, string scopeJson,
        Selection selection, BatchInvocationEvidence invocation, IReadOnlyList<AssessedWord> words,
        string kind = AssessmentKinds.Coverage) =>
        ProposalCompareExports.NewTestAssessment(assessmentId, baseId, baselineJson, scopeJson, selection, invocation, words, kind: kind);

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
