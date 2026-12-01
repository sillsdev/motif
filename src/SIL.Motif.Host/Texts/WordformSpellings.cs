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

    /// <summary>
    /// The Unicode script codes (ICU <c>UScriptCode</c>) of the non-default vernacular writing systems whose script subtag
    /// differs from the default writing system's. Empty when the default has no script subtag or no other script differs,
    /// which means an unknown typed word is never refused.
    /// </summary>
    public IReadOnlyList<int> ScriptCodes { get; init; } = [];

    /// <summary>Whether the index changes nothing; such an index is left out of the Baseline summary.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Resolved.Count == 0 && Unresolved.Count == 0 && Ambiguous.Count == 0 && ScriptCodes.Count == 0;

    // ICU UScriptCode values for the ISO 15924 subtags a vernacular writing system is likely to declare.
    private static readonly Dictionary<string, int> ScriptCodeBySubtag = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arab"] = 2, ["Armn"] = 3, ["Beng"] = 4, ["Bopo"] = 5, ["Cher"] = 6, ["Copt"] = 7, ["Cyrl"] = 8,
        ["Deva"] = 10, ["Ethi"] = 11, ["Geor"] = 12, ["Goth"] = 13, ["Grek"] = 14, ["Gujr"] = 15, ["Guru"] = 16,
        ["Hani"] = 17, ["Hang"] = 18, ["Hebr"] = 19, ["Hira"] = 20, ["Knda"] = 21, ["Kana"] = 22, ["Khmr"] = 23,
        ["Laoo"] = 24, ["Latn"] = 25, ["Mlym"] = 26, ["Mong"] = 27, ["Mymr"] = 28, ["Orya"] = 31, ["Sinh"] = 33,
        ["Syrc"] = 34, ["Taml"] = 35, ["Telu"] = 36, ["Thaa"] = 37, ["Thai"] = 38, ["Tibt"] = 39, ["Cans"] = 40,
        ["Yiii"] = 41,
    };

    private const int CommonScript = 0;
    private const int InheritedScript = 1;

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
        foreach (var wordform in wordforms)
        {
            var phonemic = WordformSpellings.Form(wordform, defaultWs);
            foreach (var handle in others)
            {
                if (WordformSpellings.Form(wordform, handle) is not { } spelling) continue;
                if (defaults.Contains(spelling)) continue;
                if (!owners.TryGetValue(spelling, out var list)) owners[spelling] = list = [];
                if (!list.Any(owner => owner.Wordform == wordform.Guid)) list.Add((wordform.Guid, phonemic));
            }
        }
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
            ScriptCodes = DeclaredScriptCodes(cache),
        };
    }

    private static IReadOnlyList<int> DeclaredScriptCodes(LcmCache cache)
    {
        var writingSystems = cache.ServiceLocator.WritingSystems;
        var defaultSubtag = writingSystems.DefaultVernacularWritingSystem.Script?.Code;
        if (string.IsNullOrEmpty(defaultSubtag) || !ScriptCodeBySubtag.TryGetValue(defaultSubtag, out var defaultCode)) return [];
        return writingSystems.VernacularWritingSystems
            .Where(ws => ws.Handle != writingSystems.DefaultVernacularWritingSystem.Handle)
            .Select(ws => ws.Script?.Code)
            .Where(code => !string.IsNullOrEmpty(code) && ScriptCodeBySubtag.ContainsKey(code))
            .Select(code => ScriptCodeBySubtag[code!]).Where(code => code != defaultCode).Distinct().Order().ToArray();
    }

    // Every letter and mark is in a declared non-default script; Common and Inherited marks fit any.
    private bool LooksLikeScript(string word)
    {
        if (ScriptCodes.Count == 0) return false;
        var sawScriptLetter = false;
        foreach (var rune in word.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var letter = category is System.Globalization.UnicodeCategory.UppercaseLetter or System.Globalization.UnicodeCategory.LowercaseLetter
                or System.Globalization.UnicodeCategory.TitlecaseLetter or System.Globalization.UnicodeCategory.ModifierLetter
                or System.Globalization.UnicodeCategory.OtherLetter;
            var mark = category is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark;
            if (!letter && !mark) return false;
            var script = Icu.Character.GetIntPropertyValue(rune.Value, Icu.Character.UProperty.SCRIPT);
            if (script is CommonScript or InheritedScript) { if (letter) return false; continue; }
            if (!ScriptCodes.Contains(script)) return false;
            sawScriptLetter = true;
        }
        return sawScriptLetter;
    }

    /// <summary>The ICU script code of a code point; the tests use it to pin the subtag table.</summary>
    public static int UnicodeScriptOf(int codePoint) =>
        Icu.Character.GetIntPropertyValue(codePoint, Icu.Character.UProperty.SCRIPT);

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
