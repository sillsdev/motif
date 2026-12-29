using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Runner;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class MotifTextAppendTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly LcmCache _parsing;
    private readonly string _ws;

    private readonly ITestOutputHelper _output;

    public MotifTextAppendTests(PristineProjectFixture pristine, ITestOutputHelper output)
    {
        _output = output;
        _cache = pristine.NewScratch();
        _parsing = pristine.NewScratch();
        _ws = _cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        // A project FieldWorks made has a Genres list; the test project has none.
        Edit(() => _cache.LangProject.GenreListOA ??= _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create());
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
        if (!_parsing.IsDisposed) _parsing.Dispose();
    }

    [Fact]
    public void ATextMotifWritesTakesMoreParagraphsAfterFieldWorksHasSavedIt()
    {
        var first = Compose(Paragraph("q1", "sita mutu.", "why"));
        Apply(first);
        ReparseAndSave();
        var kept = Single().ContentsOA.ParagraphsOS.OfType<IStTxtPara>().Single().SegmentsOS[0].Guid;

        var second = Compose(Paragraph("q1", "sita mutu.", "why"), Paragraph("q2", "kitu sita.", "second"));
        Assert.Equal([MotifParagraphState.AlreadyThere, MotifParagraphState.Added], States(second));
        Assert.Contains(second.Operations, operation => operation.Kind == LangProjectTextsAppendOperationKinds.Append);
        Apply(second);
        ReparseAndSave();
        var third = Compose(Paragraph("q3", "mutu.", "third"));
        Apply(third);

        var text = Single();
        Assert.Equal(MotifTextComposer.TextIdentity("source", 1).ToGuid(), text.Guid);
        Assert.True(MotifGenre.Holds(text));
        Assert.False(CountedTexts.Counts(text));
        Assert.Single(_cache.LangProject.GenreListOA.PossibilitiesOS, genre => genre.Guid == MotifGenre.Id);
        var paragraphs = text.ContentsOA.ParagraphsOS.OfType<IStTxtPara>().ToArray();
        Assert.Equal(new[] { first.Paragraphs[0], second.Paragraphs[1], third.Paragraphs[0] }.Select(item => item.Id.ToGuid()),
            paragraphs.Select(paragraph => paragraph.Guid));
        Assert.Equal(kept, paragraphs[0].SegmentsOS[0].Guid);
        Assert.Equal(["why", "second", "third"], paragraphs.Select(paragraph =>
            Assert.Single(paragraph.SegmentsOS[0].NotesOS).Content.get_String(_cache.DefaultAnalWs).Text));
        Assert.Empty(Compose(Paragraph("q1", "sita mutu.", "why"), Paragraph("q3", "mutu.", "third")).Operations);
    }

    [Fact]
    public void AnAppendDryRunSurvivesAnotherAppendToTheSameText()
    {
        Apply(Compose(Paragraph("q1", "sita.", "one")));
        var mine = Proposal(Compose(Paragraph("q2", "mutu.", "two")));
        var theirs = Compose(Paragraph("q3", "kitu.", "three"));
        var dryRun = ScratchDryRun.Of(_cache, mine);
        Apply(theirs);

        ProposalApplier.Apply(_cache, mine, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal(3, Single().ContentsOA.ParagraphsOS.Count);
    }

    [Fact]
    public void EachParagraphIsAnsweredAndAnEditedOrRemovedOneStopsNoOther()
    {
        var first = Compose(Paragraph("q1", "sita.", "one"), Paragraph("q2", "mutu.", "two"), Paragraph("q3", "kitu.", "three"));
        Apply(first);
        var written = first.Paragraphs.Select(item => item.Id).ToArray();
        Edit(() =>
        {
            var paragraphs = Single().ContentsOA.ParagraphsOS.OfType<IStTxtPara>().ToArray();
            paragraphs[1].Contents = TsStringUtils.MakeString("sita.", _cache.DefaultVernWs);
            Single().ContentsOA.ParagraphsOS.Remove(paragraphs[2]);
        });

        var again = MotifTextComposer.Build(_cache, _parsing, new MotifTextIntent("source", 1, "Decisions 1", _ws,
            [Paragraph("q1", "sita.", "one"), Paragraph("q2", "mutu.", "two"), Paragraph("q3", "kitu.", "three"),
                Paragraph("q4", "mutu.", "four")], WrittenBefore: written));

        Assert.Equal([MotifParagraphState.AlreadyThere, MotifParagraphState.Differs, MotifParagraphState.Gone,
            MotifParagraphState.Added], States(again));
        Assert.Equal("its text differs", again.Paragraphs[1].Difference);
        Apply(again);
        Assert.Equal(new[] { written[0], written[1], again.Paragraphs[3].Id }.Select(id => id.ToGuid()),
            Single().ContentsOA.ParagraphsOS.Select(paragraph => paragraph.Guid));
    }

    [Fact]
    public void AnAppendAppliedAgainOverItsParagraphsChangesNothingHoweverItsWordsAreBound()
    {
        Apply(Compose(Paragraph("q1", "sita.", "one")));
        var append = Compose(Paragraph("q2", "sita.", "two"));
        Assert.Equal(LangProjectTextsAppendOperationKinds.Append, Assert.Single(append.Operations).Kind);
        Apply(append);
        Edit(() =>
        {
            var other = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("Sita", _cache.DefaultVernWs));
            Single().ContentsOA.ParagraphsOS.OfType<IStTxtPara>().Last().SegmentsOS[0].AnalysesRS[0] = other;
        });

        Apply(append);

        Assert.Equal(2, Single().ContentsOA.ParagraphsOS.Count);
        Assert.Equal([MotifParagraphState.AlreadyThere], States(Compose(Paragraph("q2", "sita.", "two"))));
    }

    [Fact]
    public void TheAppendOperationRefusesAnIdHoldingOtherContent()
    {
        Apply(Compose(Paragraph("q1", "sita.", "one")));
        var mine = Compose(Paragraph("q2", "mutu.", "two"));
        Apply(Compose(Paragraph("q2", "kitu.", "two")));

        var refused = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(_cache, Proposal(mine)));

        Assert.Contains(mine.Paragraphs[0].Id.Value, refused.Message, StringComparison.Ordinal);
        Assert.Contains("is already there but its text differs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextMotifDidNotWriteTakesAParagraphAndStaysCounted()
    {
        Apply(Compose(Paragraph("q1", "sita.", "one")));
        IText story = null!;
        IStTxtPara held = null!;
        Edit(() =>
        {
            story = _cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            story.ContentsOA = _cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            held = _cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            story.ContentsOA.ParagraphsOS.Add(held);
            held.Contents = TsStringUtils.MakeString("sita.", _cache.DefaultVernWs);
        });
        var sita = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Single(item => item.Form.get_String(_cache.DefaultVernWs).Text == "sita");
        var added = CanonicalId.Mint();
        var after = JsonSerializer.SerializeToElement(new
        {
            paragraphs = new[]
            {
                new
                {
                    id = added.Value, ws = _ws, text = "sita.",
                    segments = new[]
                    {
                        new
                        {
                            id = CanonicalId.Mint().Value, beginOffset = 0,
                            words = new[] { CanonicalId.FromGuid(sita.Guid).Value },
                        },
                    },
                },
            },
        });
        var proposal = new Proposal(new Dictionary<string, string> { ["texts"] = "1.0" }, CanonicalId.Mint(), null,
            [new OperationEnvelope(CanonicalId.Mint(), LangProjectTextsAppendOperationKinds.Append,
                target: CanonicalId.FromGuid(story.Guid), after: after)]);
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal([held.Guid, added.ToGuid()], story.ContentsOA.ParagraphsOS.Select(paragraph => paragraph.Guid));
        Assert.Equal("sita.", held.Contents.Text);
        Assert.True(CountedTexts.Counts(story));
    }

    [Fact]
    public void AProjectWithoutAGenresListGetsFieldWorksListAndOpensAgain()
    {
        foreach (var cache in new[] { _cache, _parsing })
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.GenreListOA = null);
        var create = Compose(Paragraph("q1", "sita.", "one"));
        Assert.Contains(ScratchDryRun.Of(_cache, Proposal(create)).ExpectedEffects,
            effect => effect.After.ContainsKey("genreListCreated"));
        Apply(create);

        var path = _cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(_cache);
        _cache.Dispose();
        using var opened = new FwDataProjectLoader().LoadPrivateCache(path);

        var genres = opened.LangProject.GenreListOA;
        Assert.Equal("Genres", genres.Name.get_String(opened.WritingSystemFactory.GetWsFromStr("en")).Text);
        Assert.Equal(127, genres.Depth);
        Assert.True(genres.IsSorted);
        Assert.Equal(CmPossibilityTags.kClassId, genres.ItemClsid);
        Assert.Equal(5, genres.PossibilitiesOS.Count);
        Assert.Contains(genres.ReallyReallyAllPossibilities, genre => genre.Guid == MotifGenre.Id);
        Assert.Contains(genres.ReallyReallyAllPossibilities,
            genre => genre.Name.AnalysisDefaultWritingSystem.Text == "Narrative");
        new FwDataProjectLoader().SavePrivate(opened);
    }

    [Fact]
    public void TheDryRunSaysWhenTheGenreIsCreated()
    {
        var create = Compose(Paragraph("q1", "sita.", "one"));
        var effects = ScratchDryRun.Of(_cache, Proposal(create)).ExpectedEffects;

        Assert.Single(effects, effect => effect.After.ContainsKey("genreCreated"));
        Apply(create);
        var next = MotifTextComposer.Build(_cache, _parsing,
            new MotifTextIntent("source", 2, "Decisions 2", _ws, [Paragraph("q1", "sita.", "one")]));
        Assert.DoesNotContain(ScratchDryRun.Of(_cache, Proposal(next)).ExpectedEffects,
            effect => effect.After.ContainsKey("genreCreated"));
    }

    [Fact]
    public void TwoThousandParagraphsAreComposedAppliedAndAnsweredAgain()
    {
        var paragraphs = Enumerable.Range(0, 2000)
            .Select(index => Paragraph("q" + index, "sita mutu.", "note " + index)).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var plan = Compose(paragraphs);
        _output.WriteLine($"2000 paragraphs composed in {clock.Elapsed.TotalSeconds:F1} s");
        clock.Restart();
        Apply(plan);
        _output.WriteLine($"2000 paragraphs dry-run and applied in {clock.Elapsed.TotalSeconds:F1} s");
        clock.Restart();
        var again = Compose(paragraphs);
        _output.WriteLine($"2000 paragraphs answered again in {clock.Elapsed.TotalSeconds:F1} s");

        Assert.Equal(2000, Single().ContentsOA.ParagraphsOS.Count);
        Assert.All(again.Paragraphs, item => Assert.Equal(MotifParagraphState.AlreadyThere, item.State));
        Assert.Empty(again.Operations);
    }

    [Fact]
    public void AGenreOfTheSameNameUnderAnotherIdIsRefusedInAnyWritingSystem()
    {
        ICmPossibility other = null!;
        Edit(() =>
        {
            other = _cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(),
                _cache.LangProject.GenreListOA);
            other.Name.set_String(_cache.DefaultVernWs, TsStringUtils.MakeString("motif", _cache.DefaultVernWs));
        });
        var proposal = Proposal(Compose(Paragraph("q1", "sita.", "one")));

        var refused = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(_cache, proposal));

        Assert.Contains(CanonicalId.FromGuid(other.Guid).Value, refused.Message, StringComparison.Ordinal);
        Assert.Contains("Rename that Genre", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppendToATextThatLostTheGenreIsRefused()
    {
        Apply(Compose(Paragraph("q1", "sita.", "one")));
        Edit(() => Single().GenresRC.Clear());
        var proposal = Proposal(Compose(Paragraph("q2", "mutu.", "two")));

        var refused = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(_cache, proposal));

        Assert.Contains("no longer in the Genre", refused.Message, StringComparison.Ordinal);
    }

    private static MotifParagraphState[] States(MotifTextPlan plan) => [.. plan.Paragraphs.Select(item => item.State)];

    private static MotifTextParagraph Paragraph(string key, string text, string note) =>
        new(key, [new AuthorTextSegment(text, Notes: [note])]);

    private MotifTextPlan Compose(params MotifTextParagraph[] paragraphs) =>
        MotifTextComposer.Build(_cache, _parsing, new MotifTextIntent("source", 1, "Decisions 1", _ws, paragraphs));

    private static Proposal Proposal(MotifTextPlan plan) => new(
        new Dictionary<string, string> { ["analysis"] = "1.0", ["texts"] = "1.0" }, CanonicalId.Mint(), null,
        [.. plan.Operations]);

    private void Apply(MotifTextPlan plan)
    {
        var proposal = Proposal(plan);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    private IText Single() => Assert.Single(_cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances(),
        text => text.Guid == MotifTextComposer.TextIdentity("source", 1).ToGuid());

    private void Edit(Action change) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, change);

    // What opening the Text in FieldWorks does before it saves: the paragraphs are parsed again.
    private void ReparseAndSave()
    {
        Edit(() =>
        {
            foreach (var paragraph in Single().ContentsOA.ParagraphsOS.OfType<IStTxtPara>())
            {
                paragraph.ParseIsCurrent = false;
                ParagraphParser.ParseParagraph(paragraph);
            }
        });
        new FwDataProjectLoader().SavePrivate(_cache);
    }
}
