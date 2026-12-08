using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Warns about a compound rule whose non-head side no root can fill. HermitCrab keeps a split of a compound only when
/// the non-head is one root allomorph (Machine AnalysisCompoundingRule.cs, lines 66-70), with the rule's part of
/// speech and the intersection of its productivity restrictions with the root's (HCLoader.LoadEndoCompoundingRule), so
/// a category reached only by derivation, or by roots the rule's restrictions exclude, never compounds.
/// </summary>
internal static class CompoundNonHeadRootWarnings
{
    private const int ExampleLimit = 5;

    internal static GrammarCheckResponse AddTo(GrammarCheckResponse check, LcmCache cache)
    {
        var rules = cache.LangProject.MorphologicalDataOA?.CompoundRulesOS.OfType<IMoBinaryCompoundRule>()
            .Where(rule => !rule.Disabled).OrderBy(rule => rule.Guid).ToArray() ?? [];
        if (rules.Length == 0) return check;
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().ToArray();
        var warnings = new List<GrammarWarning>();
        foreach (var rule in rules)
            foreach (var (side, msa) in CompoundStemNameAdvisories.NonHeadMembers(rule))
            {
                if (msa is null) continue;
                var roots = entries.Where(entry => HasRootForm(entry)).ToArray();
                var inCategory = roots.SelectMany(entry => entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>()
                    .Where(stem => InCategory(stem, msa)).Select(stem => (Entry: entry, Stem: stem))).ToArray();
                if (inCategory.Any(item => Allowed(msa, item.Stem))) continue;
                var excluded = inCategory.Select(item => Headword(item.Entry)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var derived = msa.PartOfSpeechRA is not { } member ? [] : entries.Where(entry => entry.MorphoSyntaxAnalysesOC
                        .OfType<IMoDerivAffMsa>().Any(deriv => deriv.ToPartOfSpeechRA is { } to && CompoundStemNameAdvisories.Covers(member, to)))
                    .Select(Headword).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                warnings.Add(Warning(cache, rule, side, msa, excluded, derived));
            }
        if (warnings.Count == 0) return check;
        var ordered = warnings.OrderBy(warning => warning.Description, StringComparer.Ordinal).ToArray();
        var summary = check.Summary.ToList();
        summary.Add(new GrammarWarningSummary(GrammarFindingCodes.CompoundNonHeadNoRoot,
            "Compound rule's non-head has no root", GrammarDiagnosticLevel.Warning, ordered.Length));
        return check with { Findings = check.Findings.Concat(ordered).ToArray(), Summary = summary };
    }

    private static bool InCategory(IMoStemMsa stem, IMoStemMsa member) =>
        member.PartOfSpeechRA is null || stem.PartOfSpeechRA is null
        || CompoundStemNameAdvisories.Covers(member.PartOfSpeechRA, stem.PartOfSpeechRA);

    // HermitCrab's CompoundMprFeaturesMatch: no rule restriction, or one the stem's class or restrictions share.
    private static bool Allowed(IMoStemMsa member, IMoStemMsa stem)
    {
        if (member.ProdRestrictRC.Count == 0) return true;
        var held = stem.ProdRestrictRC.Select(item => item.Guid).ToHashSet();
        if (stem.InflectionClassRA is { } inflectionClass) held.Add(inflectionClass.Guid);
        return member.ProdRestrictRC.Any(item => held.Contains(item.Guid));
    }

    private static bool HasRootForm(ILexEntry entry) =>
        entry.AlternateFormsOS.Concat(entry.LexemeFormOA is null ? [] : [entry.LexemeFormOA]).OfType<IMoStemAllomorph>()
            .Any(form => !form.IsAbstract && form.Form.VernacularDefaultWritingSystem?.Text is { Length: > 0 } text
                && text.Replace("◌", "").Length > 0);

    private static string Headword(ILexEntry entry) => entry.HeadWord?.Text is { Length: > 0 } text ? text : "unnamed entry";

    private static string Name(LcmCache cache, IMultiAccessorBase? name, string fallback) =>
        NegatedFeatureValueWarnings.Name(cache, name, fallback);

    private static string Examples(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(ExampleLimit).Select(name => $"'{name}'")) +
        (names.Count > ExampleLimit ? $" and {names.Count - ExampleLimit} more" : "");

    private static GrammarWarning Warning(LcmCache cache, IMoBinaryCompoundRule rule, string side, IMoStemMsa member,
        IReadOnlyList<string> excluded, IReadOnlyList<string> derived)
    {
        var ruleName = Name(cache, rule.Name, "unnamed compound rule");
        var category = member.PartOfSpeechRA is { } pos ? $"category '{Name(cache, pos.Name, "unnamed category")}'" : "any category";
        var id = CanonicalId.FromGuid(rule.Guid).Value;
        var subject = new GrammarWarningPart($"Compound rule {ruleName}", GrammarWarningPartRole.Object, id, rule.ClassName)
        {
            Title = ruleName,
            Subtitle = id,
            SubjectGuid = rule.Guid.ToString("D"),
            Status = GrammarSubjectStatus.Object,
        };
        var because = new List<string>();
        if (excluded.Count > 0)
            because.Add($"{excluded.Count} root entries of {category} are excluded by the rule's restrictions: {Examples(excluded)}");
        if (derived.Count > 0)
            because.Add($"{derived.Count} derivational affixes produce {category}, so its words are derived stems, which are not roots: {Examples(derived)}");
        if (because.Count == 0) because.Add($"no root entry has {category}");
        var description = $"Compound rule '{ruleName}': its {side} member ({category}) is not the head and no root can fill it; " +
            string.Join("; ", because) + ".";
        return new GrammarWarning(GrammarDiagnosticLevel.Warning, "Compound rule's non-head has no root", [subject], [], description)
        {
            Code = GrammarFindingCodes.CompoundNonHeadNoRoot,
            Group = "Compound rules",
            Title = "Compound rule's non-head has no root",
            Description = description,
            Explanation = "HermitCrab keeps a compound analysis only when the non-head member is a single root allomorph of the " +
                "rule's category that the rule's restrictions allow; it discards a non-head that carries an affix, an interfix or any " +
                "derivation (Machine AnalysisCompoundingRule.cs lines 66-70; FieldWorks loads an interfix as a plain affix, HCLoader.cs " +
                "lines 566-576; LT-22151, LT-22721). The rule therefore never applies, so no compound it describes parses. " +
                "XAmple has no such limit.",
            Guidance = $"Make the {side} member a root: give the category root entries the rule allows, drop or widen the rule's " +
                "restrictions, or swap the head so the derived side is the head. An interfix that must sit on the non-head can go on " +
                "the head as a suffix, or be written into stem allomorphs of each root. Read `motif help grammar check`.",
            Origin = GrammarFindingOrigin.Check,
            Scope = GrammarSubjectStatus.Object,
        };
    }
}
