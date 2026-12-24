using SIL.Motif.Host.Baselines;
using SIL.Motif.Host;
using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;
using Xunit;

namespace SIL.Motif.Tests.Host;

public sealed class HeldProjectRetryTests
{
    private const string Path = "/tmp/never-opened/Proj/Proj.fwdata";

    private static LcmInitializationException Violation() => new(
        "The process cannot access the file 'Proj.fwdata' because it is being used by another process.");

    [Fact]
    public void AFileMotifGaveASecondNameIsRefusedAsHeldByMotif()
    {
        var folder = MachineScope.Scratch("SIL.Motif.HeldProjectRetryTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = System.IO.Path.Combine(folder, "a.fwdata");
            File.WriteAllText(file, "x");
            BaselineScratchFactory.Link(file, System.IO.Path.Combine(folder, "b.fwdata"));

            var refusal = Assert.Throws<ProjectStartupBusyException>(() => FwDataProjectLoader.RetryWhileHeld<string>(
                file, () => throw new IOException("held", unchecked((int)0x80070020)), _ => { }, attempts: 2));

            Assert.Contains("Another Motif task", refusal.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ASharingViolationThatClearsBeforeTheProbeIsRetriedAndThenOpens()
    {
        var attempts = 0;
        var sleeps = 0;
        var opened = FwDataProjectLoader.RetryWhileHeld(Path, () =>
        {
            if (++attempts < 3) throw Violation();
            return "cache";
        }, _ => sleeps++);

        Assert.Equal("cache", opened);
        Assert.Equal(3, attempts);
        Assert.Equal(2, sleeps);
    }

    [Fact]
    public void ASharingViolationThatLastsIsTheInUseRefusalNeverAnUnreadableProject()
    {
        var attempts = 0;
        var slept = 0;

        Assert.Throws<ProjectFileHeldException>(() => FwDataProjectLoader.RetryWhileHeld<string>(
            Path, () => { attempts++; throw Violation(); }, ms => slept += ms));

        Assert.InRange(attempts, 5, 10);
        Assert.True(slept <= 1000, $"waited {slept} ms");
    }

    [Fact]
    public void AnUnrelatedInitializationFailureIsNotRetried()
    {
        var attempts = 0;

        Assert.Throws<LcmInitializationException>(() => FwDataProjectLoader.RetryWhileHeld<string>(
            Path, () => { attempts++; throw new LcmInitializationException("The file is damaged."); }, _ => { }));

        Assert.Equal(1, attempts);
    }
}
