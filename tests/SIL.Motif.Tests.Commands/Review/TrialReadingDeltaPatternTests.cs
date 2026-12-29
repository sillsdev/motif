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
    public void WhenTheBaselinesPatternsCannotBeReadTheDeltaSaysSo()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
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

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        try { Directory.Delete(scratch, true); } catch (IOException) { }
        Assert.Contains(AmbiguityPatternCover.PatternsUnavailable, delta.Limitations);
    }

    [Fact]
    public void ABaselineRecordWhoseCopyIsGoneReportsThePatternsUnavailable()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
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

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        try { Directory.Delete(scratch, true); } catch (IOException) { }
        Assert.Contains(AmbiguityPatternCover.PatternsUnavailable, delta.Limitations);
    }

    [Fact]
    public void ADisapprovalMadeAfterTheBaselineCountsForTheGateExactlyAsItDoesForTheAlerts()
    {
        var project = pristine.CopyProjectFile();
        Change(project, (database, located) =>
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
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = Publish(fixture.Project, Form("same", [8], [8]), Form("lost", [1], []));

        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!;

        Assert.DoesNotContain(AmbiguityPatternCover.PatternsUnavailable, delta.Limitations);
    }
}
