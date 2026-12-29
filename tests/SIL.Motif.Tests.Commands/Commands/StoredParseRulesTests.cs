using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

public sealed class StoredParseRulesTests
{
    private static readonly BatchInvocationEvidence Run = new("inv", "s", "sha256:s", "sha256:p",
        "w", "sha256:w", "t", "sha256:t", "e", "sha256:e", 1000, new ParserWorkLimit(200_000), 1);

    private static readonly StoppedWordRetry TimeRetry = new(10_000, 1, 1, 1, 0, "retry", "a", "b", "c", "d", string.Empty);

    private static readonly TrialLimits Limits = new(TimeSpan.FromSeconds(1), new ParserWorkLimit(200_000))
    {
        SecondPass = new TrialLimits(TimeSpan.FromSeconds(10), new ParserWorkLimit(2_000_000)),
    };

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    [InlineData(null, false)]
    public void AfterATimeRetryOnlyAWordSettledInsideTheTimeLimitAnswers(int? elapsedMs, bool serves) =>
        Assert.Equal(serves, StoredParseRules.WordServes(
            Run with { StoppedWordRetry = TimeRetry }, Limits, elapsedMs, 100));

    [Theory]
    [InlineData(200_000L, true)]
    [InlineData(200_001L, false)]
    [InlineData(null, false)]
    public void UnderAnotherSecondPassLimitOnlyAWordTheFirstPassSettledAnswers(long? parserWork, bool serves) =>
        Assert.Equal(serves, StoredParseRules.WordServes(
            Run with { StoppedWordRetry = TimeRetry with { SecondPassWorkLimit = new ParserWorkLimit(3_000_000) } },
            Limits, 10, parserWork));

    [Theory]
    // Over the first time limit and within the first work limit, so only the longer time settled it.
    [InlineData(10, 2_000_000L, true)]
    [InlineData(20, 2_000_000L, true)]
    [InlineData(5, 2_000_000L, false)]
    [InlineData(10, 3_000_000L, false)]
    [InlineData(null, null, false)]
    public void AWordTheSecondPassTimeSettledNeedsItsWholeLimits(int? seconds, long? work, bool serves)
    {
        var limits = Limits with
        {
            SecondPass = work is { } units
                ? new TrialLimits(TimeSpan.FromSeconds(seconds!.Value), new ParserWorkLimit(units)) : null,
        };
        var second = new ParserWorkLimit(2_000_000);
        var ran = Run with { StoppedWordRetry = TimeRetry with { SecondPassWorkLimit = second } };
        var took = Run with
        {
            TakenOver = new TakenOverParses("job", 1) { SecondPassWorkLimit = second, SecondPassTimeLimitMs = 10_000 },
        };

        Assert.Equal(serves, StoredParseRules.WordServes(ran, limits, 5000, 100));
        Assert.Equal(serves, StoredParseRules.WordServes(took, limits, 5000, 100));
    }
}
