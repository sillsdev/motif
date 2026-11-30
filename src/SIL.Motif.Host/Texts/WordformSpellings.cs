using System.Text;
using SIL.LCModel;

namespace SIL.Motif.Host.Texts;

/// <summary>The words a caller named, moved to the default vernacular spelling where their wordform has one.</summary>
/// <param name="Words">The resolved words in input order, without the refused ones.</param>
/// <param name="Unresolved">Named spellings that are in a non-default vernacular writing system and have no wordform with a default spelling.</param>
/// <param name="Ambiguous">Named spellings that belong to more than one wordform, each with those wordforms' default spellings.</param>
public sealed record SpellingResolution(
    IReadOnlyList<string> Words,
    IReadOnlyList<string> Unresolved,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Ambiguous)
{
    /// <summary>Whether every named word resolved.</summary>
    public bool IsComplete => Unresolved.Count == 0 && Ambiguous.Count == 0;
}

/// <summary>
/// How a project's non-default vernacular spellings map back to wordform default spellings. It is captured with the
/// Baseline so saved Selections and pasted words follow one rule.
/// </summary>
public sealed record ScriptWordIndex
{
    /// <summary>The label an ambiguity list gives a wordform that has no default spelling.</summary>
    public const string NoDefaultSpelling = "(no default spelling)";

    /// <summary>An index for a project with a single vernacular writing system: every word passes through.</summary>
    public static ScriptWordIndex Empty { get; } = new();

    /// <summary>Each spelling held in a non-default vernacular writing system by exactly one wordform, mapped to its default spelling.</summary>
    public IReadOnlyDictionary<string, string> Resolved { get; init; } = new Dictionary<string, string>();

    /// <summary>Spellings of one wordform that has no default spelling yet.</summary>
    public IReadOnlyList<string> Unresolved { get; init; } = [];

    /// <summary>Spellings that belong to several wordforms, with those wordforms' default spellings.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Ambiguous { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Every character that occurs in a non-default spelling.</summary>
    public string ScriptCharacters { get; init; } = string.Empty;

    /// <summary>Characters that occur in non-default spellings and in no default spelling.</summary>
    public string ScriptOnlyCharacters { get; init; } = string.Empty;

    /// <summary>Reads the index from a project model.</summary>
    public static ScriptWordIndex Read(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var defaultWs = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var others = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle)
            .Where(handle => handle != defaultWs).ToArray();
        if (others.Length == 0) return Empty;
        var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().ToArray();
        var defaults = wordforms.Select(wordform => WordformSpellings.Form(wordform, defaultWs))
            .Where(form => form is not null).ToHashSet(StringComparer.Ordinal);
        var owners = new SortedDictionary<string, List<(Guid Wordform, string? Default)>>(StringComparer.Ordinal);
        var scriptChars = new HashSet<char>();
        var allScriptChars = new HashSet<char>();
        foreach (var wordform in wordforms)
        {
            var phonemic = WordformSpellings.Form(wordform, defaultWs);
            foreach (var handle in others)
            {
                if (WordformSpellings.Form(wordform, handle) is not { } spelling) continue;
                foreach (var character in spelling) { scriptChars.Add(character); allScriptChars.Add(character); }
                if (defaults.Contains(spelling)) continue;
                if (!owners.TryGetValue(spelling, out var list)) owners[spelling] = list = [];
                if (!list.Any(owner => owner.Wordform == wordform.Guid)) list.Add((wordform.Guid, phonemic));
            }
        }
        foreach (var form in defaults)
            foreach (var character in form!) scriptChars.Remove(character);
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var unresolved = new List<string>();
        var ambiguous = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (spelling, list) in owners)
        {
            if (list.Count > 1)
                ambiguous[spelling] = list.Select(owner => owner.Default ?? NoDefaultSpelling)
                    .OrderBy(text => text, StringComparer.Ordinal).ToArray();
            else if (list[0].Default is { } target) resolved[spelling] = target;
            else unresolved.Add(spelling);
        }
        return new ScriptWordIndex
        {
            Resolved = resolved,
            Unresolved = unresolved,
            Ambiguous = ambiguous,
            ScriptCharacters = new string(allScriptChars.OrderBy(character => character).ToArray()),
            ScriptOnlyCharacters = new string(scriptChars.OrderBy(character => character).ToArray()),
        };
    }

    private bool LooksLikeScript(string word) =>
        ScriptOnlyCharacters.Length > 0 && word.All(character => ScriptCharacters.Contains(character)) &&
        word.IndexOfAny(ScriptOnlyCharacters.ToCharArray()) >= 0;

    /// <summary>
    /// Moves each word that is a non-default vernacular spelling to its wordform's default spelling. A word that no wordform
    /// spells but is written wholly in characters the non-default spellings use, with one that no default spelling uses,
    /// is script with no default spelling, so it is unresolved. Words in a project with a single vernacular writing system are untouched.
    /// </summary>
    public SpellingResolution Apply(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var resolved = new List<string>(words.Count);
        var unresolved = new List<string>();
        var ambiguous = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var unresolvedSet = Unresolved.Count == 0 ? null : Unresolved.ToHashSet(StringComparer.Ordinal);
        foreach (var word in words)
        {
            if (Resolved.TryGetValue(word, out var target)) resolved.Add(target);
            else if (Ambiguous.TryGetValue(word, out var owners)) ambiguous[word] = owners;
            else if (unresolvedSet?.Contains(word) == true ||
                     LooksLikeScript(word))
            {
                if (!unresolved.Contains(word, StringComparer.Ordinal)) unresolved.Add(word);
            }
            else resolved.Add(word);
        }
        return new SpellingResolution(resolved, unresolved, ambiguous);
    }
}

/// <summary>Maps between a wordform's default vernacular spelling and its spelling in the other vernacular writing systems.</summary>
public static class WordformSpellings
{
    /// <summary>The other-vernacular spelling of each wordform that has a default spelling, keyed by that default spelling.</summary>
    public static IReadOnlyDictionary<string, string> ScriptByDefault(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var defaultWs = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var others = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle)
            .Where(handle => handle != defaultWs).ToArray();
        if (others.Length == 0) return result;
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            var phonemic = Form(wordform, defaultWs);
            if (phonemic is null || result.ContainsKey(phonemic)) continue;
            var script = others.Select(handle => Form(wordform, handle)).FirstOrDefault(text => text is not null);
            if (script is not null) result[phonemic] = script;
        }
        return result;
    }

    internal static string? Form(IWfiWordform wordform, int handle) =>
        wordform.Form.get_String(handle)?.Text?.Trim().Normalize(NormalizationForm.FormD) is { Length: > 0 } text ? text : null;

    /// <summary>The words the caller named, each moved to its wordform's default spelling when it is that wordform's spelling in another vernacular writing system.</summary>
    public static SpellingResolution ResolveToDefault(LcmCache cache, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(words);
        return ScriptWordIndex.Read(cache).Apply(words);
    }
}
