using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Deletes one compound rule. FieldWorks path: Grammar, Compound Rules, select the rule, Delete
/// (<c>IMoMorphData.CompoundRulesOS</c>, LibLCM <c>ICmObject.Delete</c>). Turning the rule off with
/// <c>compose-edit-compound-rule</c> keeps it; deletion is final.
/// </summary>
/// <param name="Target">Canonical id of an existing endocentric or exocentric compound rule.</param>
/// <param name="ExpectedName">The name the rule must still carry, or for a rule with no name what it joins, such as "Noun + Noun makes a Noun"; so the wrong rule is never deleted.</param>
public sealed record DeleteCompoundRuleIntent(CanonicalId Target, string ExpectedName);

/// <summary>Parses the closed JSON intent for deleting a compound rule.</summary>
public static class DeleteCompoundRuleIntentParser
{
    /// <summary>Reads the target and the expected name.</summary>
    public static DeleteCompoundRuleIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteCompoundRule", "target", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "target"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }
}

/// <summary>
/// Builds the deletion after the name guard. It does not refuse because something refers to the rule: FieldWorks allows
/// the delete, and the Dry Run warning lists the referrers (<see cref="CompoundRuleDeleteWarnings"/>).
/// </summary>
public static class DeleteCompoundRuleComposer
{
    private const string ConstructName = "DeleteCompoundRule";

    /// <summary>Returns the deletion, or throws on a target that is not a compound rule or on a stale name.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, DeleteCompoundRuleIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var rule = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Target, ConstructName) as IMoCompoundRule
            ?? throw new InvalidOperationException(
                $"'{ConstructName}': target '{intent.Target.Value}' is not a compound rule. Only an endocentric or exocentric compound rule can be deleted here.");
        var names = new List<string>();
        foreach (var ws in rule.Name.AvailableWritingSystemIds)
            if (rule.Name.get_String(ws).Text is { Length: > 0 } text) names.Add(text);
        names.Add(CompoundRuleDeleteWarnings.Joins(rule));
        var wanted = intent.ExpectedName.Normalize(System.Text.NormalizationForm.FormC);
        if (!names.Exists(name => string.Equals(name.Normalize(System.Text.NormalizationForm.FormC), wanted, StringComparison.Ordinal)))
            throw new InvalidOperationException(
                $"'{ConstructName}': '{intent.Target.Value}' is {string.Join(" / ", names.ConvertAll(n => $"'{n}'"))}, not '{intent.ExpectedName}'.");
        return [new OperationEnvelope(CanonicalId.Mint(), CompoundRuleDeleteOperationKinds.Delete,
            target: intent.Target, after: JsonSerializer.SerializeToElement(new { }),
            rationale: "Authored by the DeleteCompoundRule composer: the rule is deleted with its member analyses.")];
    }
}
