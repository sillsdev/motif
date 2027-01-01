using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The Trial page names the meanings of the words it shows from the Baseline.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialPageMeaningTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    private const string Alpha = "alpha";

    private static IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> Sense(Guid entry, Guid? sense) =>
        [[new TrialMorphemeIds(CanonicalId.FromGuid(entry).Value, sense is { } id ? CanonicalId.FromGuid(id).Value : null)]];

    // A report of one word that kept a reading and lost one, pinned to the project's captured Baseline or another.
    private static ReportView Changed(ReviewAcceptanceFixture fixture, string path,
        IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> before, IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> after,
        bool pinnedToCurrent = true)
    {
        var report = Report(fixture);
        var current = SIL.Motif.Commands.ProjectStoreCommand.Run<BaselineToken>(path,
            SIL.Motif.Host.MotifProductVersion.CurrentText, (database, project) =>
                SIL.Motif.Contract.Commands.CommandOutcome<BaselineToken>.Success(
                    new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project))!.Token)).Value!;
        return report with
        {
            Pins = report.Pins with
            {
                BaselineToken = pinnedToCurrent ? current : new BaselineToken(current.ProjectIdentity,
                    "sha256:" + new string('b', 64), current.ProjectionVersion, current.CapturedUtc,
                    "sha256:" + new string('b', 64)),
            },
            ChangeFacts = new TrialChangeFacts(
            [
                new TrialKindCount(TrialChangeKind.AnotherMeaning, new TrialWordGroup(1, 3,
                    [new TrialChangeWord(Alpha, 3, before, after)]), null),
            ], []),
        };
    }

    private static readonly AlertRead NoAlerts = new(null, "not read here");

    private static string Text(string path, ReportView report) => string.Join("\n",
        TrialPage.Lines(TrialPage.Of(path, new AvailableTrialResult(report), NoAlerts, new(null), TestActors.Person)!));

    private static string MeaningLine(string text) =>
        Assert.Single(text.Split('\n'), item => item.Contains("another meaning", StringComparison.Ordinal));

    [Fact]
    public void AnExampleReadsAsTheGlossesOfItsSenses()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path)).Succeeded);
        var first = Sense(pristine.Seed.FirstEntryId, pristine.Seed.FirstSenseId);
        var second = Sense(pristine.Seed.SecondEntryId, pristine.Seed.SecondSenseId);
        using var fixture = new ReviewAcceptanceFixture();

        var text = Text(path, Changed(fixture, path, [.. first, .. second], first));

        Assert.Matches("Most used: \"alpha\": \".+\" stays, \".+\" goes\\.$", MeaningLine(text));
        Assert.DoesNotContain("could not be read", text);
    }

    [Fact]
    public void ASenseTheBaselineDoesNotHaveIsNotReadAsAnotherSense()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path)).Succeeded);
        var first = Sense(pristine.Seed.FirstEntryId, pristine.Seed.FirstSenseId);
        using var fixture = new ReviewAcceptanceFixture();

        var unknown = Text(path, Changed(fixture, path, [.. Sense(pristine.Seed.SecondEntryId, Guid.NewGuid()), .. first], first));
        var ambiguous = Text(path, Changed(fixture, path, [.. Sense(pristine.Seed.SecondEntryId, null), .. first], first));

        Assert.Contains("meaning not known goes", MeaningLine(unknown));
        Assert.Contains("meaning not known goes", MeaningLine(ambiguous));
        Assert.Contains("Some meanings are not known.", unknown);
    }

    [Fact]
    public void MeaningsComeOnlyFromTheBaselineTheReportWasMeasuredOn()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path)).Succeeded);
        var first = Sense(pristine.Seed.FirstEntryId, pristine.Seed.FirstSenseId);
        using var fixture = new ReviewAcceptanceFixture();

        var text = Text(path, Changed(fixture, path, first, first, pinnedToCurrent: false));

        Assert.Contains("Meanings could not be read from this Trial's Baseline.", text);
        Assert.EndsWith("(3 uses). Most used: \"alpha\".", MeaningLine(text));
    }

    [Fact]
    public void LongGlossesInAnotherScriptStillFitTheAnswer()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var gloss = new string('\u0915', 400);
        var sense = scratch.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId);
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            sense.Gloss.set_String(scratch.DefaultAnalWs, TsStringUtils.MakeString(gloss, scratch.DefaultAnalWs)));
        new FwDataProjectLoader().SavePrivate(scratch);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path)).Succeeded);
        var first = Sense(pristine.Seed.FirstEntryId, pristine.Seed.FirstSenseId);
        using var fixture = new ReviewAcceptanceFixture();
        var report = Changed(fixture, path, first, first);
        var group = report.ChangeFacts!.Kinds[0].Group;
        report = report with
        {
            ChangeFacts = new TrialChangeFacts(
                [.. Enum.GetValues<TrialChangeKind>().Select(kind => new TrialKindCount(kind, group, null))], []),
        };

        var read = ProposalTrialReads.Summarize(path, new AvailableTrialResult(report), TestActors.Person);

        Assert.True(read.Succeeded, read.Refusal?.Message);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(read.Value!.Json);
        Assert.True(bytes <= 8192, $"trial page: the answer is {bytes} bytes, over 8192.");
        var printed = SIL.Motif.Cli.Rendering.TrialReviewTextRenderer.Summary(read.Value.Json);
        Assert.Contains("\u0915...", printed);
        Assert.InRange(printed.TrimEnd().Split('\n').Length, 1, 25);
    }

    private static ReportView Report(ReviewAcceptanceFixture fixture) =>
        SIL.Motif.Commands.ProjectStoreCommand.Run<TrialReviewResult>(fixture.Project,
            SIL.Motif.Host.MotifProductVersion.CurrentText, (database, _) =>
                new TrialReviewCommands(database).Read(new ReviewReadRequest(fixture.ProjectKey, fixture.Proposal,
                    ReportId: fixture.Report, Detail: DetailLevel.Failures))).Value is AvailableTrialResult available
            ? available.Report : throw new InvalidOperationException("The fixture has no report.");
}
