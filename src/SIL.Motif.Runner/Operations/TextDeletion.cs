using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>What deleting one Text would remove, keep and unlink, read without changing the project.</summary>
public sealed class TextDeletion
{
    private const string Translation = "translation";
    private const string SegmentNote = "note";
    private const string ChosenAnalysis = "chosen analysis";
    private const string Tag = "tag";
    private const string Chart = "chart";

    private static readonly Regex GuidText = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    private static readonly Regex WordText = new(@"[\p{L}\p{M}\p{N}'’\-]+", RegexOptions.CultureInvariant);

    /// <summary>A wordform of the Text that stays, and why.</summary>
    internal sealed record KeptWord(IWfiWordform Word, string Why, bool InNoText);

    private TextDeletion(IText text) => Text = text;

    internal IText Text { get; }

    /// <summary>A person's work that goes with the Text, one row per object and kind.</summary>
    public IReadOnlyList<(Guid Id, string Kind)> Work { get; private init; } = [];

    internal IReadOnlyList<IWfiWordform> Removed { get; private init; } = [];
    internal IReadOnlyList<KeptWord> Kept { get; private init; } = [];
    internal IReadOnlyList<(ICmObject From, string Name)> Links { get; private init; } = [];
    internal IReadOnlyList<(IStTxtPara Paragraph, string Name)> Hyperlinks { get; private init; } = [];
    internal IReadOnlyList<IDsConstChart> Charts { get; private init; } = [];

    /// <summary>The person's work that goes, counted by kind, such as <c>2 note, 1 tag</c>.</summary>
    public string WorkCounts => string.Join(", ", Work.GroupBy(item => item.Kind, StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Count()} {group.Key}"));

    /// <summary>Plans the deletion of <paramref name="text"/>.</summary>
    public static TextDeletion Of(LcmCache cache, IText text)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(text);
        var charts = (cache.LangProject.DiscourseDataOA?.ChartsOC.OfType<IDsConstChart>() ?? [])
            .Where(chart => text.ContentsOA is { } contents && chart.BasedOnRA?.Guid == contents.Guid)
            .OrderBy(chart => chart.Guid).ToArray();
        var graph = OwnedGraphGuard.Members(text).Concat(charts.SelectMany(OwnedGraphGuard.Members)).ToArray();
        var going = graph.Select(item => item.Guid).ToHashSet();
        var paragraphs = text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>().ToArray() ?? [];

        var (removed, kept) = Words(cache, paragraphs, going);
        var links = graph.SelectMany(item => item.ReferringObjects)
            .Where(from => !going.Contains(from.Guid) && !Within(from, going))
            .GroupBy(from => from.Guid).Select(group => group.First()).OrderBy(from => from.Guid)
            .Select(from => (from, RemovedObjectNames.Of(from))).ToArray();
        var hyperlinks = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().AllInstances()
            .Where(paragraph => !going.Contains(paragraph.Guid) && LinkRuns(paragraph, going).Any())
            .OrderBy(paragraph => paragraph.Guid)
            .Select(paragraph => (paragraph, RemovedObjectNames.Of(paragraph.Owner?.Owner ?? paragraph))).ToArray();

        return new TextDeletion(text)
        {
            Work = PersonWork(cache, text, paragraphs, charts),
            Removed = removed,
            Kept = kept,
            Links = links,
            Hyperlinks = hyperlinks,
            Charts = charts,
        };
    }

    /// <summary>Removes the charts, hyperlinks, Text and words this plan lists, in the open unit of work.</summary>
    internal void Execute(LcmCache cache)
    {
        var going = OwnedGraphGuard.Members(Text).Concat(Charts.SelectMany(OwnedGraphGuard.Members))
            .Select(item => item.Guid).ToHashSet();
        foreach (var (paragraph, _) in Hyperlinks)
        {
            var builder = paragraph.Contents.GetBldr();
            foreach (var (start, end) in LinkRuns(paragraph, going).ToArray())
                builder.SetStrPropValue(start, end, (int)FwTextPropType.ktptObjData, null);
            paragraph.Contents = builder.GetString();
        }
        foreach (var chart in Charts)
            if (chart.IsValidObject) cache.DomainDataByFlid.DeleteObj(chart.Hvo);
        cache.DomainDataByFlid.DeleteObj(Text.Hvo);
        foreach (var word in Removed)
            if (word.IsValidObject) cache.DomainDataByFlid.DeleteObj(word.Hvo);
    }

    private static bool Within(ICmObject item, IReadOnlySet<Guid> ids)
    {
        for (var above = item; above is not null; above = above.Owner)
            if (ids.Contains(above.Guid)) return true;
        return false;
    }

