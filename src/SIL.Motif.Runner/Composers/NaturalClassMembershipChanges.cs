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
/// feature class lists the phonemes whose feature structure the class's structure subsumes: the phoneme carries every feature value the class
/// names. That is how Machine's synthesis matches a segment against a class, which decides what a word is accepted as (SynthesisRewriteRule
/// builds its MatcherSettings with the default MatchingMethod.Subsumption; Input.Matches then calls _fs.Subsumes(fs); phonological features
/// have no default values, so UseDefaults adds none). A phoneme with no value for a feature the class names is not listed. Analysis
/// (AnalysisRewriteRule, MatchingMethod.Unification) is looser on underspecified shapes, but its candidates are checked by synthesis.
/// The report helpers (<see cref="Members"/>/<see cref="Specified"/>) read closed values because the phonological feature system holds
/// only closed features; <see cref="TrySubsumes"/> also handles nested <see cref="IFsComplexValue"/> feature structures and returns
/// <see langword="null"/> for unsupported or incomplete specifications. The report is read from the project's own data: it
/// states which phonemes a class lists and which rules name the class, and says nothing about how a parser then treats the rule. Its output is
/// bounded: member lists, classes per rule, rules and total text are capped, and a truncation entry names the query that lists the rest.
/// </summary>
public static class NaturalClassMembershipChanges
{
    /// <summary>Related-object kind of a rule that uses a class whose members change; its Where holds the class's members before and after.</summary>
    public const string ClassUserRuleKind = "class-user-rule";

    /// <summary>Related-object kind of the warning for a class that now lists a phoneme another natural class also lists.</summary>
    public const string ClassGrowsKind = "warning-class-grows-into-other-classes";

