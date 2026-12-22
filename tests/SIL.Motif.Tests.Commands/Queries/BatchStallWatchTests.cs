using SIL.Motif.Commands.Queries;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>What one look of <see cref="BatchStallWatch"/> at a batch's files decides, on a stepped clock.</summary>
public sealed class BatchStallWatchTests : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly string _folder = Directory.CreateTempSubdirectory("stall-watch-").FullName;
    private readonly SteppedClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly CancellationTokenSource _stop = new();

    public void Dispose()
    {
        _stop.Dispose();
        _clock.Dispose();
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private string Rows => Path.Combine(_folder, "out.tsv");

    private BatchStallWatch Watch(params string[] words) =>
        new(_clock, Window, Rows, Path.Combine(_folder, "analyses.jsonl"), words, _stop);

    private bool CheckAfter(BatchStallWatch watch, TimeSpan passed)
    {
        _clock.Advance(passed);
        return watch.Check();
    }

    [Fact]
    public void SilenceForTheWholeWindowStopsTheBatchAndCountsTheFinishedWords()
    {
        var watch = Watch("a", "b");
        File.WriteAllText(Rows, "0\ta\t1\tOK\t-\n");
        Assert.True(watch.Check());
        Assert.True(CheckAfter(watch, Window - TimeSpan.FromSeconds(1)));
        Assert.Null(watch.Stalled);

        Assert.False(CheckAfter(watch, TimeSpan.FromSeconds(1)));

        Assert.Equal((Window, 1), watch.Stalled);
        Assert.True(_stop.IsCancellationRequested);
    }

    [Theory]
    [InlineData("out.tsv")]
    [InlineData("analyses.jsonl")]
    public void GrowthOfEitherFileStartsTheSilenceAgain(string file)
    {
        var watch = Watch("a");
        Assert.True(watch.Check());
        for (var step = 0; step < 3; step++)
        {
            File.AppendAllText(Path.Combine(_folder, file), "more\n");
            Assert.True(CheckAfter(watch, Window));
        }

        Assert.Null(watch.Stalled);
        Assert.False(_stop.IsCancellationRequested);
    }

    [Fact]
    public void TheFirstLookStartsTheSilenceHoweverLateItIs()
    {
        var watch = Watch("a");

        Assert.True(CheckAfter(watch, TimeSpan.FromHours(1)));

        Assert.Null(watch.Stalled);
    }
}
