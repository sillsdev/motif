using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>
/// The word types of the project's lexicon example sentences (the default vernacular string of every
/// <c>LexExampleSentence.Example</c>), segmented by FieldWorks's own word-forming rules through the project's
/// default vernacular writing system (a sentence with text only in another writing system is counted in the header, not read), as the word list the corpus forms engine reads for <c>--in examples</c>.
/// </summary>
internal static class ExampleWords
{
    /// <summary>Writes <c>examples.tsv</c> (form, token count) in a new folder and names what it read.</summary>
    internal static CommandOutcome<WordsSubject.TextsRead> Read(string projectPath, out string folder)
    {
        folder = Path.Combine(Path.GetTempPath(), "motif-words-" + Guid.NewGuid().ToString("N"));
        var located = ProjectStoreCommand.LocateProject(projectPath);
        if (!located.Succeeded) return CommandOutcome<WordsSubject.TextsRead>.Refused(located.Refusal!);
        var made = folder;
        return ProjectStoreCommand.RunOperation(projectPath, () => ProjectReadCache.ReadSaved(located.Value!, (copy, cache) =>
        {
            var (counts, sentences, withWords, otherOnly) = Count(cache);
            Directory.CreateDirectory(made);
            var path = Path.Combine(made, "examples.tsv");
            File.WriteAllText(path, string.Concat(counts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + "\t" + pair.Value.ToString(CultureInfo.InvariantCulture) + "\n")), new UTF8Encoding(false));
            var header = new JsonObject
            {
                ["sentences"] = sentences,
                ["sentencesWithWords"] = withWords,
                ["skippedOtherWritingSystem"] = otherOnly,
                ["wordTypes"] = counts.Count,
                ["tokens"] = counts.Values.Sum(),
                ["writingSystem"] = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            };
            return CommandOutcome<WordsSubject.TextsRead>.Success(new WordsSubject.TextsRead(path, null, header));
        }));
    }

    /// <summary>The token count of each word type over every example sentence, and how many sentences were read.</summary>
    internal static (Dictionary<string, int> Counts, int Sentences, int WithWords, int OtherWritingSystemOnly) Count(LcmCache cache)
    {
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
