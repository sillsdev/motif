using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The Trial page names the meanings of the words it shows from the Baseline.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialPageMeaningTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    [Fact]
    public void AnExampleReadsAsTheGlossesOfItsSenses()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path)).Succeeded);
        IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> Sense(Guid entry, Guid sense) =>
            [[new TrialMorphemeIds(CanonicalId.FromGuid(entry).Value, CanonicalId.FromGuid(sense).Value)]];
        var first = Sense(pristine.Seed.FirstEntryId, pristine.Seed.FirstSenseId);
        var second = Sense(pristine.Seed.SecondEntryId, pristine.Seed.SecondSenseId);
        using var fixture = new ReviewAcceptanceFixture();
        var report = Report(fixture) with
        {
            ChangeFacts = new TrialChangeFacts(
            [
                new TrialKindCount(TrialChangeKind.AnotherMeaning, new TrialWordGroup(1, 3,
                    [new TrialChangeWord("alpha", 3, [.. first, .. second], first)]), null),
            ], []),
        };

        var text = string.Join("\n", TrialPage.Lines(TrialPage.Of(path, new AvailableTrialResult(report))!));

        var line = Assert.Single(text.Split('\n'), item => item.Contains("another meaning", StringComparison.Ordinal));
        Assert.Matches("Most used: \"alpha\": \".+\" stays, \".+\" goes\\.$", line);
        Assert.DoesNotContain("could not be read", text);
    }

    private static ReportView Report(ReviewAcceptanceFixture fixture) =>
        SIL.Motif.Commands.ProjectStoreCommand.Run<TrialReviewResult>(fixture.Project,
            SIL.Motif.Host.MotifProductVersion.CurrentText, (database, _) =>
                new TrialReviewCommands(database).Read(new ReviewReadRequest(fixture.ProjectKey, fixture.Proposal,
                    ReportId: fixture.Report, Detail: DetailLevel.Failures))).Value is AvailableTrialResult available
            ? available.Report : throw new InvalidOperationException("The fixture has no report.");
}
