using SIL.Motif.Host.LcmUtils;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class ProjectStartupGateTests : IDisposable
{
    private static readonly TimeSpan ShortBudget = TimeSpan.FromMilliseconds(150);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "motif-startup-gate-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public ProjectStartupGateTests()
    {
        Directory.CreateDirectory(_folder);
        _project = Path.Combine(_folder, "Gate.fwdata");
        File.WriteAllText(_project, "gate input");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ASecondEnterOnTheSameProjectIsRefusedWhenTheWaitBudgetRunsOut()
    {
        using var holder = ProjectStartupGate.Enter(_project)!;

        var started = DateTime.UtcNow;
        var refused = Assert.Throws<ProjectStartupBusyException>(() => ProjectStartupGate.Enter(_project, waitBudget: ShortBudget));

        Assert.True(DateTime.UtcNow - started >= ShortBudget - TimeSpan.FromMilliseconds(50), "The refusal came before the budget ran out");
        Assert.Equal("project.startup-busy", refused.ToRefusal().Code);
    }

    [Fact]
    public void ANoWaitEnterIsRefusedAtOnce()
    {
        using var holder = ProjectStartupGate.Enter(_project)!;

        Assert.Throws<ProjectStartupBusyException>(() => ProjectStartupGate.Enter(_project, waitForAvailability: false));
    }

    [Theory]
    [InlineData(false, "Another Motif project opener")]
    [InlineData(true, "The Source index worker")]
    public void TheRefusalNamesWhatHoldsTheGate(bool holderIndexes, string expectedKind)
    {
        using var holder = ProjectStartupGate.Enter(_project, sourceIndex: holderIndexes)!;

        var refused = Assert.Throws<ProjectStartupBusyException>(() => ProjectStartupGate.Enter(_project, waitBudget: ShortBudget));

        Assert.Equal(expectedKind, refused.ToRefusal().Facts["holderKind"]);
    }

    [Fact]
    public void CancellationEndsTheWaitBeforeTheBudget()
    {
        using var holder = ProjectStartupGate.Enter(_project)!;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ProjectStartupGate.Enter(_project, cancel.Token, waitBudget: TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void TheGateCanBeTakenAgainAfterItIsReleased()
    {
        ProjectStartupGate.Enter(_project)!.Dispose();

        using var again = ProjectStartupGate.Enter(_project, waitForAvailability: false);

        Assert.NotNull(again);
    }
}
