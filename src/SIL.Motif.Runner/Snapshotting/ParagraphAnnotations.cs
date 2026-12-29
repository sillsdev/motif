using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// Lists the word choices, text tags and chart objects that a change of paragraphs removes or changes. It does not model
/// what LibLCM removes: every id hanging on the text is read before, and whatever is gone afterwards was removed.
/// </summary>
public static class ParagraphAnnotations
{
    private const int NamedInWarning = 10;
    private const int Context = 20;

    /// <summary>One text tag, chart row or chart cell part of any kind.</summary>
    public sealed record Item(Guid Id, bool IsTag, bool IsRow, string Name, string Place, string Words,
        Guid SpanningIn = default);

    /// <summary>Everything that hangs on one StText.</summary>
    public sealed record Text(Guid Id, IReadOnlyList<Item> Items);

    /// <summary>The words of one kept segment whose chosen analysis is gone.</summary>
    public sealed record LostWords(Guid Segment, string Sentence, string Words);

    internal static Text Read(LcmCache cache, IStText text)
    {
        var words = new WordReader();
        var rows = (cache.LangProject.DiscourseDataOA?.ChartsOC.OfType<IDsConstChart>() ?? [])
            .Where(chart => chart.BasedOnRA?.Guid == text.Guid)
            .SelectMany(chart => chart.RowsOS).ToArray();
        var items = text.TagsOC.Select(words.Tag)
            .Concat(rows.SelectMany(row => row.CellsOS).Select(words.Cell))
            .Concat(rows.Select(row => new Item(row.Guid, false, true, "row", row.Label?.Text ?? "",
                string.Join(" ", row.CellsOS.OfType<IConstChartWordGroup>().Select(words.Of)))))
            .OrderBy(item => item.Id);
        return new(text.Guid, items.ToArray());
    }

    internal static string Around(string sentence, int at, int length)
    {
        var start = Math.Max(0, at - Context);
        var end = Math.Min(sentence.Length, at + length + Context);
        if (start >= end) return sentence.Trim();
        return (start > 0 ? "..." : "") + sentence[start..end].Trim() + (end < sentence.Length ? "..." : "");
    }

    internal static void Append(LcmCache cache, Text before, IReadOnlyList<LostWords> choices, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var words = new WordReader();
        var removed = new List<Item>();
        var changed = new List<(Item Was, string Now)>();
        foreach (var item in before.Items)
        {
            if (!repository.TryGetObject(item.Id, out var found))
                removed.Add(item);
            else if (!item.IsRow && found switch
                     {
                         ITextTag tag => words.Tag(tag),
                         IConstituentChartCellPart cell => words.Cell(cell),
                         _ => item,
                     } is var now && (now.Words != item.Words || !item.IsTag && now.Place != item.Place))
                changed.Add((item, now.Words));
        }

        var id = CanonicalId.FromGuid(before.Id);
        var lost = choices.Select(choice => (choice.Segment, Name: "word choice", Place: choice.Sentence, choice.Words)).ToArray();
        var removedTags = removed.Where(item => item.IsTag).Select(Entry).ToArray();
        var removedCells = removed.Where(item => !item.IsTag).Select(Entry).ToArray();
        Removed(ParagraphAnnotationViews.LostWordChoices, "Lose word choices in {0} kept sentences.", lost);
        Removed(ParagraphAnnotationViews.RemovedTextTags, "Remove {0} text tags.", removedTags);
        Removed(ParagraphAnnotationViews.RemovedChartCells, "Remove {0} chart cells, markers and rows.", removedCells);
        Changed(ParagraphAnnotationViews.ChangedTextTags, "Move {0} text tags to other words.",
            changed.Where(item => item.Was.IsTag).ToArray());
        Changed(ParagraphAnnotationViews.ChangedChartCells, "Change {0} chart cells.",
            changed.Where(item => !item.Was.IsTag).ToArray());

        void Removed(string field, string summary, IReadOnlyList<(Guid Id, string Name, string Place, string Words)> items)
        {
            if (items.Count == 0) return;
            effects.Add(new ExpectedEffect(id, field, items.ToDictionary(item => Key(item.Id), item => item.Words),
                new Dictionary<string, string>(), Preview(summary, items.Count, items.Select(item =>
                    (object)new { id = Key(item.Id), name = item.Name, place = item.Place, words = item.Words }))));
        }

        void Changed(string field, string summary, IReadOnlyList<(Item Was, string Now)> items)
        {
            if (items.Count == 0) return;
            effects.Add(new ExpectedEffect(id, field, items.ToDictionary(item => Key(item.Was.Id), item => item.Was.Words),
                items.ToDictionary(item => Key(item.Was.Id), item => item.Now),
                Preview(summary, items.Count, items.Select(item => (object)new
                    { id = Key(item.Was.Id), name = item.Was.Name, place = item.Was.Place, words = item.Was.Words, wordsAfter = item.Now }))));
        }
    }

