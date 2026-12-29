using SIL.Motif.Host.Corpus;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Decisions;

/// <summary>Finds a sentence for each of many words in one reading of the sentences.</summary>
internal static class SentencePicker
{
    /// <summary>A shorter sentence shows too little of how the word is used.</summary>
    public const int FewestWords = 3;

    /// <summary>A longer sentence is slow to read when reviewing a word.</summary>
    public const int MostWords = 30;

    /// <summary>
    /// For each word that a sentence holds in exactly that form, the first such sentence of ordinary length, or
    /// else the first of any length. Words are compared as <see cref="MotifNote.Clean"/> gives them.
    /// </summary>
    public static IReadOnlyDictionary<string, SourceSentence> Pick(IEnumerable<string> words,
        IEnumerable<SourceSentence> sentences, IWordTokeniser tokeniser)
    {
        var wanted = words.Select(MotifNote.Clean).ToHashSet(StringComparer.Ordinal);
        var picked = new Dictionary<string, SourceSentence>(StringComparer.Ordinal);
        var other = new Dictionary<string, SourceSentence>(StringComparer.Ordinal);
        if (wanted.Count == 0) return picked;
        foreach (var sentence in sentences)
        {
            var tokens = tokeniser.Tokenise(sentence.Text).Select(MotifNote.Clean).ToArray();
            var ordinary = tokens.Length is >= FewestWords and <= MostWords;
            foreach (var token in tokens)
            {
                if (!wanted.Contains(token)) continue;
                if (!ordinary) other.TryAdd(token, sentence);
                else
                {
                    picked[token] = sentence;
                    wanted.Remove(token);
                }
            }
            if (wanted.Count == 0) break;
        }
        foreach (var word in wanted)
            if (other.TryGetValue(word, out var sentence)) picked[word] = sentence;
        return picked;
    }
}
