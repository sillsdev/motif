using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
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

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialAffectedAuditTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();

    private static ReadingSignature Sig(int number) => TrialReadingDeltaTests.Sig(number);

    [Fact]
    public void AuditOptionRequiresScopeAll()
    {
        var plain = new EnqueueTrialRequest("project.fwdata", "1.0", "proposal/x") { AuditAffectedSet = true };

        var autoRefused = TrialAffectedFreeze.ScopeOf(plain);
        Assert.False(autoRefused.Succeeded);
        Assert.Equal(RefusalCodes.TrialScopeInvalid, autoRefused.Refusal!.Code);
        Assert.Contains("--scope all", autoRefused.Refusal.Message, StringComparison.Ordinal);

        var affectedRefused = TrialAffectedFreeze.ScopeOf(plain with { Scope = TrialUniverse.ScopeAffected });
        Assert.False(affectedRefused.Succeeded);
        Assert.Equal(RefusalCodes.TrialScopeInvalid, affectedRefused.Refusal!.Code);

        var allAllowed = TrialAffectedFreeze.ScopeOf(plain with { Scope = TrialUniverse.ScopeAll });
        Assert.True(allAllowed.Succeeded, allAllowed.Refusal?.Message);
        Assert.Equal(TrialUniverse.ScopeAll, allAllowed.Value);
    }

    [Fact]
    public void AScreenThatOmitsAChangedWordCountsOneNamesItStoresItAndDoesNotHoldTheTrial()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            // Screen intentionally leaves out "missed", which gains a reading between Before and After.
            string[] allWords = ["inside", "missed", "unchanged"];
            string[] auditedSet = ["inside", "unchanged"];
            var audit = new TrialAffectedAudit(auditedSet.Length, allWords.Length, 0.25, null)
            {
                Class = TrialScreenCost.Grammar,
                Backend = ScreenRecords.Backend,
                Digest = AffectedSet.Digest(auditedSet),
            };
            var (available, resultJson, summaryJson, latestResult) = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("missed", parsed: false, work: 100, signature: Sig(2)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(3)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("missed", parsed: true, work: 100, signature: Sig(2)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(3)),
                ],
                audit,
                auditedSet);

            // Whole-corpus Trial result stands: missed word does NOT hold the gate.
            Assert.Equal(TrialGateState.Green, available.Report.Gate!.State);
            Assert.Equal(TrialUniverse.WholeCorpus, available.Report.Affected!.Universe);

            var reportedAudit = available.Report.Affected.Audit!;
            Assert.Equal(2, reportedAudit.SetSize);
            Assert.Equal(3, reportedAudit.UniverseWords);
            Assert.Equal(0.25, reportedAudit.ScreenSeconds);
            Assert.Null(reportedAudit.NoScreenReason);
            Assert.Equal(1, reportedAudit.MissedCount);
            Assert.Equal(["missed"], reportedAudit.MissedWords);
            Assert.Equal(TrialScreenCost.Grammar, reportedAudit.Class);

            // Persisted on the Trial job result JSON (and surfaced by --latest reads).
            var jobNode = JsonNode.Parse(resultJson)!.AsObject();
            var storedAudit = jobNode["affectedAudit"]!.AsObject();
            Assert.Equal(1, storedAudit["missedCount"]!.GetValue<int>());
            Assert.Equal("missed", storedAudit["missedWords"]!.AsArray()[0]!.GetValue<string>());
            Assert.Equal(TrialScreenCost.Grammar, storedAudit["class"]!.GetValue<string>());
            Assert.Equal(1, latestResult.Affected!.Audit!.MissedCount);
            Assert.Equal(["missed"], latestResult.Affected.Audit.MissedWords);

            // Text report names the missed word and notes it is not holding.
            var text = TrialReviewTextRenderer.Render(available);
            Assert.Contains("Affected Set audit: 2 of 3 words (screen 0.25 s); 1 changed word outside set (not holding): missed.", text, StringComparison.Ordinal);

            // Bounded summary JSON preserves affected.audit.
            var summaryNode = JsonNode.Parse(summaryJson)!.AsObject();
            var summaryAudit = summaryNode["affected"]!["audit"]!.AsObject();
            Assert.Equal(1, summaryAudit["missedCount"]!.GetValue<int>());
            Assert.Equal("missed", summaryAudit["missedWords"]!.AsArray()[0]!.GetValue<string>());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void WhenAllChangedWordsAreInTheAuditedSetMissedCountIsZero()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            string[] allWords = ["inside", "unchanged"];
            string[] auditedSet = ["inside"];
            var audit = new TrialAffectedAudit(auditedSet.Length, allWords.Length, 0.1, null)
            {
                Class = TrialScreenCost.Lexical,
                Backend = ScreenRecords.Backend,
                Digest = AffectedSet.Digest(auditedSet),
            };
            var (available, resultJson, _, _) = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: false, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                ],
                audit,
                auditedSet);

            Assert.Equal(TrialGateState.Green, available.Report.Gate!.State);
            Assert.Equal(0, available.Report.Affected!.Audit!.MissedCount);
            Assert.Empty(available.Report.Affected.Audit.MissedWords!);
            Assert.Equal(0, JsonNode.Parse(resultJson)!["affectedAudit"]!["missedCount"]!.GetValue<int>());
            Assert.Contains("0 changed words outside set.", TrialReviewTextRenderer.Render(available), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void WhenNoScreenRanAuditRecordsReasonAndDoesNotFail()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            var universe = AffectedSet.Universe(["alpha", "beta", "gamma"], []);
            var fallbackSet = AffectedSet.Compute(universe, AffectedMarks.None, null, null, null, "unmarkable:test-kind");
            var run = new AffectedRun(fallbackSet, universe, null, 0, "after", "skipped (unmarkable)")
            {
                Remeasure = () => fallbackSet,
                ScreenClass = TrialScreenCost.Grammar,
            };
            var (built, setWords) = TrialAffectedFreeze.BuildAudit(run, fallbackSet, universe.Count, null);
            Assert.Equal(3, built.SetSize);
            Assert.Equal(3, built.UniverseWords);
            Assert.Null(built.ScreenSeconds);
            Assert.Equal("unmarkable:test-kind", built.NoScreenReason);
            Assert.Null(setWords);

            var (unavailable, unavailableWords) = TrialAffectedFreeze.BuildAudit(null, null, 5, "query.unavailable");
            Assert.Equal(5, unavailable.SetSize);
            Assert.Equal(5, unavailable.UniverseWords);
            Assert.Null(unavailable.ScreenSeconds);
            Assert.Equal("affected-unavailable:query.unavailable", unavailable.NoScreenReason);
            Assert.Null(unavailableWords);

            string[] allWords = ["alpha", "beta", "gamma"];
            var (available, resultJson, _, _) = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("alpha", parsed: false, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("beta", parsed: true, work: 100, signature: Sig(2)),
                    ProposalCompareExports.SyntheticWord("gamma", parsed: true, work: 100, signature: Sig(3)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("alpha", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("beta", parsed: true, work: 100, signature: Sig(2)),
                    ProposalCompareExports.SyntheticWord("gamma", parsed: true, work: 100, signature: Sig(3)),
                ],
                built,
                setWords);

            Assert.Equal(TrialGateState.Green, available.Report.Gate!.State);
            Assert.Equal("unmarkable:test-kind", available.Report.Affected!.Audit!.NoScreenReason);
            Assert.Null(available.Report.Affected.Audit.ScreenSeconds);
            Assert.Equal(0, available.Report.Affected.Audit.MissedCount);
            Assert.Empty(available.Report.Affected.Audit.MissedWords!);
            Assert.Equal("unmarkable:test-kind", JsonNode.Parse(resultJson)!["affectedAudit"]!["noScreenReason"]!.GetValue<string>());
            Assert.Contains("no screen: unmarkable:test-kind", TrialReviewTextRenderer.Render(available), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private (string Root, string ProjectPath) CreateScratchProject()
    {
        using var cache = pristine.NewScratch();
        new FwDataProjectLoader().Save(cache);
        var projectPath = cache.ProjectId.Path;
        return (Path.GetDirectoryName(projectPath)!, projectPath);
    }

    private sealed record PublishedAudit(
        AvailableTrialResult Available, string ResultJson, string SummaryJson, TrialJobResult LatestResult);

    private static PublishedAudit PublishWholeCorpusWithAudit(
            string projectPath,
            string[] allWords,
            AssessedWord[] baseRows,
            AssessedWord[] afterRows,
            TrialAffectedAudit audit,
            IReadOnlyList<string>? auditSetWords)
    {
        var parserSha = new string('p', 64);
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = allWords.Select((w, i) =>
            new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        const string jobId = "job/affected-audit";

        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var fullScope = ScopeCodec.Write(new StoredScope.Trial("all", allWords, [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
                null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
            assessments.Record(ProposalCompareExports.NewTestAssessment("aud-before", null, baselineJson, fullScope,
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("aud-after", "aud-before", baselineJson, fullScope,
                Selection.Create("all", allWords), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var auditSetList = auditSetWords is { Count: > 0 } ? JobWordLists.Store(database, auditSetWords) : null;
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                AllWords = true,
                WholeCorpus = true,
                BaselineAssessmentIds = ["aud-before"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["aud-before"])],
                AuditSetList = auditSetList,
                Affected = new TrialAffected(
                    TrialUniverse.ScopeAll,
                    TrialUniverse.WholeCorpus,
                    allWords.Length,
                    allWords.Length,
                    AffectedSet.Digest(allWords),
                    TrialAffectedFreeze.ScopeAll,
                    [],
                    new TrialAffectedMarks(0, 0, 0),
                    new TrialAffectedScreen("none needed", 0))
                {
                    Audit = audit,
                },
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "aud-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["aud-after"]) },
            }, MotifJson.CreateOptions());
            var jobs = new JobRepository(database);
            jobs.Create(jobId, projectKey, "trial",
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
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);
            var reportId = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger).GetAwaiter().GetResult();

            var reviewCommands = new TrialReviewCommands(database, null);
            var read = reviewCommands.Read(new ReviewReadRequest(projectKey, proposalId, null, reportId.Value));
            Assert.True(read.Succeeded, read.Refusal?.Message);
            var available = Assert.IsType<AvailableTrialResult>(read.Value);

            var latest = reviewCommands.Read(new ReviewReadRequest(projectKey, proposalId, null, null, Latest: true));
            Assert.True(latest.Succeeded, latest.Refusal?.Message);
            var latestResult = Assert.IsType<TrialJobResult>(latest.Value);

            var persistedResultJson = jobs.GetResultJson(jobId)!;
            var summary = BoundedReviewSummary.Project(available, null, null, null, null, null,
                BoundedReviewSummary.SummaryBudget.Default(wordLimit: 10));
            Assert.Null(summary.Refusal);
            return CommandOutcome<PublishedAudit>.Success(
                new PublishedAudit(available, persistedResultJson, summary.Json!, latestResult));
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }
}
