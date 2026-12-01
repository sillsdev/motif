using SIL.Motif.Commands.Records;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A test's hook on the record import must never fire in another test running beside it in the same process.</summary>
public sealed class RecordImportHookIsolationTests
{
    [Fact]
    public async Task AHookOneTestSetsIsNotSeenByAnotherTestRunningBesideIt()
    {
        await Task.Run(() =>
        {
            RecordImportCommand.BeforeStage = () => throw new InvalidOperationException("fired in the wrong test");
            RecordImportCommand.ScratchProbe = _ => throw new InvalidOperationException("fired in the wrong test");
            RecordImportCommand.CapsOverride = (1, 1);
            RecordImportCommand.FileReaderOverride = _ => throw new InvalidOperationException("fired in the wrong test");
            RecordImportCommand.PendingScanOverride = (_, _) => throw new InvalidOperationException("fired in the wrong test");
        });

        Assert.Null(RecordImportCommand.BeforeStage);
        Assert.Null(RecordImportCommand.ScratchProbe);
        Assert.Null(RecordImportCommand.CapsOverride);
        Assert.Null(RecordImportCommand.FileReaderOverride);
        Assert.Null(RecordImportCommand.PendingScanOverride);
    }
}
