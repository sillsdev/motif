using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// Lists what LibLCM removes or changes when a Proposal edits or removes paragraphs: segments, word choices, text tags and
/// chart cells. LibLCM decides what goes, so all of it is read from the paragraphs before and after the operations.
/// </summary>
public static class RemovedSegmentEffects
{
    private const int NamedInWarning = 10;
    private const int TextShown = 60;

    /// <summary>One segment's text and work as they were before the operations.</summary>
    public sealed record Segment(Guid Id, string Text, IReadOnlyList<(int Ws, string Text)> FreeTranslation,
        IReadOnlyList<(int Ws, string Text)> LiteralTranslation, IReadOnlyList<Guid> Notes, IReadOnlyList<(Guid Id, string Word)> Analyses);

    /// <summary>One paragraph's segments, and the tags, chart cells and chart rows on them, before the operations.</summary>
    public sealed record Paragraph(Guid Id, IReadOnlyList<Segment> Segments, IReadOnlyList<ParagraphAnnotations.Item> Annotations);

    /// <summary>Each existing paragraph that <paramref name="proposal"/> may change.</summary>
    public static IReadOnlyList<Paragraph> Read(LcmCache cache, Proposal proposal) =>
        DeletedObjectFootprint.Roots(cache, proposal)
            .SelectMany(OwnedGraphGuard.Members)
            .OfType<IStTxtPara>()
            .DistinctBy(paragraph => paragraph.Guid)
            .OrderBy(paragraph => paragraph.Guid)
            .Select(paragraph => new Paragraph(paragraph.Guid, paragraph.SegmentsOS.Select(Capture).ToArray(),
                ParagraphAnnotations.Read(paragraph)))
            .ToArray();

    /// <summary>Appends the effects for what each paragraph lost or changed since <paramref name="before"/>.</summary>
    public static void Append(IReadOnlyList<Paragraph> before, LcmCache cache,
        List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        foreach (var (paragraphId, segments, annotations) in before)
        {
            var remaining = repository.TryGetObject(paragraphId, out var item) && item is IStTxtPara paragraph
                ? paragraph.SegmentsOS.Select(Capture).ToArray()
                : [];
            var removed = segments.Where(segment => !repository.IsValidObjectId(segment.Id)).ToArray();
            ParagraphAnnotations.Append(cache, paragraphId, annotations, LostChoices(segments, remaining), effects);
            if (removed.Length == 0) continue;
            var lost = Lost(segments, removed, remaining);
            var work = removed.Select((segment, index) => new
                {
                    segmentId = CanonicalId.FromGuid(segment.Id).Value,
                    text = segment.Text,
                    holds = lost[index],
                })
                .Where(segment => segment.holds.Count > 0).ToArray();
            var id = CanonicalId.FromGuid(paragraphId);
            var summary = $"Remove {removed.Length} segments; {work.Length} of them hold work that cannot be rebuilt.";
            effects.Add(new ExpectedEffect(id, RemovedSegmentViews.Field,
                removed.ToDictionary(segment => CanonicalId.FromGuid(segment.Id).Value, segment => segment.Text),
                new Dictionary<string, string>(),
                JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["summary"] = summary,
                    [RemovedSegmentViews.Work] = work,
                })));
            if (work.Length == 0) continue;

