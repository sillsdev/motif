using System.Text;
using SIL.LCModel;

namespace SIL.Motif.Host.Texts;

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

    /// <summary>
    /// Maps each spelling held only in a non-default vernacular writing system to its wordform's default spelling, or
    /// to <see langword="null"/> when that wordform has no default spelling yet.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> DefaultByOtherSpelling(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        var defaultWs = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var others = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(ws => ws.Handle)
            .Where(handle => handle != defaultWs).ToArray();
        if (others.Length == 0) return result;
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            var phonemic = Form(wordform, defaultWs);
            foreach (var handle in others)
                if (Form(wordform, handle) is { } spelling && !result.ContainsKey(spelling)) result[spelling] = phonemic;
        }
        return result;
    }

    /// <summary>Each spelling that is only held in another vernacular writing system, mapped to its wordform's default spelling.</summary>
    public static IReadOnlyDictionary<string, string> ResolutionMap(LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var defaultWs = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var defaults = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Select(wordform => Form(wordform, defaultWs)).Where(form => form is not null).ToHashSet(StringComparer.Ordinal);
        return DefaultByOtherSpelling(cache).Where(pair => pair.Value is not null && !defaults.Contains(pair.Key))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
    }

    private static string? Form(IWfiWordform wordform, int handle) =>
        wordform.Form.get_String(handle)?.Text?.Trim().Normalize(NormalizationForm.FormD) is { Length: > 0 } text ? text : null;

    /// <summary>The words the caller named, each moved to its wordform's default spelling when it is that wordform's spelling in another vernacular writing system.</summary>
    /// <returns>The resolved words in input order, and the named spellings whose wordform has no default spelling yet.</returns>
    public static (IReadOnlyList<string> Words, IReadOnlyList<string> Unresolved) ResolveToDefault(
        LcmCache cache, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(words);
        var defaultWs = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Handle;
        var others = DefaultByOtherSpelling(cache);
        if (others.Count == 0) return (words, []);
        var defaults = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Select(wordform => Form(wordform, defaultWs)).Where(form => form is not null).ToHashSet(StringComparer.Ordinal);
        var resolved = new List<string>(words.Count);
        var unresolved = new List<string>();
        foreach (var word in words)
        {
            if (defaults.Contains(word) || !others.TryGetValue(word, out var target)) resolved.Add(word);
            else if (target is null) { if (!unresolved.Contains(word, StringComparer.Ordinal)) unresolved.Add(word); }
            else resolved.Add(target);
        }
        return (resolved, unresolved);
    }
}
