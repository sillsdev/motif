using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The text report names a dropped-grammar check that did not run, whatever else failed.</summary>
public sealed class TrialReviewDroppedGrammarTextTests
{
    [Fact]
    public void ATrialThatLostAWordStillSaysTheDroppedGrammarCheckDidNotRun()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = "";
        var key = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            const string job = "job/unchecked";
            proposal = ProposalCompareExports.AddTrial(database, located,
                [new ProposalCompareExports.FormSpec("lost", [1], [])], jobId: job);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            ProposalCompareExports.RecordDroppedGrammar(database, job, DroppedGrammar.NotChecked("the parser could not start"));
            return CommandOutcome<string>.Success(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(located));
        }).Value!;
        var read = TrialReviewReads.ReadStoredWhole(fixture.Project, new ReviewReadRequest(key, proposal));
        Assert.True(read.Succeeded, read.Refusal?.Message);

        var text = TrialReviewTextRenderer.Render(read.Value!);

        Assert.Contains("apply.not-ready", text);
        Assert.Contains("the parser could not start", text);
        Assert.Contains("jobs show job/unchecked", text);
        Assert.Contains("run a new Trial", text);
    }
}
