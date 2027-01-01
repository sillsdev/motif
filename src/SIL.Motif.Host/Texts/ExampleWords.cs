using SIL.LCModel;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Host.Texts;

/// <summary>
/// Counts word types across every lexicon example sentence (<c>LexExampleSentence.Example</c>) in the project's
/// default vernacular writing system, segmented by FieldWorks's own word-forming rules.
/// </summary>
public static class ExampleWords
{
    /// <summary>The token count of each word type over every example sentence, and how many sentences were read.</summary>
    public static (Dictionary<string, int> Counts, int Sentences, int WithWords, int OtherWritingSystemOnly) Count(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
        var tokeniser = new WritingSystemWordTokeniser(vernacular);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var sentences = 0;
        var withWords = 0;
        var otherOnly = 0;
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances())
            foreach (var sentence in AllSenses(entry).SelectMany(sense => sense.ExamplesOS))
            {
                sentences++;
                var text = sentence.Example.get_String(vernacular.Handle)?.Text;
                if (string.IsNullOrWhiteSpace(text))
                {
                    if (sentence.Example.AvailableWritingSystemIds.Any(ws => !string.IsNullOrWhiteSpace(sentence.Example.get_String(ws)?.Text))) otherOnly++;
                    continue;
                }
                var any = false;
                foreach (var word in tokeniser.Tokenise(text))
                {
                    counts[word] = counts.GetValueOrDefault(word) + 1;
                    any = true;
                }
                if (any) withWords++;
            }
        return (counts, sentences, withWords, otherOnly);
    }

    private static IEnumerable<ILexSense> AllSenses(ILexEntry entry)
    {
        var pending = new Stack<ILexSense>(entry.SensesOS.Reverse());
        while (pending.Count > 0)
        {
            var sense = pending.Pop();
            yield return sense;
            foreach (var child in sense.SensesOS.Reverse()) pending.Push(child);
        }
    }
}
