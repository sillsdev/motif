using System.Globalization;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.HandAnalysis;

/// <summary>What the project says a word type is, when it is not a word to analyse.</summary>
/// <param name="Key">The <see cref="WordTypeKey"/> of the word.</param>
/// <param name="Form">The word as the Note names it, or as FieldWorks holds it.</param>
/// <param name="Category">The wire name of a <see cref="DispositionCategory"/>.</param>
/// <param name="Evidence">The recorded reason, or where the disposition comes from.</param>
/// <param name="Intended">The intended form of a misspelling.</param>
/// <param name="ByAgent">Whether an agent decided.</param>
public sealed record ProjectDisposition(string Key, string Form, string Category, string Evidence, string? Intended,
    bool ByAgent);

/// <summary>
/// The word type dispositions of the saved project: the decisions Motif's Notes record, and FieldWorks' spelling status.
/// A person's decision stands over an agent's, then the newest, then the later paragraph.
/// </summary>
public static class ProjectDispositions
{
    private sealed record Said(long When, ProjectDisposition? Disposition);

    /// <summary>Every word type that has a disposition, by its key.</summary>
    public static IReadOnlyDictionary<string, ProjectDisposition> Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var people = new Dictionary<string, Said>(StringComparer.Ordinal);
        var agents = new Dictionary<string, Said>(StringComparer.Ordinal);
        foreach (var note in MotifNote.All(cache))
        {
            if (MotifNote.Fields(note) is not { } field || field("Word") is not { } word ||
                MotifNote.Time(field("When")) is not { } time) continue;
            var decision = field("Decision");
            var withdrawn = decision == MotifTags.NameOf(MotifTagKind.Withdrawn);
            var category = CategoryOf(decision);
            // A withdrawal that names a reading takes back that evaluation only.
            if (category is null && (!withdrawn || field("Reading") is not null)) continue;
            var byAgent = field("Decided by") == "an agent";
            var key = WordTypeKey.Of(word);
            var said = new Said(time.ToUnixTimeSeconds(), withdrawn ? null : new(key, word,
                DispositionCategories.Wire(category!.Value),
                field("Reason") ?? "Recorded in the project on " + field("When") + ".",
                field("Intended form"), byAgent));
            Keep(byAgent ? agents : people, key, said);
        }

        var result = new Dictionary<string, ProjectDisposition>(StringComparer.Ordinal);
        foreach (var key in people.Keys.Union(agents.Keys, StringComparer.Ordinal))
        {
            var person = people.GetValueOrDefault(key);
            var agent = agents.GetValueOrDefault(key);
            // A person's withdrawal also takes back what an agent had said by then.
            var standing = person?.Disposition ?? (person is null || agent?.When > person.When ? agent?.Disposition : null);
            if (standing is not null) result[key] = standing;
        }
        Spelling(cache, result);
        return result;
    }

    // A person's mark in FieldWorks: incorrect is a misspelling, and correct takes one back.
    private static void Spelling(LcmCache cache, Dictionary<string, ProjectDisposition> result)
    {
        var misspelling = DispositionCategories.Wire(DispositionCategory.Misspelling);
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            var status = wordform.SpellingStatus;
            if (status is not ((int)SpellingStatusStates.incorrect or (int)SpellingStatusStates.correct)) continue;
            foreach (var ws in wordform.Form.AvailableWritingSystemIds)
            {
                if (wordform.Form.get_String(ws)?.Text is not { Length: > 0 } text) continue;
                var key = WordTypeKey.Of(text);
                if (status == (int)SpellingStatusStates.incorrect)
                    result.TryAdd(key, new(key, text, misspelling, "Marked incorrect in FieldWorks.", null, false));
                else if (result.GetValueOrDefault(key)?.Category == misspelling)
                    result.Remove(key);
            }
        }
    }

    private static DispositionCategory? CategoryOf(string? decision) =>
        decision == MotifTags.NameOf(MotifTagKind.Misspelled) ? DispositionCategory.Misspelling
        : decision == MotifTags.NameOf(MotifTagKind.ForeignWord) ? DispositionCategory.OtherLanguage
        : decision == MotifTags.NameOf(MotifTagKind.Abbreviation) ? DispositionCategory.Abbreviation
        : decision == MotifTags.NameOf(MotifTagKind.Numeral) ? DispositionCategory.Numeral
        : decision == MotifTags.NameOf(MotifTagKind.NonWord) ? DispositionCategory.NonWord
        : null;

    private static void Keep(Dictionary<string, Said> newest, string key, Said said)
    {
        if (!newest.TryGetValue(key, out var held) || said.When >= held.When) newest[key] = said;
    }
}
