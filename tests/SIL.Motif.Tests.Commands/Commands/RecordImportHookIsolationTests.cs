using SIL.Motif.Commands.Records;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A test's hook on the record import must never fire in another test that runs later on the same thread or beside it.</summary>
public sealed class RecordImportHookIsolationTests
{
    [Fact]
    public async Task AHookOneTestSetsIsNotSeenByAnotherTestRunningBesideIt()
    {
        await Task.Run(() =>
        {
            RecordImportCommand.BeforeStage.Set(() => throw new InvalidOperationException("fired in the wrong test"));
            RecordImportCommand.ScratchProbe.Set(_ => throw new InvalidOperationException("fired in the wrong test"));
            RecordImportCommand.CapsOverride.Set(new(1, 1));
            RecordImportCommand.FileReaderOverride.Set(_ => throw new InvalidOperationException("fired in the wrong test"));
            RecordImportCommand.PendingScanOverride.Set((_, _) => throw new InvalidOperationException("fired in the wrong test"));
        });

        Assert.Null(RecordImportCommand.BeforeStage.Value);
        Assert.Null(RecordImportCommand.ScratchProbe.Value);
        Assert.Null(RecordImportCommand.CapsOverride.Value);
        Assert.Null(RecordImportCommand.FileReaderOverride.Value);
        Assert.Null(RecordImportCommand.PendingScanOverride.Value);
    }

    /// <summary>
    /// sillsdev/motif#800: a test body that sets a hook synchronously writes into its worker thread's own context, and the
    /// next test on that thread, in another class, still saw it and reopened a project already deleted.
    /// </summary>
    [Fact]
    public void AHookSetByOneSynchronousTestIsGoneWhenTheNextTestRunsOnTheSameThread()
    {
        Action? seenByNextTest = null;
        var worker = new Thread(() =>
        {
            using (RecordImportCommand.BeforeStage.Set(() => throw new InvalidOperationException("fired in the wrong test")))
                Assert.NotNull(RecordImportCommand.BeforeStage.Value);
            seenByNextTest = RecordImportCommand.BeforeStage.Value;
        });
        worker.Start();
        worker.Join();

        Assert.Null(seenByNextTest);
    }

    [Fact]
    public void ADisposedScopePutsBackTheHookThatWasInForceBeforeIt()
    {
        var outer = new Action(() => { });
        using (RecordImportCommand.BeforeStage.Set(outer))
        {
            using (RecordImportCommand.BeforeStage.Set(() => { }))
                Assert.NotSame(outer, RecordImportCommand.BeforeStage.Value);

            Assert.Same(outer, RecordImportCommand.BeforeStage.Value);
        }

        Assert.Null(RecordImportCommand.BeforeStage.Value);
    }
}