            var named = string.Join("; ", work.Take(NamedInWarning)
                .Select(segment => $"\"{Short(segment.text)}\" ({string.Join(", ", segment.holds)})"));
            var more = work.Length > NamedInWarning ? $"; and {work.Length - NamedInWarning} more" : "";
            var warning = $"{DryRunWarningMarkers.RemovedSegmentWork}: paragraph {id.Value} removes {work.Length} segments " +
                $"with work that cannot be rebuilt: {named}{more}.";
            effects.Add(new ExpectedEffect(id, ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new { warning, code = DryRunWarningMarkers.RemovedSegmentWork })));
        }
    }

    private static Segment Capture(ISegment segment) => new(segment.Guid, segment.BaselineText?.Text ?? "",
        Alternatives(segment.FreeTranslation), Alternatives(segment.LiteralTranslation),
        segment.NotesOS.Select(note => note.Guid).ToArray(),
        Enumerable.Range(0, segment.AnalysesRS.Count)
            .Where(index => segment.AnalysesRS[index] is IWfiAnalysis or IWfiGloss)
            .Select(index => (segment.AnalysesRS[index].Guid, new AnalysisOccurrence(segment, index).BaselineText.Text))
            .ToArray());

    private static IReadOnlyList<(int Ws, string Text)> Alternatives(IMultiAccessorBase value) =>
        value.AvailableWritingSystemIds.Order()
            .Select(ws => (ws, value.get_String(ws).Text ?? "")).Where(item => item.Item2.Length > 0).ToArray();

    // How many uses of each word choice the whole paragraph lost, so that a choice that moved is not counted.
    private static Dictionary<Guid, int> Missing(IReadOnlyList<Segment> before, IReadOnlyList<Segment> remaining)
    {
        var missing = before.SelectMany(segment => segment.Analyses).GroupBy(item => item.Id)
            .ToDictionary(group => group.Key, group => group.Count());
        foreach (var (id, _) in remaining.SelectMany(segment => segment.Analyses))
            if (missing.TryGetValue(id, out var count))
                missing[id] = count - 1;
        return missing;
    }

    // The words of each kept segment whose own choice is gone.
    private static List<ParagraphAnnotations.LostWords> LostChoices(IReadOnlyList<Segment> before,
        IReadOnlyList<Segment> remaining) =>
        KeptLosses(before, remaining).GroupBy(item => item.Segment)
            .Select(group => new ParagraphAnnotations.LostWords(group.Key.Id, group.Key.Text,
                string.Join(" ", group.Select(item => item.Word))))
            .ToList();

    private static IEnumerable<(Segment Segment, Guid Id, string Word)> KeptLosses(IReadOnlyList<Segment> before,
        IReadOnlyList<Segment> remaining)
    {
        var missing = Missing(before, remaining);
        var after = remaining.ToDictionary(segment => segment.Id);
        foreach (var segment in before)
        {
            if (!after.TryGetValue(segment.Id, out var now)) continue;
            var still = now.Analyses.GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.Count());
            foreach (var (id, word) in segment.Analyses)
            {
                if (still.GetValueOrDefault(id) > 0) still[id]--;
                else if (missing[id] > 0)
                {
                    missing[id]--;
                    yield return (segment, id, word);
                }
            }
        }
    }

    // In the order of "removed". Where it cannot be told which holder's copy survived, every holder is named.
    private static List<string>[] Lost(IReadOnlyList<Segment> before, IReadOnlyList<Segment> removed,
        IReadOnlyList<Segment> remaining)
    {
        var missing = Missing(before, remaining);
        foreach (var (_, id, _) in KeptLosses(before, remaining))
            missing[id]--;
        var notes = remaining.SelectMany(segment => segment.Notes).ToHashSet();
        var free = Unmoved(before, removed, remaining, segment => segment.FreeTranslation);
        var literal = Unmoved(before, removed, remaining, segment => segment.LiteralTranslation);
        return removed.Select(segment =>
        {
            var lost = new List<string>();
            if (segment.FreeTranslation.Any(free.Contains)) lost.Add("free translation");
            if (segment.LiteralTranslation.Any(literal.Contains)) lost.Add("literal translation");
            if (segment.Notes.Any(note => !notes.Contains(note))) lost.Add("note");
            if (segment.Analyses.Any(item => missing[item.Id] > 0)) lost.Add("chosen analysis");
            return lost;
        }).ToArray();
    }

    // The translations of removed segments that did not arrive in a remaining segment as often as they were held.
    private static HashSet<(int Ws, string Text)> Unmoved(IReadOnlyList<Segment> before, IReadOnlyList<Segment> removed,
        IReadOnlyList<Segment> remaining, Func<Segment, IReadOnlyList<(int Ws, string Text)>> field)
    {
        var earlier = before.ToDictionary(segment => segment.Id, field);
        var now = remaining.SelectMany(segment => field(segment).Select(item => (item.Ws,
            Was: earlier.GetValueOrDefault(segment.Id)?.FirstOrDefault(old => old.Ws == item.Ws).Text ?? "",
            Now: item.Text))).ToArray();
        return removed.SelectMany(field).GroupBy(item => item)
            .Where(group => now.Where(item => item.Ws == group.Key.Ws).Sum(item =>
                Math.Max(0, Occurrences(item.Now, group.Key.Text) - Occurrences(item.Was, group.Key.Text))) < group.Count())
            .Select(group => group.Key).ToHashSet();
    }

    private static int Occurrences(string value, string part)
    {
        var count = 0;
        for (var at = value.IndexOf(part, StringComparison.Ordinal); at >= 0;
             at = value.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string Short(string text) => text.Length <= TextShown ? text.Trim() : text[..TextShown].Trim() + "...";
}
