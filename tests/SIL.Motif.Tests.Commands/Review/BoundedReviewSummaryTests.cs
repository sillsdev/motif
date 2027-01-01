using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Commands.Review.SyntheticTrialPublish;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Proves that review summary JSON stays within budget even when variable-length report lists are huge.</summary>
public sealed class BoundedReviewSummaryTests
{
    private static readonly string NoProject = MachineScope.UniqueScratch("motif-no-project-") + ".fwdata";

    private static readonly AlertRead NoAlerts = new(new ReadingAlertTable.Result(
        new ReadingAlerts(new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
        new Dictionary<string, string>()), null);

    [Fact]
    public async Task LargeAffectedFallbacksAreSummarizedByCodeWithinBudget()
    {
        var published = await RunAsync(4, _ => [Reading(1, 1)], _ => null);
        var fallbacks = new List<TrialAffectedFallback>(661 + 15);
        for (var i = 0; i < 661; i++)
            fallbacks.Add(new TrialAffectedFallback($"q-{i}", "after", "budget.query-answers"));
        for (var code = 0; code < 12; code++)
            fallbacks.Add(new TrialAffectedFallback($"other-{code}", "before", $"reason.{code:D2}"));

        var report = published.Report with
        {
            Affected = new TrialAffected(
                TrialUniverse.ScopeAffected,
                TrialUniverse.WholeCorpus,
                Count: 1200,
                UniverseWords: 1200,
                Digest: "sha256:" + new string('a', 64),
                WholeCorpusReason: "fallback:query-refused",
                Fallbacks: fallbacks,
                Marks: new TrialAffectedMarks(fallbacks.Count, 0, fallbacks.Count),
                Screen: new TrialAffectedScreen("pangloss", 1.25))
            {
                WholeCorpusDetail = new string('d', 500),
                UnmeasuredReason = new string('u', 500),
                ScreenDetail = new string('s', 500),
            },
        };

        var result = BoundedReviewSummary.Project(
            new AvailableTrialResult(report),
            NoAlerts,
            facts: null,
            page: null,
            coverageNotice: null,
            request: null,
            BoundedReviewSummary.SummaryBudget.Default(ProposalTrialRequest.DefaultLimit));

        Assert.Null(result.Refusal);
        Assert.NotNull(result.Json);
        Assert.True(Encoding.UTF8.GetByteCount(result.Json!) <= ProposalTrialRequest.BudgetBytes);

        var root = JsonNode.Parse(result.Json!)!.AsObject();
        var affected = root["affected"]!.AsObject();
        Assert.False(affected.ContainsKey("fallbacks"));
        Assert.Equal(fallbacks.Count, affected["fallbackCount"]!.GetValue<int>());
        Assert.Equal(fallbacks.Count, affected["fallbacksOmitted"]!.GetValue<int>());
        var byCode = affected["fallbacksByCode"]!.AsObject();
        Assert.Equal(10, byCode.Count);
        Assert.Equal(661, byCode["budget.query-answers"]!.GetValue<int>());
        Assert.Equal(3, affected["otherFallbackCodes"]!.GetValue<int>());
        Assert.Equal(3, affected["otherFallbackCount"]!.GetValue<int>());
        Assert.True(affected["wholeCorpusDetail"]!.GetValue<string>().Length <= 201);
        Assert.True(affected["unmeasuredReason"]!.GetValue<string>().Length <= 201);
        Assert.True(affected["screenDetail"]!.GetValue<string>().Length <= 201);
    }

    [Fact]
    public async Task LargeAdvisoryChangeListsShrinkWithinBudgetAndCapRemovedSenseIds()
    {
        static string Cid(int n, short k) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(new Guid(n, k, 0, new byte[8])).Value;
        var published = await RunAsync(4, _ => [Reading(1, 1)], _ => null);
        var featureChanges = Enumerable.Range(1, 10)
            .Select(i => new FeatureChangeGroup(Cid(i, 1), Cid(i, 2), Cid(i, 3), "removed", i, "word" + i))
            .ToArray();
        var allomorphChanges = Enumerable.Range(1, 10)
            .Select(i => new AllomorphChangeGroup(Cid(i, 1), Cid(i, 2), Cid(i, 3), Cid(i, 4), i, "word" + i))
            .ToArray();
        var senseChanges = Enumerable.Range(1, 10)
            .Select(i => new SenseReducedGroup(Cid(i, 1), Cid(i, 2),
                [.. Enumerable.Range(1, 12).Select(s => Cid(s + i * 20, 5))], i, "word" + i))
            .ToArray();
        var report = published.Report with
        {
            Losses = new TrialLosses([], [], [])
            {
                PartialLosses = new TrialPartialLosses(3, 2)
                {
                    FeatureOnly = new TrialFeatureOnlyChanges(10, featureChanges),
                    AllomorphOnly = new TrialAllomorphOnlyChanges(10, allomorphChanges),
                    SenseReduced = new TrialSenseReducedChanges(10, senseChanges),
                },
            },
        };
        var alertRows = featureChanges.Select(c => new ReadingAlert(
            c.ExampleWord, "c1", "informational", ReadingAlertKinds.DisapprovedGained)).ToArray();
        var alertSummary = new ReadingAlertSummary(0, 10, new Dictionary<string, long> { [ReadingAlertKinds.DisapprovedGained] = 10 },
            0, 10, 0, 0.0) { FeatureChanges = featureChanges };
        var alerts = new AlertRead(new ReadingAlertTable.Result(
            new ReadingAlerts(alertSummary, alertRows), new Dictionary<string, string>()), null);

        var result = BoundedReviewSummary.Project(
            new AvailableTrialResult(report),
            alerts,
            facts: null,
            page: null,
            coverageNotice: null,
            request: null,
            BoundedReviewSummary.SummaryBudget.Default(ProposalTrialRequest.DefaultLimit));

        Assert.Null(result.Refusal);
        Assert.NotNull(result.Json);
        Assert.True(Encoding.UTF8.GetByteCount(result.Json!) <= ProposalTrialRequest.BudgetBytes,
            $"Expected <= {ProposalTrialRequest.BudgetBytes} bytes, got {Encoding.UTF8.GetByteCount(result.Json!)}");
        var root = JsonNode.Parse(result.Json!)!.AsObject();
        var counts = root["counts"]!;
        Assert.Equal(10, counts["featureOnlyChanges"]!["words"]!.GetValue<long>());
        Assert.Equal(10, counts["allomorphOnlyChanges"]!["words"]!.GetValue<long>());
        Assert.Equal(10, counts["senseReducedChanges"]!["words"]!.GetValue<long>());
        foreach (var row in counts["senseReducedChanges"]!["changes"]!.AsArray())
        {
            Assert.Equal(5, row!["removedSenseIds"]!.AsArray().Count);
            Assert.Equal(7, row["removedSenseIdsOmitted"]!.GetValue<int>());
        }
        var shrunkAlerts = root["alerts"]!["featureChanges"]!.AsArray();
        Assert.True(shrunkAlerts.Count < 10,
            $"Expected alerts.featureChanges to shrink under the 8 KB budget, got {shrunkAlerts.Count} items");
        Assert.Equal(10 - shrunkAlerts.Count, root["alerts"]!["featureChangesOmitted"]!.GetValue<int>());
        Assert.Equal(shrunkAlerts.Count, counts["featureOnlyChanges"]!["changes"]!.AsArray().Count);
    }

    [Fact]
    public async Task LargeLaterDeclarationsAndMeaningLossesStayWithinBudget()
    {
        var published = await RunAsync(4, _ => [Reading(1, 1)], _ => null);
        var later = Enumerable.Range(0, 60)
            .Select(i => new TrialLaterDeclaration(
                TrialDeclarationKinds.Loss,
                "agent",
                $"2027-01-01T00:00:{i:D2}Z",
                Enumerable.Range(0, 30).Select(j => $"word-{i}-{j}").ToArray(),
                [$"missing-{i}"]))
            .ToArray();
        var changes = Enumerable.Range(0, 25)
            .Select(i => new MeaningLossChange(
                MeaningLossKind.GlossEdited,
                $"sense-{i}",
                $"entry-{i}",
                $"headword-{i}",
                [new MeaningLossGlossPart("en", $"meaning-{i}")],
                TotalWords: 100,
                TotalUses: 500,
                NowhereElseWords: 40,
                NowhereElseUses: 200,
                Words: Enumerable.Range(0, 10)
                    .Select(w => new MeaningLossWord(
                        $"affected-word-{i}-{w}",
                        Uses: 50,
                        NowhereElse: true,
                        AfterMeasured: true,
                        AfterReadingCount: 1,
                        Texts: [new MeaningLossText($"Text {w}", 10)],
                        TextsTotal: 1,
                        Dropped: [new MeaningLossGlossPart("en", $"meaning-{i}")]))
                    .ToArray()))
            .ToArray();

        var report = published.Report with
        {
            LaterDeclarations = later,
            MeaningLosses = new MeaningLossSummary(
                changes, TotalChanges: 25, OmittedChanges: 0, TotalWords: 2500, TotalUses: 12500,
                NowhereElseWords: 1000, NowhereElseUses: 5000, ReadingsAvailable: true),
        };

        var result = BoundedReviewSummary.Project(
            new AvailableTrialResult(report),
            NoAlerts,
            facts: null,
            page: null,
            coverageNotice: null,
            request: null,
            BoundedReviewSummary.SummaryBudget.Default(ProposalTrialRequest.DefaultLimit));

        Assert.Null(result.Refusal);
        Assert.NotNull(result.Json);
        Assert.True(Encoding.UTF8.GetByteCount(result.Json!) <= ProposalTrialRequest.BudgetBytes);

        var root = JsonNode.Parse(result.Json!)!.AsObject();
        Assert.False(root.ContainsKey("meaningLosses"));
        Assert.Equal(10, root["laterDeclarations"]!.AsArray().Count);
        Assert.Equal(60, root["laterDeclarationsCount"]!.GetValue<int>());
        Assert.Equal(50, root["laterDeclarationsOmitted"]!.GetValue<int>());
    }

    [Fact]
    public void OverBudgetRepeatsCallerOptionsAndNamesSavedReport()
    {
        var request = new ProposalTrialRequest(
            NoProject,
            "prop-42",
            JobId: "job-7",
            RefreshReport: true,
            ExpectCapped: "/tmp/capped.txt",
            ExpectWork: "known rise");

        var refusal = BoundedReviewSummary.OverBudget("top", 9001, request, savedReportId: "rpt-99");

        Assert.Equal(RefusalCodes.TrialSummaryOverBudget, refusal.Code);
        Assert.Contains("prop-42", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--job job-7", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--refresh-report", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--expect-capped <file>", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--expect-work <reason>", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--out <file.jsonl> --select report", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("rpt-99", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("pass --report rpt-99 instead of --refresh-report", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrialPageHintsMatchBoundedReviewSummaryFieldTable()
    {
        Assert.Equal(SummaryFieldLocation.FullReportOnly, BoundedReviewSummary.LocationOf("meaningLosses"));
        Assert.Equal(SummaryFieldLocation.FullReportOnly, BoundedReviewSummary.LocationOf("affected.fallbacks"));
        Assert.Equal(SummaryFieldLocation.InSummaryJson, BoundedReviewSummary.LocationOf("hermitCrabDrops"));
        Assert.Equal(SummaryFieldLocation.InSummaryJson, BoundedReviewSummary.LocationOf("alerts.rows"));
        Assert.Throws<ArgumentOutOfRangeException>(() => BoundedReviewSummary.LocationOf("not-a-field"));

        var published = await RunAsync(4, _ => [Reading(1, 1)], _ => null);
        var report = published.Report with
        {
            Freshness = new Freshness(FreshnessRelation.Current, []),
            HermitCrabDrops = new HermitCrabDrops(
                [new HermitCrabDroppedForm("entry-1", "head-1", "form-1", Affix: false, "x")],
                AlreadyThere: 0),
            MeaningLosses = new MeaningLossSummary(
                [], TotalChanges: 2, OmittedChanges: 2, TotalWords: 4, TotalUses: 8,
                NowhereElseWords: 1, NowhereElseUses: 2, ReadingsAvailable: true),
        };

        var page = TrialPage.Of(
            NoProject,
            new AvailableTrialResult(report),
            NoAlerts,
            new ApplyVerdict.Answer(null),
            TestActors.Person)!;

        var notesText = string.Join(" ", page["notes"]!.AsArray().Select(n => n!.GetValue<string>()));
        var changesText = string.Join(" ", page["changes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains($"hermitCrabDrops {BoundedReviewSummary.WhereIs("hermitCrabDrops")}", notesText, StringComparison.Ordinal);
        Assert.Contains($"meaningLosses {BoundedReviewSummary.WhereIs("meaningLosses")}", changesText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollidingTruncatedFallbackCodesSumInsteadOfOverwriting()
    {
        var published = await RunAsync(4, _ => [Reading(1, 1)], _ => null);
        var prefix = new string('x', 220);
        var fallbacks = new[]
        {
            new TrialAffectedFallback("q-1", "after", prefix + "alpha"),
            new TrialAffectedFallback("q-2", "after", prefix + "alpha"),
            new TrialAffectedFallback("q-3", "after", prefix + "beta"),
        };
        var report = published.Report with
        {
            Affected = new TrialAffected(
                TrialUniverse.ScopeAffected, TrialUniverse.WholeCorpus, 4, 4, "sha256:" + new string('a', 64),
                "fallback:query-refused", fallbacks, new TrialAffectedMarks(3, 0, 3), new TrialAffectedScreen("pangloss", 0.5)),
        };

        var result = BoundedReviewSummary.Project(
            new AvailableTrialResult(report), NoAlerts, facts: null, page: null, coverageNotice: null, request: null,
            BoundedReviewSummary.SummaryBudget.Default(ProposalTrialRequest.DefaultLimit));

        Assert.Null(result.Refusal);
        var affected = JsonNode.Parse(result.Json!)!["affected"]!.AsObject();
        var byCode = affected["fallbacksByCode"]!.AsObject();
        Assert.Equal(3, affected["fallbackCount"]!.GetValue<int>());
        Assert.Single(byCode);
        Assert.Equal(3, byCode.First().Value!.GetValue<int>());
    }
}
