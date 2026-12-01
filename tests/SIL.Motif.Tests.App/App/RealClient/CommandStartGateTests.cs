using SIL.Motif.App.Services;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.App.Walkthrough;
using Xunit;

namespace SIL.Motif.Tests.App.RealClient;

[Collection(LcmCacheTestCollection.Name)]
[Trait("MotifTestLevel", "Integration")]
public sealed class CommandStartGateTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task CancellingAnAssessmentAtTheStartGateReturnsItsTypedRefusal()
    {
        using var project = new WalkthroughProject(pristine);
        var gate = new HoldingStartGate(holdAssess: true);
        var client = new CommandClient(new CommandClientOptions(project.ManagedRoot, null,
            new NoRunnerLauncher(new JobRunnerLaunchOptions(project.ManagedRoot, null)), gate));
        using var cancellation = new CancellationTokenSource();
        var request = new AssessRequest(project.FwDataPath,
            new SelectionRequest(false, [], ["motifa"], false, null));

        var running = client.AssessAsync(request, new Progress<AssessmentProgress>(), cancellation.Token);
        Assert.Equal(1, gate.Waiting);
        cancellation.Cancel();
        var outcome = await running.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(outcome.Succeeded);
        Assert.Equal(FailureReason.Cancelled, outcome.Refusal!.Reason);
        Assert.Equal("assessment.cancelled", outcome.Refusal.Code);
        Assert.Equal(1, gate.Waiting);
    }
}
