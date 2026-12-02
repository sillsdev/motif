using System;
using System.Linq;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

internal static class GrammarReadTextRenderer
{
    private const int TextListLimit = 10;
    private const string NullAffixForm = "∅";

    public static string Render(GrammarReadResponse response)
    {
        var text = new StringBuilder();
        if (response.Counts is { } counts)
        {
            text.AppendLine("Grammar objects by kind:");
            foreach (var (kind, count) in counts) text.AppendLine($"  {kind}: {count}");
            return text.ToString();
        }
        text.AppendLine($"Grammar objects: {response.Kind} ({response.Returned} of {response.Total}; limit {response.Limit})");
        if (response.AtLabel is null)
            text.AppendLine(response.Baseline is { } baseline
                ? $"Baseline: {baseline.ProjectIdentity}; {(response.IsStale ? "saved since capture" : "current")}; " +
                    $"snapshot {baseline.SemanticSnapshotDigest}; bundle {baseline.BundleDigest}; captured {baseline.CapturedUtc}."
                : $"Baseline identity unavailable; {(response.IsStale ? "saved since capture" : "current")}.");
        if (response.At is not null)
            text.AppendLine(response.AtLabel is null ? $"Read at: {response.At}." : $"Read at: {response.At}: {response.AtLabel}.");
        if (response.ExactNote is not null) text.AppendLine($"Note: {response.ExactNote}");
        foreach (var item in response.Items.Take(TextListLimit)) RenderItem(text, item);
        AppendOverflow(text, response.Items.Count);
        if (response.Items.Count == 0) text.AppendLine("No matching objects.");
        var shown = Math.Min(response.Items.Count, TextListLimit);
        if (response.NextCursor is { } next)
            text.AppendLine($"Next page: --cursor {next} --limit {response.Limit}");
        return text.ToString();
    }

