using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class AssessCommandOverloadTests
{
    private static readonly string MissingProject =
        MachineScope.Scratch("motif-missing-" + Guid.NewGuid().ToString("N"), "absent.fwdata");

    private static readonly string Root =
        MachineScope.UniqueScratch("motif-overload-root-");

    [Fact]
    public void ANullThirdArgumentIsTheProgressCallbackNotAParser() =>
        Assert.False(AssessCommand.Assess(new AssessRequest(MissingProject), Root, null).Succeeded);
}
