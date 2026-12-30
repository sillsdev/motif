using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Responses;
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
    private const string MediaFile = "media file";
    private const string TimeAlignedSegment = "time-aligned segment";
    private const string Speaker = "speaker";
    private const string IncomingLink = "incoming link";
    private const string Hyperlink = "hyperlink";

    /// <summary>How many of each kind the Dry Run's summary shows; the effect lists them all.</summary>
    internal const int Shown = 10;

    private static readonly Regex GuidText = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    private static readonly Regex WordText = new(@"[\p{L}\p{M}\p{N}'’\-]+", RegexOptions.CultureInvariant);

    /// <summary>A wordform of the Text that stays, and why.</summary>
    internal sealed record KeptWord(IWfiWordform Word, string Why, bool InNoText);

    private TextDeletion(IText text) => Text = text;

    internal IText Text { get; }

    /// <summary>A person's work that goes with the Text, one row per object and kind.</summary>
    public IReadOnlyList<(Guid Id, string Kind)> Work { get; private init; } = [];

    /// <summary>Whether any wordform standing in this Text has a person's opinion on an analysis.</summary>
    public bool HasHumanApprovedWords { get; private init; }

    /// <summary>
    /// Whether an agent may Apply deletion: explicitly Motif-owned corpus Text, not internal storage,
    /// zero person work, and zero human-judged wordforms.
    /// </summary>
    public bool CanAgentDelete =>
        MotifCorpusGenre.Holds(Text) &&
        !MotifGenre.Holds(Text) &&
        !MotifGenre.Lost(Text) &&
        Work.Count == 0 &&
        !HasHumanApprovedWords &&
        Links.Count == 0 &&
        Hyperlinks.Count == 0;

    internal IReadOnlyList<IWfiWordform> Removed { get; private init; } = [];
    internal IReadOnlyList<KeptWord> Kept { get; private init; } = [];
    internal IReadOnlyList<(ICmObject From, string Name)> Links { get; private init; } = [];
    internal IReadOnlyList<(IStTxtPara Paragraph, string Name)> Hyperlinks { get; private init; } = [];
    internal IReadOnlyList<IDsConstChart> Charts { get; private init; } = [];

    /// <summary>The person's work that goes, counted by kind, such as <c>2 note, 1 tag</c>.</summary>
    public string WorkCounts => string.Join(", ", Work.GroupBy(item => item.Kind, StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Count()} {group.Key}"));

    /// <summary>Plans the deletion of <paramref name="text"/>.</summary>
    public static TextDeletion Of(LcmCache cache, IText text, IReadOnlySet<Guid>? alsoGoing = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(text);
        var charts = (cache.LangProject.DiscourseDataOA?.ChartsOC.OfType<IDsConstChart>() ?? [])
            .Where(chart => text.ContentsOA is { } contents && chart.BasedOnRA?.Guid == contents.Guid)
            .OrderBy(chart => chart.Guid).ToArray();
        var graph = OwnedGraphGuard.Members(text).Concat(charts.SelectMany(OwnedGraphGuard.Members)).ToArray();
        var going = graph.Select(item => item.Guid).ToHashSet();
        var paragraphs = text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>().ToArray() ?? [];

        var (removed, kept) = Words(cache, paragraphs, going, alsoGoing ?? new HashSet<Guid>());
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
            Work = PersonWork(cache, text, paragraphs, charts, links, hyperlinks),
            HasHumanApprovedWords = AnyHumanJudgedWord(cache, paragraphs),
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
        LcmCache cache, IReadOnlyList<IStTxtPara> paragraphs, IReadOnlySet<Guid> going, IReadOnlySet<Guid> alsoGoing)
    {
        var held = paragraphs.SelectMany(paragraph => paragraph.SegmentsOS)
            .SelectMany(segment => segment.AnalysesRS).Select(analysis => analysis.Wordform)
            .OfType<IWfiWordform>().DistinctBy(word => word.Guid).ToDictionary(word => word.Guid);
        // A wordform nothing refers to any more can still spell a word only this Text holds.
        var spelled = Spellings(paragraphs);
        // A paragraph nobody has segmented refers to no wordform, so only its letters show that it holds one.
        var spelledElsewhere = Spellings(cache.ServiceLocator.GetInstance<IStTxtParaRepository>().AllInstances()
            .Where(paragraph => paragraph.Owner?.Owner is IText other && !going.Contains(other.Guid) &&
                !alsoGoing.Contains(other.Guid) && !MotifGenre.Holds(other) && !MotifGenre.Lost(other)));
        foreach (var word in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
            if (!held.ContainsKey(word.Guid) && !Graph(word).Any(item => item.ReferringObjects.Any()) &&
                spelled.Contains(Spelling(word)))
                held[word.Guid] = word;

        var assistantId = MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, MotifAssistantAgent.Name,
            MotifAssistantAgent.Version);
        var assistant = cache.ServiceLocator.ObjectRepository.TryGetObject(assistantId, out var found)
            ? found as ICmAgent : null;
        var people = HumanAgents(cache);
        var removed = new List<IWfiWordform>();
        var kept = new List<KeptWord>();
        foreach (var word in held.Values.OrderBy(word => word.Guid))
        {
            var graph = Graph(word).ToArray();
            var own = graph.Select(item => item.Guid).ToHashSet();
            var outside = graph.SelectMany(item => item.ReferringObjects)
                .Where(from => !going.Contains(from.Guid) && !Within(from, going) && !own.Contains(from.Guid))
                .ToArray();
            // A later operation of the same Proposal deletes the only other holders, so it decides.
            if (outside.Length > 0 && outside.All(from => from is ISegment segment &&
                    segment.Owner?.Owner?.Owner is IText other && alsoGoing.Contains(other.Guid)))
                continue;
            var elsewhere = outside.OfType<ISegment>().Any(segment => Counted(segment) &&
                !(segment.Owner?.Owner?.Owner is IText other && alsoGoing.Contains(other.Guid)));
            var spelledThere = spelledElsewhere.Contains(Spelling(word));
            string? why = null;
            if (outside.OfType<ISegment>().Any()) why = elsewhere ? "it stands in another Text" : "a Text Motif wrote holds it";
            else if (outside.Length > 0) why = "the project refers to it: " + RemovedObjectNames.Of(outside[0]);
            else if (word.AnalysesOC.Any(analysis => people.Any(person => analysis.GetAgentOpinion(person) != Opinions.noopinion)))
                why = "a person approves or disapproves an analysis of it";
            else if (word.SpellingStatus != 0) why = "a person set its spelling status";
            else if (assistant is not null &&
                word.AnalysesOC.Any(analysis => analysis.GetAgentOpinion(assistant) != Opinions.noopinion))
                why = "Motif's assistant approves or disapproves an analysis of it";
            else if (spelledThere) why = "another Text spells it";
            if (why is null) removed.Add(word);
            else kept.Add(new KeptWord(word, why, !elsewhere && !spelledThere));
        }
        return (removed, kept);
    }

    private static HashSet<string> Spellings(IEnumerable<IStTxtPara> paragraphs) => paragraphs
        .SelectMany(paragraph => WordText.Matches(paragraph.Contents?.Text ?? ""))
        .Select(match => match.Value.Normalize(System.Text.NormalizationForm.FormD))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string Spelling(IWfiWordform word) => Form(word).Normalize(System.Text.NormalizationForm.FormD);

    private static IEnumerable<ICmObject> Graph(IWfiWordform word) => word.AllOwnedObjects.Prepend(word);

    private static bool Counted(ISegment segment) => segment.Owner?.Owner?.Owner is not IText text ||
        !MotifGenre.Holds(text) && !MotifGenre.Lost(text);

    internal static string Form(IWfiWordform word) => word.Form.BestVernacularAlternative?.Text ?? "";

    private static ICmAgent[] HumanAgents(LcmCache cache) =>
        cache.LangProject.AnalyzingAgentsOC
            .Where(agent => agent.Human)
            .Prepend(cache.LangProject.DefaultUserAgent)
            .OfType<ICmAgent>()
            .DistinctBy(agent => agent.Guid)
            .ToArray();

    private static bool AnyHumanJudgedWord(LcmCache cache, IReadOnlyList<IStTxtPara> paragraphs)
    {
        var people = HumanAgents(cache);
        return paragraphs.SelectMany(paragraph => paragraph.SegmentsOS)
            .SelectMany(segment => segment.AnalysesRS).Select(analysis => analysis.Wordform)
            .OfType<IWfiWordform>().DistinctBy(word => word.Guid)
            .Any(word => word.AnalysesOC.Any(analysis =>
                people.Any(person => analysis.GetAgentOpinion(person) != Opinions.noopinion)));
    }

    private static IReadOnlyList<(Guid, string)> PersonWork(LcmCache cache, IText text,
        IReadOnlyList<IStTxtPara> paragraphs, IReadOnlyList<IDsConstChart> charts,
        IReadOnlyList<(ICmObject From, string Name)> links,
        IReadOnlyList<(IStTxtPara Paragraph, string Name)> hyperlinks)
    {
        var work = new List<(Guid, string)>();
        var people = HumanAgents(cache);
        foreach (var segment in paragraphs.SelectMany(paragraph => paragraph.SegmentsOS))
        {
            if (Written(segment.FreeTranslation) || Written(segment.LiteralTranslation))
                work.Add((segment.Guid, Translation));
            if (Aligned(segment))
                work.Add((segment.Guid, TimeAlignedSegment));
            if (segment.SpeakerRA is { } speaker)
                work.Add((speaker.Guid, Speaker));
            work.AddRange(segment.NotesOS.Select(note => (note.Guid, SegmentNote)));
            // A choice the parser or the assistant made is no person's work.
            work.AddRange(segment.AnalysesRS.Select(item => item.Analysis).OfType<IWfiAnalysis>()
                .Where(analysis => people.Any(person => analysis.GetAgentOpinion(person) == Opinions.approves))
                .Select(analysis => (analysis.Guid, ChosenAnalysis)));
        }
        work.AddRange(paragraphs.SelectMany(paragraph => paragraph.TranslationsOC)
            .Where(translation => Written(translation.Translation)).Select(translation => (translation.Guid, Translation)));
        work.AddRange((text.MediaFilesOA?.MediaURIsOC ?? Enumerable.Empty<ICmMediaURI>()).Select(media => (media.Guid, MediaFile)));
        work.AddRange((text.ContentsOA?.TagsOC ?? Enumerable.Empty<ITextTag>())
            .Where(tag => tag.TagRA?.Owner?.Guid != MotifTags.GroupId).Select(tag => (tag.Guid, Tag)));
        work.AddRange(charts.Select(chart => (chart.Guid, Chart)));
        work.AddRange(links.Select(link => (link.From.Guid, IncomingLink)));
        work.AddRange(hyperlinks.Select(link => (link.Paragraph.Guid, Hyperlink)));
        return work.Distinct().OrderBy(item => item.Item1).ThenBy(item => item.Item2, StringComparer.Ordinal).ToArray();
    }

    private static bool Written(ITsMultiString value) => Said(value) is not null;

    private static string? Said(ITsMultiString value)
    {
        for (var index = 0; index < value.StringCount; index++)
            if (value.GetStringFromIndex(index, out _).Text is { Length: > 0 } said) return said;
        return null;
    }

    private IEnumerable<ISegment> Segments => (Text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
        .SelectMany(paragraph => paragraph.SegmentsOS);

    /// <summary>The media, time alignment and unjudged analyses that go, one row per object.</summary>
    internal IEnumerable<(Guid Id, string What)> Carried() =>
        (Text.MediaFilesOA?.MediaURIsOC.Select(media => (media.Guid, "media file " + media.MediaURI)) ?? [])
        .Concat(Segments.Where(Aligned).Select(segment => (segment.Guid, "time-aligned segment")))
        .Concat(Removed.SelectMany(word => word.AnalysesOC).SelectMany(analysis => analysis.MeaningsOC
            .Select(gloss => (gloss.Guid, "unjudged gloss"))
            .Prepend((analysis.Guid, "unjudged analysis"))));

    private IEnumerable<string> MediaFiles =>
        Text.MediaFilesOA?.MediaURIsOC.Select(media => media.MediaURI) ?? [];

    private IEnumerable<string> Translations => Segments
        .SelectMany(segment => new[] { Said(segment.FreeTranslation), Said(segment.LiteralTranslation) })
        .Concat((Text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
            .SelectMany(paragraph => paragraph.TranslationsOC).Select(item => Said(item.Translation)))
        .OfType<string>();

    private IEnumerable<ICmObject> Notes => Segments.SelectMany(segment => segment.NotesOS);

    private IEnumerable<ITextTag> Tags => (Text.ContentsOA?.TagsOC ?? Enumerable.Empty<ITextTag>())
        .Where(tag => tag.TagRA?.Owner?.Guid != MotifTags.GroupId);

    /// <summary>The Dry Run's warning: who may Apply, and how many of each kind of work goes, zeros left out.</summary>
    internal string Warning()
    {
        var goes = new (int Count, string One, string Many)[]
        {
            (Translations.Count(), "translation", "translations"),
            (Notes.Count(), "note", "notes"),
            (MediaFiles.Count(), "media file", "media files"),
            (Segments.Count(Aligned), "time-aligned segment", "time-aligned segments"),
            (Work.Count(item => item.Kind == ChosenAnalysis), "approved word choice", "approved word choices"),
            (Tags.Count(), "tag", "tags"),
            (Charts.Count, "chart", "charts"),
        }.Where(kind => kind.Count > 0).Select(kind => $"{kind.Count} {(kind.Count == 1 ? kind.One : kind.Many)}").ToArray();
        if (CanAgentDelete)
            return $"{DryRunWarningMarkers.TextDeletion}: Motif-owned corpus Text \"{Said(Text.Name)}\" has no " +
                "human-approved words or person work; an agent may Apply this deletion.";
        return $"{DryRunWarningMarkers.TextDeletion}: only a person may Apply the deletion of Text \"{Said(Text.Name)}\"." +
            (goes.Length == 0 ? "" : $" With it go {string.Join(", ", goes)}.");
    }

    /// <summary>What a person should read before applying: the Text's own record, then each kind that goes with it.</summary>
    internal string Describe()
    {
        var said = new List<string> { $"Text \"{Said(Text.Name)}\"." };
        if (Said(Text.Source) is { } source) said.Add($"Source: {source}.");
        if (Said(Text.Description) is { } description) said.Add($"Description: {description}.");
        if (Text.GenresRC.Count > 0) said.Add($"Genres: {string.Join(", ", Text.GenresRC.Select(genre => Said(genre.Name)))}.");
        var segments = Segments.ToArray();
        var paragraphs = Text.ContentsOA?.ParagraphsOS.Count ?? 0;
        var words = segments.Sum(segment => segment.AnalysesRS.Count(item => item.Wordform is not null));
        said.Add($"{paragraphs} paragraphs, {words} words.");
        void Kind(string one, string many, IEnumerable<string?> items)
        {
            var all = items.ToArray();
            if (all.Length == 0) return;
            said.Add($"{all.Length} {(all.Length == 1 ? one : many)}: {string.Join("; ", all.Take(Shown))}" +
                (all.Length > Shown ? "; and more." : "."));
        }
        Kind("media file", "media files", MediaFiles);
        Kind("time-aligned segment", "time-aligned segments",
            segments.Where(Aligned).Select(segment => $"{segment.BeginTimeOffset}-{segment.EndTimeOffset}"));
        Kind("speaker", "speakers", segments.Select(segment => segment.SpeakerRA).OfType<ICmPerson>()
            .DistinctBy(speaker => speaker.Guid).Select(speaker => Said(speaker.Name)));
        Kind("translation", "translations", Translations);
        Kind("note", "notes", Segments.SelectMany(segment => segment.NotesOS).Select(note => Said(note.Content)));
        Kind("tag", "tags", Tags.Select(tag => tag.TagRA is { } named ? Said(named.Name) : null));
        Kind("chart", "charts", Charts.Select(chart => Said(chart.Name)));
        Kind("record linking to it", "records linking to it", Links.Select(link => link.Name));
        var analyses = Removed.SelectMany(word => word.AnalysesOC.Select(analysis => (Word: word, Analysis: analysis))).ToArray();
        Kind("unjudged analysis", "unjudged analyses", analyses.Select(item => Form(item.Word)));
        Kind("unjudged gloss", "unjudged glosses", analyses.SelectMany(item => item.Analysis.MeaningsOC)
            .Select(gloss => Said(gloss.Form)));
        return string.Join(" ", said);
    }

    private static bool Aligned(ISegment segment) =>
        !string.IsNullOrEmpty(segment.BeginTimeOffset) || !string.IsNullOrEmpty(segment.EndTimeOffset);
}
