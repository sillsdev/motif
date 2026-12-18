using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Grammar Guide decisions and edits of a section added earlier in the same Draft (#772).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GdrDecideStagedSectionTests(PristineProjectFixture pristine)
{
    private const string Body = "### How it works\n\nFirst paragraph.";

    [Fact]
    public void DecideAndEditResolveASectionAddedEarlierInTheSameNamedDraft()
    {
        var path = ProjectWith(HeadingStyles);
        NewDraft(path, "guide-r1");
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body, Draft: "guide-r1"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, added.Value!.Abbreviation, "a", "b", "it fits", "guide-r1"), TestActors.Person);
        Assert.True(decided.Succeeded, decided.Refusal?.Message);
        Assert.Equal("guide-r1", decided.Value!.DraftName);
        Assert.Equal(added.Value.Abbreviation, decided.Value.Abbreviation);
        Assert.Equal(added.Value.Id, decided.Value.Id);

        // The canonical id names the same section, and an edit of the previewed text keeps the decision.
        var preview = AsOf(path, added.Value.Id, "guide-r1");
        Assert.Contains("I am choosing a", preview, StringComparison.Ordinal);
        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, added.Value.Id,
            preview.Replace("First paragraph.", "Edited paragraph.", StringComparison.Ordinal), "guide-r1"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        var final = AsOf(path, added.Value.Abbreviation, "guide-r1");
        Assert.Contains("Edited paragraph.", final, StringComparison.Ordinal);
        Assert.Contains("I am choosing a", final, StringComparison.Ordinal);
        Assert.DoesNotContain("First paragraph.", final, StringComparison.Ordinal);
        Assert.Empty(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records);
    }

    [Fact]
    public void OneProposalWithAddDecideAndEditGivesTheSameGuideAsAddApplyCaptureDecideApply()
    {
        var oneShot = ProjectWith(HeadingStyles);
        var one = GdrAddCommands.Add(new GdrAddRequest(oneShot, "Stems", Markdown: Body), TestActors.Person);
        Assert.True(one.Succeeded, one.Refusal?.Message);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(oneShot, "GDR-1", "a", "b", "it fits"), TestActors.Person).Succeeded);
        var edit = GdrEditCommands.Edit(new GdrEditRequest(oneShot, "GDR-1",
            AsOf(oneShot, "GDR-1", PendingChanges.DraftName) + "\n\nLast paragraph."), TestActors.Person);
        Assert.True(edit.Succeeded, edit.Refusal?.Message);
        Applied(oneShot);

        var twoStep = ProjectWith(HeadingStyles);
        Assert.True(GdrAddCommands.Add(new GdrAddRequest(twoStep, "Stems", Markdown: Body), TestActors.Person).Succeeded);
        Applied(twoStep);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(twoStep, "GDR-1", "a", "b", "it fits"), TestActors.Person).Succeeded);
        Applied(twoStep);
        var second = GdrEditCommands.Edit(new GdrEditRequest(twoStep, "GDR-1", DiscussionOf(twoStep, "GDR-1") + "\n\nLast paragraph."), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Applied(twoStep);

        // The record's guid differs between the two projects; its fields do not.
        Assert.Equal(DiscussionOf(twoStep, "GDR-1"), DiscussionOf(oneShot, "GDR-1"));
        Assert.Equal(GdrQuery.ShowWhole(new GdrShowRequest(twoStep, "GDR-1")).Value!.Record with { Id = "" },
            GdrQuery.ShowWhole(new GdrShowRequest(oneShot, "GDR-1")).Value!.Record with { Id = "" });
        Assert.Contains("I am choosing a", Markdown(oneShot, "GDR-1"), StringComparison.Ordinal);
        Assert.Contains("Last paragraph.", Markdown(oneShot, "GDR-1"), StringComparison.Ordinal);
    }

    [Fact]
    public void ABatchDecidesStagedAndBaselineSectionsAndNamesThemTheSameOnADryRunAndForReal()
    {
        var path = ProjectWith(HeadingStyles, SeededGdrs.Seed);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Fresh", Markdown: Body), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var rows = new GdrDecisionRow[]
        {
            new(1, "GDR-1", "a", "b", "baseline reason"),
            new(2, added.Value!.Abbreviation, "c", "d", "staged reason"),
            new(3, added.Value.Abbreviation, "e", "f", "second staged reason"),
        };

        var dry = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows, DryRun: true), TestActors.Person);
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.False(dry.Value!.Staged);
        Assert.Equal(["GDR-1", added.Value.Abbreviation, added.Value.Abbreviation], dry.Value.Rows.Select(row => row.Abbreviation));
        Assert.DoesNotContain("staged reason", AsOf(path, added.Value.Abbreviation, PendingChanges.DraftName), StringComparison.Ordinal);

        var real = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.True(real.Succeeded, real.Refusal?.Message);
        Assert.True(real.Value!.Staged);
        Assert.Equal(dry.Value.Rows.Select(row => (row.Row, row.Abbreviation)), real.Value.Rows.Select(row => (row.Row, row.Abbreviation)));
        var staged = AsOf(path, added.Value.Abbreviation, PendingChanges.DraftName);
        Assert.Contains("I am choosing c", staged, StringComparison.Ordinal);
        Assert.Contains("I am choosing e", staged, StringComparison.Ordinal);
        Assert.Contains("baseline reason", AsOf(path, "GDR-1", PendingChanges.DraftName), StringComparison.Ordinal);
        Applied(path);
        Assert.Contains("second staged reason", Markdown(path, added.Value.Abbreviation), StringComparison.Ordinal);
    }

    [Fact]
    public void ASectionAddedInAnotherDraftIsStillRefusedAndStagesNothing()
    {
        var path = ProjectWith(HeadingStyles);
        NewDraft(path, "guide-r1");
        NewDraft(path, "guide-r2");
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body, Draft: "guide-r1"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        foreach (var draft in new string?[] { "guide-r2", null })
        {
            var decide = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "c", draft), TestActors.Person);
            Assert.Equal(RefusalCodes.GdrNotFound, decide.Refusal!.Code);
            Assert.Contains("guide add", decide.Refusal.Message, StringComparison.Ordinal);
            var edit = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "text", draft), TestActors.Person);
            Assert.Equal(RefusalCodes.GdrNotFound, edit.Refusal!.Code);
            var batch = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, [new(1, "GDR-1", "a", "b", "c")], draft), TestActors.Person);
            Assert.Equal(RefusalCodes.GdrNotFound, batch.Refusal!.Code);
            Assert.Equal("1", batch.Refusal.Facts["row"]);
        }
        Assert.DoesNotContain("I am choosing", AsOf(path, "GDR-1", "guide-r1"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADecisionBeforeItsSectionIsAddedIsRefusedNamingTheLineAndWorksOnceTheSectionIsAdded()
    {
        var path = ProjectWith(HeadingStyles);
        var rows = new GdrDecisionRow[] { new(1, "GDR-1", "a", "b", "c") };

        var early = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrNotFound, early.Refusal!.Code);
        Assert.StartsWith("Line 1:", early.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was staged", early.Refusal.Message, StringComparison.Ordinal);

        Assert.True(GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Person).Succeeded);
        var late = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, rows), TestActors.Person);
        Assert.True(late.Succeeded, late.Refusal?.Message);
    }

    [Fact]
    public void ARemovedAddLeavesTheDecisionWithNoSectionAndItsOwnDecisionsWereRemovedWithIt()
    {
        var path = ProjectWith(HeadingStyles);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Stems", Markdown: Body), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "c"), TestActors.Person).Succeeded);
        var create = GdrQuery.ShowWithOperations(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName))
            .Value!.Operations.Single(operation => operation.Kind == SIL.Motif.Runner.Operations.GdrSectionOperationKinds.Create);

        // The decision depends on the add, so removing the add alone is refused and nothing changes.
        var refused = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(path, MotifProductVersion.CurrentText,
            PendingChanges.DraftName, [create.OperationId.Value], Force: false));
        Assert.False(refused.Succeeded);
        Assert.Contains("I am choosing a", AsOf(path, "GDR-1", PendingChanges.DraftName), StringComparison.Ordinal);

        // Forced, it removes the dependent edits with it, so no decision is left for a missing or other section.
        var removed = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(path, MotifProductVersion.CurrentText,
            PendingChanges.DraftName, [create.OperationId.Value], Force: true));
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.NotEmpty(removed.Value!.ForcedDependents);

        var decide = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "a", "b", "c"), TestActors.Person);
        Assert.Equal(RefusalCodes.GdrNotFound, decide.Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", "text"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-1", AsOf: PendingChanges.DraftName)).Refusal!.Code);
    }

    [Fact]
    public void TwoAddsWithTheSameTitleGetOwnNumbersAndEachTakesItsOwnDecisions()
    {
        var path = ProjectWith(HeadingStyles);
        var first = GdrAddCommands.Add(new GdrAddRequest(path, "Same title", Markdown: Body), TestActors.Person);
        var second = GdrAddCommands.Add(new GdrAddRequest(path, "Same title", Markdown: Body), TestActors.Person);
        Assert.True(first.Succeeded && second.Succeeded, first.Refusal?.Message + second.Refusal?.Message);
        Assert.NotEqual(first.Value!.Abbreviation, second.Value!.Abbreviation);

        Assert.True(GdrEditCommands.Decide(new GdrDecideRequest(path, second.Value.Abbreviation, "x", "y", "second only"), TestActors.Person).Succeeded);

        Assert.DoesNotContain("second only", AsOf(path, first.Value.Abbreviation, PendingChanges.DraftName), StringComparison.Ordinal);
        Assert.Contains("second only", AsOf(path, second.Value.Abbreviation, PendingChanges.DraftName), StringComparison.Ordinal);
        Assert.Contains("second only", AsOf(path, second.Value.Id, PendingChanges.DraftName), StringComparison.Ordinal);
    }

    private static void NewDraft(string path, string name) =>
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, MotifProductVersion.CurrentText, name, null), TestActors.Person).Succeeded);

    private static string Markdown(string path, string id)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return new GdrMarkdownView(shown.Value!, Path.GetFileNameWithoutExtension(path)).Text;
    }

    private static string DiscussionOf(string path, string id) =>
        new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, id)).Value!, Path.GetFileNameWithoutExtension(path))
            .Fields.Single(field => field.Name == "discussion").Body;

    private static string AsOf(string path, string id, string draft)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id, AsOf: draft));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return new GdrMarkdownView(shown.Value!, Path.GetFileNameWithoutExtension(path)).Fields.Single(field => field.Name == "discussion").Body;
    }

    private static void Applied(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
            Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied, applied.Value.Summary);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
    }

    private string ProjectWith(params Action<LcmCache>[] seeds)
    {
        using var cache = pristine.NewScratch();
        foreach (var seed in seeds) seed(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        return path;
    }

    private static void HeadingStyles(LcmCache cache) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        foreach (var name in new[] { "Heading 3", "Bulleted List" })
        {
            if (cache.LangProject.StylesOC.Any(style => style.Name == name)) continue;
            var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
            cache.LangProject.StylesOC.Add(style);
            style.Name = name;
            style.Type = StyleType.kstParagraph;
        }
    });

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "gdr-decide-staged-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
