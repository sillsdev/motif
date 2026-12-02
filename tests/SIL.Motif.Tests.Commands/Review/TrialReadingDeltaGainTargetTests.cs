using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests
{
    private static string PublishWithGain(string project, string[] targets, params ProposalCompareExports.FormSpec[] forms)
    {
        var id = "";
        var result = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
        {
            id = ProposalCompareExports.AddTrial(database, located, forms, expectedGain: targets);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return id;
    }

    [Fact]
    public void EachDeclaredGainTargetIsGainedNotGainedOrAlreadyParsedByTheGainedClassRule()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = PublishWithGain(fixture.Project, ["won", "stuck", "had", "missing"], Form("won", [], [2]), Form("stuck", [], []),
            Form("had", [5], [5, 6]), Form("other", [], [9]));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.Equal(
            [new GainTarget("had", "already parsed"), new GainTarget("missing", "not gained"), new GainTarget("stuck", "not gained"),
             new GainTarget("won", "gained")],
            delta.GainTargets);
        // The gained class counts the same word the target reports, and an undeclared gain is not a target.
        Assert.Equal(["other", "won"], delta.Classes.Single(item => item.Class == "gained").Rows.Select(row => row.Word).Order());
    }

    [Fact]
    public void ATrialThatDeclaredNoTargetsReportsNoGainTargets()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("won", [], [2]));

        Assert.Null(TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!.GainTargets);
    }
}
