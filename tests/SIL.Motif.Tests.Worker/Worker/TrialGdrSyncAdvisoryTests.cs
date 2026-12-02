using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class TrialGdrSyncAdvisoryTests
{
    private static GdrCheckResponse Check() => new(true, true, [], [], new GdrSyncCounts(0, 0, 0, 0, 0, []));

    [Fact]
    public void ACheckThatThrowsIsLoggedAndLeavesNoResult()
    {
        var original = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            Assert.Null(TrialJobHandler.GdrSyncAdvisory("job-1", () => throw new InvalidOperationException("boom")));
        }
        finally { Console.SetError(original); }
        Assert.Contains("Trial 'job-1' could not run the advisory Guide check", captured.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ACheckThatSucceedsIsReturned() => Assert.NotNull(TrialJobHandler.GdrSyncAdvisory("job-1", Check));

    [Fact]
    public void TheTrialReportAddsTheClaimLinesForItsChangedWordsAndLeavesAnUntouchedCheckAlone()
    {
        var ledger = new SIL.Motif.Worker.Jobs.TrialReviewLedger("job-1", default!, [], [], [])
        {
            GdrSync = Check(),
            GdrClaimScopes = [new SIL.Motif.Host.Gdr.GdrClaimScope("pl-s", "GDR-1", "Plural", "s$")],
        };
        var touched = SIL.Motif.Worker.Runtime.Review.TrialReviewPublisher.ClaimsTouched(ledger, ["cats"], "PROP-1");
        Assert.Equal("pl-s", Assert.Single(touched!.ClaimsTouched!).Id);
        Assert.Null(SIL.Motif.Worker.Runtime.Review.TrialReviewPublisher.ClaimsTouched(ledger, ["bat"], "PROP-1")!.ClaimsTouched);
        Assert.Null(SIL.Motif.Worker.Runtime.Review.TrialReviewPublisher.ClaimsTouched(ledger with { GdrSync = null }, ["cats"], "PROP-1"));
    }
}
