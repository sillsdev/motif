using SIL.LCModel;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Host.WritingSystems;

namespace SIL.Motif.Host.Texts;

/// <summary>Captures the project and Text counts needed by stored Overview and Timing reads.</summary>
public static class ProjectSummaryReader
{
    /// <summary>Reads counts and word identities from a saved scratch or live project model.</summary>
    public static ProjectSummarySnapshot Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var elsewhere = new Dictionary<string, int>(StringComparer.Ordinal);
        var every = cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
            .Select(text =>
            {
                var occurrences = TextOccurrenceReader.Read(cache, [text.Guid]);
                if (CountedTexts.Counts(text))
                    foreach (var (tag, count) in occurrences.OtherWritingSystemOccurrencesByTag)
                        elsewhere[tag] = elsewhere.GetValueOrDefault(tag) + count;
                var byWord = occurrences.OccurrencesByWord.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
                return new ProjectTextSummary(text.Guid, ReadTitle(text), byWord.Count,
                    occurrences.TotalOccurrences, byWord)
                {
                    InterlinearizedWordCount = occurrences.InterlinearizedOccurrencesByWord.Count,
                    InterlinearizedOccurrenceCount = occurrences.InterlinearizedOccurrences,
                    DigitOccurrenceCount = occurrences.DigitOccurrences,
                    OtherWritingSystemOccurrenceCount = occurrences.OtherWritingSystemOccurrences,
                    GenreMissing = MotifGenre.Lost(text),
                };
            })
            .OrderBy(text => text.TextId.ToString("D"), StringComparer.Ordinal)
            .ToArray();
        var uncountedIds = cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
            .Where(text => !CountedTexts.Counts(text)).Select(text => text.Guid).ToHashSet();
        var texts = every.Where(text => !uncountedIds.Contains(text.TextId)).ToArray();
        var uncounted = every.Where(text => uncountedIds.Contains(text.TextId)).ToArray();
        var words = texts.SelectMany(text => text.OccurrencesByWord.Keys)
            .Distinct(StringComparer.Ordinal).Count();
        var inventory = ProjectGrammarInventoryReader.Read(cache);
        var counted = CountedTexts.Wordforms(cache).ToArray();
        var wordforms = LcmWordformCorpus.FormsOf(counted)
            .Distinct(StringComparer.Ordinal).OrderBy(word => word, StringComparer.Ordinal).ToArray();
        var writingSystems = WritingSystemDisplayReader.Read(cache);
        var hasOtherVernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Count > 1;
        var scriptWords = hasOtherVernacular ? ScriptWordIndex.Read(cache) : ScriptWordIndex.Empty;
        return new ProjectSummarySnapshot(words, texts.Sum(text => text.OccurrenceCount), counted.Length,
            inventory.LexemeCount, wordforms, texts)
        { UncountedTexts = uncounted.Length == 0 ? null : uncounted,
            WritingSystems = writingSystems, WordWritingSystems = ReadWordWritingSystems(cache),
            StemsWithoutInflectionClass = UntaggedStemReader.Read(cache),
            ScriptWords = scriptWords is { IsEmpty: false } ? scriptWords : null,
            ScriptWordsScanned = hasOtherVernacular,
            ActiveParser = ReadActiveParser(cache),
            OtherWritingSystemOccurrencesByTag = elsewhere.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) };
    }

    /// <summary>The parser FieldWorks runs for the project, or <see cref="ProjectSummarySnapshot.UnreadableParser"/>.</summary>
    public static string ReadActiveParser(LcmCache cache) =>
        ActiveParserParameters.TryReadStored(cache.LangProject.MorphologicalDataOA?.ParserParameters, out var stored)
            ? stored ?? ActiveParserParameters.XAmple
            : ProjectSummarySnapshot.UnreadableParser;

    public static IReadOnlyDictionary<string, string?> ReadWordWritingSystems(LcmCache cache) =>
        cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .SelectMany(wordform => wordform.Form.AvailableWritingSystemIds.Select(ws =>
                (Text: wordform.Form.get_String(ws)?.Text?.Trim().Normalize(System.Text.NormalizationForm.FormD),
                 Tag: cache.WritingSystemFactory.GetStrFromWs(ws))))
            .Where(value => !string.IsNullOrEmpty(value.Text)).GroupBy(value => value.Text!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(value => value.Tag).Distinct().Take(2).ToArray() is
                { Length: 1 } tags ? tags[0] : null, StringComparer.Ordinal);

    private static string ReadTitle(IText text)
    {
        foreach (var writingSystem in text.Name.AvailableWritingSystemIds.OrderBy(id => id))
        {
            var value = text.Name.get_String(writingSystem)?.Text;
            if (!string.IsNullOrEmpty(value)) return value;
        }
        return "(Untitled Text)";
    }
}
