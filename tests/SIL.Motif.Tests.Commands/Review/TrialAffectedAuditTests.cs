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

            var syntheticScreen = new MarkedScreenRun([], [], AffectedFallbacks.ListedStemGuessesRefused, NoMarkedScreenSource.Name, 0);
            var syntheticRun = new AffectedRun(fallbackSet, universe, syntheticScreen, 0, "after", "skipped (listed-stem-guesses-refused)")
            {
                Remeasure = () => fallbackSet,
                ScreenClass = TrialScreenCost.Grammar,
            };
            var (syntheticAudit, syntheticWords) = TrialAffectedFreeze.BuildAudit(syntheticRun, fallbackSet, universe.Count, null);
            Assert.Null(syntheticAudit.ScreenSeconds);
            Assert.Null(syntheticAudit.Backend);
            Assert.Null(syntheticAudit.Digest);
            Assert.Null(syntheticWords);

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

    [Fact]
    public void SummaryBudgetShrinksAndDropsAuditBeforeRefusingOverBudget()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            string[] allWords = ["inside", "unchanged"];
            var audit = new TrialAffectedAudit(1, 2, 0.1, null)
            {
                Class = TrialScreenCost.Grammar,
                Backend = ScreenRecords.Backend,
                Digest = AffectedSet.Digest(["inside"]),
            };
            var published = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                ],
                audit,
                ["inside"]);

            var longWords = Enumerable.Range(0, 20).Select(i => $"w{i:D2}_" + new string('a', 150)).ToArray();
            var longReason = new string('r', 400);
            var bloated = published.Available with
            {
                Report = published.Available.Report with
                {
                    Affected = published.Available.Report.Affected! with
                    {
                        Audit = new TrialAffectedAudit(1, 2, null, longReason, 25, longWords)
                        {
                            Class = TrialScreenCost.Grammar,
                            Digest = AffectedSet.Digest(["inside"]),
                        },
                    },
                },
            };

            // Tight budget forces shrinking missedWords while keeping missedCount and clipping noScreenReason.
            var shrunk = BoundedReviewSummary.Project(bloated, null, null, null, null, null,
                new BoundedReviewSummary.SummaryBudget(MaxBytes: 3000, WordLimit: 10));
            Assert.Null(shrunk.Refusal);
            var shrunkNode = JsonNode.Parse(shrunk.Json!)!.AsObject();
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(shrunk.Json!) <= 3000);
            var shrunkAudit = shrunkNode["affected"]!["audit"]!.AsObject();
            Assert.Equal(25, shrunkAudit["missedCount"]!.GetValue<int>());
            Assert.True(shrunkAudit["noScreenReason"]!.GetValue<string>().Length <= 200);
            Assert.True(shrunkAudit["missedWordsOmitted"]!.GetValue<int>() > 0);

            // Baseline report without audit determines the exact floor needed once audit is dropped.
            var withoutAudit = published.Available with
            {
                Report = published.Available.Report with
                {
                    Affected = published.Available.Report.Affected! with { Audit = null },
                },
            };
            var baseline = BoundedReviewSummary.Project(withoutAudit, null, null, null, null, null,
                BoundedReviewSummary.SummaryBudget.Default(wordLimit: 10));
            Assert.Null(baseline.Refusal);
            var floorBytes = System.Text.Encoding.UTF8.GetByteCount(baseline.Json!) + 32;

            var dropped = BoundedReviewSummary.Project(bloated, null, null, null, null, null,
                new BoundedReviewSummary.SummaryBudget(MaxBytes: floorBytes, WordLimit: 10));
            Assert.Null(dropped.Refusal);
            var droppedNode = JsonNode.Parse(dropped.Json!)!.AsObject();
            Assert.False(droppedNode["affected"]!.AsObject().ContainsKey("audit"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void NonUniverseWordsAreNotReportedAsMissed()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            string[] corpusWords = ["inside", "unchanged"];
            string[] allWords = ["inside", "unchanged", "declaredGain", "probeWord", "gateOnly"];
            string[] auditedSet = ["inside", "unchanged"];
            var audit = new TrialAffectedAudit(auditedSet.Length, corpusWords.Length, 0.15, null)
            {
                Class = TrialScreenCost.Grammar,
                Backend = ScreenRecords.Backend,
                Digest = AffectedSet.Digest(auditedSet),
            };
            var extraCases = new[]
            {
                new ReviewPlannedCase("case-2", "wk-2", "declaredGain", "en", null, [], []) { DeclaredOnly = true },
                new ReviewPlannedCase("case-3", "wk-3", "probeWord", "en", null,
                    [new ReviewMembership("$inline-negative-probes", "$probe:1", "negative", 1, null, null, [])], []),
                new ReviewPlannedCase("case-4", "wk-4", "gateOnly", "en", null,
                    [new ReviewMembership("gold-set", "g:1", "gold", 1, null, null, [])], []),
            };
            var (available, resultJson, _, _) = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                    ProposalCompareExports.SyntheticWord("declaredGain", parsed: false, work: 100, signature: Sig(3)),
                    ProposalCompareExports.SyntheticWord("probeWord", parsed: false, work: 100, signature: Sig(4)),
                    ProposalCompareExports.SyntheticWord("gateOnly", parsed: false, work: 100, signature: Sig(5)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                    ProposalCompareExports.SyntheticWord("declaredGain", parsed: true, work: 100, signature: Sig(3)),
                    ProposalCompareExports.SyntheticWord("probeWord", parsed: true, work: 100, signature: Sig(4)),
                    ProposalCompareExports.SyntheticWord("gateOnly", parsed: true, work: 100, signature: Sig(5)),
                ],
                audit,
                auditedSet,
                corpusUniverseWords: corpusWords,
                caseOverrides: extraCases);

            Assert.Equal(0, available.Report.Affected!.Audit!.MissedCount);
            Assert.Empty(available.Report.Affected.Audit.MissedWords!);
            Assert.Equal(0, JsonNode.Parse(resultJson)!["affectedAudit"]!["missedCount"]!.GetValue<int>());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void IncompleteOrNonCompletedTrialLeavesAuditMissedCountNull()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            string[] allWords = ["inside", "missed"];
            string[] auditedSet = ["inside"];
            var audit = new TrialAffectedAudit(1, 2, 0.2, null)
            {
                Class = TrialScreenCost.Grammar,
                Backend = ScreenRecords.Backend,
                Digest = AffectedSet.Digest(auditedSet),
            };
            var (available, resultJson, _, _) = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("missed", parsed: false, work: 100, signature: Sig(2)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("missed", parsed: true, work: 100, signature: Sig(2)),
                ],
                audit,
                auditedSet,
                jobStatus: "cancelled");

            Assert.Null(available.Report.Affected!.Audit!.MissedCount);
            Assert.Null(available.Report.Affected.Audit.MissedWords);
            Assert.False(JsonNode.Parse(resultJson)!.AsObject().ContainsKey("affectedAudit"));
            Assert.Contains("not yet compared.", TrialReviewTextRenderer.Render(available), StringComparison.Ordinal);
            Assert.DoesNotContain("0 changed words outside set.", TrialReviewTextRenderer.Render(available), StringComparison.Ordinal);

            var interrupted = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("missed", parsed: false, work: 100, signature: Sig(2)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("missed", parsed: true, work: 100, signature: Sig(2)),
                ],
                audit,
                auditedSet,
                jobStatus: "completed",
                interruptions: [new TrialReviewInterruption("after", "killed", ["case-0"], [], [])],
                jobId: "job/affected-audit-interrupted");

            Assert.Null(interrupted.Available.Report.Affected!.Audit!.MissedCount);
            Assert.Null(interrupted.Available.Report.Affected.Audit.MissedWords);
            Assert.False(JsonNode.Parse(interrupted.ResultJson)!.AsObject().ContainsKey("affectedAudit"));
            Assert.Contains("not yet compared.", TrialReviewTextRenderer.Render(interrupted.Available), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TextRendererShowsAllTwentyMissedWordsAndSingleMoreSuffix()
    {
        var (root, projectPath) = CreateScratchProject();
        try
        {
            string[] allWords = ["inside", "unchanged"];
            var audit = new TrialAffectedAudit(1, 2, 0.3, null)
            {
                Class = TrialScreenCost.Grammar,
                Backend = ScreenRecords.Backend,
                Digest = AffectedSet.Digest(["inside"]),
            };
            var published = PublishWholeCorpusWithAudit(
                projectPath,
                allWords,
                baseRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                ],
                afterRows:
                [
                    ProposalCompareExports.SyntheticWord("inside", parsed: true, work: 100, signature: Sig(1)),
                    ProposalCompareExports.SyntheticWord("unchanged", parsed: true, work: 100, signature: Sig(2)),
                ],
                audit,
                ["inside"]);

            var twenty = Enumerable.Range(1, 20).Select(i => $"miss{i:D2}").ToArray();
            var withTwentyFive = published.Available with
            {
                Report = published.Available.Report with
                {
                    Affected = published.Available.Report.Affected! with
                    {
                        Audit = audit with { MissedCount = 25, MissedWords = twenty },
                    },
                },
            };

            var text = TrialReviewTextRenderer.Render(withTwentyFive);
            Assert.Contains("25 changed words outside set (not holding): " + string.Join(", ", twenty) + " and 5 more.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("use --json for all", text, StringComparison.Ordinal);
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
            IReadOnlyList<string>? auditSetWords,
            IReadOnlyList<string>? corpusUniverseWords = null,
            IReadOnlyList<ReviewPlannedCase>? caseOverrides = null,
            string jobStatus = "completed",
            IReadOnlyList<TrialReviewInterruption>? interruptions = null,
            string jobId = "job/affected-audit")
    {
        var parserSha = new string('p', 64);
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var overrideByWord = caseOverrides?.ToDictionary(c => c.Word, StringComparer.Ordinal);
        var planned = allWords.Select((w, i) =>
            overrideByWord is not null && overrideByWord.TryGetValue(w, out var custom) ? custom
            : new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();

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
            var beforeId = jobId + "-before";
            var afterId = jobId + "-after";
            assessments.Record(ProposalCompareExports.NewTestAssessment(beforeId, null, baselineJson, fullScope,
                Selection.Create("all", allWords), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment(afterId, beforeId, baselineJson, fullScope,
                Selection.Create("all", allWords), invocation with { InvocationId = jobId + "/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var auditSetList = auditSetWords is { Count: > 0 } ? JobWordLists.Store(database, auditSetWords) : null;
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null,
                Words: corpusUniverseWords, ReviewInputs: reference)
            {
                AllWords = true,
                WholeCorpus = true,
                BaselineAssessmentIds = [beforeId],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], [beforeId])],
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
                assessmentIds = new[] { afterId },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], [afterId]) },
            }, MotifJson.CreateOptions());
            var jobs = new JobRepository(database);
            jobs.Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status=$s, FailureCategory=$f, ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$s", jobStatus);
                cmd.Parameters.AddWithValue("$f", jobStatus == "cancelled" ? "cancellation" : "none");
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, interruptions ?? []);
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
