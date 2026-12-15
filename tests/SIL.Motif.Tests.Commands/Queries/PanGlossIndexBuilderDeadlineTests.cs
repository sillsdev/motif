using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using System.Runtime.Versioning;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A hung <c>pangloss import</c> or <c>batch</c> is stopped at a deadline derived from its work, stepped on a test lane.</summary>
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
            $"echo up > '{marker}'\nexec sleep 600\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    [Fact]
    public void ABatchDeadlineIsEveryWordsNetAcrossTheThreadsPlusOneNetForStartUp()
    {
        Assert.Equal(TimeSpan.FromSeconds(4), RealizesBatchDeadline(10, 4, 1_000));
        Assert.Equal(TimeSpan.FromSeconds(2), RealizesBatchDeadline(1, 4, 1_000));
        Assert.Null(RealizesBatchDeadline(10, 4, null));
    }

    private static TimeSpan? RealizesBatchDeadline(int words, int threads, int? timeoutMs) => PanGlossIndexBuilder.BatchDeadline(words, threads, timeoutMs);

    [RequiresNonWindowsFact]
    public async Task AHungBatchIsStoppedAtItsDeadlineAndRefusedAsTimedOut()
    {
        var marker = Path.Combine(_folder, "batch-up");
        var grammar = Path.Combine(_folder, "grammar.json");
        File.WriteAllText(grammar, "{}");
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var builder = new PanGlossIndexBuilder(HangingParser(marker), new ParseLimitsUsed(ParserWorkLimit.Default, 1_000, "test"));

        var build = Task.Run(() => builder.Build(grammar, ["a"], null, CancellationToken.None));
        await Wait.UntilAsync(() => File.Exists(marker), "the batch child started");
        await Wait.UntilAsync(() => { lane.Advance(TimeSpan.FromSeconds(2)); return build.IsCompleted; }, "the batch deadline fired");

        var failure = await Assert.ThrowsAsync<RealizesIndexException>(() => build);
        Assert.Contains("pangloss batch did not finish within 2 s", failure.Message);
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
        await Wait.UntilAsync(() => { lane.Advance(ParseRunLimits.SecondPassFallbackNet); return prepare.IsCompleted; }, "the import deadline fired");

        var failure = await Assert.ThrowsAsync<RealizesIndexException>(() => prepare);
        Assert.Contains("pangloss import did not finish within 3600 s", failure.Message);
    }
}
