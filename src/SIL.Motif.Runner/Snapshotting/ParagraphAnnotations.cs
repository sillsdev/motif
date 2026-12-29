using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>Lists the word choices, text tags and chart cells that a change of a paragraph removes or changes.</summary>
public static class ParagraphAnnotations
{
    private const int NamedInWarning = 10;

    /// <summary>One tag, chart cell or chart row, with the words it stands on and the sentence or row it is in.</summary>
    public sealed record Item(Guid Id, bool IsTag, string Name, string Place, string Words, bool SpansSentences);

    /// <summary>The words of one kept segment whose chosen analysis is gone.</summary>
    public sealed record LostWords(Guid Segment, string Sentence, string Words);

    internal static IReadOnlyList<Item> Read(IStTxtPara paragraph)
    {
        var tags = paragraph.GetTags().Select(Tag).ToArray();
        var cells = paragraph.GetChartCellRefs();
        return tags.Concat(cells.Select(Cell))
            .Concat(cells.Select(cell => cell.Owner).OfType<IConstChartRow>().Distinct()
                .Select(row => new Item(row.Guid, false, "row", row.Label?.Text ?? "",
                    string.Join(" ", row.CellsOS.OfType<IConstChartWordGroup>().Select(Words)), false)))
            .ToArray();
    }

    internal static void Append(LcmCache cache, Guid paragraph, IReadOnlyList<Item> before,
        IReadOnlyList<LostWords> choices, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var removed = new List<Item>();
        var changed = new List<(Item Was, string Now)>();
        foreach (var item in before)
        {
            if (!repository.TryGetObject(item.Id, out var now))
                removed.Add(item);
            else if (now is IAnalysisReference reference && Words(reference) is var words && words != item.Words)
                changed.Add((item, words));
        }

        var id = CanonicalId.FromGuid(paragraph);
        var lost = choices.Select(choice => (choice.Segment, Name: "word choice", Place: choice.Sentence, choice.Words)).ToArray();
        var removedTags = removed.Where(item => item.IsTag).Select(Entry).ToArray();
        var removedCells = removed.Where(item => !item.IsTag).Select(Entry).ToArray();
        Removed(ParagraphAnnotationViews.LostWordChoices, "Lose word choices in {0} kept sentences.", lost);
        Removed(ParagraphAnnotationViews.RemovedTextTags, "Remove {0} text tags.", removedTags);
        Removed(ParagraphAnnotationViews.RemovedChartCells, "Remove {0} chart cells and rows.", removedCells);
        Changed(ParagraphAnnotationViews.ChangedTextTags, "Move {0} text tags to other words.",
            changed.Where(item => item.Was.IsTag).ToArray());
        Changed(ParagraphAnnotationViews.ChangedChartCells, "Change the words of {0} chart cells and rows.",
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

    /// <summary>Appends one warning for each paragraph whose listed word choices, tags or chart cells are lost.</summary>
    internal static void Warn(List<ExpectedEffect> effects)
    {
        var paragraphs = effects.Where(effect => effect.Field is ParagraphAnnotationViews.LostWordChoices or
                ParagraphAnnotationViews.RemovedTextTags or ParagraphAnnotationViews.RemovedChartCells)
            .GroupBy(effect => effect.CanonicalId).ToArray();
        foreach (var paragraph in paragraphs)
        {
            int Count(string field) => paragraph.Where(effect => effect.Field == field).Sum(effect => effect.Before.Count);
            var named = paragraph.SelectMany(effect =>
                effect.Preview!.Value.GetProperty(ParagraphAnnotationViews.Items).EnumerateArray()).ToArray();
            var list = string.Join("; ", named.Take(NamedInWarning).Select(item =>
                $"{item.GetProperty("name").GetString()} on \"{item.GetProperty("words").GetString()}\""));
            var more = named.Length > NamedInWarning ? $"; and {named.Length - NamedInWarning} more" : "";
            var warning = $"{DryRunWarningMarkers.RemovedWordWork}: paragraph {paragraph.Key.Value} loses word choices in " +
                $"{Count(ParagraphAnnotationViews.LostWordChoices)} kept sentences, " +
                $"{Count(ParagraphAnnotationViews.RemovedTextTags)} text tags and " +
                $"{Count(ParagraphAnnotationViews.RemovedChartCells)} chart cells and rows: {list}{more}.";
            effects.Add(new ExpectedEffect(paragraph.Key, ExpectedEffect.WarningField, new Dictionary<string, string>(),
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

    private static Item Tag(ITextTag tag) => new(tag.Guid, true, tag.TagRA?.Name.BestAnalysisAlternative.Text ?? "tag",
        tag.BegRef().Segment.BaselineText.Text.Trim(), Words(tag), tag.BegRef().Segment != tag.EndRef().Segment);

    private static Item Cell(IConstChartWordGroup cell) => new(cell.Guid, false,
        cell.ColumnRA?.Name.BestAnalysisAlternative.Text ?? "cell",
        (cell.Owner as IConstChartRow)?.Label?.Text ?? "", Words(cell), false);

    private static string Words(IAnalysisReference reference) => reference.IsValidRef
        ? string.Join(" ", reference.GetOccurrences().Where(at => at.HasWordform).Select(at => at.BaselineText.Text))
        : "";
}
