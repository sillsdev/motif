using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.HandAnalysis;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class SharedSpellingTests
{
    [Fact]
    public void AnApprovedReadingLostInOneWritingSystemIsLostThoughAnotherKeepsIt()
    {
        var approved = TrialReadingDeltaTests.Sig(1);
        var forms = SharedSpelling.Join([.. Delta([approved]), .. Delta([])]);

        var form = Assert.Single(forms);
        Assert.Equal(1, Assert.Single(form.Retired).Count);
        var alerts = ReadingAlertTable.Evaluate(forms, 1,
            _ => WordOpinions.None with { HumanApproved = [approved] }, _ => false);
        Assert.Equal(ReadingAlertKinds.ApprovedLost, Assert.Single(alerts.Alerts.Rows).Kind);

        IReadOnlyList<ReadingDeltaForm> Delta(SIL.Motif.Contract.HandAnalysis.ReadingSignature[] after) =>
            ReadingDeltaBuilder.Compute([new ReadingDeltaInput("subject", "case", false,
                [new(approved.Id, approved)], [.. after.Select(signature => new ReadingCopy(signature.Id, signature))])]);
    }
}
