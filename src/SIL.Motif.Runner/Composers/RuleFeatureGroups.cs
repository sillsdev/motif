using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// How HermitCrab matches the features a phonological rule requires or excludes. FieldWorks loads every inflection
/// class into one "any of these" group and every exception feature into an "all of these" group (HCLoader.cs
/// LoadLanguage, lines 181 and 192). A rule that excludes a feature of an any-of group excludes a word only when the
/// word carries every named member of that group (Machine MprFeatureSet.IsMatchExcluded, lines 72-95), and a stem has
/// one inflection class, so two or more excluded classes exclude no word. HCLoader expands a class to itself and
/// all its subclasses (LoadAllInflClasses, line 2642), so a class with subclasses counts as several.
/// </summary>
public static class RuleFeatureGroups
{
    /// <summary>The name of the group the loader puts every inflection class in.</summary>
    public const string InflectionClasses = "inflection-classes";

    /// <summary>The name of the group the loader puts every exception feature in.</summary>
    public const string ExceptionFeatures = "exception-features";

    /// <summary>The classes HermitCrab sees for the chosen items: each chosen class and all its subclasses, once each.</summary>
    public static IReadOnlyList<IMoInflClass> ExcludedClassMembers(IEnumerable<ICmObject> chosen) =>
        chosen.OfType<IMoInflClass>().SelectMany(Expand).DistinctBy(c => c.Guid).ToArray();

    /// <summary>Whether excluding <paramref name="chosen"/> names two or more members of the inflection-class group.</summary>
    public static bool ExcludesNoWord(IEnumerable<ICmObject> chosen) => ExcludedClassMembers(chosen).Count >= 2;

    /// <summary>Throws a refusal for an excluded set that excludes no word; its message gives two ways to get the intended effect.</summary>
    public static void RequireExcludable(IEnumerable<ICmObject> chosen, string field)
    {
        var items = chosen.ToArray();
        var members = ExcludedClassMembers(items);
        if (members.Count < 2) return;
        var named = items.OfType<IMoInflClass>().Select(c => $"'{Name(c)}'").ToArray();
        var subclassed = items.OfType<IMoInflClass>().Where(c => c.SubclassesOC.Count > 0).Select(c => $"'{Name(c)}'").ToArray();
        var because = subclassed.Length > 0
            ? $" {string.Join(", ", subclassed)} counts as {members.Count} classes because HermitCrab reads a class together with its subclasses."
            : string.Empty;
        throw new RuleFeatureGroupRefusal(
            $"'{field}' names {members.Count} inflection classes ({string.Join(", ", named)}), and HermitCrab excludes a word " +
            "only when it carries every one of them; a stem has one class, so this rule would exclude nothing." + because +
            " Tag the stems to exclude with one exception feature and exclude that feature, or merge the classes into one.",
            string.Join(",", members.Select(c => CanonicalId.FromGuid(c.Guid).Value).Order(StringComparer.Ordinal)));
    }

    /// <summary>
    /// The match type of each feature group a rule's right-hand sides name, for the rule read: which group, whether
    /// a word needs any or all of its members, and whether an excluded any-of group can exclude no word.
    /// </summary>
    public static JsonArray Describe(IPhRegularRule rule)
    {
        var result = new JsonArray();
        var number = 0;
        foreach (var rhs in rule.RightHandSidesOS)
        {
            number++;
            Add(result, number, "required", rhs.ReqRuleFeatsRC.Select(w => w.ItemRA).OfType<ICmObject>().ToArray());
            Add(result, number, "excluded", rhs.ExclRuleFeatsRC.Select(w => w.ItemRA).OfType<ICmObject>().ToArray());
        }
        return result;
    }

    private static void Add(JsonArray result, int rightHandSide, string role, ICmObject[] items)
    {
        foreach (var (group, matchType, chosen) in new[]
                 {
                     (InflectionClasses, "any", items.OfType<IMoInflClass>().Cast<ICmObject>().ToArray()),
                     (ExceptionFeatures, "all", items.Where(i => i is not IMoInflClass).ToArray()),
                 })
        {
            if (chosen.Length == 0) continue;
            var members = group == InflectionClasses ? ExcludedClassMembers(chosen).Count : chosen.Length;
            var entry = new JsonObject
            {
                ["rightHandSide"] = rightHandSide, ["role"] = role, ["group"] = group, ["matchType"] = matchType,
                ["features"] = new JsonArray(chosen.Select(i => CanonicalId.FromGuid(i.Guid).Value).Order(StringComparer.Ordinal)
                    .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()),
                ["effect"] = Effect(role, matchType),
            };
            if (role == "excluded" && matchType == "any")
            {
                entry["members"] = members;
                entry["excludesNoWord"] = members >= 2;
            }
            result.Add(entry);
        }
    }

    private static string Effect(string role, string matchType) => (role, matchType) switch
    {
        ("excluded", "any") => "A word is excluded only when it carries every one of these.",
        ("excluded", _) => "A word is excluded when it carries any one of these.",
        (_, "any") => "A word needs at least one of these.",
        _ => "A word needs every one of these.",
    };

    private static IEnumerable<IMoInflClass> Expand(IMoInflClass inflectionClass) =>
        new[] { inflectionClass }.Concat(inflectionClass.SubclassesOC.SelectMany(Expand));

    /// <summary>The class name, or its id when it has no name.</summary>
    public static string Name(IMoInflClass inflectionClass) =>
        inflectionClass.Name.BestAnalysisAlternative.Text is { Length: > 0 } name ? name : CanonicalId.FromGuid(inflectionClass.Guid).Value;

    /// <summary>The rules and right-hand sides of the project whose excluded inflection classes exclude no word.</summary>
    public static IReadOnlyList<(IPhRegularRule Rule, int RightHandSide, IReadOnlyList<IMoInflClass> Members)> Find(LcmCache cache)
    {
        var found = new List<(IPhRegularRule, int, IReadOnlyList<IMoInflClass>)>();
        foreach (var rule in cache.LangProject.PhonologicalDataOA?.PhonRulesOS.OfType<IPhRegularRule>() ?? [])
        {
            var number = 0;
            foreach (var rhs in rule.RightHandSidesOS)
            {
                number++;
                var members = ExcludedClassMembers(rhs.ExclRuleFeatsRC.Select(w => w.ItemRA).OfType<ICmObject>());
                if (members.Count >= 2) found.Add((rule, number, members));
            }
        }
        return found;
    }
}

/// <summary>An excluded set of inflection classes that HermitCrab can never match.</summary>
internal sealed class RuleFeatureGroupRefusal(string message, string classes)
    : ProposalRefusalException(RefusalCodes.PhonologicalRuleExcludedClassesAnyOf, FailureReason.Refused, message,
        new Dictionary<string, string> { ["classes"] = classes });
