using Xunit;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Tests.Commands.Store;

public sealed class DroppedJobsNoticeTests
{
    [Fact]
    public void DroppedJobsAreNotCalledRecomputedAndNameTheTrialCommand()
    {
        var notice = new StoreUpgradeNotice("store.db", 88, 89, "backup", null, new Dictionary<string, long> { ["Jobs"] = 3 });

        var result = Assert.Single(notice.Rebuild);
        Assert.Equal(3L, result.Rows);
        Assert.Equal("motif trial --project <fwdata> <proposalId>", result.Command);
        Assert.Contains("stay in the backup only", result.What, StringComparison.Ordinal);
        Assert.Contains("Trial must be rerun", result.What, StringComparison.Ordinal);
        Assert.Contains("Jobs (3)", notice.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Motif recomputes it", notice.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("other recomputed results", notice.Message, StringComparison.Ordinal);
        Assert.Contains("run `motif trial --project <fwdata> <proposalId>`", notice.Message, StringComparison.Ordinal);
    }
}
