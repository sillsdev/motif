using System.Diagnostics;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A cancel whose waiter deadline is already spent still ends Cancelled and keeps the rows the parser wrote.</summary>
public sealed class CancelledBatchPartialResultsTests
{
    [Fact]
    public async Task ACancelledBatchWithASpentBudgetEndsCancelledAndKeepsItsPartialRows()
    {
        using var job = new WritingJob();
        var scope = new PanGlossCleanupScope();
        scope.SetDeadline(Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        using var cleanup = PanGlossCleanupScope.Use(scope);
        IReadOnlyList<ParseWordEvidence>? kept = null;
        var batch = new PanGlossRequest.Batch("project.fwdata", ["first", "second"], null) { OnPartial = rows => kept = rows };
        using var cancel = new CancellationTokenSource();

        var run = PanGlossInvoker.LaunchAsync("fake-pangloss", batch, job, TimeSpan.FromHours(1), cancel.Token,
            onStarted: _ => cancel.Cancel());
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.IsType<PanGlossOutcome.Cancelled>(outcome);
        Assert.False(scope.Unconfirmed);
        Assert.Equal("first", Assert.Single(kept!).Word);
    }

    // Writes one finished row, and the process is gone only after the kill.
    private sealed class WritingJob() : PanGlossContainmentJob(new(null, null, false, "", "", "", []))
    {
        private readonly Child _child = new();

        public override PanGlossChildProcess Start(ProcessStartInfo startInfo)
        {
            var scratch = Path.GetDirectoryName(startInfo.ArgumentList.First(argument => argument.EndsWith("words.txt")))!;
            var row = new ParseWordEvidence("pangloss.parse-analysis", 0, "first", 1, false, false, false, [], []);
            File.WriteAllText(Path.Combine(scratch, "analyses.jsonl"),
                System.Text.Json.JsonSerializer.Serialize(row, ParseMorphEvidence.JsonOptions) + "\n");
            return new PanGlossChildProcess(_child);
        }

        public override void Terminate(PanGlossChildProcess process) => _child.Exit();
        public override void Dispose() { }
    }

    private sealed class Child : IPanGlossChildProcess
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Exit() => Task.Run(_exit.SetResult);
        public int Id => 4248;
        public int ExitCode => 0;
        public bool HasExited => _exit.Task.IsCompleted;
        public PanGlossMemoryKill? MemoryKill => null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);
        public Task<string> ReadStandardOutputAsync() => Task.FromResult("");
        public Task<string> ReadStandardErrorAsync() => Task.FromResult("");
        public void KillProcessTree() { }
        public void Dispose() { }
    }
}
