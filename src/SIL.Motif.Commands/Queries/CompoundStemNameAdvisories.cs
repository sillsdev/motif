using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Finds the compound rules whose non-head member can carry a stem name. HermitCrab checks every stem-named
/// allomorph against the features of the whole word (SIL.Machine.Morphology.HermitCrab RootAllomorph.cs line 65, reached
/// for each allomorph of the word from Morpher.cs line 798), so a non-head's stem name sees the head's inflection and
/// its other allomorphs are excluded wherever a sibling's stem name matches (sillsdev/machine#663). The advice is shared
/// by compose-batch, which reads the scratch project, and by the whole-grammar check.
/// </summary>
internal static class CompoundStemNameAdvisories
{
    private const int NamedEntryLimit = 5;

    /// <summary>One compound member, one stem name and the entries of the member's category that use it.</summary>
    internal sealed record Hit(IMoBinaryCompoundRule Rule, string RuleName, string Member, IMoStemName StemName,
        string StemNameText, IReadOnlyList<string> Entries);

    internal static IReadOnlyList<Hit> Find(LcmCache cache)
    {
        var hits = new List<Hit>();
        var rules = cache.LangProject.MorphologicalDataOA?.CompoundRulesOS.OfType<IMoBinaryCompoundRule>()
            .Where(rule => !rule.Disabled).OrderBy(rule => rule.Guid).ToArray() ?? [];
        if (rules.Length == 0) return hits;
        var named = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .Select(entry => (Entry: entry, Names: StemNames(entry))).Where(item => item.Names.Count > 0).ToArray();
        if (named.Length == 0) return hits;
        foreach (var rule in rules)
            foreach (var (side, msa) in NonHeadMembers(rule))
            {
                if (msa?.PartOfSpeechRA is not { } member) continue;
                var users = named.Where(item => item.Entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Any(stem =>
                    stem.PartOfSpeechRA is { } category && Covers(member, category))).ToArray();
                foreach (var group in users.SelectMany(item => item.Names.Select(name => (item.Entry, Name: name)))
                             .GroupBy(item => item.Name.Guid).OrderBy(group => group.Key))
                {
                    var name = group.First().Name;
                    hits.Add(new Hit(rule, Text(rule.Name), $"{side} member '{Text(member.Name)}'", name, Text(name.Name),
                        group.Select(item => item.Entry.HeadWord.Text ?? string.Empty).Distinct(StringComparer.Ordinal)
                            .OrderBy(text => text, StringComparer.Ordinal).ToArray()));
                }
            }
        return hits;
    }

    /// <summary>The members no head stands for: the one the head is not, or both of an exocentric rule.</summary>
    internal static IEnumerable<(string Side, IMoStemMsa? Msa)> NonHeadMembers(IMoBinaryCompoundRule rule)
    {
        if (rule is IMoEndoCompound endo)
            yield return endo.HeadLast ? ("left", rule.LeftMsaOA) : ("right", rule.RightMsaOA);
        else
        {
            yield return ("left", rule.LeftMsaOA);
            yield return ("right", rule.RightMsaOA);
        }
    }

    internal static bool Covers(IPartOfSpeech member, IPartOfSpeech category)
    {
        for (ICmObject? current = category; current is IPartOfSpeech; current = current.Owner)
            if (current.Guid == member.Guid) return true;
        return false;
    }

    private static IReadOnlyList<IMoStemName> StemNames(ILexEntry entry) =>
        entry.AlternateFormsOS.Concat(entry.LexemeFormOA is null ? [] : [entry.LexemeFormOA]).OfType<IMoStemAllomorph>()
            .Select(allomorph => allomorph.StemNameRA).OfType<IMoStemName>().ToArray();

    private static string Text(IMultiUnicode? name) =>
        name?.BestAnalysisAlternative.Text is { Length: > 0 } text and not "***" ? text : "unnamed";

    internal static string Message(Hit hit)
    {
        var shown = string.Join(", ", hit.Entries.Take(NamedEntryLimit).Select(entry => $"'{entry}'"));
        var more = hit.Entries.Count > NamedEntryLimit ? $" and {hit.Entries.Count - NamedEntryLimit} more" : "";
        return $"Compound rule '{hit.RuleName}': its {hit.Member} is not the head, yet entries in that category " +
            $"({shown}{more}) have an allomorph with stem name '{hit.StemNameText}'. The match is by category only: " +
            "it ignores the member's feature, inflection-class and restriction limits, so an entry outside them may be " +
            "named here though the rule never uses it. HermitCrab checks a stem name against the features of the whole " +
            "compound word, the head's inflection included, not the member's own, and excludes the entry's other " +
            "allomorphs wherever the stem name's region matches the word. A member with a stem name may therefore read " +
            "no case, or the compound may not parse at all, when the head carries a case " +
            "(sillsdev/machine#663; Black, Parsing Conceptual Introduction 3.7.1). Remove the stem name from the " +
            "member, or check each compound word it should parse.";
    }

    internal static IReadOnlyList<GrammarCheckAdvisoryObject> Objects(Hit hit) =>
    [
        new(CanonicalId.FromGuid(hit.Rule.Guid).Value, hit.RuleName),
        new(CanonicalId.FromGuid(hit.StemName.Guid).Value, hit.StemNameText),
    ];
}
