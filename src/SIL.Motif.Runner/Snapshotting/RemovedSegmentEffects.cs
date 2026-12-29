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
/// Lists the segments LibLCM removes when a Proposal edits or removes paragraphs, and warns about translations, notes and
/// chosen analyses that are on no remaining segment of the paragraph. LibLCM decides which segments go, so both are read
/// from the paragraphs before and after the operations.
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
            var work = removed.Select(segment => new
                {
                    segmentId = CanonicalId.FromGuid(segment.Id).Value,
                    text = segment.Text,
                    holds = Lost(segment, remaining),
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

    // LibLCM joins a removed segment's translations and notes onto a neighbour, so those are not lost.
    private static List<string> Lost(Segment segment, IReadOnlyList<Segment> remaining)
    {
        var lost = new List<string>();
        bool Gone(IEnumerable<(int Ws, string Text)> had, Func<Segment, IReadOnlyList<(int Ws, string Text)>> field) =>
            had.Any(item => !remaining.SelectMany(field).Any(kept => kept.Ws == item.Ws && kept.Text.Contains(item.Text, StringComparison.Ordinal)));
        if (Gone(segment.FreeTranslation, kept => kept.FreeTranslation)) lost.Add("free translation");
        if (Gone(segment.LiteralTranslation, kept => kept.LiteralTranslation)) lost.Add("literal translation");
        if (segment.Notes.Except(remaining.SelectMany(kept => kept.Notes)).Any()) lost.Add("note");
        if (segment.Analyses.Except(remaining.SelectMany(kept => kept.Analyses)).Any()) lost.Add("chosen analysis");
        return lost;
    }

    private static string Short(string text) => text.Length <= TextShown ? text.Trim() : text[..TextShown].Trim() + "...";
}