    /// <summary>Appends one warning for each text whose listed word choices, tags or chart cells are lost.</summary>
    internal static void Warn(List<ExpectedEffect> effects)
    {
        var texts = effects.Where(effect => effect.Field is ParagraphAnnotationViews.LostWordChoices or
                ParagraphAnnotationViews.RemovedTextTags or ParagraphAnnotationViews.RemovedChartCells)
            .GroupBy(effect => effect.CanonicalId).ToArray();
        foreach (var text in texts)
        {
            int Count(string field) => text.Where(effect => effect.Field == field).Sum(effect => effect.Before.Count);
            var named = text.SelectMany(effect =>
                effect.Preview!.Value.GetProperty(ParagraphAnnotationViews.Items).EnumerateArray()).ToArray();
            var list = string.Join("; ", named.Take(NamedInWarning).Select(item =>
                $"{item.GetProperty("name").GetString()} on \"{item.GetProperty("words").GetString()}\""));
            var more = named.Length > NamedInWarning ? $"; and {named.Length - NamedInWarning} more" : "";
            var warning = $"{DryRunWarningMarkers.RemovedWordWork}: text {text.Key.Value} loses word choices in " +
                $"{Count(ParagraphAnnotationViews.LostWordChoices)} kept sentences, " +
                $"{Count(ParagraphAnnotationViews.RemovedTextTags)} text tags and " +
                $"{Count(ParagraphAnnotationViews.RemovedChartCells)} chart cells and rows: {list}{more}.";
            effects.Add(new ExpectedEffect(text.Key, ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new { warning, code = DryRunWarningMarkers.RemovedWordWork })));
        }
    }

    private static (Guid Id, string Name, string Place, string Words) Entry(Item item) =>
        (item.Id, item.Name, item.Place, item.Words);

    private static string Key(Guid id) => CanonicalId.FromGuid(id).Value;

    private static JsonElement Preview(string summary, int count, IEnumerable<object> items) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["summary"] = string.Format(System.Globalization.CultureInfo.InvariantCulture, summary, count),
            [ParagraphAnnotationViews.Items] = items.ToArray(),
        });

    // Reads each segment's word offsets once, however many tags and cells stand on it.
    private sealed class WordReader
    {
        private readonly Dictionary<Guid, IList<Tuple<IAnalysis, int, int>>> _offsets = new();

        public Item Tag(ITextTag tag)
        {
            var place = "";
            if (tag.IsValidRef)
            {
                var first = tag.BegRef();
                var (begin, end) = Span(first.Segment, first.Index);
                place = Around(first.Segment.BaselineText.Text, begin - first.Segment.BeginOffset, end - begin);
            }
            return new(tag.Guid, true, false, tag.TagRA?.Name.BestAnalysisAlternative.Text ?? "tag", place, Of(tag),
                SpanningIn(tag));
        }

        public Item Cell(IConstituentChartCellPart cell)
        {
            var column = cell.ColumnRA?.Name.BestAnalysisAlternative.Text ?? "cell";
            var (name, words, spanning) = cell switch
            {
                IConstChartWordGroup group => (column, Of(group), SpanningIn(group)),
                IConstChartMovedTextMarker marker => ($"{column} moved text marker",
                    marker.WordGroupRA is { } moved ? Of(moved) : "", Guid.Empty),
                IConstChartClauseMarker marker => ($"{column} clause marker",
                    string.Join(", ", marker.DependentClausesRS.Select(row => row.Label?.Text ?? "")), Guid.Empty),
                _ => ($"{column} {cell.ClassName}", "", Guid.Empty),
            };
            return new(cell.Guid, false, false, name, (cell.Owner as IConstChartRow)?.Label?.Text ?? "", words, spanning);
        }

        public string Of(IAnalysisReference reference)
        {
            if (!reference.IsValidRef) return "";
            return string.Join(" ", reference.GetOccurrences().Where(at => at.HasWordform).Select(at =>
            {
                var (begin, end) = Span(at.Segment, at.Index);
                return at.Segment.Paragraph.Contents.Text[begin..end];
            }));
        }

        private static Guid SpanningIn(IAnalysisReference reference) =>
            reference.IsValidRef && reference.BegRef().Segment != reference.EndRef().Segment
                ? reference.BegRef().Segment.Paragraph.Guid
                : Guid.Empty;

        private (int Begin, int End) Span(ISegment segment, int index)
        {
            if (!_offsets.TryGetValue(segment.Guid, out var offsets))
                _offsets[segment.Guid] = offsets = segment.GetAnalysesAndOffsets();
            return (offsets[index].Item2, offsets[index].Item3);
        }
    }
}
