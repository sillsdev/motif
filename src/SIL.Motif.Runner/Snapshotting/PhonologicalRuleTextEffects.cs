using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// One effect per phonological rule whose name or text changed, with the rule's id, name and its before and after text in
/// <see cref="PhonologicalRuleNotation"/>. The field-level effects of a rule edit name the right-hand-side and context objects, never the rule.
/// </summary>
public static class PhonologicalRuleTextEffects
{
    /// <summary>The effect field that carries a rule's text.</summary>
    public const string Field = "grammar/phSegmentRule/notation";

    /// <summary>Each rule's name and text, by rule id.</summary>
    public static IReadOnlyDictionary<CanonicalId, (string Name, string Text)> Read(LcmCache cache) =>
        cache.LangProject.PhonologicalDataOA.PhonRulesOS.ToDictionary(rule => CanonicalId.FromGuid(rule.Guid),
            rule => (rule.Name.BestAnalysisAlternative?.Text ?? string.Empty, PhonologicalRuleNotation.Render(rule)));

    /// <summary>Appends an effect for every rule created, deleted, renamed or rewritten since <paramref name="before"/>.</summary>
    public static void Append(IReadOnlyDictionary<CanonicalId, (string Name, string Text)> before, LcmCache cache, List<ExpectedEffect> effects)
    {
        var after = Read(cache);
        foreach (var id in before.Keys.Union(after.Keys).OrderBy(key => key.Value, System.StringComparer.Ordinal))
        {
            var had = before.TryGetValue(id, out var was);
            var has = after.TryGetValue(id, out var now);
            if (had && has && was == now) continue;
            var preview = JsonSerializer.SerializeToElement(new
            {
                ruleId = id.Value, name = has ? now.Name : was.Name, before = had ? was.Text : null, after = has ? now.Text : null,
            });
            effects.Add(new ExpectedEffect(id, Field, Map(had, was), Map(has, now), preview));
        }
    }

    private static Dictionary<string, string> Map(bool present, (string Name, string Text) rule) =>
        present ? new() { ["name"] = rule.Name, ["notation"] = rule.Text } : new();
}
