using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// What LibLCM keeps of a person's word choices, text tags and chart cells when a parsed paragraph's text changes.
/// A Dry Run lists from this behaviour, so a LibLCM that changes it fails here first.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ParagraphChangeRemovalTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Two = "aa bb cc. dd ee ff.";
    private readonly LcmCache _cache = pristine.NewScratch();
    private IStTxtPara _paragraph = null!;
    private IDsConstChart _chart = null!;

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Theory]
    [InlineData("aa bb cc. dd ee ff gg.",
        "choices aa bb cc | dd ee ff; tags aa bb cc dd ee ff bc=bb,cc cd=cc,dd; rows aa bb cc | dd ee ff")]
    [InlineData("aa xx cc. dd ee ff.",
        "choices aa cc | dd ee ff; tags aa cc dd ee ff bc=cc cd=cc,dd; rows aa cc | dd ee ff")]
    [InlineData("aa cc. dd ee ff.",
        "choices aa cc | dd ee ff; tags aa cc dd ee ff bc=cc cd=cc,dd; rows aa cc | dd ee ff")]
    [InlineData("aa bb cc.",
        "choices aa bb cc; tags aa bb cc bc=bb,cc cd=cc; rows aa bb cc")]
    [InlineData("aa bb cc. gg hh ii.",
        "choices aa bb cc | ; tags aa bb cc bc=bb,cc cd=cc; rows aa bb cc")]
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
