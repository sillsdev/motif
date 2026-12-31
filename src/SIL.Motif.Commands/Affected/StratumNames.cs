using System.Text;
using System.Xml;
using System.Xml.Linq;
using SIL.LCModel;

namespace SIL.Motif.Commands.Affected;

/// <summary>
/// The names FieldWorks' HCLoader or PanGloss places in strata: an entry's headword, and the name of a compound rule,
/// phonological rule or affix template. A change to what a listed name finds can move any of them, which no mark bounds.
/// </summary>
internal static class StratumNames
{
    private static readonly char[] Separators = ['(', ')', ','];
    // The default affix markers, which PanGloss writes whatever the project's morph types hold.
    private static readonly char[] Markers = ['*', '-', '=', '~'];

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
    private static IEnumerable<(Guid Id, string Name)> ByName(IEnumerable<(Guid Id, string Name)> found) =>
        found.OrderBy(item => item.Name, StringComparer.Ordinal);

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

    // Both names, even when equal: with no citation form, PanGloss skips any form that has no morph type.
    private static IEnumerable<string> Names(LcmCache cache, ILexEntry entry)
    {
        yield return entry.ShortName ?? "";
        var ws = cache.DefaultVernWs;
        var citation = entry.CitationForm.get_String(ws).Text;
        if (!string.IsNullOrEmpty(citation))
        {
            yield return citation;
            yield break;
        }

        string? Usable(IMoForm? form) => form?.MorphTypeRA is null ? null : form.Form.get_String(ws).Text;
        var lexeme = Usable(entry.LexemeFormOA);
        var alternate = Usable(entry.AlternateFormsOS.FirstOrDefault(form => form.MorphTypeRA is not null));
        yield return !string.IsNullOrEmpty(lexeme) ? lexeme : !string.IsNullOrEmpty(alternate) ? alternate : "???";
    }

    private static IEnumerable<(Guid Id, string Name)> Found(LcmCache cache, Func<string, bool> lists)
    {
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .OrderBy(entry => entry.Guid)
            .SelectMany(entry => Names(cache, entry).Select(name => (entry.Guid, Name: name)));
        var compounds = cache.LanguageProject.MorphologicalDataOA.CompoundRulesOS
            .Select(rule => (rule.Guid, Name: rule.Name.BestAnalysisAlternative.Text ?? ""));
        var rules = cache.LanguageProject.PhonologicalDataOA.PhonRulesOS
            .Select(rule => (rule.Guid, Name: rule.Name.BestAnalysisAlternative.Text ?? ""));
        var templates = cache.LanguageProject.AllPartsOfSpeech.SelectMany(pos => pos.AffixTemplatesOS)
            .Select(template => (template.Guid, Name: template.Name.BestAnalysisAlternative.Text ?? ""));
        return entries.Concat(compounds).Concat(rules).Concat(templates).Where(item => lists(item.Name));
    }
}