    private static IEnumerable<(int Start, int End)> LinkRuns(IStTxtPara paragraph, IReadOnlySet<Guid> ids)
    {
        var contents = paragraph.Contents;
        for (var run = 0; run < (contents?.RunCount ?? 0); run++)
        {
            var data = contents!.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData);
            if (string.IsNullOrEmpty(data) || data[0] != (char)FwObjDataTypes.kodtExternalPathName ||
                !GuidText.Matches(data).Any(match => ids.Contains(Guid.Parse(match.Value)))) continue;
            contents.GetBoundsOfRun(run, out var start, out var end);
            yield return (start, end);
        }
    }

    private static (IReadOnlyList<IWfiWordform> Removed, IReadOnlyList<KeptWord> Kept) Words(
        LcmCache cache, IReadOnlyList<IStTxtPara> paragraphs, IReadOnlySet<Guid> going)
    {
        var held = paragraphs.SelectMany(paragraph => paragraph.SegmentsOS)
            .SelectMany(segment => segment.AnalysesRS).Select(analysis => analysis.Wordform)
            .OfType<IWfiWordform>().ToDictionary(word => word.Guid);
        // A wordform nothing refers to any more can still spell a word only this Text holds.
        var spelled = paragraphs.SelectMany(paragraph => WordText.Matches(paragraph.Contents?.Text ?? ""))
            .Select(match => match.Value.Normalize(System.Text.NormalizationForm.FormD))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var word in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
            if (!held.ContainsKey(word.Guid) && !Graph(word).Any(item => item.ReferringObjects.Any()) &&
                spelled.Contains(Form(word).Normalize(System.Text.NormalizationForm.FormD)))
                held[word.Guid] = word;

        var assistantId = MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, MotifAssistantAgent.Name,
            MotifAssistantAgent.Version);
        var assistant = cache.ServiceLocator.ObjectRepository.TryGetObject(assistantId, out var found)
            ? found as ICmAgent : null;
        var person = cache.LangProject.DefaultUserAgent;
        var removed = new List<IWfiWordform>();
        var kept = new List<KeptWord>();
        foreach (var word in held.Values.OrderBy(word => word.Guid))
        {
            var graph = Graph(word).ToArray();
            var own = graph.Select(item => item.Guid).ToHashSet();
            var outside = graph.SelectMany(item => item.ReferringObjects)
                .Where(from => !going.Contains(from.Guid) && !Within(from, going) && !own.Contains(from.Guid))
                .ToArray();
            var elsewhere = outside.OfType<ISegment>().Any(segment => Counted(segment));
            string? why = null;
            if (outside.OfType<ISegment>().Any()) why = elsewhere ? "it stands in another Text" : "a Text Motif wrote holds it";
            else if (outside.Length > 0) why = "the project refers to it: " + RemovedObjectNames.Of(outside[0]);
            else if (word.AnalysesOC.Any(analysis => analysis.GetAgentOpinion(person) != Opinions.noopinion))
                why = "a person approves or disapproves an analysis of it";
            else if (word.SpellingStatus != 0) why = "a person set its spelling status";
            else if (assistant is not null &&
                word.AnalysesOC.Any(analysis => analysis.GetAgentOpinion(assistant) == Opinions.approves))
                why = "Motif's assistant approves an analysis of it";
            if (why is null) removed.Add(word);
            else kept.Add(new KeptWord(word, why, !elsewhere));
        }
        return (removed, kept);
    }

    private static IEnumerable<ICmObject> Graph(IWfiWordform word) => word.AllOwnedObjects.Prepend(word);

    private static bool Counted(ISegment segment) => segment.Owner?.Owner?.Owner is not IText text ||
        !MotifGenre.Holds(text) && !MotifGenre.Lost(text);

    internal static string Form(IWfiWordform word) => word.Form.BestVernacularAlternative?.Text ?? "";

    private static IReadOnlyList<(Guid, string)> PersonWork(LcmCache cache, IText text,
        IReadOnlyList<IStTxtPara> paragraphs, IReadOnlyList<IDsConstChart> charts)
    {
        var work = new List<(Guid, string)>();
        var person = cache.LangProject.DefaultUserAgent;
        foreach (var segment in paragraphs.SelectMany(paragraph => paragraph.SegmentsOS))
        {
            if (Written(segment.FreeTranslation) || Written(segment.LiteralTranslation))
                work.Add((segment.Guid, Translation));
            work.AddRange(segment.NotesOS.Select(note => (note.Guid, SegmentNote)));
            // A choice the parser or the assistant made is no person's work.
            work.AddRange(segment.AnalysesRS.Select(item => item.Analysis).OfType<IWfiAnalysis>()
                .Where(analysis => analysis.GetAgentOpinion(person) == Opinions.approves)
                .Select(analysis => (analysis.Guid, ChosenAnalysis)));
        }
        work.AddRange(paragraphs.SelectMany(paragraph => paragraph.TranslationsOC)
            .Where(translation => Written(translation.Translation)).Select(translation => (translation.Guid, Translation)));
        work.AddRange((text.ContentsOA?.TagsOC ?? Enumerable.Empty<ITextTag>())
            .Where(tag => tag.TagRA?.Owner?.Guid != MotifTags.GroupId).Select(tag => (tag.Guid, Tag)));
        work.AddRange(charts.Select(chart => (chart.Guid, Chart)));
        return work.Distinct().OrderBy(item => item.Item1).ThenBy(item => item.Item2, StringComparer.Ordinal).ToArray();
    }

    private static bool Written(ITsMultiString value)
    {
        for (var index = 0; index < value.StringCount; index++)
            if (!string.IsNullOrEmpty(value.GetStringFromIndex(index, out _).Text)) return true;
        return false;
    }
}
