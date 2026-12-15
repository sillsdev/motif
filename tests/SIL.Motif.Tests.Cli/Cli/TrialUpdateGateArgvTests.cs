using SIL.Motif.Host;
using System.Diagnostics;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Installation;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>Tests that hold the machine's update gate; they run alone so no sibling test sees it held.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UpdateGateCollection
{
    public const string Name = "Update gate";
}

[Collection(UpdateGateCollection.Name)]
public sealed class TrialUpdateGateArgvTests
{
    [Fact]
    public async Task ATrialRefusedDuringAnUpdateExitsThreeAndKeepsItsCode()
    {
        var gateNamespace = Guid.NewGuid().ToString("N");
        // The gate's lock file lives in the machine scope, so the CLI child must run in the same one.
        using var scope = AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = gateNamespace });
        using var update = MotifUpdateGate.TryAcquireForUpdate();
        Assert.NotNull(update);

        var start = new ProcessStartInfo(BuildOutput.Cli)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "trial", "--project", "missing.fwdata", "proposal/one", "--json" })
            start.ArgumentList.Add(argument);
        start.Environment[MotifSettings.MachineScope] = gateNamespace;
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, error, process.WaitForExitAsync()).WaitAsync(Wait.Scaled(TimeSpan.FromMinutes(30)));

        Assert.True(process.ExitCode == 3, "exit " + process.ExitCode + ": " + await error + await output);
        Assert.Equal(RefusalCodes.TrialUpdateInProgress,
            ProjectionJson.Deserialize<FailureEnvelope>(await error)!.Code);
    }
}
