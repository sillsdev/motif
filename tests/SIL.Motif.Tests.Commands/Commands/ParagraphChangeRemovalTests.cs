using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Projection.Rendering;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Operations;
using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// What LibLCM keeps of a person's word choices, text tags and chart cells when a parsed paragraph's text changes.
/// A Dry Run lists from this behaviour, so a LibLCM that changes it fails here first.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ParagraphChangeRemovalTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Two = "aa bb cc. dd ee ff.";
    private readonly LcmCache _cache = pristine.NewScratch();
    private IStTxtPara _paragraph = null!;
    private IDsConstChart _chart = null!;
    private Proposal _proposal = null!;
    private SIL.Motif.Model.Receipts.Receipt _receipt = null!;

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Theory]
    [InlineData("aa bb cc. dd ee ff gg.",
        "choices aa bb cc | dd ee ff; tags aa bb cc dd ee ff bc=bb,cc cd=cc,dd; rows aa bb cc | dd ee ff")]
    [InlineData("aa xx cc. dd ee ff.",
        "choices aa cc | dd ee ff; tags aa bb cc dd ee ff bc=xx,cc cd=cc,dd; rows aa xx cc | dd ee ff")]
    [InlineData("aa cc. dd ee ff.",
        "choices aa cc | dd ee ff; tags aa cc dd ee ff bc=cc cd=cc,dd; rows aa cc | dd ee ff")]
    [InlineData("aa bb cc.",
        "choices aa bb cc; tags aa bb cc bc=bb,cc cd=cc; rows aa bb cc")]
    [InlineData("aa bb cc. gg hh ii.",
        "choices aa bb cc | ; tags aa bb cc dd bc=bb,cc cd=cc,gg,hh,ii; rows aa bb cc | gg,hh,ii")]
    [InlineData("aa bb cc dd ee ff.",
        "choices aa bb cc dd ee ff; tags aa bb cc dd ee ff bc=bb,cc cd=cc,dd; rows aa bb cc | dd ee ff")]
    public void AChangeOfTextKeepsOnlyThis(string contents, string kept)
    {
        Seed(Two);

        NonUndo(() => _paragraph.Contents = TsStringUtils.MakeString(contents, _cache.DefaultVernWs));

        var actual = Describe();
        Assert.True(kept == actual, $"kept: {actual}");
    }

    [Fact]
    public void ClearingAParagraphRemovesEveryTagAndRow()
    {
        Seed(Two, across: false);

        NonUndo(() => _paragraph.Contents = TsStringUtils.MakeString("", _cache.DefaultVernWs));

        var actual = Describe();
        Assert.True(actual == "choices ; tags ; rows ", $"kept: {actual}");
    }

    [Fact]
    public void ClearingAParagraphWithATagAcrossTwoSentencesThrows()
    {
        Seed(Two);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            NonUndo(() => _paragraph.Contents = TsStringUtils.MakeString("", _cache.DefaultVernWs)));
    }

    [Theory]
    [InlineData("aa xx cc. dd ee ff.")]
    [InlineData("aa cc. dd ee ff.")]
    [InlineData("aa bb cc.")]
    [InlineData("aa bb cc. gg hh ii.")]
    [InlineData("aa bb cc dd ee ff.")]
    [InlineData("aa bb cc. dd ee ff gg.")]
    public void TheDryRunListsEveryTagChartCellAndRowTheChangeRemoves(string contents)
    {
        Seed(Two);
        var before = Annotations().Select(item => item.Guid).ToArray();

        var dryRun = Change(contents);

        var removed = before.Where(id => !_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id))
            .Select(id => CanonicalId.FromGuid(id).Value).Order(StringComparer.Ordinal).ToArray();
        var listed = dryRun.ExpectedEffects
            .Where(effect => effect.Field is "analysis/stText/removedTextTags" or "analysis/stText/removedChartCells")
            .SelectMany(effect => effect.Before.Keys).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(removed, listed);
    }

    [Fact]
    public void AChangedWordOfAKeptSentenceHasItsChoiceListed()
    {
        Seed(Two);
        var segment = CanonicalId.FromGuid(_paragraph.SegmentsOS[0].Guid).Value;

        var dryRun = Change("aa xx cc. dd ee ff.");

        var effect = Assert.Single(dryRun.ExpectedEffects,
            effect => effect.Field == "analysis/stText/lostWordChoices");
        Assert.Equal("bb", Assert.Single(effect.Before, item => item.Key == segment).Value);
        Assert.Single(dryRun.ExpectedEffects, item => item.Field == ExpectedEffect.WarningField &&
            item.After["warning"].StartsWith("dry-run.removed-word-work", StringComparison.Ordinal));
    }

    [Fact]
    public void JoiningSentencesListsNoLostChoiceTagOrCell()
    {
        Seed(Two);

        var dryRun = Change("aa bb cc dd ee ff.");

        Assert.DoesNotContain(dryRun.ExpectedEffects, effect => effect.Field is
            "analysis/stText/lostWordChoices" or "analysis/stText/removedTextTags" or
            "analysis/stText/removedChartCells");
    }

    [Fact]
    public void AShrunkTagIsListedAsChangedAndNotAsRemoved()
    {
        Seed(Two);
        var tag = ((IStText)_paragraph.Owner).TagsOC.Single(tag => tag.TagRA.Name.get_String(_cache.DefaultAnalWs).Text == "bc");
        var id = CanonicalId.FromGuid(tag.Guid).Value;

        var dryRun = Change("aa cc. dd ee ff.");

        var changed = Assert.Single(dryRun.ExpectedEffects, effect => effect.Field == "analysis/stText/changedTextTags");
        Assert.Equal(("bb cc", "cc"), (changed.Before[id], changed.After[id]));
        Assert.DoesNotContain(dryRun.ExpectedEffects, effect =>
            effect.Field == "analysis/stText/removedTextTags" && effect.Before.ContainsKey(id));
    }

    [Fact]
    public void TheTextListsTenRemovedTagsAndCountsTheRest()
    {
        Seed("aa bb cc dd ee ff gg hh ii jj kk ll.", across: false);

        var dryRun = Change("");

        var text = ProjectionTextRenderer.Render(
            DryRunProjectionBuilder.Build("proposal/many", dryRun, _proposal), includeEffects: true);
        var tags = Assert.Single(dryRun.ExpectedEffects, effect => effect.Field == "analysis/stText/removedTextTags");
        Assert.Equal(13, tags.Before.Count);
        Assert.Contains("and 3 more", text);
    }

    private SIL.Motif.Model.DryRun.DryRun Change(string contents)
    {
        var proposal = _proposal = Draft(contents);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        _receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);
        return dryRun;
    }

    private IEnumerable<ICmObject> Annotations() => ((IStText)_paragraph.Owner).TagsOC.Cast<ICmObject>()
        .Concat(_chart.RowsOS).Concat(_chart.RowsOS.SelectMany(row => row.CellsOS));

    [Theory]
    [InlineData("")]
    [InlineData("gg hh")]
    public void AChangeThatLibLcmCannotMakeIsRefusedByName(string contents)
    {
        Seed(Two);
        var tag = ((IStText)_paragraph.Owner).TagsOC.Single(tag => tag.BegRef().Segment != tag.EndRef().Segment);

        var refused = Assert.ThrowsAny<ProposalRefusalException>(() => Change(contents));

        Assert.Equal(RefusalCodes.TextTagBlocksChange, refused.Code);
        Assert.Contains(CanonicalId.FromGuid(_paragraph.Guid).Value, refused.Message);
        Assert.Contains(CanonicalId.FromGuid(tag.Guid).Value, refused.Message);
    }

    [Fact]
    public void AnApplyThatLibLcmCannotMakeChangesNothing()
    {
        Seed(Two, across: false);
        var proposal = Draft("");
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ITextTag tag = null!;
        NonUndo(() => tag = _cache.ServiceLocator.GetInstance<ITextTagFactory>().CreateOnText(
            First(0), First(1), ((IStText)_paragraph.Owner).TagsOC.First().TagRA));
        var annotations = Annotations().Select(item => item.Guid).Order().ToArray();

        var refused = Assert.ThrowsAny<ProposalRefusalException>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(RefusalCodes.TextTagBlocksChange, refused.Code);
        Assert.Equal(Two, _paragraph.Contents.Text);
        Assert.Equal(annotations, Annotations().Select(item => item.Guid).Order().ToArray());
        Assert.True(tag.IsValidObject);
    }

    [Fact]
    public void AChartCellAcrossTwoSentencesIsNamedByTheRefusal()
    {
        Seed(Two, across: false);
        IConstChartWordGroup cell = null!;
        NonUndo(() => cell = _cache.ServiceLocator.GetInstance<IConstChartWordGroupFactory>().Create(
            _chart.RowsOS[0], _chart.RowsOS[0].CellsOS.Count, Column(), First(0), First(1)));

        var refused = Assert.ThrowsAny<ProposalRefusalException>(() => Change(""));

        Assert.Contains(CanonicalId.FromGuid(cell.Guid).Value, refused.Message);
    }

    [Fact]
    public void MarkersAndRowsThatLibLcmDeletesBesideTheWordsAreListed()
    {
        Seed(Two, across: false);
        ICmObject moved = null!, clause = null!;
        var second = _chart.RowsOS[1];
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var row = _chart.RowsOS[0];
            moved = services.GetInstance<IConstChartMovedTextMarkerFactory>().Create(row, row.CellsOS.Count, Column(),
                true, (IConstChartWordGroup)second.CellsOS[0]);
            clause = services.GetInstance<IConstChartClauseMarkerFactory>().Create(row, row.CellsOS.Count, Column(), [second]);
        });
        var expected = new[] { moved.Guid, clause.Guid, second.Guid };
        var before = Annotations().Select(item => item.Guid).ToArray();

        var dryRun = Change("aa bb cc.");

        var removed = before.Where(id => !_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id)).ToArray();
        Assert.All(expected, id => Assert.Contains(id, removed));
        Assert.Equal(removed.Select(Key).Order(StringComparer.Ordinal), dryRun.ExpectedEffects
            .Where(effect => effect.Field is "analysis/stText/removedTextTags" or "analysis/stText/removedChartCells")
            .SelectMany(effect => effect.Before.Keys).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AChartCellWhoseWordIsReplacedIsListedAsChanged()
    {
        Seed(Two);
        var cell = Key(_chart.RowsOS[0].CellsOS[1].Guid);

        var dryRun = Change("aa xx cc. dd ee ff.");

        var changed = Assert.Single(dryRun.ExpectedEffects, effect => effect.Field == "analysis/stText/changedChartCells");
        Assert.Equal(("bb", "xx"), (changed.Before[cell], changed.After[cell]));
    }

    [Fact]
    public void ApplyListsExactlyWhatTheDryRunListed()
    {
        Seed(Two);

        var dryRun = Change("aa bb cc. gg hh ii.");

        static string[] Listed(IEnumerable<ExpectedEffect> effects) => effects
            .Where(effect => effect.Field.StartsWith("analysis/st", StringComparison.Ordinal) ||
                effect.Field == ExpectedEffect.WarningField)
            .Select(effect => effect.Field + " " + string.Join(";", effect.Before.Select(item => item.Key + "=" + item.Value)) +
                " " + string.Join(";", effect.After.Select(item => item.Key + "=" + item.Value)))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Listed(dryRun.ExpectedEffects), Listed(_receipt.ActualEffects));
    }

    [Fact]
    public void TheTextAndJsonOutputCarryTheRemovedTagsAndCells()
    {
        Seed(Two);

        var dryRun = Change("aa bb cc.");

        var projection = DryRunProjectionBuilder.Build("proposal/out", dryRun, _proposal);
        var text = ProjectionTextRenderer.Render(projection, includeEffects: true);
        var json = JsonSerializer.Serialize(projection, MotifJson.CreateOptions());
        Assert.Contains("\"dd\"", text);
        Assert.Contains("analysis/stText/removedTextTags", json);
        var removed = dryRun.ExpectedEffects
            .Where(effect => effect.Field is "analysis/stText/removedTextTags" or "analysis/stText/removedChartCells")
            .SelectMany(effect => effect.Before.Keys).ToArray();
        Assert.NotEmpty(removed);
        Assert.All(removed, id => Assert.Contains(id, json));
    }

    private static string Key(Guid id) => CanonicalId.FromGuid(id).Value;

    private ICmPossibility Column() => _chart.RowsOS[0].CellsOS[0].ColumnRA;

    private AnalysisOccurrence First(int segment) => new(_paragraph.SegmentsOS[segment], 0);

    private Proposal Draft(string contents)
    {
        var ws = _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultVernWs);
        var operation = new OperationEnvelope(CanonicalId.Mint(), StTxtParaContentsOperationKinds.Set, null,
            CanonicalId.FromGuid(_paragraph.Guid), JsonSerializer.SerializeToElement(new { ws, text = contents }));
        return new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, [operation]);
    }

    // Each word gets a choice, a tag and a chart cell; "bc" and "cd" tag two words.
    private void Seed(string contents, bool across = true)
    {
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var text = services.GetInstance<ITextFactory>().Create();
            var contentsText = services.GetInstance<IStTextFactory>().Create();
            text.ContentsOA = contentsText;
            _paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            contentsText.ParagraphsOS.Add(_paragraph);
            _paragraph.Contents = TsStringUtils.MakeString(contents, _cache.DefaultVernWs);
            ParagraphParser.ParseParagraph(_paragraph);

            var words = new Dictionary<string, AnalysisOccurrence>(StringComparer.Ordinal);
            foreach (var segment in _paragraph.SegmentsOS)
                for (var index = 0; index < segment.AnalysesRS.Count; index++)
                {
                    if (segment.AnalysesRS[index] is not IWfiWordform wordform) continue;
                    var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    segment.AnalysesRS[index] = analysis;
                    words[wordform.Form.VernacularDefaultWritingSystem.Text] = new AnalysisOccurrence(segment, index);
                }

            var list = _cache.LangProject.LexDbOA.DomainTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            ICmPossibility Possibility(string name)
            {
                var item = services.GetInstance<ICmPossibilityFactory>().Create();
                list.PossibilitiesOS.Add(item);
                item.Name.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString(name, _cache.DefaultAnalWs));
                return item;
            }

            var tags = services.GetInstance<ITextTagFactory>();
            foreach (var (word, at) in words) tags.CreateOnText(at, at, Possibility(word));
            tags.CreateOnText(words["bb"], words["cc"], Possibility("bc"));
            if (across) tags.CreateOnText(words["cc"], words["dd"], Possibility("cd"));

            var discourse = _cache.LangProject.DiscourseDataOA ??= services.GetInstance<IDsDiscourseDataFactory>().Create();
            var column = Possibility("column");
            _chart = services.GetInstance<IDsConstChartFactory>().Create(discourse, contentsText, column);
            foreach (var segment in _paragraph.SegmentsOS)
            {
                var row = services.GetInstance<IConstChartRowFactory>().Create(_chart, _chart.RowsOS.Count,
                    TsStringUtils.MakeString($"{_chart.RowsOS.Count + 1}", _cache.DefaultAnalWs));
                foreach (var at in words.Values.Where(word => word.Segment == segment).OrderBy(word => word.Index))
                    services.GetInstance<IConstChartWordGroupFactory>().Create(row, row.CellsOS.Count, column, at, at);
            }
        });
    }

    private string Describe()
    {
        static string Word(IAnalysis analysis) => ((IWfiWordform)analysis.Owner).Form.VernacularDefaultWritingSystem.Text;
        static string Words(IAnalysisReference reference) =>
            string.Join(",", reference.GetOccurrences().Where(at => at.HasWordform).Select(at => at.BaselineText.Text));

        var choices = string.Join(" | ", _paragraph.SegmentsOS.Select(segment =>
            string.Join(" ", segment.AnalysesRS.OfType<IWfiAnalysis>().Select(Word))));
        var tags = ((IStText)_paragraph.Owner).TagsOC.Select(tag =>
            {
                var name = tag.TagRA.Name.get_String(_cache.DefaultAnalWs).Text;
                return name.Length == 2 && name[0] != name[1] ? $"{name}={Words(tag)}" : name;
            })
            .OrderBy(tag => tag.Contains('='), Comparer<bool>.Default).ThenBy(tag => tag, StringComparer.Ordinal);
        var rows = string.Join(" | ", _chart.RowsOS.Select(row =>
            string.Join(" ", row.CellsOS.OfType<IConstChartWordGroup>().Select(Words))));
        return $"choices {choices}; tags {string.Join(" ", tags)}; rows {rows}";
    }

    private void NonUndo(Action action) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, action);
}
