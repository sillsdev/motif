using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Reports what a change to a natural class's members does to the rules that use it. For each changed class it lists every
/// rule that uses the class, with the class's member set before and after. It adds a structured warning, in the related objects and not a
/// refusal, when the class now lists a phoneme that another natural class also lists. A segment class lists the phonemes it names; a
/// feature class lists the phonemes whose feature structure unifies with the class's, which is how the FieldWorks loader builds the class
/// (HCLoader.cs, a feature class is a NaturalClass of the class's feature structure) and how Hermit Crab matches it (Machine
/// FeatureStruct.IsUnifiableImpl: a feature the phoneme has no value for unifies with any value). The report is read from the project's own data:
/// it states which phonemes a class lists and which rules name the class, and says nothing about how a parser then treats the rule.
/// </summary>
public static class NaturalClassMembershipChanges
{
    /// <summary>Related-object kind of a rule that uses a class whose members change; its Where holds the class's members before and after.</summary>
    public const string ClassUserRuleKind = "class-user-rule";

    /// <summary>Related-object kind of the warning for a class that now lists a phoneme another natural class also lists.</summary>
    public const string ClassGrowsKind = "warning-class-grows-into-other-classes";

    /// <summary>One class and the members it will list after the change.</summary>
    internal sealed record Change(IPhNaturalClass NaturalClass, IReadOnlyList<IPhPhoneme> After, IReadOnlyList<IPhPhoneme>? Before = null);

    /// <summary>Lists each rule that uses a changed class and warns for each class that grows into another class's members.</summary>
    internal static IReadOnlyList<ComposedRelatedObject> Report(LcmCache cache, IReadOnlyList<Change> changes)
    {
        var result = new List<ComposedRelatedObject>();
        var rules = cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().ToArray();
        var perRule = new Dictionary<Guid, (IPhSegmentRule Rule, List<string> Where)>();
        var afterByClass = changes.ToDictionary(change => change.NaturalClass.Guid, change => change.After);
        IReadOnlyList<IPhPhoneme> AfterMembers(IPhNaturalClass naturalClass) =>
            afterByClass.TryGetValue(naturalClass.Guid, out var after) ? after : Members(naturalClass);
        foreach (var change in changes)
        {
            var before = (change.Before ?? Members(change.NaturalClass)).ToArray();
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
                    .Where(other => other.Guid != change.NaturalClass.Guid && AfterMembers(other).Contains(member)).ToArray()))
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

    /// <summary>The phonemes a class lists now: a segment class's own members, a feature class's unifying phonemes.</summary>
    internal static IReadOnlyList<IPhPhoneme> Members(IPhNaturalClass naturalClass) => naturalClass switch
    {
        IPhNCSegments segments => segments.SegmentsRC.ToArray(),
        IPhNCFeatures features => Phonemes(naturalClass.Cache).Where(phoneme => Unifies(Specified(features.FeaturesOA), Specified(phoneme.FeaturesOA))).ToArray(),
        _ => [],
    };

    /// <summary>Every phoneme of every phoneme set, in project order.</summary>
    internal static IPhPhoneme[] Phonemes(LcmCache cache) =>
        cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.SelectMany(set => set.PhonemesOC).ToArray();

    /// <summary>The closed feature values of a structure, by feature then value guid.</summary>
    internal static Dictionary<Guid, Guid> Specified(IFsFeatStruc? structure) =>
        structure is null ? [] : structure.FeatureSpecsOC.OfType<IFsClosedValue>().Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null)
            .GroupBy(spec => spec.FeatureRA!.Guid).ToDictionary(group => group.Key, group => group.First().ValueRA!.Guid);

    /// <summary>True when every feature the class names is absent from the phoneme or has the same value there.</summary>
    internal static bool Unifies(IReadOnlyDictionary<Guid, Guid> wanted, IReadOnlyDictionary<Guid, Guid> have) =>
        wanted.All(pair => !have.TryGetValue(pair.Key, out var value) || value == pair.Value);

    /// <summary>
    /// Lists the rules whose feature classes list different phonemes once the feature edit is applied: an edit of a phoneme's features
    /// moves it in or out of the classes it now unifies with, and an edit of a class's features changes the class's own members.
    /// </summary>
    public static IReadOnlyList<ComposedRelatedObject> ReportFeatureEdit(LcmCache cache, EditFeatureValuesIntent intent, bool targetIsClass)
    {
        var phonemes = Phonemes(cache);
        var target = ReferenceFieldLowering.Resolve<ICmObject>(cache, intent.Target, "feature edit");
        var edited = Edit(Specified(targetIsClass ? ((IPhNCFeatures)target).FeaturesOA : ((IPhPhoneme)target).FeaturesOA), intent);
        var changes = new List<Change>();
        foreach (var naturalClass in cache.LangProject.PhonologicalDataOA.NaturalClassesOS.OfType<IPhNCFeatures>())
        {
            var before = Members(naturalClass);
            var wanted = targetIsClass && naturalClass.Guid == target.Guid ? edited : Specified(naturalClass.FeaturesOA);
            var after = phonemes.Where(phoneme => Unifies(wanted, !targetIsClass && phoneme.Guid == target.Guid ? edited : Specified(phoneme.FeaturesOA))).ToArray();
            if (!before.SequenceEqual(after)) changes.Add(new Change(naturalClass, after, before));
        }
        return changes.Count == 0 ? [] : Report(cache, changes);
    }

    private static Dictionary<Guid, Guid> Edit(Dictionary<Guid, Guid> current, EditFeatureValuesIntent intent)
    {
        var result = new Dictionary<Guid, Guid>(current);
        foreach (var feature in intent.Clear) result.Remove(feature.ToGuid());
        foreach (var pair in intent.Set) result[pair.Feature.ToGuid()] = pair.Value.ToGuid();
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
