using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A Draft that creates a list gives it one identity at Trial and at Apply (#1793).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GuideSourceTrialParityTests(PristineProjectFixture pristine)
{
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task TwoSourceAddsTwoLinksAndAGrammarChangeApplyWithTheTrialsGrammar()
    {
        const string word = "parity-sources";
        var (path, wordformId) = NewProject(word);
        Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "A Grammar of Koro", Citation: "Smith 1998"), TestActors.Person));
        Staged(GuideSourceCommands.Add(new GuideSourceAddRequest(path, "grammar", "A Second Grammar", Citation: "Jones 2001"), TestActors.Person));
        Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-2", "A Grammar of Koro", At: "p. 1"), TestActors.Person));
        Staged(GuideSourceCommands.Link(new GuideSourceLinkRequest(path, "GDR-1", "A Second Grammar", At: "p. 2"), TestActors.Person));
        var put = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion,
            PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value, word, OriginPage: "Texts")), TestActors.Person);
        Assert.True(put.Succeeded, put.Refusal?.Message);

        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        var pending = PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!;
        var measured = await Wait.Bound(PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, pending.DraftId,
            pending.Revision, [word]), new Progress<MeasureProgress>(), CancellationToken.None, StepBound, runner),
            "Trial measurement to finish", StepBound + TimeSpan.FromSeconds(30));
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle after Trial", StepBound);
        pending = PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!;

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to finish with parity receipt", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var parity = applied.Value!.Receipt!.Parity!;
        Assert.True(parity.Equal, parity.Reason + " " + string.Join(",", parity.DifferingObjects ?? []));
        Assert.True(parity.DifferingObjects is null || parity.DifferingObjects.Count == 0);
    }

    private static void Staged<T>(CommandOutcome<T> outcome) where T : class =>
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);

    private (string Path, Guid WordformId) NewProject(string word)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        SeededGdrs.Seed(scratch);
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().SavePrivate(scratch);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        return (path, wordformId);
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "parity-root");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;
}
