using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Parsimony;

public sealed class ParsimonySummaryLimitTests : IDisposable
{
    private readonly string _root = Path.Combine(TestTempDirectory.RunRoot, "ParsimonyLimit", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task OnlyAnAutomaticRunSkipsAVeryLargeGrammar()
    {
        Directory.CreateDirectory(_root);
        var project = Path.Combine(_root, "large.fwdata");
        File.WriteAllText(project, "<languageproject>" + string.Concat(Enumerable.Repeat(
            "<rt class=\"LexEntry\" />", ParsimonySummaryRunner.AutomaticEntryLimit + 1)) + "</languageproject>");
        var parser = new RefusingInvoker();

        var automatic = await ParsimonySummaryRunner.RunAsync(parser, Request(project) with { Automatic = true });
        Assert.StartsWith("not checked", automatic.Summary!.NotCheckedReason);
        Assert.Empty(automatic.Summary.Checks);
        Assert.Equal(0, parser.Calls);

        var requested = await ParsimonySummaryRunner.RunAsync(parser, Request(project));
        Assert.NotNull(requested.Failure);
        Assert.Equal(1, parser.Calls);
    }

    [Theory]
    [InlineData(10, 1, 500L, 10)]
    [InlineData(10, 1, 5000L, 50)]
    [InlineData(5, 20, 58L, 11)]
    [InlineData(5, 20, null, 5)]
    public void ALimitWithAPercentageAllowsTheLargerOfTheTwo(int count, int percent, long? checkedItems, long allowed) =>
        Assert.Equal(allowed, new ParsimonyWarningLimit(count, percent).For(checkedItems));

    private static ParsimonySummaryRequest Request(string project) => new(project,
        new BaselineToken("sample", "sha256:" + new string('a', 64), "1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64)),
        new HumanJudgmentLineageProjection("project", "Available", "available", "sha256:" + new string('a', 64),
            "sha256:" + new string('a', 64), [], [], []));

    private sealed class RefusingInvoker : IPanGlossInvoker
    {
        public int Calls { get; private set; }

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null)
        {
            Calls++;
            return Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Unavailable("no parser"));
        }
    }
}
