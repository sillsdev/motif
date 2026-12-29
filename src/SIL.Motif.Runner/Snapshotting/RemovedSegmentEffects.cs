using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// Lists the segments LibLCM removes when a Proposal edits or removes paragraphs, and warns about the translations, notes
/// and chosen analyses the paragraph loses with them. LibLCM decides which segments go, so both are read from the
/// paragraphs before and after the operations.
/// </summary>
public static class RemovedSegmentEffects
{
    private const int NamedInWarning = 10;
    private const int TextShown = 60;

    /// <summary>One segment's text and work as they were before the operations.</summary>
    public sealed record Segment(Guid Id, string Text, IReadOnlyList<(int Ws, string Text)> FreeTranslation,
        IReadOnlyList<(int Ws, string Text)> LiteralTranslation, IReadOnlyList<Guid> Notes, IReadOnlyList<Guid> Analyses);

    /// <summary>The segments of each existing paragraph that <paramref name="proposal"/> may change.</summary>
    public static IReadOnlyList<(Guid Paragraph, IReadOnlyList<Segment> Segments)> Read(LcmCache cache, Proposal proposal) =>
        DeletedObjectFootprint.Roots(cache, proposal)
            .SelectMany(OwnedGraphGuard.Members)
            .OfType<IStTxtPara>()
            .DistinctBy(paragraph => paragraph.Guid)
            .OrderBy(paragraph => paragraph.Guid)
            .Select(paragraph => (paragraph.Guid, (IReadOnlyList<Segment>)paragraph.SegmentsOS.Select(Capture).ToArray()))
            .ToArray();

    /// <summary>Appends an effect for every paragraph that lost a segment since <paramref name="before"/>.</summary>
    public static void Append(IReadOnlyList<(Guid Paragraph, IReadOnlyList<Segment> Segments)> before, LcmCache cache,
        List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        foreach (var (paragraphId, segments) in before)
        {
            var removed = segments.Where(segment => !repository.IsValidObjectId(segment.Id)).ToArray();
            if (removed.Length == 0) continue;
            var remaining = repository.TryGetObject(paragraphId, out var item) && item is IStTxtPara paragraph
                ? paragraph.SegmentsOS.Select(Capture).ToArray()
                : [];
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
        segment.AnalysesRS.Where(analysis => analysis is IWfiAnalysis or IWfiGloss).Select(analysis => analysis.Guid).ToArray());

    private static IReadOnlyList<(int Ws, string Text)> Alternatives(IMultiAccessorBase value) =>
        value.AvailableWritingSystemIds.Order()
            .Select(ws => (ws, value.get_String(ws).Text ?? "")).Where(item => item.Item2.Length > 0).ToArray();

    // What each removed segment held that is gone, in the order of "removed". A word choice is counted across the
    // paragraph, and a translation has moved only where a remaining segment's own one grew to contain it.
    private static List<string>[] Lost(IReadOnlyList<Segment> before, IReadOnlyList<Segment> removed,
        IReadOnlyList<Segment> remaining)
    {
        var missing = before.SelectMany(segment => segment.Analyses).GroupBy(id => id)
            .ToDictionary(group => group.Key, group => group.Count());
        foreach (var id in remaining.SelectMany(segment => segment.Analyses))
            if (missing.TryGetValue(id, out var count))
                missing[id] = count - 1;
        var notes = remaining.SelectMany(segment => segment.Notes).ToHashSet();
        var free = Arrivals(before, remaining, segment => segment.FreeTranslation);
        var literal = Arrivals(before, remaining, segment => segment.LiteralTranslation);
        return removed.Select(segment =>
        {
            var lost = new List<string>();
            if (!Arrived(segment.FreeTranslation, free)) lost.Add("free translation");
            if (!Arrived(segment.LiteralTranslation, literal)) lost.Add("literal translation");
            if (segment.Notes.Any(note => !notes.Contains(note))) lost.Add("note");
            var analyses = false;
            foreach (var id in segment.Analyses)
            {
                if (missing[id] <= 0) continue;
                missing[id]--;
                analyses = true;
            }
            if (analyses) lost.Add("chosen analysis");
            return lost;
        }).ToArray();
    }

    // The text of each remaining segment's translation that the operations changed, with what it read before.
    private static List<(int Ws, string Was, string Now)> Arrivals(IReadOnlyList<Segment> before,
        IReadOnlyList<Segment> remaining, Func<Segment, IReadOnlyList<(int Ws, string Text)>> field)
    {
        var earlier = before.ToDictionary(segment => segment.Id, field);
        return remaining.SelectMany(segment => field(segment).Select(item => (item.Ws,
                Was: earlier.GetValueOrDefault(segment.Id)?.FirstOrDefault(old => old.Ws == item.Ws).Text ?? "",
                Now: item.Text)))
            .Where(item => item.Was != item.Now).ToList();
    }

    // Each arrival is used once, so two removed segments with the same words need them to arrive twice.
    private static bool Arrived(IReadOnlyList<(int Ws, string Text)> had, List<(int Ws, string Was, string Now)> arrivals)
    {
        var all = true;
        foreach (var (ws, text) in had)
        {
            var index = arrivals.FindIndex(item => item.Ws == ws && Occurrences(item.Now, text) > Occurrences(item.Was, text));
            if (index < 0)
            {
                all = false;
                continue;
            }
            var (_, was, now) = arrivals[index];
            arrivals[index] = (ws, was + "\n" + text, now);
        }
        return all;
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
