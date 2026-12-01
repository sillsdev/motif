using SIL.Motif.Commands.Records;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A hook one test leaves set on <see cref="RecordImportCommand.BeforeStage"/> must not run in another test's import (#744).</summary>
public sealed class RecordImportBeforeStageIsolationTests
{
    [Fact]
    public async Task ABeforeStageHookSetInOneExecutionContextIsNotSeenFromAnother()
    {
        await Task.Run(() => RecordImportCommand.BeforeStage = () => throw new InvalidOperationException("leaked hook"));

        Assert.Null(RecordImportCommand.BeforeStage);
    }
}
