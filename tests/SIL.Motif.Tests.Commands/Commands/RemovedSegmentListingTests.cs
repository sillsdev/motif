using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using Xunit;
using ProjectionText = SIL.Motif.Projection.Rendering.ProjectionTextRenderer;

namespace SIL.Motif.Tests.Commands;

/// <summary>A Dry Run names every segment an edit of paragraph text removes, and the work that goes with it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class RemovedSegmentListingTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Field = "analysis/stTxtPara/removedSegments";
    private const string Three = "Aa bb. Cc dd. Ee ff.";
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void ClearingAParagraphListsEverySegmentAndItsWork()
    {
        var paragraph = TextParagraph(Three);
        Translate(paragraph, 0);
        Note(paragraph, 1);
        Choose(paragraph, 2);

        var warning = Assert.Single(Edit(paragraph, null, [0, 1, 2]).Warnings);

        Assert.Contains("free translation", warning);
        Assert.Contains("note", warning);
        Assert.Contains("chosen analysis", warning);
    }

    [Fact]
    public void ReplacingTextListsTheSegmentsWhollyInsideTheChange()
    {
        var paragraph = TextParagraph(Three);
        Translate(paragraph, 0);
        Note(paragraph, 1);

        var warning = Assert.Single(Edit(paragraph, "Aa bb. Zz yy! Ff.", [1]).Warnings);

        Assert.Contains("note", warning);
        Assert.DoesNotContain("free translation", warning);
    }

    [Fact]
    public void ReplacingTheTextOfAOneSegmentParagraphKeepsItsSegment()
    {
        var paragraph = TextParagraph("Aa bb.");
        Translate(paragraph, 0);
        Note(paragraph, 0);

        Assert.Empty(Edit(paragraph, "Cc dd.", []).Warnings);

        var segment = Assert.Single(paragraph.SegmentsOS);
        Assert.Single(segment.NotesOS);
        Assert.Equal("translation", segment.FreeTranslation.get_String(_cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void CuttingOffTheEndOfAParagraphListsTheSegmentsCutOff()
    {
        var paragraph = TextParagraph(Three);
        Translate(paragraph, 1);
        Note(paragraph, 2);

        var warning = Assert.Single(Edit(paragraph, "Aa bb.", [1, 2]).Warnings);

        Assert.Contains("free translation", warning);
        Assert.Contains("note", warning);
    }

    [Fact]
    public void JoiningTwoSentencesListsTheSecondSegmentWithoutCallingMovedWorkLost()
    {
        var paragraph = TextParagraph("Aa bb. Cc dd.");
        Translate(paragraph, 1);
        Note(paragraph, 1);

        Assert.Empty(Edit(paragraph, "Aa bb Cc dd.", [1]).Warnings);

        var segment = Assert.Single(paragraph.SegmentsOS);
        Assert.Single(segment.NotesOS);
        Assert.Equal("translation", segment.FreeTranslation.get_String(_cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void JoiningTwoSentencesSaysAChosenAnalysisOfTheSecondIsLost()
    {
        var paragraph = TextParagraph("Aa bb. Cc dd.");
        Choose(paragraph, 1);

        var warning = Assert.Single(Edit(paragraph, "Aa bb Cc dd.", [1]).Warnings);

        Assert.Contains("chosen analysis", warning);
    }

    [Fact]
    public void RemovingAParagraphListsItsSegmentsAndTheirWork()
    {
        ICmPossibility item = null!;
        IStTxtPara removed = null!, kept = null!;
        var ws = _cache.DefaultAnalWs;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var list = _cache.LangProject.LexDbOA.DomainTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            item = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(item);
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            removed = services.GetInstance<IStTxtParaFactory>().Create();
            kept = services.GetInstance<IStTxtParaFactory>().Create();
            text.ParagraphsOS.Add(removed);
            text.ParagraphsOS.Add(kept);
            removed.Contents = TsStringUtils.MakeString("Aa bb. Cc dd.", ws);
            kept.Contents = TsStringUtils.MakeString("Ee ff.", ws);
        });
        Note(removed, 1);
        var payload = new TextParagraphsPayload("CmPossibility.Discussion", [Id(kept)], [], [Id(removed)],
            new Dictionary<string, TextParagraphExpected>
            {
                [Id(removed)] = new("Aa bb. Cc dd.", removed.StyleName ?? "", TextParagraphsHandler.Digest(removed)),
            });
        var operation = new OperationEnvelope(CanonicalId.Mint(), TextParagraphsOperationKinds.Set, null,
            CanonicalId.FromGuid(item.Guid), payload.ToJson());

        var warning = Assert.Single(Run(operation, removed, [0, 1]).Warnings);

        Assert.Contains("note", warning);
    }

    [Fact]
    public void ALongParagraphIsCutInTextButEverySegmentWithWorkIsShown()
    {
        var paragraph = TextParagraph(string.Join(" ", Enumerable.Repeat("Aa bb.", 40)));
        for (var index = 25; index < 40; index++) Note(paragraph, index);
        var withWork = paragraph.SegmentsOS.Skip(25).Select(segment => CanonicalId.FromGuid(segment.Guid).Value).ToArray();

        var result = Edit(paragraph, null, Enumerable.Range(0, 40).ToArray());

        var warning = Assert.Single(result.Warnings);
        Assert.Contains("15 segments", warning);
        Assert.Contains("and 5 more", warning);
        var text = ProjectionText.Render(
            DryRunProjectionBuilder.Build("proposal/long", result.DryRun, result.Proposal), includeEffects: true);
        Assert.All(withWork, id => Assert.Contains(id, text));
        Assert.Contains("and 15 more", text);
    }

    [Fact]
    public void AWordChoiceAlsoStandingInAKeptSentenceIsStillLost()
    {
        var paragraph = TextParagraph("Aa bb. Aa cc.");
        var gloss = Gloss();
        Put(paragraph, 0, gloss);
        Put(paragraph, 1, gloss);

        var warning = Assert.Single(Edit(paragraph, "Aa bb.", [1]).Warnings);

        Assert.Contains("chosen analysis", warning);
    }

    [Fact]
    public void ATranslationThatAKeptSentenceAlreadyContainsIsStillLost()
    {
        var paragraph = TextParagraph("Aa bb. Cc dd.");
        Translate(paragraph, 0, "yes indeed");
        Translate(paragraph, 1, "yes");

        var warning = Assert.Single(Edit(paragraph, "Aa bb.", [1]).Warnings);

        Assert.Contains("free translation", warning);
    }

    [Fact]
    public void EveryLostWordChoicePastTheTenthSegmentIsStillShown()
    {
        var paragraph = TextParagraph("Aa bb. " + string.Join(" ", Enumerable.Repeat("Cc dd.", 14)));
        var gloss = Gloss();
        for (var index = 0; index < 15; index++) Put(paragraph, index, gloss);
        var removed = paragraph.SegmentsOS.Skip(1).Select(segment => CanonicalId.FromGuid(segment.Guid).Value).ToArray();

        var result = Edit(paragraph, "Aa bb.", Enumerable.Range(1, 14).ToArray());

        var warning = Assert.Single(result.Warnings);
        Assert.Contains("14 segments", warning);
        Assert.Contains("and 4 more", warning);
        var text = ProjectionText.Render(
            DryRunProjectionBuilder.Build("proposal/shared", result.DryRun, result.Proposal), includeEffects: true);
        Assert.All(removed, id => Assert.Contains($"{id} \"", text));
        Assert.DoesNotContain("no work to lose", text);
        Assert.Equal(14, text.Split("loses: chosen analysis").Length - 1);
    }

    [Fact]
    public void JoiningParsedSentencesKeepsTheWordChoiceOfTheSecond()
    {
        var paragraph = TextParagraph("Aa bb. Cc dd.");
        Parse(paragraph);
        var chosen = ChooseParsed(paragraph, 1);

        Assert.Empty(Edit(paragraph, "Aa bb Cc dd.", [1]).Warnings);

        Assert.Contains(chosen, Assert.Single(paragraph.SegmentsOS).AnalysesRS);
    }

    [Fact]
    public void ReplacingParsedTextSaysTheWordChoiceOfARemovedSentenceIsLost()
    {
        var paragraph = TextParagraph(Three);
        Parse(paragraph);
        // Every word also occurs elsewhere, so LibLCM has no unused wordform to tidy up on this warm cache.
        Parse(TextParagraph(Three));
        var chosen = ChooseParsed(paragraph, 1);

        var warning = Assert.Single(Edit(paragraph, "Aa bb. Zz yy! Ff.", [1]).Warnings);

        Assert.Contains("chosen analysis", warning);
        Assert.DoesNotContain(chosen, paragraph.SegmentsOS.SelectMany(segment => segment.AnalysesRS));
    }

    private void Parse(IStTxtPara paragraph) => NonUndo(() => ParagraphParser.ParseParagraph(paragraph));

    // Chooses an analysis of the word the parser found first in the segment.
    private IWfiAnalysis ChooseParsed(IStTxtPara paragraph, int index)
    {
        IWfiAnalysis analysis = null!;
        NonUndo(() =>
        {
            var analyses = paragraph.SegmentsOS[index].AnalysesRS;
            var wordform = Assert.IsAssignableFrom<IWfiWordform>(analyses[0]);
            analysis = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            analyses[0] = analysis;
        });
        return analysis;
    }

    private IWfiGloss Gloss()
    {
        IWfiGloss gloss = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>().Create(
                TsStringUtils.MakeString("shared", _cache.DefaultVernWs));
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            gloss = services.GetInstance<IWfiGlossFactory>().Create();
            analysis.MeaningsOC.Add(gloss);
        });
        return gloss;
    }

    private void Put(IStTxtPara paragraph, int index, IAnalysis choice) => NonUndo(() =>
    {
        var analyses = paragraph.SegmentsOS[index].AnalysesRS;
        if (analyses.Count == 0) analyses.Add(choice);
        else analyses[0] = choice;
    });

    private sealed record Result(SIL.Motif.Model.DryRun.DryRun DryRun, Proposal Proposal, string[] Warnings);

    private Result Edit(IStTxtPara paragraph, string? text, int[] removed)
    {
        var ws = _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultVernWs);
        var (kind, after) = text is null
            ? (StTxtParaContentsOperationKinds.Clear, (object)new { ws })
            : (StTxtParaContentsOperationKinds.Set, new { ws, text });
        var operation = new OperationEnvelope(CanonicalId.Mint(), kind, null, CanonicalId.FromGuid(paragraph.Guid),
            JsonSerializer.SerializeToElement(after));
        return Run(operation, paragraph, removed);
    }

    // The indices are those of the segments before the edit.
    private Result Run(OperationEnvelope operation, IStTxtPara paragraph, int[] removed)
    {
        var before = paragraph.SegmentsOS.Select(segment => segment.Guid).ToArray();
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, [operation]);
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        var vanished = Enumerable.Range(0, before.Length)
            .Where(index => !_cache.ServiceLocator.ObjectRepository.IsValidObjectId(before[index])).ToArray();
        Assert.Equal(removed, vanished);
        var listed = dryRun.ExpectedEffects.Where(effect => effect.Field == Field)
            .SelectMany(effect => effect.Before.Keys).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(vanished, Enumerable.Range(0, before.Length)
            .Where(index => listed.Contains(CanonicalId.FromGuid(before[index]).Value)).ToArray());
        return new(dryRun, proposal, dryRun.ExpectedEffects.Where(effect => effect.Field == ExpectedEffect.WarningField)
            .Select(effect => effect.After["warning"]).ToArray());
    }

    private IStTxtPara TextParagraph(string contents)
    {
        IStTxtPara paragraph = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var text = services.GetInstance<ITextFactory>().Create();
            text.ContentsOA = services.GetInstance<IStTextFactory>().Create();
            paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            text.ContentsOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(contents, _cache.DefaultVernWs);
        });
        return paragraph;
    }

    private void Translate(IStTxtPara paragraph, int index, string words = "translation") => NonUndo(() =>
        paragraph.SegmentsOS[index].FreeTranslation
            .set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString(words, _cache.DefaultAnalWs)));

    private void Note(IStTxtPara paragraph, int index) => NonUndo(() =>
    {
        var note = _cache.ServiceLocator.GetInstance<INoteFactory>().Create();
        paragraph.SegmentsOS[index].NotesOS.Add(note);
        note.Content.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString("check", _cache.DefaultAnalWs));
    });

    private void Choose(IStTxtPara paragraph, int index)
    {
        IWfiAnalysis analysis = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>().Create(
                TsStringUtils.MakeString($"chosen{index}", _cache.DefaultVernWs));
            analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
        });
        Put(paragraph, index, analysis);
    }

    private static string Id(ICmObject item) => CanonicalId.FromGuid(item.Guid).Value;

    private void NonUndo(Action action) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, action);
}
