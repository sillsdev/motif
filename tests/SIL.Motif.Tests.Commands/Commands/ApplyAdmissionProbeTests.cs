using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins what Apply admission and Review readiness each say about the same Proposal.</summary>
public sealed class ApplyAdmissionProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "apply-admission-probe-" + Guid.NewGuid().ToString("N"));

    // Review asks the same rules, so an agent is not told ready and then refused.
    [Fact]
    public void ReviewReadinessCarriesAnAgentsRefusalOfAPersonsApproval()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var saved = fixture.SaveProposal();
        var record = new ProposalRepository(fixture.Database).Get(saved.Id);
        var approval = new OperationEnvelope(CanonicalId.Mint(), ScriptureApprovalOperationKinds.Approve,
            target: CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { }));
        var content = new Proposal(new Dictionary<string, string>(), saved.Id, null, [approval]);
        var manifest = new ManifestDocument { ProposalId = saved.Id.Value };

        using var agent = TestActors.EnterAutonomousCli();
        var decision = ApplyAuthorization.Evaluate(fixture.Database, fixture.Project, record, content, manifest, TestActors.Agent, null, null,
            ApplyAdmissionPhase.Readiness);

        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, decision.PendingRefusal?.Code);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson,
            ApplyAdmission.Check(new ApplyAdmissionContext(fixture.Database, fixture.Project, saved.Id,
                () => content.Operations, TestActors.Agent), ApplyAdmissionPhase.Readiness)!.Code);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