    private static void RenderItem(StringBuilder text, GrammarReadItem item)
    {
        switch (item)
        {
            case GrammarPhonemeRead phoneme:
                text.AppendLine($"{Display(phoneme.Name)}  {phoneme.Id}");
                foreach (var representation in phoneme.Representations.Take(TextListLimit))
                    text.AppendLine($"  Representation: {Display(representation.Text)} ({Display(representation.WritingSystem)})");
                AppendOverflow(text, phoneme.Representations.Count);
                break;
            case GrammarNaturalClassRead naturalClass:
                text.AppendLine($"{DisplayWithAbbreviation(naturalClass.Name, naturalClass.Abbreviation)}  " +
                    $"{naturalClass.Id}  {naturalClass.ClassKind}");
                foreach (var member in naturalClass.Members.Take(TextListLimit))
                    text.AppendLine($"  Member: {Display(member.Name)}  {member.Id}");
                AppendOverflow(text, naturalClass.Members.Count);
                foreach (var feature in naturalClass.Features.Take(TextListLimit))
                    text.AppendLine($"  Feature: {Display(feature.Feature.Name)}  {feature.Feature.Id}" +
                        (feature.Value is null ? string.Empty : $" = {Display(feature.Value.Name)}  {feature.Value.Id}"));
                AppendOverflow(text, naturalClass.Features.Count);
                break;
            case GrammarEnvironmentRead environment:
                text.AppendLine($"{Display(environment.Name)}  {environment.Id}");
                text.AppendLine($"  Notation: {Display(environment.Notation)}");
                break;
            case GrammarPartOfSpeechRead category:
                text.AppendLine($"{DisplayWithAbbreviation(category.Name, category.Abbreviation)}  {category.Id}");
                if (category.Parent is not null)
                    text.AppendLine($"  Parent: {Display(category.Parent.Name)}  {category.Parent.Id}");
                break;
            case GrammarInflectionFeatureRead feature:
                text.AppendLine($"{DisplayWithAbbreviation(feature.Name, feature.Abbreviation)}  " +
                    $"{feature.Id}  {feature.FeatureKind}");
                foreach (var value in feature.Values.Take(TextListLimit))
                    text.AppendLine($"  Value: {Display(value.Name)}  {value.Id}");
                AppendOverflow(text, feature.Values.Count);
                break;
            case GrammarPhonologicalFeatureRead feature:
                text.AppendLine($"{DisplayWithAbbreviation(feature.Name, feature.Abbreviation)}  " +
                    $"{feature.Id}  {feature.FeatureKind}");
                foreach (var value in feature.Values.Take(TextListLimit))
                    text.AppendLine($"  Value: {Display(value.Name)}  {value.Id}");
                AppendOverflow(text, feature.Values.Count);
                break;
            case GrammarStratumRead stratum:
                text.AppendLine($"{DisplayWithAbbreviation(stratum.Name, stratum.Abbreviation)}  {stratum.Id}");
                break;
            case GrammarMorphTypeRead morphType:
                text.AppendLine($"{DisplayWithAbbreviation(morphType.Name, morphType.Abbreviation)}  {morphType.Id}" +
                    (morphType.Prefix is null ? string.Empty : $"  prefix marker {Display(morphType.Prefix)}") +
                    (morphType.Postfix is null ? string.Empty : $"  postfix marker {Display(morphType.Postfix)}"));
                break;
            case GrammarPhonologicalRuleRead rule:
                text.AppendLine($"{rule.Position}. {Display(rule.Name)}  {rule.Id}  {rule.RuleKind}{(rule.Disabled ? "  disabled" : string.Empty)}");
                if (rule.RightHandSideCount is { } outcomes) text.AppendLine($"  Outcomes: {outcomes}");
                text.AppendLine(rule.Intent is null
                    ? "  Intent: not expressible by the edit verbs"
                    : "  Intent: use --json for the whole intent an edit guard copies");
                break;
            case GrammarAffixTemplateRead template:
                text.AppendLine($"{Display(template.Name)}  {template.Id}  {(template.Final ? "final" : "not final")}" +
                    (template.PartOfSpeech is { } owner ? $"  {Display(owner.Name)}" : string.Empty));
                RenderSlots(text, "Prefix slot", template.PrefixSlots);
                RenderSlots(text, "Suffix slot", template.SuffixSlots);
                break;
            case GrammarInflectionClassRead inflectionClass:
                text.AppendLine($"{DisplayWithAbbreviation(inflectionClass.Name, inflectionClass.Abbreviation)}  {inflectionClass.Id}" +
                    (inflectionClass.Category is { } classCategory ? $"  {Display(classCategory.Name)}" : string.Empty) +
                    $"  {inflectionClass.StemCount:N0} stems  {inflectionClass.RestrictedAffixFormCount:N0} restricted affix forms");
                if (inflectionClass.Parent is { } parent) text.AppendLine($"  Parent: {Display(parent.Name)}  {parent.Id}");
                foreach (var subclass in inflectionClass.Subclasses.Take(TextListLimit))
                    text.AppendLine($"  Subclass: {Display(subclass.Name)}  {subclass.Id}");
                AppendOverflow(text, inflectionClass.Subclasses.Count);
                foreach (var stem in (inflectionClass.Stems ?? []).Take(TextListLimit))
                {
                    text.AppendLine($"  Stem: {Display(stem.Headword)}  {stem.EntryId}" +
                        (stem.Gloss is null ? string.Empty : $"  '{stem.Gloss}'") +
                        (stem.DoNotUseForParsing ? "  not used for parsing" : string.Empty) + $"  msa {stem.Msa.Id}");
                    if (stem.Msa.InflectionClass is { } named) text.AppendLine($"    Class: {Display(named.Name)}  {named.Id}");
                    if (stem.Msa.ExceptionFeatures is { Count: > 0 } exceptions)
                        text.AppendLine("    Exception features: " + string.Join(", ", exceptions.Select(feature => Display(feature.Name))));
                    foreach (var specification in (stem.Msa.InflectionFeatures ?? []).Take(TextListLimit))
                        text.AppendLine($"    Inflection feature: {Display(specification.Feature.Name)}" +
                            (specification.Value is null ? string.Empty : $" = {Display(specification.Value.Name)}"));
                    foreach (var allomorph in stem.Allomorphs.Take(TextListLimit)) RenderForm(text, "Allomorph", allomorph);
                }
                AppendOverflow(text, inflectionClass.Stems?.Count ?? 0);
                foreach (var affix in (inflectionClass.RestrictedAffixForms ?? []).Take(TextListLimit))
                {
                    text.AppendLine($"  Restricted affix: {Display(affix.Headword)}  {affix.EntryId}" +
                        (affix.Slots.Count > 0 ? "  slots " + string.Join(", ", affix.Slots.Select(slot => Display(slot.Name))) : string.Empty));
                    RenderForm(text, "Form", affix.Form);
                }
                AppendOverflow(text, inflectionClass.RestrictedAffixForms?.Count ?? 0);
                break;
            case GrammarLexicalEntryRead entry:
                text.AppendLine($"{Display(entry.Headword)}  {entry.Id}");
                if (entry.LexemeForm is { } lexeme) RenderForm(text, "Lexeme form", lexeme);
                foreach (var sense in entry.Senses.Take(TextListLimit))
                {
                    text.AppendLine($"  Sense: {DisplayWithWritingSystem(sense.Gloss, sense.GlossWritingSystem)}  {sense.Id}");
                    if (sense.Definition is not null)
                        text.AppendLine($"    Definition: {DisplayWithWritingSystem(sense.Definition, sense.DefinitionWritingSystem)}");
                    if (sense.GrammaticalInfo is { } grammaticalInfo)
                    {
                        text.AppendLine($"    Grammatical information: {grammaticalInfo.Kind}  {grammaticalInfo.Id}");
                        if (grammaticalInfo.PartOfSpeech is { } category)
                            text.AppendLine($"      Part of speech: {Display(category.Name)}  {category.Id}");
                        if (grammaticalInfo.ResultPartOfSpeech is { } resultCategory)
                            text.AppendLine($"      Result part of speech: {Display(resultCategory.Name)}  {resultCategory.Id}");
                    }
                }
                AppendOverflow(text, entry.Senses.Count);
                foreach (var msa in (entry.Msas ?? []).Take(TextListLimit))
                {
                    text.AppendLine($"  Analysis: {msa.Kind}  {msa.Id}" +
                        (msa.PartOfSpeech is { } pos ? $"  {Display(pos.Name)}" : string.Empty) +
                        (msa.InflectionClass is { } cls ? $"  class {Display(cls.Name)}" : string.Empty) +
                        (msa.ExceptionFeatures is { Count: > 0 } exceptions ? "  exceptions " + string.Join(", ", exceptions.Select(feature => Display(feature.Name))) : string.Empty) +
                        (msa.InflectionFeatures is { Count: > 0 } features ? "  features " + string.Join(", ", features.Select(specification =>
                            Display(specification.Feature.Name) + (specification.Value is null ? string.Empty : "=" + Display(specification.Value.Name)))) : string.Empty) +
                        (msa.Slots is { Count: > 0 } ? "  slots " + string.Join(", ", msa.Slots.Select(slot => Display(slot.Name))) : string.Empty));
                }
                AppendOverflow(text, entry.Msas?.Count ?? 0);
                foreach (var form in entry.AlternateForms.Take(TextListLimit)) RenderForm(text, "Alternate form", form);
                AppendOverflow(text, entry.AlternateForms.Count);
                break;
        }
    }

