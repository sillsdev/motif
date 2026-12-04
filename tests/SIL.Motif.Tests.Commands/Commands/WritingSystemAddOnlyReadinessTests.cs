using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class WritingSystemAddOnlyReadinessTests
{
    private static OperationEnvelope Operation(string kind, string tag) => new(CanonicalId.Mint(), kind,
        target: CanonicalId.FromGuid(Guid.NewGuid()), after: JsonSerializer.SerializeToElement(new { ws = tag }));

    private static Proposal Of(params OperationEnvelope[] operations) =>
        new(new Dictionary<string, string> { ["writingSystems"] = "1.0" }, CanonicalId.Mint(), [], operations);

    private static ExpectedEffect Effect() => new(CanonicalId.FromGuid(Guid.NewGuid()),
        SnapshotFields.LangProjectWritingSystemVernacular, new Dictionary<string, string>(),
        new Dictionary<string, string> { ["ta-Latn"] = "" });

    [Fact]
    public void ADraftThatOnlyAddsAWritingSystemNeedsNoCorrectnessAssessment()
    {
        var proposal = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"));

        Assert.Equal(WritingSystemAddOnlyReadiness.ExemptionReason,
            WritingSystemAddOnlyReadiness.ExemptionFor(proposal, [Effect()]));
    }

    [Fact]
    public void ADraftThatAlsoMakesTheWritingSystemTheDefaultStillNeedsOne()
    {
        var proposal = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"),
            Operation(LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular, "ta-Latn"));

        Assert.Null(WritingSystemAddOnlyReadiness.ExemptionFor(proposal, [Effect(), Effect()]));
    }

    [Fact]
    public void TheTrialGateExemptsAnAddOnlyDraftSoApplyAsksForNoTrial()
    {
        var add = Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn");
        var setDefault = Operation(LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular, "ta-Latn");
        var project = (SIL.Motif.Contract.Projects.ProjectLocator)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(SIL.Motif.Contract.Projects.ProjectLocator));

        Assert.True(AutonomousTrialGate.ExemptOperations(project, [add]));
        Assert.True(WritingSystemAddOnlyReadiness.OnlyAddsWritingSystems([add, add]));
        Assert.False(WritingSystemAddOnlyReadiness.OnlyAddsWritingSystems([add, setDefault]));
        Assert.False(WritingSystemAddOnlyReadiness.OnlyAddsWritingSystems([]));
    }

    [Fact]
    public void ADraftWithNoOperationsOrNoShownEffectIsNotExempt()
    {
        var add = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"));

        Assert.Null(WritingSystemAddOnlyReadiness.ExemptionFor(Of(), [Effect()]));
        Assert.Null(WritingSystemAddOnlyReadiness.ExemptionFor(add, []));
    }
}
