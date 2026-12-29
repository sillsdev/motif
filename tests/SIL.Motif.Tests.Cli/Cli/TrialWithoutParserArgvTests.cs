using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>What <c>trial</c> answers on a machine with no parser when the request itself is wrong.</summary>
[Collection(UpdateGateCollection.Name)]
public sealed class TrialWithoutParserArgvTests : IDisposable
{
    private const string AbsentProposal = "agent_AAECAwQFBgcICQoLDA0ODw";

    private readonly UnreadableProposalProject _project = UnreadableProposalProject.Create();
    private readonly string _workerRoot = MachineScope.UniqueScratch("motif-cli-no-parser-");

    public void Dispose()
    {
        _project.Dispose();
        if (Directory.Exists(_workerRoot)) Directory.Delete(_workerRoot, recursive: true);
    }

    [Fact]
    public void AMissingProjectIsNamedFirst() =>
        AssertCode("project.not-found", Path.Combine(_workerRoot, "absent.fwdata"), "proposal/absent");

    [Fact]
    public void AnAbsentProposalIsNamedFirst()
    {
        var envelope = Trial(_project.ProjectPath, AbsentProposal);

        Assert.Equal(FailureReason.NotFound, envelope.Reason);
    }

    [Fact]
    public void AnUnreadableDraftIsNamedFirst() =>
        AssertCode(RefusalCodes.ProposalUnreadable, _project.ProjectPath, _project.ProposalId);

    [Fact]
    public void AnUpdateInProgressIsNamedFirst()
    {
        var gateNamespace = Guid.NewGuid().ToString("N");
        // The command takes the gate in the machine scope this test holds it in.
        using var scope = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.MachineScope] = gateNamespace,
        });
        using var update = MotifUpdateGate.TryAcquireForUpdate();
        Assert.NotNull(update);

        var envelope = Trial(Path.Combine(_workerRoot, "absent.fwdata"), "proposal/one", gateNamespace);

        Assert.Equal(RefusalCodes.TrialUpdateInProgress, envelope.Code);
    }

    private void AssertCode(string code, string project, string proposal) =>
        Assert.Equal(code, Trial(project, proposal).Code);

    private FailureEnvelope Trial(string project, string proposal, string? machineScope = null)
    {
        Directory.CreateDirectory(_workerRoot);
        var start = CliProcess.CreateStartInfo(_workerRoot, FakeParser.MissingPath, true,
            "trial", "--project", project, proposal, "--json");
        if (machineScope is not null) start.Environment[MotifSettings.MachineScope] = machineScope;
        var result = CliInProcess.RunStart(start);
        return ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
    }
}
