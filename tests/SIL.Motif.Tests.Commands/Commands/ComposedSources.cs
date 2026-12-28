using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Edits the Sources list the way <c>compose</c> does: in a named Draft, then finalize, Dry Run and apply.</summary>
internal static class ComposedSources
{
    public static void Apply(string path, string runnerRoot, params (string Verb, object Intent)[] steps)
    {
        var version = MotifProductVersion.CurrentText;
        var finalized = Finalize(path, steps).Finalized;
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;

        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(runnerRoot));
        try
        {
            var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, version, proposalId, NoBackground: true));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
            runner.Start(path);
            var waited = JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, version, proposalId, dryRun.Value!.JobId,
                TimeSpan.FromMinutes(2)), wakeRunner: () => runner.Start(path));
            Assert.True(waited.Succeeded, waited.Refusal?.Message);
            var applied = ProposalCommands.Apply(new ApplyRequest(path, version, proposalId, TestActors.Person));
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            var drained = runner.WhenIdleAsync();
            Wait.Until(() => drained.IsCompleted, "The composed Source edit's runner finishes its queued work");
            drained.GetAwaiter().GetResult();
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), runnerRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    /// <summary>
    /// Composes each step into one new named Draft, one call per step, and asks to finalize it. Returns that outcome and
    /// each call's advisories in step order.
    /// </summary>
    public static (CommandOutcome<ProposalFinalizedResponse> Finalized, IReadOnlyList<IReadOnlyList<ComposeAdvisory>> Advisories)
        Finalize(string path, params (string Verb, object Intent)[] steps)
    {
        var version = MotifProductVersion.CurrentText;
        var draft = "sources-" + Guid.NewGuid().ToString("N")[..8];
        Assert.True(ProposalCommands.New(new(path, version, draft, "Sources"), TestActors.Person).Succeeded);
        var advisories = new List<IReadOnlyList<ComposeAdvisory>>();
        foreach (var step in steps)
        {
            var composed = Compose(path, draft, [step]);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
            advisories.Add(composed.Value!.Advisories ?? []);
        }
        Assert.True(DraftRationale.Write(path, version, draft, "Edit the Sources list.").Succeeded);
        return (DraftRationale.Finalize(new FinalizeRequest(path, version, draft)), advisories);
    }

    /// <summary>The refusal code of composing one step into a new named Draft.</summary>
    public static string? Refusal(string path, string verb, object intent)
    {
        var draft = "refused-" + Guid.NewGuid().ToString("N")[..8];
        Assert.True(ProposalCommands.New(new(path, MotifProductVersion.CurrentText, draft, "Refused"), TestActors.Person).Succeeded);
        return Compose(path, draft, [(verb, intent)]).Refusal?.Code;
    }

    private static CommandOutcome<ComposedBatchResponse> Compose(
        string path, string draft, (string Verb, object Intent)[] steps) =>
        ProposalCommands.Compose(new ComposeRequest(path, MotifProductVersion.CurrentText, draft,
            steps.Select(step => new ComposeStepRequest(step.Verb, JsonSerializer.SerializeToElement(step.Intent))).ToArray()),
            TestActors.Person);
}
