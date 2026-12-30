using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class WritingSystemAddOnlyExemptionTests
{
    private static readonly CanonicalId LangProjectId = CanonicalId.FromGuid(Guid.NewGuid());

    private static OperationEnvelope Operation(string kind, string tag) => new(CanonicalId.Mint(), kind,
        target: LangProjectId, after: JsonSerializer.SerializeToElement(new { ws = tag }));

    private static Proposal Of(params OperationEnvelope[] operations) =>
        new(new Dictionary<string, string> { ["writingSystems"] = "1.0" }, CanonicalId.Mint(), [], operations);

    private static ExpectedEffect Effect(int position = 1) => new(LangProjectId,
        SnapshotFields.LangProjectWritingSystemVernacular, new Dictionary<string, string>(),
        new Dictionary<string, string> { ["ta-Latn"] = $"current@{position}" });

    [Fact]
    public void ADraftThatOnlyAddsAWritingSystemNeedsNoCorrectnessAssessment()
    {
        var proposal = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"));

        Assert.Equal(OperationParseImpact.WritingSystemAddExemptionReason,
            OperationParseImpact.ExemptionReasonFor(proposal, [Effect()]));
    }

    [Fact]
    public void ADraftThatAlsoMakesTheWritingSystemTheDefaultStillNeedsOne()
    {
        var proposal = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"),
            Operation(LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular, "ta-Latn"));

        Assert.Null(OperationParseImpact.ExemptionReasonFor(proposal, [Effect(), Effect()]));
    }

    [Fact]
    public void AnAddThatWouldBecomeTheFirstWritingSystemIsNotExempt()
    {
        var proposal = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"));

        Assert.Null(OperationParseImpact.ExemptionReasonFor(proposal, [Effect(0)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(proposal, [Effect(1), Effect(0)]));
    }

    [Fact]
    public void OnlyAddsWritingSystemsNeedsAtLeastOneOperationAndNothingElse()
    {
        var add = Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn");
        var setDefault = Operation(LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular, "ta-Latn");

        Assert.True(OperationParseImpact.NeedsProjectRead([add, add]));
        Assert.False(OperationParseImpact.NeedsProjectRead([add, setDefault]));
        Assert.False(OperationParseImpact.NeedsProjectRead([]));
    }

    [Fact]
    public void ADraftWithNoOperationsOrNoShownEffectIsNotExempt()
    {
        var add = Of(Operation(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, "ta-Latn"));

        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(), [Effect()]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(add, []));
    }
}
