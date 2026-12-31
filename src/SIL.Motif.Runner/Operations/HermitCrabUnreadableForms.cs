using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Runner.Operations;

/// <summary>A form HermitCrab cannot segment, with the object ids that tell it apart from another one.</summary>
public sealed record UnreadableForm(Guid FormId, Guid EntryId, string Headword, string Form, bool Affix, string Letter);

/// <summary>
/// The stems and affixes FieldWorks's HermitCrab drops on load because they hold a character its table lacks. The
/// table and the forms read here follow FieldWorks's HCLoader.
/// </summary>
public static class HermitCrabUnreadableForms
{
    private const string DottedCircle = "\u25cc";

    /// <summary>
    /// The longest of <paramref name="graphemesLongestFirst"/> that <paramref name="form"/> holds at
    /// <paramref name="at"/>, or null when none does.
    /// </summary>
    public static string? LongestGrapheme(string form, int at, IReadOnlyList<string> graphemesLongestFirst)
    {
        foreach (var grapheme in graphemesLongestFirst)
            if (grapheme.Length > 0 && at + grapheme.Length <= form.Length &&
                form.AsSpan(at, grapheme.Length).Equals(grapheme.AsSpan(), StringComparison.Ordinal))
                return grapheme;
        return null;
    }

    /// <summary>
    /// Empty when the project's parser is not HermitCrab, or when it is set to accept graphemes no phoneme spells.
    /// </summary>
    public static IReadOnlyList<UnreadableForm> Read(LcmCache cache)
    {
        var parameters = cache.LangProject.MorphologicalDataOA?.ParserParameters;
        if (!ActiveParserParameters.TryReadStored(parameters, out var parser) ||
            parser != ActiveParserParameters.HermitCrab || AcceptsUnspecified(parameters!))
            return [];
        var set = cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.FirstOrDefault();
        if (set is null) return [];
        var table = Table(set);

        var unreadable = new List<UnreadableForm>();
        foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances())
        foreach (var form in entry.AlternateFormsOS.Append(entry.LexemeFormOA))
        {
            if (form is null || form.IsAbstract || form is IMoAffixProcess || Kind(form) is not { } affix) continue;
            var text = form.Form.VernacularDefaultWritingSystem.Text?.Replace(DottedCircle, string.Empty);
            // A bracketed form is a pattern over natural classes, not a spelling.
            if (string.IsNullOrEmpty(text) || text.Contains('[')) continue;
            var spelled = text.Trim().Replace(' ', '.').Normalize(NormalizationForm.FormD);
            for (var at = 0; at < spelled.Length;)
            {
                if (LongestGrapheme(spelled, at, table) is { } grapheme)
                {
                    at += grapheme.Length;
                    continue;
                }
                unreadable.Add(new UnreadableForm(form.Guid, entry.Guid, entry.HeadWord.Text, text, affix,
                    Rune.GetRuneAt(spelled, at).ToString()));
                break;
            }
        }
        return unreadable.OrderBy(form => form.Headword, StringComparer.Ordinal)
            .ThenBy(form => form.Form, StringComparer.Ordinal).ThenBy(form => form.FormId).ToArray();
    }

    /// <summary>What a Draft brought in, comparing the forms read before and after it; null when there are none at all.</summary>
    public static HermitCrabDrops? Compare(IReadOnlyList<UnreadableForm> before, IReadOnlyList<UnreadableForm> after)
    {
        if (after.Count == 0) return null;
        var had = before.Select(form => form.FormId).ToHashSet();
        var introduced = after.Where(form => !had.Contains(form.FormId)).ToArray();
        return new HermitCrabDrops(
            introduced.Take(HermitCrabDrops.MaxListed).Select(form => new HermitCrabDroppedForm(
                CanonicalId.FromGuid(form.EntryId).Value, form.Headword, form.Form, form.Affix, form.Letter)).ToArray(),
            after.Count - introduced.Length)
        { Omitted = Math.Max(0, introduced.Length - HermitCrabDrops.MaxListed) };
    }

    private static bool AcceptsUnspecified(string parameters) =>
        string.Equals(XElement.Parse(parameters).Element("HC")?.Element("AcceptUnspecifiedGraphemes")?.Value.Trim(),
            "true", StringComparison.OrdinalIgnoreCase);

    private static string[] Table(IPhPhonemeSet set)
    {
        var phonemes = set.PhonemesOC.SelectMany(phoneme => phoneme.CodesOS)
            .Select(code => code.Representation.VernacularDefaultWritingSystem.Text);
        var boundaries = set.BoundaryMarkersOC.Where(marker => marker.Guid != LangProjectTags.kguidPhRuleWordBdry)
            .SelectMany(marker => marker.CodesOS)
            .Select(code => code.Representation.BestVernacularAlternative.Text);
        return phonemes.Concat(boundaries).Concat(["^0", "*0", "&0", "\u2205", "."])
            .Select(code => code?.Replace(DottedCircle, string.Empty).Normalize(NormalizationForm.FormD) ?? string.Empty)
            .Where(code => code.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderByDescending(code => code.Length).ToArray();
    }

    // False for a stem, true for an affix or clitic rule, null for a form the loader never segments.
    private static bool? Kind(IMoForm form)
    {
        var type = form.MorphTypeRA?.Guid;
        if (type is null) return null;
        var id = type.Value;
        if (form is IMoStemAllomorph)
            return id == MoMorphTypeTags.kguidMorphRoot || id == MoMorphTypeTags.kguidMorphStem ||
                   id == MoMorphTypeTags.kguidMorphBoundRoot || id == MoMorphTypeTags.kguidMorphBoundStem ||
                   id == MoMorphTypeTags.kguidMorphPhrase || id == MoMorphTypeTags.kguidMorphClitic ||
                   id == MoMorphTypeTags.kguidMorphEnclitic || id == MoMorphTypeTags.kguidMorphProclitic ||
                   id == MoMorphTypeTags.kguidMorphParticle
                ? false : null;
        return id == MoMorphTypeTags.kguidMorphPrefix || id == MoMorphTypeTags.kguidMorphPrefixingInterfix ||
               id == MoMorphTypeTags.kguidMorphSuffix || id == MoMorphTypeTags.kguidMorphSuffixingInterfix ||
               id == MoMorphTypeTags.kguidMorphInfix || id == MoMorphTypeTags.kguidMorphInfixingInterfix ||
               id == MoMorphTypeTags.kguidMorphProclitic || id == MoMorphTypeTags.kguidMorphEnclitic
            ? true : null;
    }
}
