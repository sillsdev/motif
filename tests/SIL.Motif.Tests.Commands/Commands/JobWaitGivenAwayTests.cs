using SIL.Motif.Contract.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The time a job stood aside for another parse, as a terminal wait adds it up.</summary>
public sealed class JobWaitGivenAwayTests
{
    [Fact]
    public void TimeSeenGivenAwayAddsUpAcrossTurns()
    {
        var away = new SIL.Motif.Commands.JobWait.GivenAway();

        foreach (var (stage, second) in new (string?, int)[]
        {
            (null, 0), (JobStageProgress.GaveWay, 10), (JobStageProgress.GaveWay, 70),
            (JobStageProgress.ParsingAgain, 100), (JobStageProgress.GaveWay, 200), (JobStageProgress.GaveWay, 230),
        })
            away.Observe(Job(stage), TimeSpan.FromSeconds(second));

        Assert.Equal(TimeSpan.FromSeconds(120), away.Total);
    }

    private static JobStatusResponse Job(string? stage) =>
        new("job/1", "project", true, "trial", JobStatus.Running, 1, null, false, null, 1)
        {
            StageProgress = stage is null ? null : new JobStageProgress(stage, 1, 1),
        };
}
