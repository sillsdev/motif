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

namespace SIL.Motif.Tests.Runner;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class MotifTextAppendTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly LcmCache _parsing;
    private readonly string _ws;

    public MotifTextAppendTests(PristineProjectFixture pristine)
    {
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
        Assert.Equal([first.ParagraphIds[0]], second.AlreadyThere);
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
        Assert.Equal(new[] { first.ParagraphIds[0], second.ParagraphIds[1], third.ParagraphIds[0] }.Select(id => id.ToGuid()),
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
    public void AParagraphIdWithOtherContentIsRefusedByName()
    {
        var first = Compose(Paragraph("q1", "sita.", "one"));
        var changed = Compose(Paragraph("q2", "mutu.", "two"));
        Apply(first);

        var composed = Assert.Throws<InvalidOperationException>(() => Compose(Paragraph("q1", "mutu.", "one")));
        Assert.Contains("'q1'", composed.Message, StringComparison.Ordinal);

        // The same operation reaching a Text where its paragraph id now holds other words.
        Apply(Compose(Paragraph("q2", "kitu.", "two")));
        var refused = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(_cache, Proposal(changed)));
        Assert.Contains(changed.ParagraphIds[0].Value, refused.Message, StringComparison.Ordinal);
        Assert.Contains("is already there but", refused.Message, StringComparison.Ordinal);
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
