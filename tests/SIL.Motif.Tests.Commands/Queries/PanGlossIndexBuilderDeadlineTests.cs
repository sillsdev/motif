using SIL.Motif.Commands.Queries;
using System.Runtime.Versioning;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A hung <c>pangloss import</c> is stopped at the one-hour hang stop, and a <c>batch</c> that goes silent for its stall window, on a test lane; a slow batch is never stopped for its length.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class PanGlossIndexBuilderDeadlineTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("index-deadline-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private string HangingParser(string marker)
    {
        var exe = Path.Combine(_folder, "fake-pangloss.sh");
        File.WriteAllText(exe, "#!/bin/sh\n" +
            "if [ \"$1\" = --describe ]; then printf '%s' '{\"commands\":[{\"name\":\"batch\",\"flags\":[{\"name\":\"--morph-spans\"}]}]}'; exit 0; fi\n" +
            // Renamed into place whole: the child's pid, then its word list's folder.
            $"printf '%s\\n%s\\n' $$ \"$(dirname -- \"$3\")\" > '{marker}.tmp'\nmv '{marker}.tmp' '{marker}'\nexec sleep 600\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    private (PanGlossIndexBuilder Builder, string Grammar, string Marker) Fixture()
    {
        var marker = Path.Combine(_folder, "batch-up");
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "{}");
        return (new PanGlossIndexBuilder(HangingParser(marker), new ParseLimitsUsed(ParserWorkLimit.Default, 1_000, "test")), grammar, marker);
    }

    [RequiresNonWindowsFact]
    public async Task ASilentBatchIsStoppedAfterTheStallWindowAndTheDetailNamesTheSilence()
    {
        var (builder, grammar, marker) = Fixture();
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);

        var build = Task.Run(() => builder.Build(grammar, ["a", "b", "c"], null, CancellationToken.None));
        await Wait.UntilAsync(() => File.Exists(marker), "the batch child started");
        await Wait.UntilAsync(() => lane.Clock.PendingTimers > 0, "the silence watch was armed");
        // Exactly the window: a longer advance would also expire the kill's confirmation budget on the same clock.
        lane.Advance(ParseRunLimits.BatchStallWindow(1_000));

        var failure = await Assert.ThrowsAsync<RealizesIndexException>(() => build);
        Assert.Contains("pangloss batch produced no output for 600 s after 0 of 3 words", failure.Message);
        var child = int.Parse(File.ReadAllLines(marker)[0], System.Globalization.CultureInfo.InvariantCulture);
        await Wait.UntilAsync(() => !Directory.Exists($"/proc/{child}"), "the stalled child is gone");
    }

    [RequiresNonWindowsFact]
    public async Task ASlowButSteadyBatchIsNotStoppedPastTheOldFixedHour()
    {
        var (builder, grammar, marker) = Fixture();
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var cancel = new CancellationTokenSource();

        var build = Task.Run(() => builder.Build(grammar, ["a", "b", "c"], null, cancel.Token));
        await Wait.UntilAsync(() => File.Exists(marker), "the batch child started");
        await Wait.UntilAsync(() => lane.Clock.PendingTimers > 0, "the silence watch was armed");
        var folder = File.ReadAllLines(marker)[1];
        // A row every five minutes for 70 stepped minutes, then only the analyses file grows, as after the last word.
        for (var minutes = 0; minutes < 70; minutes += 5)
        {
            File.AppendAllText(Path.Combine(folder, "out.tsv"), $"{minutes}\tx\tSTARTED\n");
            lane.Advance(TimeSpan.FromMinutes(5));
        }
        for (var step = 0; step < 4; step++)
        {
            File.AppendAllText(Path.Combine(folder, "analyses.jsonl"), "{}\n");
            lane.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.False(build.IsCompleted, "a steady batch is not stopped");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);
    }

    [RequiresNonWindowsFact]
    public async Task TimeBeforeTheBatchStartsDoesNotCountAsSilence()
    {
        var (builder, grammar, marker) = Fixture();
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var cancel = new CancellationTokenSource();
        // An hour of admission wait passes on the clock before the batch is even asked to start.
        lane.Advance(TimeSpan.FromHours(1));

        var build = Task.Run(() => builder.Build(grammar, ["a"], null, cancel.Token));
        await Wait.UntilAsync(() => File.Exists(marker), "the batch child started");
        await Wait.UntilAsync(() => lane.Clock.PendingTimers > 0, "the silence watch was armed");
        lane.Advance(TimeSpan.FromMinutes(9));
        Assert.False(build.IsCompleted, "the silence clock began when the child started");
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);
    }

    [RequiresNonWindowsFact]
    public async Task AHungImportIsStoppedAtTheHangStopAndRefusedAsTimedOut()
    {
        var marker = Path.Combine(_folder, "import-up");
        var project = Path.Combine(_folder, "p.fwdata");
        File.WriteAllText(project, "x");
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var builder = new PanGlossIndexBuilder(HangingParser(marker), new ParseLimitsUsed(ParserWorkLimit.Default, 1_000, "test"));

        var prepare = Task.Run(() => builder.Prepare(project, CancellationToken.None));
        await Wait.UntilAsync(() => File.Exists(marker), "the import child started");
        // One advance only: a second would also expire the kill's confirmation budget on the same clock.
        await Wait.UntilAsync(() => lane.ArmedTimers > 0, "the import deadline was armed");
        lane.Advance(ParseRunLimits.SecondPassFallbackNet);

        var failure = await Assert.ThrowsAsync<RealizesIndexException>(() => prepare);
        Assert.Contains("pangloss import did not finish within 3600 s", failure.Message);
    }
}
