using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Reports what a change to a segment natural class's member list does to the rules that use it. For each changed class it lists every
/// rule that uses the class, with the class's member set before and after. It adds a structured warning, in the related objects and not a
/// refusal, when the class now lists a phoneme that another natural class also lists. The report is read from the project's own data:
/// it states which phonemes a class lists and which rules name the class, and says nothing about how a parser then treats the rule.
/// </summary>
public static class NaturalClassMembershipChanges
{
    /// <summary>Related-object kind of a rule that uses a class whose members change; its Where holds the class's members before and after.</summary>
    public const string ClassUserRuleKind = "class-user-rule";

    /// <summary>Related-object kind of the warning for a class that now lists a phoneme another natural class also lists.</summary>
    public const string ClassGrowsKind = "warning-class-grows-into-other-classes";

    /// <summary>One class and the members it will list after the change.</summary>
    internal sealed record Change(IPhNCSegments NaturalClass, IReadOnlyList<IPhPhoneme> After);

    /// <summary>Lists each rule that uses a changed class and warns for each class that grows into another class's members.</summary>
    internal static IReadOnlyList<ComposedRelatedObject> Report(LcmCache cache, IReadOnlyList<Change> changes)
    {
        var result = new List<ComposedRelatedObject>();
        var rules = cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().ToArray();
        var perRule = new Dictionary<Guid, (IPhSegmentRule Rule, List<string> Where)>();
        foreach (var change in changes)
        {
            var before = change.NaturalClass.SegmentsRC.ToArray();
            var name = Named(change.NaturalClass);
            var line = $"uses class '{name}': before {Members(cache, before)}, after {Members(cache, change.After)}";
            foreach (var rule in rules.Where(rule => EditNaturalClassComposer.RuleContexts(rule).OfType<IPhSimpleContextNC>()
                         .Any(context => context.FeatureStructureRA?.Guid == change.NaturalClass.Guid)))
            {
                if (!perRule.TryGetValue(rule.Guid, out var held)) perRule[rule.Guid] = held = (rule, []);
                held.Where.Add(line);
            }

            var gained = change.After.Where(member => !before.Contains(member)).ToArray();
            var others = gained.Select(member => (Member: member, Classes: cache.LangProject.PhonologicalDataOA.NaturalClassesOS
                    .OfType<IPhNCSegments>().Where(other => other.Guid != change.NaturalClass.Guid && other.SegmentsRC.Contains(member)).ToArray()))
                .Where(item => item.Classes.Length > 0).ToArray();
            if (others.Length == 0) continue;
            var users = rules.Count(rule => perRule.TryGetValue(rule.Guid, out var held) && held.Where.Contains(line));
            result.Add(new ComposedRelatedObject(ClassGrowsKind, SoundSystemAuthoring.Id(change.NaturalClass).Value,
                $"{name}: now also lists phonemes that other natural classes list; {users} rule(s) use it and will meet the added phonemes",
                others.Select(item => $"{Label(cache, item.Member)} is also in " +
                    string.Join(", ", item.Classes.Select(other => $"'{Named(other)}'"))).ToArray()));
        }
        result.AddRange(perRule.Values.OrderBy(item => item.Rule.Guid).Select(item => new ComposedRelatedObject(ClassUserRuleKind,
            SoundSystemAuthoring.Id(item.Rule).Value, Named(item.Rule), item.Where.ToArray())));
        return result;
    }

    private static string Named(IPhNaturalClass naturalClass) =>
        EditPhonemeComposer.Named(naturalClass.Name.BestAnalysisAlternative.Text, naturalClass.Guid);

    private static string Named(IPhSegmentRule rule) => EditPhonemeComposer.Named(rule.Name.BestAnalysisAlternative.Text, rule.Guid);

    private static string Members(LcmCache cache, IEnumerable<IPhPhoneme> members) =>
        "[" + string.Join(" ", members.Select(member => Label(cache, member))) + "]";

    private static string Label(LcmCache cache, IPhPhoneme phoneme) =>
        phoneme.CodesOS.Select(code => code.Representation.get_String(cache.DefaultVernWs)?.Text)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? SoundSystemAuthoring.Id(phoneme).Value;
}
