using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class TrialParsimonyRunTests
{
    private static ParsimonySummary Summary(ParsimonyMeasureStatus status, long? count, params string[] findings) =>
        new(null, [new ParsimonyCheckSummary("P-statement-unused", status, count, 9, 3, count > 3, 0,
            findings.Select(id => new ParsimonySummaryItem(id, "sha256:" + id, "name " + id, "new")).ToArray(), null,
            "statements", "Static",
            findings.Select(id => new ParsimonySummaryFinding(id, "sha256:" + id)).ToArray())], []);

    [Fact]
    public void ARiseIsWarnedWithTheNewFindingNamed()
    {
        var compared = TrialParsimonyRun.Compare(Summary(ParsimonyMeasureStatus.Computed, 1, "a"),
            Summary(ParsimonyMeasureStatus.Computed, 2, "a", "b"));

        var check = Assert.Single(compared.Checks);
        Assert.Equal((1L, 2L), (check.Before, check.After));
        Assert.Equal("a", Assert.Single(check.Unchanged).FindingId);
        Assert.Equal("b", Assert.Single(check.Added).FindingId);
        Assert.Equal("Parsimony P-statement-unused: 1 -> 2 statements (limit 3). New: name b.",
            Assert.Single(compared.Warnings));
    }

    [Fact]
    public void AnOptedInMeasureHoldsOnAFindingTheProposalLeavesUnchanged()
    {
        var compared = TrialParsimonyRun.Compare(Summary(ParsimonyMeasureStatus.Computed, 1, "a"),
            Summary(ParsimonyMeasureStatus.Computed, 1, "a"));
        var trial = new JobRecord("job/1", "project", "trial", JobStatus.Completed, 1, "{}",
            JsonSerializer.Serialize(new { parsimony = compared }, MotifJson.CreateOptions()),
            "2026-01-01T00:00:00Z", "2026-01-01T00:00:00Z", null, null);

        var reason = DeclaredTrialGateEvaluation.BlockOnReason(["P-statement-unused"],
            TrialReviewParsimony.Read(trial));

        Assert.Equal("The opted-in Parsimony measure P-statement-unused reports a wrong reading.", reason);
    }

    [Fact]
    public void AnIdAStoredGateFrozeThatCanNoLongerBlockHoldsNothing()
    {
        Assert.Null(DeclaredTrialGateEvaluation.BlockOnReason(["P-variant-same-shape"], parsimony: null));
        Assert.Equal("The opted-in Parsimony measure R-word-negative-accepted was not measured.",
            DeclaredTrialGateEvaluation.BlockOnReason(["P-variant-same-shape", "R-word-negative-accepted"], parsimony: null));
    }

    [Fact]
    public void ChecksThatNeitherSideCouldRunAreCountedInOneWarning()
    {
        var compared = TrialParsimonyRun.Compare(Summary(ParsimonyMeasureStatus.NotAvailable, null),
            Summary(ParsimonyMeasureStatus.NotAvailable, null));

        Assert.Equal("Parsimony: 1 of 1 checks could not be compared.", Assert.Single(compared.Warnings));
    }

    [Fact]
    public async Task ASavedSideThatFailsEndsTheRunWithoutParsingTheCandidate()
    {
        var folder = Directory.CreateDirectory(Path.Combine(TestTempDirectory.RunRoot, Guid.NewGuid().ToString("N")));
        var project = Path.Combine(folder.FullName, "p.fwdata");
        File.WriteAllText(project, "<languageproject />");
        var rulings = new HumanJudgmentLineageProjection("p", "available", "", "s", "d", [], [], []);
        var invoker = new TimingOutInvoker();

        var result = await new TrialParsimonyRun(invoker, Path.Combine(folder.FullName, "pangloss")).RunAsync("job/1",
            new TrialParsimonySides(project, new BaselineToken("p", "sha256:" + new string('a', 64), "1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                rulings, project, rulings), 0, CancellationToken.None);

        Assert.Equal("too slow", result.Comparison.NotAvailableReason);
        Assert.Equal(1, invoker.Calls);
    }

    [Fact]
    public async Task ASavedSideLeftWaitingByBusySlotsSaysTheParserWasBusy()
    {
        var folder = Directory.CreateDirectory(Path.Combine(TestTempDirectory.RunRoot, Guid.NewGuid().ToString("N")));
        var project = Path.Combine(folder.FullName, "p.fwdata");
        File.WriteAllText(project, "<languageproject />");
        var rulings = new HumanJudgmentLineageProjection("p", "available", "", "s", "d", [], [], []);
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Unavailable("The slots stayed busy.") { SlotsBusy = true },
        };

        var result = await new TrialParsimonyRun(invoker, Path.Combine(folder.FullName, "pangloss")).RunAsync("job/1",
            new TrialParsimonySides(project, new BaselineToken("p", "sha256:" + new string('a', 64), "1", "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64)),
                rulings, project, rulings), 0, CancellationToken.None);

        Assert.Equal("parser busy: The slots stayed busy.", result.Comparison.NotAvailableReason);
    }

    private sealed class TimingOutInvoker : IPanGlossInvoker
    {
        public int Calls { get; private set; }

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            Calls++;
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.TimedOut(TimeSpan.FromMinutes(1), "too slow"));
        }
    }

    [Fact]
    public void ACheckThatDidNotRunIsNeitherZeroNorUnchanged()
    {
        var compared = TrialParsimonyRun.Compare(Summary(ParsimonyMeasureStatus.Computed, 1, "a"),
            Summary(ParsimonyMeasureStatus.NotAvailable, null));

        var check = Assert.Single(compared.Checks);
        Assert.Null(check.After);
        Assert.Equal("parsimony-detector-incomplete", check.Limitation);
        Assert.Empty(check.Removed);
        Assert.Contains("could not be compared", Assert.Single(compared.Warnings), StringComparison.Ordinal);
    }
}
