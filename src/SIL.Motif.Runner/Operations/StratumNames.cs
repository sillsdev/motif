using System.Text;
using System.Xml;
using System.Xml.Linq;
using SIL.LCModel;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// The names FieldWorks' HCLoader or PanGloss places in strata: an entry's headword, and the name of a compound rule,
/// phonological rule or affix template. A change to what a listed name finds can move any of them, which no mark bounds.
/// </summary>
public static class StratumNames
{
    private static readonly char[] Separators = ['(', ')', ','];
    // The default affix markers, which PanGloss writes whatever the project's morph types hold.
    private static readonly char[] Markers = ['*', '-', '=', '~'];

    /// <summary>A pre-apply snapshot of the Strata setting and the objects its listed names match.</summary>
    public sealed class StratumSnapshot
    {
        private readonly string _text;
        private readonly Func<string, bool>? _lists;
        private readonly (Guid Id, bool Picked, string Name)[]? _found;

        internal StratumSnapshot(string text, Func<string, bool>? lists, (Guid Id, bool Picked, string Name)[]? found)
        {
            _text = text;
            _lists = lists;
            _found = found;
        }

        /// <summary>True when the Strata setting lists no names and cannot move unless the setting itself changes.</summary>
        public bool IsEmpty => _lists is null;

        /// <summary>Whether the Strata setting, or what a name it lists finds, differs in <paramref name="after"/>.</summary>
        public bool MovedSince(LcmCache after)
        {
            var now = Setting(after);
            if (!string.Equals(_text, now.Text, StringComparison.Ordinal)) return true;
            if (_lists is null) return false;
            return !_found!.SequenceEqual(ByName(Found(after, _lists)));
        }
    }

    /// <summary>Whether the cache's Strata setting lists any name (or cannot be parsed, which fails closed to true).</summary>
    public static bool HasStrata(LcmCache cache) => Setting(cache).Lists is not null;

    /// <summary>Captures the pre-apply Strata state so movement can be checked after apply without holding two open caches.</summary>
    public static StratumSnapshot Capture(LcmCache before)
    {
        var was = Setting(before);
        return new StratumSnapshot(was.Text, was.Lists,
            was.Lists is null ? null : [.. ByName(Found(before, was.Lists))]);
    }

    /// <summary>Whether the Strata setting, or what a name it lists finds, differs between the two sides.</summary>
    public static bool Move(LcmCache before, LcmCache after)
    {
        var was = Setting(before);
        var now = Setting(after);
        if (!string.Equals(was.Text, now.Text, StringComparison.Ordinal)) return true;
        if (was.Lists is null) return false;
        return !ByName(Found(before, was.Lists)).SequenceEqual(ByName(Found(after, was.Lists)));
    }

    // HCLoader moves every match in the Strata list's order, so only holders of one name keep their own order.
    private static IEnumerable<(Guid Id, bool Picked, string Name)> ByName(
        IEnumerable<(Guid Id, bool Picked, string Name)> found) => found.OrderBy(item => item.Name, StringComparer.Ordinal);

    // Lists is null when no name is listed; an unreadable setting lists every name.
    private static (string Text, Func<string, bool>? Lists) Setting(LcmCache cache)
    {
        var parameters = cache.LanguageProject.MorphologicalDataOA.ParserParameters;
        if (string.IsNullOrWhiteSpace(parameters)) return ("", null);
        string text;
        try
        {
            text = string.Join(",", XElement.Parse(parameters).Elements("HC").Elements("Strata").Select(e => e.Value));
        }
        catch (XmlException)
        {
            return (parameters, _ => true);
        }

        var listed = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Bare).ToHashSet(StringComparer.Ordinal);
        return listed.Count == 0 ? ("", null) : (text, name => listed.Contains(Bare(name)));
    }

    // Matched with or without affix markers, and homograph numbers, which FieldWorks may hide or move.
    private static string Bare(string name)
    {
        var text = name.Normalize(NormalizationForm.FormD);
        var start = 0;
        var end = text.Length;
        while (start < end && Affix(text[start])) start++;
        while (end > start && Affix(text[end - 1])) end--;
        return text[start..end];
    }

    private static bool Affix(char c) => char.IsNumber(c) || Array.IndexOf(Markers, c) >= 0;

    // The two names stay apart, so trading places is a change. PanGloss skips any form that has no morph type.
    private static IEnumerable<(bool Picked, string Name)> Names(LcmCache cache, ILexEntry entry)
    {
        var ws = cache.DefaultVernWs;
        // A saved project holds a text of only spaces as empty.
        static string? Filled(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
        string? Usable(IMoForm? form) => form?.MorphTypeRA is null ? null : Filled(form.Form.get_String(ws).Text);
        var picked = Filled(entry.CitationForm.get_String(ws).Text) ?? Usable(entry.LexemeFormOA)
            ?? Usable(entry.AlternateFormsOS.FirstOrDefault(form => form.MorphTypeRA is not null)) ?? "???";
        var shown = entry.ShortName ?? "";
        yield return (false, string.IsNullOrWhiteSpace(Bare(shown)) ? picked : shown);
        yield return (true, picked);
    }

    private static IEnumerable<(Guid Id, bool Picked, string Name)> Found(LcmCache cache, Func<string, bool> lists)
    {
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .OrderBy(entry => entry.Guid)
            .SelectMany(entry => Names(cache, entry).Select(name => (entry.Guid, name.Picked, name.Name)));
        var compounds = cache.LanguageProject.MorphologicalDataOA.CompoundRulesOS
            .Select(rule => (rule.Guid, Picked: false, Name: rule.Name.BestAnalysisAlternative.Text ?? ""));
        var rules = cache.LanguageProject.PhonologicalDataOA.PhonRulesOS
            .Select(rule => (rule.Guid, Picked: false, Name: rule.Name.BestAnalysisAlternative.Text ?? ""));
        var templates = cache.LanguageProject.AllPartsOfSpeech.SelectMany(pos => pos.AffixTemplatesOS)
            .Select(template => (template.Guid, Picked: false, Name: template.Name.BestAnalysisAlternative.Text ?? ""));
        return entries.Concat(compounds).Concat(rules).Concat(templates).Where(item => lists(item.Name));
    }
}
