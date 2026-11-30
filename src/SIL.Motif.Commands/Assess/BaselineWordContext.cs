using SIL.LCModel;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Assess;

/// <summary>The complete analysis context of selected forms in one already loaded Baseline.</summary>
internal sealed record BaselineWordContext(
    IReadOnlyDictionary<string, IReadOnlyList<ParserReading>> Analyses,
    IReadOnlyDictionary<string, string> WordLinks,
    IReadOnlySet<string> PresentWords)
{
    internal IReadOnlyDictionary<string, string?> WordWritingSystems { get; init; } = new Dictionary<string, string?>();

    /// <summary>The other-vernacular spelling of each wordform, keyed by its default spelling.</summary>
    internal IReadOnlyDictionary<string, string> ScriptSpellings { get; init; } = new Dictionary<string, string>();

    /// <summary>Projects all opinions and links before the caller disposes its Baseline cache.</summary>
    internal static BaselineWordContext Read(LcmCache cache, SavedProjectNavigation navigation, IReadOnlyList<string> words)
    {
        var forms = ApprovedMorphologyReader.FormsOf(words);
        return Read(cache, navigation, words, ApprovedMorphologyReader.Read(cache, forms),
            ApprovedMorphologyReader.ReadDisapproved(cache, forms), ApprovedMorphologyReader.ReadCandidates(cache, forms));
    }

    /// <summary>Names already captured opinions from the same loaded cache without reading them again.</summary>
    internal static BaselineWordContext Read(LcmCache cache, SavedProjectNavigation navigation, IReadOnlyList<string> words,
        IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> approved,
        IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> rejected,
        IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> candidates)
    {
        var analyses = words.ToDictionary(word => word, word => ReadAnalyses(cache, navigation,
            approved.GetValueOrDefault(word) ?? [], rejected.GetValueOrDefault(word) ?? [],
            candidates.GetValueOrDefault(word) ?? []), StringComparer.Ordinal);
        var forms = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
            foreach (var ws in wordform.Form.AvailableWritingSystemIds)
            {
                var form = wordform.Form.get_String(ws)?.Text?.Normalize(System.Text.NormalizationForm.FormD);
                if (string.IsNullOrEmpty(form)) continue;
                if (!forms.TryGetValue(form, out var identities)) forms[form] = identities = [];
                identities.Add(wordform.Guid);
            }
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in words)
            if (forms.TryGetValue(word, out var identities) && identities.Count == 1 &&
                navigation.LinkFor(new("Analyses", identities.Single())) is { } link) links[word] = link;
        var present = forms.Keys.ToHashSet(StringComparer.Ordinal);
        return new(analyses, links, present)
        {
            WordWritingSystems = SIL.Motif.Host.Texts.ProjectSummaryReader.ReadWordWritingSystems(cache),
            ScriptSpellings = SIL.Motif.Host.Texts.WordformSpellings.ScriptByDefault(cache),
        };
    }

    /// <summary>Names the stored opinions in the same order for fresh and reopened rows.</summary>
    internal static IReadOnlyList<ParserReading> ReadAnalyses(LcmCache cache, SavedProjectNavigation navigation,
        IReadOnlyList<ApprovedMorphology> approved, IReadOnlyList<ApprovedMorphology> rejected,
        IReadOnlyList<ApprovedMorphology> candidates) =>
        approved.Select(analysis => AssessCommand.ReadStoredAnalysis(cache, string.Empty, analysis, ReadingGrade.Approved, navigation.LinkFor))
            .Concat(rejected.Select(analysis =>
                AssessCommand.ReadStoredAnalysis(cache, string.Empty, analysis, ReadingGrade.Disapproved, navigation.LinkFor)))
            .Concat(candidates.Select(analysis =>
                AssessCommand.ReadStoredAnalysis(cache, string.Empty, analysis, ReadingGrade.Candidate, navigation.LinkFor))).ToArray();
}