    private static void RenderSlots(StringBuilder text, string label, System.Collections.Generic.IReadOnlyList<GrammarAffixSlotRead> slots)
    {
        foreach (var slot in slots)
        {
            text.AppendLine($"  {label}: {Display(slot.Name)}  {slot.Id}  {(slot.Optional ? "optional" : "required")}");
            foreach (var affix in slot.Affixes.Take(TextListLimit))
                text.AppendLine($"    Affix: {Display(affix.Headword)}  {affix.EntryId}  msa {affix.MsaId}");
            AppendOverflow(text, slot.Affixes.Count);
        }
    }

    private static void RenderForm(StringBuilder text, string label, GrammarFormRead form)
    {
        var shown = form.Form == NullAffixForm && form.FormKind.Contains("Affix", StringComparison.Ordinal)
            ? NullAffixForm + " (null allomorph)" : Display(form.Form);
        text.AppendLine($"  {label}: {shown} ({Display(form.WritingSystem)}) " +
            $"[{form.FormKind}]  {form.Id}");
        if (form.MorphType is not null)
            text.AppendLine($"    Morph type: {form.MorphType}  {form.MorphTypeId}");
        foreach (var environment in form.Environments.Take(TextListLimit))
            text.AppendLine($"    Environment: {Display(environment.Notation)}  {environment.Id}");
        AppendOverflow(text, form.Environments.Count);
        if (form.FormKind.Contains("Affix", StringComparison.Ordinal))
            text.AppendLine(form.InflectionClasses.Count == 0
                ? "    Inflection classes: no inflection class"
                : "    Inflection classes: " + string.Join(", ", form.InflectionClasses.Select(cls => $"{Display(cls.Name)}  {cls.Id}")));
        if (form.StemName is { } stemName)
            text.AppendLine($"    Stem name: {Display(stemName.Name)}  {stemName.Id}");
    }

    private static string DisplayWithAbbreviation(string? name, string? abbreviation) =>
        abbreviation is null ? Display(name) : $"{Display(name)} [{abbreviation}]";

    private static void AppendOverflow(StringBuilder text, int count)
    {
        if (count > TextListLimit) text.AppendLine($"  and {count - TextListLimit:N0} more; use --json for all");
    }

    private static string Display(string? value) => string.IsNullOrEmpty(value) ? "(unnamed)" : value;

    private static string DisplayWithWritingSystem(string? value, string? writingSystem) =>
        writingSystem is null ? Display(value) : $"{Display(value)} ({writingSystem})";
}
