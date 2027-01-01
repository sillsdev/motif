using SIL.Motif.Host;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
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
        folder = MachineScope.UniqueScratch("motif-words-");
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
    internal static (Dictionary<string, int> Counts, int Sentences, int WithWords, int OtherWritingSystemOnly) Count(LcmCache cache) =>
        SIL.Motif.Host.Texts.ExampleWords.Count(cache);
}
