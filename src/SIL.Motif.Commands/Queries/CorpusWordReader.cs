using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Query;
using SIL.Motif.Host.Texts;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads the word types and token counts of a project's counted Texts.</summary>
internal static class CorpusWordReader
{
    private const int IncorrectSpelling = 2;

    /// <summary>Reads every counted Text (or only the requested Text GUIDs) and returns word types with counts.</summary>
    internal static List<CorpusWord> ReadCorpus(LcmCache cache, out List<string> notes, IReadOnlySet<Guid>? onlyTexts = null)
    {
        var counts = new Dictionary<Guid, int>();
        var forms = new Dictionary<Guid, (string Form, string State)>();
        var staleParagraphs = 0;
        var misspelled = 0;
        var read = onlyTexts is null ? CountedTexts.All(cache)
            : cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances().Where(text => onlyTexts.Contains(text.Guid));
        foreach (var text in read)
            foreach (var paragraph in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? Enumerable.Empty<IStTxtPara>())
            {
                if (!paragraph.ParseIsCurrent) staleParagraphs++;
                foreach (var occurrence in SegmentServices.GetAnalysisOccurrences(paragraph))
                {
                    var wordform = occurrence.Analysis switch
                    {
                        IWfiGloss gloss => (IWfiWordform)gloss.Owner.Owner,
                        IWfiAnalysis analysis => (IWfiWordform)analysis.Owner,
                        IWfiWordform bare => bare,
                        _ => null,
                    };
                    if (wordform is null) continue;
                    counts[wordform.Guid] = counts.GetValueOrDefault(wordform.Guid) + 1;
                    if (forms.ContainsKey(wordform.Guid)) continue;
                    var form = WritingSystemTextReader.First(cache, wordform.Form).Text;
                    if (wordform.SpellingStatus == IncorrectSpelling) { misspelled++; form = string.Empty; }
                    forms[wordform.Guid] = (form, StateOf(wordform));
                }
            }
        notes = [];
        if (staleParagraphs > 0)
            notes.Add($"{staleParagraphs} paragraphs have no current word analysis, so their words are not in the corpus.");
        if (misspelled > 0) notes.Add($"{misspelled} wordforms marked incorrectly spelled are left out.");
        return [.. forms.Where(item => item.Value.Form.Length > 0)
            .Select(item => new CorpusWord(item.Value.Form, item.Value.State, counts[item.Key]))];
    }

    private static string StateOf(IWfiWordform wordform)
    {
        var approved = wordform.HumanApprovedAnalyses.ToHashSet();
        if (approved.Count > 0) return CorpusParseStates.Approved;
        var disapproved = wordform.HumanDisapprovedParses.ToHashSet();
        return wordform.AnalysesOC.Any(analysis => !disapproved.Contains(analysis)) ? CorpusParseStates.Parsed : CorpusParseStates.Unparsed;
    }
}
