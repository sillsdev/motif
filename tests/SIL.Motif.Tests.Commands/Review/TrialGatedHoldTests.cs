using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialGatedHoldTests
{
    private static readonly TrialGate Green = new(TrialGateState.Green, null, 0, [], [], []) { Holds = [] };

    [Fact]
    public void DroppedGrammarIsATypedHoldOnAGreenGate()
    {
        var finding = new DroppedGrammarFinding("grammar.environment.invalid",
            [new DroppedGrammarObject("env-id", "PhEnvironment", "after a vowel", null)], "dropped");

        var gated = TrialReviewReads.Gated(Green, new DroppedGrammar([finding], 2) { OmittedFindings = 3 })!;

        var hold = Assert.Single(gated.Holds!);
        Assert.Equal((TrialGateState.DroppedGrammar, TrialHoldKind.DroppedGrammar, 4L), (gated.State, hold.Kind, hold.Count));
        Assert.Empty(hold.Words);
        Assert.Null(hold.Waiver);
    }

    [Fact]
    public void UncheckedGrammarIsATypedHoldOnAGreenGate()
    {
        var gated = TrialReviewReads.Gated(Green, DroppedGrammar.NotChecked("no parser"))!;

        var hold = Assert.Single(gated.Holds!);
        Assert.Equal((TrialGateState.Unmeasured, TrialHoldKind.UncheckedGrammar, 1L), (gated.State, hold.Kind, hold.Count));
    }
}
