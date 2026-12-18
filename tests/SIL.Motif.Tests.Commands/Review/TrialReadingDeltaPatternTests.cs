using SIL.Motif.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Review;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>#1456 on the database path: where the patterns come from, and what a Trial does when they cannot be read.</summary>
public sealed partial class TrialReadingDeltaTests
{
    [Fact]
    public void WhenTheBaselinesPatternsCannotBeReadEveryDoubleStaysFlaggedAndTheReportSaysSo()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("doubled", [5], [5, 6]));
        // The Baseline's copy exists but is not a project LCM can open.
        var scratch = Directory.CreateTempSubdirectory("motif-pattern-").FullName;
        var broken = Path.Combine(scratch, "broken.fwdata");
        File.WriteAllText(broken, "not a project");
        Change(fixture.Project, (database, located) =>
        {
            var key = ProjectWorkspaceKey.Compute(located);
            var repository = new SIL.Motif.Worker.Baselines.BaselineRepository(database);
            repository.Record(key, new SIL.Motif.Worker.Baselines.BaselinePublication(scratch, broken,
                    new SIL.Motif.Contract.Baselines.BaselineToken("project", ProposalCompareExports.BaselineDigest('c'), "test", "2026-01-01T00:00:00Z", ProposalCompareExports.BaselineDigest('c'))),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty);
            Assert.Equal(broken, repository.GetCurrent(key)!.FwDataPath);
        });

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            new TrialExpectations([], [], MaxDoubled: 0), TestActors.Person).Value!;

        try { Directory.Delete(scratch, true); } catch (IOException) { }
        Assert.Contains(AmbiguityPatternCover.PatternsUnavailable, delta.Limitations);
        Assert.NotEqual(ReadingExpectationStates.Green, delta.Expectations!.State);
        Assert.True(delta.Expectations.DoubledOverCap);
        Assert.Equal(0, delta.Expectations.DoubledPatterned);
        Assert.Null(delta.Expectations.Patterns);
    }

    [Fact]
    public void ABaselineRecordWhoseCopyIsGoneReportsThePatternsUnavailableAndKeepsEveryDoubleFlagged()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("doubled", [5], [5, 6]));
        var scratch = Directory.CreateTempSubdirectory("motif-pattern-").FullName;
        var gone = Path.Combine(scratch, "gone.fwdata");
        Change(fixture.Project, (database, located) =>
        {
            var key = ProjectWorkspaceKey.Compute(located);
            new SIL.Motif.Worker.Baselines.BaselineRepository(database).Record(key, new SIL.Motif.Worker.Baselines.BaselinePublication(scratch, gone,
                    new SIL.Motif.Contract.Baselines.BaselineToken("project", ProposalCompareExports.BaselineDigest('c'), "test", "2026-01-01T00:00:00Z", ProposalCompareExports.BaselineDigest('c'))),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty);
        });

        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            new TrialExpectations([], [], MaxDoubled: 0), TestActors.Person).Value!;

        try { Directory.Delete(scratch, true); } catch (IOException) { }
        Assert.Contains(AmbiguityPatternCover.PatternsUnavailable, delta.Limitations);
        Assert.True(delta.Expectations!.DoubledOverCap);
    }

    [Fact]
    public void ADisapprovalMadeAfterTheBaselineCountsForTheGateExactlyAsItDoesForTheAlerts()
    {
        using var fixture = new ReviewAcceptanceFixture();
        Change(fixture.Project, (database, located) =>
        {
            var signature = System.Text.Json.JsonSerializer.Serialize(new SIL.Motif.Contract.HandAnalysis.ReadingSignature([]));
            new SIL.Motif.Worker.Store.CorpusWordOpinionRepository(database).Record(
                [new SIL.Motif.Worker.Store.CorpusWordOpinion("kitu", "kitu", signature,
                    SIL.Motif.Worker.Store.CorpusWordOpinionAgents.Person, "disapprove", null, "p1", null)], DateTime.UtcNow);

            var opinions = TrialAlertReader.OpinionsOf(database, located, ["kitu"]);

            Assert.NotEmpty(opinions("kitu").HumanDisapproved);
            Assert.Empty(opinions("other").HumanDisapproved);
        });
    }

    [Fact]
    public void AReadWithNoDoubledWordNeverOpensTheBaselineForPatterns()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("same", [8], [8]), Form("lost", [1], []));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.DoesNotContain(AmbiguityPatternCover.PatternsUnavailable, delta.Limitations);
    }

    [Fact]
    public void AProposalThatChangesAfterItsTrialCannotExcuseItsOwnDoublesBecauseTheTrialIsNoLongerCurrent()
    {
        // Staging a pattern is a new Proposal revision, and the Trial of the earlier one never reads green.
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("doubled", [5], [5, 6]));
        Change(fixture.Project, (database, _) => ProposalCompareExports.SaveProposal(database, proposal,
            ProposalCompareExports.OtherProposalJson(proposal)));

        var gate = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            new TrialExpectations([], [], MaxDoubled: 100, MaxDoubledFrac: 1), TestActors.Person).Value!.Expectations!;

        Assert.Equal(ReadingExpectationStates.Unmeasured, gate.State);
        Assert.Contains("run a new Trial", gate.Reason);
    }

    [Fact]
    public void ATrialMeasuredOnAnOlderBaselineCannotBeExcusedByTheCurrentBaselinesPatterns()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var proposal = Publish(fixture.Project, Form("doubled", [5], [5, 6]));
        Change(fixture.Project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located, 'b'));

        var gate = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal),
            new TrialExpectations([], [], MaxDoubled: 100, MaxDoubledFrac: 1), TestActors.Person).Value!.Expectations!;

        Assert.Equal(ReadingExpectationStates.Unmeasured, gate.State);
        Assert.Contains("measured Baseline", gate.Reason);
    }
}