    /// <summary>One class and the members it will list after the change.</summary>
    internal sealed record Change(IPhNaturalClass NaturalClass, IReadOnlyList<IPhPhoneme> After, IReadOnlyList<IPhPhoneme>? Before = null,
        IReadOnlyList<string>? Underspecified = null);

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
            var line = $"uses class '{name}': before {Members(cache, before)}, after {Members(cache, change.After)}" +
                (change.Underspecified is { Count: > 0 } under
                    ? $"; underspecified after [{string.Join(" ", under.Take(MaxMembersShown))}{(under.Count > MaxMembersShown ? $" +{under.Count - MaxMembersShown} more" : "")}]" +
                      " (not a member: the parser drops parses that need it)"
                    : "");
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
            if (others.Length == 0 || result.Count >= MaxWarnings) continue;
            var users = rules.Count(rule => perRule.TryGetValue(rule.Guid, out var held) && held.Where.Contains(line));
            result.Add(new ComposedRelatedObject(ClassGrowsKind, SoundSystemAuthoring.Id(change.NaturalClass).Value,
                $"{name}: now also lists phonemes that other natural classes list; {users} rule(s) use it and will meet the added phonemes",
                [.. others.Take(MaxMembersShown).Select(item => $"{Label(cache, item.Member)} is also in " +
                    string.Join(", ", item.Classes.Take(MaxMembersShown).Select(other => $"'{Named(other)}'"))),
                    .. others.Length > MaxMembersShown ? [$"+{others.Length - MaxMembersShown} more phoneme(s)"] : Array.Empty<string>()]));
        }
        var ruleObjects = perRule.Values.OrderBy(item => item.Rule.Guid).Select(item => new ComposedRelatedObject(ClassUserRuleKind,
            SoundSystemAuthoring.Id(item.Rule).Value, Named(item.Rule), Capped(item.Where))).ToList();
        var used = result.Sum(Size);
        var kept = 0;
        while (kept < ruleObjects.Count && kept < MaxRules && used + Size(ruleObjects[kept]) <= TextBudget) used += Size(ruleObjects[kept++]);
        result.AddRange(ruleObjects.Take(kept));
        if (kept < ruleObjects.Count)
            result.Add(new ComposedRelatedObject(TruncatedKind, SoundSystemAuthoring.Id(changes[0].NaturalClass).Value,
                $"{ruleObjects.Count - kept} more rule(s) use the changed classes and are not listed; next: motif query objects --where \"class is phonological_rule\" --select +detail",
                null));
        return result;
    }

    /// <summary>Related-object kind that says how many rules were left out to keep the report within its size bound.</summary>
    public const string TruncatedKind = "class-report-truncated";

    private const int MaxMembersShown = 6;
    private const int MaxClassesPerRule = 3;
    private const int MaxRules = 12;
    private const int MaxWarnings = 5;
    private const int TextBudget = 6000;

    private static int Size(ComposedRelatedObject item) => item.Id.Length + item.Name.Length + (item.Where?.Sum(line => line.Length) ?? 0);

    private static string[] Capped(List<string> lines) => lines.Count <= MaxClassesPerRule ? lines.ToArray()
        : [.. lines.Take(MaxClassesPerRule), $"+{lines.Count - MaxClassesPerRule} more changed class(es) use it; next: motif query objects --where \"class is natural_class\""];

    /// <summary>The phonemes a class lists now: a segment class's own members, a feature class's unifying phonemes.</summary>
    internal static IReadOnlyList<IPhPhoneme> Members(IPhNaturalClass naturalClass) => naturalClass switch
    {
        IPhNCSegments segments => segments.SegmentsRC.ToArray(),
        IPhNCFeatures features => Phonemes(naturalClass.Cache).Where(phoneme => Subsumes(Specified(features.FeaturesOA), Specified(phoneme.FeaturesOA))).ToArray(),
        _ => [],
    };

    /// <summary>Every phoneme of every phoneme set, in project order.</summary>
    internal static IPhPhoneme[] Phonemes(LcmCache cache) =>
        cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.SelectMany(set => set.PhonemesOC).ToArray();

    /// <summary>The closed feature values of a structure, by feature then value guid.</summary>
    internal static Dictionary<Guid, Guid> Specified(IFsFeatStruc? structure) =>
        structure is null ? [] : structure.FeatureSpecsOC.OfType<IFsClosedValue>().Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null)
            .GroupBy(spec => spec.FeatureRA!.Guid).ToDictionary(group => group.Key, group => group.First().ValueRA!.Guid);

    /// <summary>True when the phoneme has a value for every feature the class names and each value is the class's.</summary>
    internal static bool Subsumes(IReadOnlyDictionary<Guid, Guid> wanted, IReadOnlyDictionary<Guid, Guid> have) =>
        wanted.All(pair => have.TryGetValue(pair.Key, out var value) && value == pair.Value);

    /// <summary>
    /// Determines statically whether <paramref name="phoneme"/> satisfies (is subsumed by) <paramref name="naturalClass"/>'s
    /// feature specification. Returns <see langword="null"/> when the specification contains unsupported or incomplete feature
    /// specifications that cannot be evaluated statically.
    /// </summary>
    internal static bool? MatchesFeatureClass(IPhPhoneme phoneme, IPhNCFeatures naturalClass) =>
        TrySubsumes(naturalClass.FeaturesOA, phoneme.FeaturesOA);

    /// <summary>
    /// Determines statically whether <paramref name="have"/> satisfies (is subsumed by) <paramref name="wanted"/>: every closed
    /// or nested complex feature specification in <paramref name="wanted"/> must be present with an equal or recursively subsumed
    /// value in <paramref name="have"/>. An absent or empty <paramref name="wanted"/> structure subsumes every structure
    /// (<see langword="true"/>). Returns <see langword="null"/> if <paramref name="wanted"/> (or a matching feature on
    /// <paramref name="have"/>) contains an unsupported or incomplete feature specification (such as a negated, disjunctive, open,
    /// or shared value, or a specification missing its feature or value).
    /// </summary>
    internal static bool? TrySubsumes(IFsFeatStruc? wanted, IFsFeatStruc? have)
    {
        if (wanted is null || wanted.FeatureSpecsOC.Count == 0)
            return true;

        var matchedAll = true;
        var sawUnknown = false;
        foreach (var spec in wanted.FeatureSpecsOC)
        {
            var result = SpecSubsumes(spec, have);
            if (result is null) sawUnknown = true;
            else if (!result.Value) matchedAll = false;
        }
        return sawUnknown ? null : matchedAll;
    }

    private static bool? SpecSubsumes(IFsFeatureSpecification wantedSpec, IFsFeatStruc? have)
    {
        switch (wantedSpec)
        {
            case IFsClosedValue closed:
                if (closed.FeatureRA is null || closed.ValueRA is null) return null;
                if (have is null) return false;
                var closedCandidates = have.FeatureSpecsOC
                    .Where(candidate => candidate.FeatureRA?.Guid == closed.FeatureRA.Guid).ToArray();
                if (closedCandidates.Length == 0) return false;
                if (closedCandidates.Any(candidate => candidate is not IFsClosedValue { ValueRA: not null })) return null;
                return closedCandidates.OfType<IFsClosedValue>()
                    .Any(candidate => candidate.ValueRA!.Guid == closed.ValueRA.Guid);

            case IFsComplexValue complex:
                if (complex.FeatureRA is null || complex.ValueOA is not IFsFeatStruc wantNested) return null;
                if (have is null) return false;
                var complexCandidates = have.FeatureSpecsOC
                    .Where(candidate => candidate.FeatureRA?.Guid == complex.FeatureRA.Guid).ToArray();
                if (complexCandidates.Length == 0) return false;
                if (complexCandidates.Any(candidate => candidate is not IFsComplexValue { ValueOA: IFsFeatStruc })) return null;
                var nestedUnknown = false;
                foreach (var candidate in complexCandidates.OfType<IFsComplexValue>())
                {
                    var nested = TrySubsumes(wantNested, (IFsFeatStruc)candidate.ValueOA);
                    if (nested is true) return true;
                    if (nested is null) nestedUnknown = true;
                }
                return nestedUnknown ? null : false;

            default:
                return null;
        }
    }

    /// <summary>The class's features the phoneme leaves unset, when every other named feature agrees; empty otherwise.</summary>
    internal static IReadOnlyList<Guid> Unset(IReadOnlyDictionary<Guid, Guid> wanted, IReadOnlyDictionary<Guid, Guid> have)
    {
        var missing = wanted.Keys.Where(feature => !have.ContainsKey(feature)).ToArray();
        return missing.Length > 0 && wanted.All(pair => !have.TryGetValue(pair.Key, out var value) || value == pair.Value) ? missing : [];
    }

    private static string FeatureName(LcmCache cache, Guid feature) =>
        cache.ServiceLocator.ObjectRepository.TryGetObject(feature, out var found) && found is IFsFeatDefn defn
            ? defn.Name.BestAnalysisAlternative.Text ?? feature.ToString() : feature.ToString();

    /// <summary>
    /// Lists the rules whose feature classes list different phonemes once the feature edit is applied: an edit of a phoneme's features
    /// moves it in or out of the classes it now unifies with, and an edit of a class's features changes the class's own members.
    /// </summary>
    public static IReadOnlyList<ComposedRelatedObject> ReportFeatureEdit(LcmCache cache, EditFeatureValuesIntent intent, bool targetIsClass)
    {
        var phonemes = Phonemes(cache);
        var target = ReferenceFieldLowering.Resolve<ICmObject>(cache, intent.Target, "feature edit");
        IFsFeatStruc? current;
        if (targetIsClass && target is IPhNCFeatures featureClass) current = featureClass.FeaturesOA;
        else if (!targetIsClass && target is IPhPhoneme phonemeTarget) current = phonemeTarget.FeaturesOA;
        else return [];
        var edited = Edit(Specified(current), intent);
        var changes = new List<Change>();
        foreach (var naturalClass in cache.LangProject.PhonologicalDataOA.NaturalClassesOS.OfType<IPhNCFeatures>())
        {
            var before = Members(naturalClass);
            var wanted = targetIsClass && naturalClass.Guid == target.Guid ? edited : Specified(naturalClass.FeaturesOA);
            var haves = phonemes.Select(phoneme => (Phoneme: phoneme, Have: !targetIsClass && phoneme.Guid == target.Guid ? edited : Specified(phoneme.FeaturesOA))).ToArray();
            var after = haves.Where(item => Subsumes(wanted, item.Have)).Select(item => item.Phoneme).ToArray();
            var under = haves.Select(item => (item.Phoneme, Missing: Unset(wanted, item.Have))).Where(item => item.Missing.Count > 0)
                .Select(item => $"{Label(cache, item.Phoneme)} ({string.Join(", ", item.Missing.Select(feature => FeatureName(cache, feature)))})").ToArray();
            if (!before.SequenceEqual(after)) changes.Add(new Change(naturalClass, after, before, under));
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
        members.Take(MaxMembersShown + 1).Count() <= MaxMembersShown
            ? "[" + string.Join(" ", members.Select(member => Label(cache, member))) + "]"
            : "[" + string.Join(" ", members.Take(MaxMembersShown).Select(member => Label(cache, member))) + $" +{members.Count() - MaxMembersShown} more]";

    private static string Label(LcmCache cache, IPhPhoneme phoneme) =>
        phoneme.CodesOS.Select(code => code.Representation.get_String(cache.DefaultVernWs)?.Text)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? SoundSystemAuthoring.Id(phoneme).Value;
}
