using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Parsimony;
using Xunit;

namespace SIL.Motif.Tests.Worker.Worker;

public sealed class ParsimonyStageTimerTests
{
    [Fact]
    public void StagesAddUpPerSideInFirstRunOrderWithATotalLast()
    {
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var timer = new ParsimonyStageTimer(clock);

        timer.Time("facts", "baseline", () => clock.Advance(TimeSpan.FromMilliseconds(30)));
        timer.Time("facts", "candidate", () => clock.Advance(TimeSpan.FromMilliseconds(50)));
        timer.Time("facts", "baseline", () => clock.Advance(TimeSpan.FromMilliseconds(20)));
        var value = timer.Time("evidence", null, () =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(5));
            return 7;
        });

        var snapshot = timer.Snapshot();

        Assert.Equal(7, value);
        Assert.Equal(["facts/baseline=50", "facts/candidate=50", "evidence/=5", "total/=105"],
            snapshot.Select(t => $"{t.Stage}/{t.Side}={t.Milliseconds}"));
    }

    [Fact]
    public async Task AStageThatThrowsStillCountsItsTime()
    {
        var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var timer = new ParsimonyStageTimer(clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() => timer.TimeAsync<int>("import", null, () =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(9));
            throw new InvalidOperationException();
        }));

        Assert.Equal(9, timer.Snapshot()[0].Milliseconds);
    }
}
