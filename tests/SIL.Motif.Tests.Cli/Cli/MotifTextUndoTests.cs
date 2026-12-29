using System.Security.Cryptography;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Undoing an Apply that appended to a Text puts the Text back as it was.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class MotifTextUndoTests(PristineProjectFixture pristine) : ApplyPromotionGatingFixtureBase(pristine)
{
    private readonly PristineProjectFixture _pristine = pristine;

    [Fact]
    public void ARestoreAfterAnAppendBringsBackTheTextAsItWas()
    {
        AddGenresList();
        ApplyParagraph("decisions-first", "q1", "sita.");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var before = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        ApplyParagraph("decisions-second", "q2", "mutu.");
        Assert.Equal(2, Paragraphs());

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));

        Assert.True(restored.Succeeded, restored.Refusal?.Message);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.Equal(1, Paragraphs());
    }

    // A project FieldWorks made has a Genres list; the test project has none.
    private void AddGenresList()
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(_fwDataPath, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.GenreListOA ??=
            cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create());
        loader.Save(cache);
    }

    private void ApplyParagraph(string draftName, string key, string text)
    {
        var proposalId = FinalizeAndTrial(draftName, draft =>
        {
            var plan = Compose(key, text);
            var staged = ProposalCommands.StageLexiconDocument(_fwDataPath, draft, "decisions", 1, _ => plan.Operations,
                TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        });
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private MotifTextPlan Compose(string key, string text)
    {
        using var cache = new FwDataProjectLoader().LoadCache(_fwDataPath);
        using var parsing = _pristine.NewScratch();
        var ws = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        return MotifTextComposer.Build(cache, parsing, new MotifTextIntent("source", 1, "Decisions 1", ws,
            [new MotifTextParagraph(key, [new AuthorTextSegment(text, Notes: ["why"])])]));
    }

    private int Paragraphs()
    {
        using var cache = new FwDataProjectLoader().LoadCache(_fwDataPath);
        return cache.ServiceLocator.GetInstance<ICmObjectRepository>()
            .GetObject(MotifTextComposer.TextIdentity("source", 1).ToGuid()) is IText { ContentsOA: { } contents }
            ? contents.ParagraphsOS.Count : 0;
    }
}
