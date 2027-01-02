using System.Reflection;
using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class TrialAndFinalizeSizeGuidanceRenderingTests
{
    [Fact]
    public void SizeGuidanceToLineFormatsSingularPluralSourceAndDraftCap()
    {
        var single = new SizeGuidance
        {
            RunningWordsChanged = 1,
            RunningWordsFrom = "issue",
            LargestOpenIssue = new LargestOpenIssue("BI-42", 1200, "Plural suffix"),
            FinishedDrafts = [new FinishedDraftSummary("fix-a", "P-1", "Fix A", 1)],
        };
        Assert.Equal(
            "1 running word changed (from issue); largest open BI-42 (1200); finished draft: fix-a",
            single.ToLine());

        var many = new SizeGuidance
        {
            LargestOpenIssue = new LargestOpenIssue("BI-7", 50, "Big issue"),
            FinishedDrafts = Enumerable.Range(1, 7)
                .Select(i => new FinishedDraftSummary($"d{i}", $"P-{i}", $"Label {i}", i))
                .ToArray(),
        };
        Assert.Equal(
            "running words changed unknown; largest open BI-7 (50); finished drafts: d1, d2, d3, d4, d5 and 2 more",
            many.ToLine());

        Assert.Null(new SizeGuidance().ToLine());
        Assert.False(new SizeGuidance().HasAny);
    }

    [Fact]
    public void RenderProposalFinalizedIncludesOneSizeLineOnlyWhenPresent()
    {
        var plain = ProposalTextRenderer.RenderProposalFinalized(new ProposalFinalizedResponse(
            "small-fix", "P-1", "sha256:abc", 1, IsAmend: false));
        Assert.DoesNotContain("size:", plain, StringComparison.Ordinal);

        var guided = ProposalTextRenderer.RenderProposalFinalized(new ProposalFinalizedResponse(
            "small-fix", "P-1", "sha256:abc", 1, IsAmend: false)
        {
            SizeGuidance = new SizeGuidance
            {
                RunningWordsChanged = 3,
                RunningWordsFrom = "issue",
                LargestOpenIssue = new LargestOpenIssue("BI-9", 400, "Top"),
                FinishedDrafts = [new FinishedDraftSummary("other-fix", "P-2", "Other", 2)],
            },
        });
        Assert.Contains(
            "  size:         3 running words changed (from issue); largest open BI-9 (400); finished draft: other-fix",
            guided, StringComparison.Ordinal);
    }

    [Fact]
    public void TrialReviewTextRendererIncludesOneSizeLineOnlyWhenPresent()
    {
        var report = (ReportView)Create(typeof(ReportView));
        report = report with { Summary = report.Summary with { Flags = [] } };

        var plain = TrialReviewTextRenderer.Render(new AvailableTrialResult(report));
        Assert.DoesNotContain("Size:", plain, StringComparison.Ordinal);

        var guided = TrialReviewTextRenderer.Render(new AvailableTrialResult(report)
        {
            SizeGuidance = new SizeGuidance
            {
                RunningWordsChanged = 12,
                RunningWordsFrom = "trial",
                LargestOpenIssue = new LargestOpenIssue("BI-42", 1200, "Large"),
                FinishedDrafts =
                [
                    new FinishedDraftSummary("fix-a", "P-2", "Fix A", 1),
                    new FinishedDraftSummary("fix-b", "P-3", "Fix B", 2),
                ],
            },
        });
        Assert.Contains(
            "Size: 12 running words changed; largest open BI-42 (1200); finished drafts: fix-a, fix-b",
            guided, StringComparison.Ordinal);

        var lines = guided.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(1, lines.Count(line => line.StartsWith("Size:", StringComparison.Ordinal)));
        Assert.True(lines.Length <= 24, guided);
    }

    [Fact]
    public void AvailableTrialResultWithSizeGuidanceRoundTripsThroughReviewJson()
    {
        var report = ValidReport();
        var original = new AvailableTrialResult(report)
        {
            SizeGuidance = new SizeGuidance
            {
                RunningWordsChanged = 8,
                RunningWordsFrom = "trial",
                LargestOpenIssue = new LargestOpenIssue("BI-12", 500, "Morphology"),
                FinishedDrafts = [new FinishedDraftSummary("ready", "P-9", "Ready draft", 3)],
            },
        };
        var json = JsonSerializer.Serialize<TrialReviewResult>(original, ReviewJson.Options);
        var roundTripped = Assert.IsType<AvailableTrialResult>(JsonSerializer.Deserialize<TrialReviewResult>(json, ReviewJson.Options));
        Assert.Equal(8, roundTripped.SizeGuidance!.RunningWordsChanged);
        Assert.Equal("trial", roundTripped.SizeGuidance.RunningWordsFrom);
        Assert.Equal(new LargestOpenIssue("BI-12", 500, "Morphology"), roundTripped.SizeGuidance.LargestOpenIssue);
        Assert.Single(roundTripped.SizeGuidance.FinishedDrafts!);
        Assert.Equal("ready", roundTripped.SizeGuidance.FinishedDrafts![0].DraftName);
    }

    private static ReportView ValidReport()
    {
        var emptyCoverage = new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []);
        var summary = new ReviewSummary(
            "No red flags means only 'not bad', never 'good'.", [],
            new IncompleteSummary("Incomplete", 0, 0, new IncompleteSide(0, 0, []), new IncompleteSide(0, 0, []), [], 0),
            new WordformSummary(1, new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), new Coverage(1, 1, 0, 0, 100.0, CoveragePrecision.Exact, []), 0, 0),
            new ApprovedSummary(0, 0, 0, 0, 0),
            new CoverageSummary(0, emptyCoverage, emptyCoverage, null),
            new CoverageSummary(0, emptyCoverage, emptyCoverage, null),
            [], new NegativeSummary(0, 0, 0, 0), new ParserWorkChange(),
            new WarningSummary(0, 0, 0), [], new EffectsSummary(null, false), []);

        return new ReportView("motif.proposal-review-report", 1, "r1", "d1", DetailLevel.Summary,
            new ReportPins("p", "prop", null, "intent", null, [], "j",
                new BaselineToken("p", "sha256:" + new string('a', 64), "v1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                new CandidatePin("c", null, null), null, [], 0, null, null, new WarningCheckPins(null, null), [], "m", "review-v13"),
            new Freshness(FreshnessRelation.Current, []),
            summary,
            [.. Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0))],
            [], DetailAvailability.Available, [], null, null, null, []);
    }

    private static object Create(Type type)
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
        if (type == typeof(EvidencePin)) return Create(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts) || type == typeof(ParserWorkChange)) return new ParserWorkChange();
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(parameter =>
            Nullable.GetUnderlyingType(parameter.ParameterType) is not null ||
            new NullabilityInfoContext().Create(parameter).ReadState == NullabilityState.Nullable
                ? null : Create(parameter.ParameterType)).ToArray());
    }
}
