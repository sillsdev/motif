using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Builds the Disabled write and the member restriction writes for a compound rule without changing the cache.</summary>
public static class EditCompoundRuleComposer
{
    private const string ConstructName = "EditCompoundRule";
    private const string Rationale = "Authored by the EditCompoundRule composer.";

    /// <summary>
    /// Resolves the exact rule, then returns an unconditional Disabled write when asked (a stale expected value is
    /// refused before a Draft receives it) and the reference writes that make each member's exception features and
    /// the compound's inflection class what the intent says.
    /// </summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditCompoundRuleIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (!EditCompoundRuleIntentParser.HasChange(intent))
            throw new InvalidOperationException($"'{ConstructName}': {EditCompoundRuleIntentParser.NothingToChange}");
        if ((intent.ExpectedDisabled is null) != (intent.Disabled is null))
            throw new InvalidOperationException($"'{ConstructName}': 'expectedDisabled' and 'disabled' go together.");
        if (intent.ResultInflectionClass is not null && intent.ClearResultInflectionClass)
            throw new InvalidOperationException(
                $"'{ConstructName}': give 'resultInflectionClass' or 'clearResultInflectionClass', not both.");

        var target = ReferenceFieldLowering.Resolve<ICmObject>(cache, intent.Target, ConstructName);
        if (target is not IMoCompoundRule rule)
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{intent.Target.Value}' is not a compound rule. " +
                "Only an endocentric or exocentric compound rule can be edited here.");

        var operations = new List<OperationEnvelope>();
        if (intent.Disabled is { } disabled)
        {
            if (rule.Disabled != intent.ExpectedDisabled)
                throw new InvalidOperationException(
                    $"'{ConstructName}': target '{intent.Target.Value}' has Disabled={rule.Disabled}; " +
                    $"the intent expected Disabled={intent.ExpectedDisabled}.");
            operations.Add(new OperationEnvelope(
                operationId: CanonicalId.Mint(),
                kind: MoCompoundRuleDisabledOperationKinds.SetDisabled,
                target: intent.Target,
                after: JsonSerializer.SerializeToElement(new { value = disabled }),
                rationale: Rationale));
        }

        if (intent.InflectBeforeCompounding is { } inflect)
            operations.AddRange(SetBeforeCompounding(cache, rule, BeforeCompoundingOption.InflectBeforeCompounding, inflect));
        if (intent.DeriveBeforeCompounding is { } derive)
            operations.AddRange(SetBeforeCompounding(cache, rule, BeforeCompoundingOption.DeriveBeforeCompounding, derive));

        if (intent.MaxApps is { } maxApps)
            operations.AddRange(SetMaxApps(cache, rule, intent.ExpectedMaxApps, maxApps));

        if (rule is not IMoBinaryCompoundRule binary)
            throw new InvalidOperationException($"'{ConstructName}': target '{intent.Target.Value}' is not a binary compound rule.");
        if (intent.LeftPartOfSpeech is not null)
            operations.AddRange(SetCategory(cache, binary.LeftMsaOA, "left", intent.LeftPartOfSpeech.Value));
        if (intent.RightPartOfSpeech is not null)
            operations.AddRange(SetCategory(cache, binary.RightMsaOA, "right", intent.RightPartOfSpeech.Value));
        if (intent.LeftExceptionFeatures is { } left)
            operations.AddRange(SetFeatures(cache, binary.LeftMsaOA, "left", left));
        if (intent.RightExceptionFeatures is { } right)
            operations.AddRange(SetFeatures(cache, binary.RightMsaOA, "right", right));
        if (intent.ResultInflectionClass is not null || intent.ClearResultInflectionClass)
            operations.AddRange(SetResultClass(cache, rule, intent));
        return operations;
    }

    /// <summary>Writes the option into the project's parser settings unless it already holds the value.</summary>
    private static IEnumerable<OperationEnvelope> SetBeforeCompounding(LcmCache cache, IMoCompoundRule rule,
        BeforeCompoundingOption option, bool wanted)
    {
        var morphData = cache.LangProject.MorphologicalDataOA ?? throw new InvalidOperationException(
            $"'{ConstructName}': the project has no morphology data to hold the option.");
        var name = CompoundRuleBeforeCompoundingParserParameters.Attribute(option);
        bool current;
        try { current = CompoundRuleBeforeCompoundingParserParameters.Read(morphData.ParserParameters, rule.Guid, option); }
        catch (System.Xml.XmlException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's ParserParameters is not well-formed XML ({error.Message}); fix it in FieldWorks first.");
        }
        catch (FormatException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's {name} for this rule is not true or false ({error.Message}); fix it in FieldWorks first.");
        }
        if (current == wanted) yield break;
        yield return new OperationEnvelope(CanonicalId.Mint(), MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.For(option),
            target: CanonicalId.FromGuid(morphData.Guid),
            after: JsonSerializer.SerializeToElement(new { rule = CanonicalId.FromGuid(rule.Guid).Value, value = wanted }),
            rationale: Rationale);
    }

    /// <summary>Writes the repeat count into the project's parser settings unless it already holds it.</summary>
    private static IEnumerable<OperationEnvelope> SetMaxApps(LcmCache cache, IMoCompoundRule rule, int? expected, int wanted)
    {
        if (rule is not IMoEndoCompound) throw CompoundRuleMaxApps.Exocentric();
        CompoundRuleMaxApps.RequireCount(wanted);
        var morphData = cache.LangProject.MorphologicalDataOA ?? throw new InvalidOperationException(
            $"'{ConstructName}': the project has no morphology data to hold maxApps.");
        int current;
        try { current = CompoundRuleMaxAppsParserParameters.Read(morphData.ParserParameters, rule.Guid); }
        catch (System.Xml.XmlException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's ParserParameters is not well-formed XML ({error.Message}); fix it in FieldWorks first.");
        }
        catch (FormatException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's maxApps for this rule is not a whole number ({error.Message}); fix it in FieldWorks first.");
        }
        if (expected is { } held && current != held)
            throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleMaxAppsStale,
                $"'{ConstructName}': the project has maxApps={current} for this rule; the intent expected maxApps={held}.");
        if (current == wanted) yield break;
        yield return new OperationEnvelope(CanonicalId.Mint(), MoMorphDataCompoundRuleMaxAppsOperationKinds.Set,
            target: CanonicalId.FromGuid(morphData.Guid),
            after: JsonSerializer.SerializeToElement(new { rule = CanonicalId.FromGuid(rule.Guid).Value, maxApps = wanted }),
            rationale: Rationale);
    }

    /// <summary>Gives a member the category; the Dry Run warns of what that drops.</summary>
    private static IEnumerable<OperationEnvelope> SetCategory(LcmCache cache, IMoStemMsa? member, string side, CanonicalId wanted)
    {
        if (member is null)
            throw new InvalidOperationException($"'{ConstructName}': the rule has no {side} member analysis to retarget.");
        var category = CompoundRule.ResolveCategory(cache, wanted, side);
        if (member.PartOfSpeechRA?.Guid == category.Guid) yield break;
        yield return new OperationEnvelope(CanonicalId.Mint(), MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
            target: CanonicalId.FromGuid(member.Guid),
            after: JsonSerializer.SerializeToElement(new { @ref = CanonicalId.FromGuid(category.Guid).Value }), rationale: Rationale);
    }

    private static IEnumerable<OperationEnvelope> SetFeatures(LcmCache cache, IMoStemMsa? member, string side,
        IReadOnlyList<CanonicalId> wanted)
    {
        if (member is null)
            throw new InvalidOperationException($"'{ConstructName}': the rule has no {side} member analysis to restrict.");
        var features = CompoundRule.ResolveFeatures(cache, wanted, side)!;
        var wantedGuids = features.Select(feature => feature.Guid).ToHashSet();
        var memberId = CanonicalId.FromGuid(member.Guid);
        foreach (var gone in member.ProdRestrictRC.Where(feature => !wantedGuids.Contains(feature.Guid))
                     .OrderBy(feature => feature.Guid))
            yield return Reference(MoStemMsaProdRestrictOperationKinds.RemoveRefProdRestrict, memberId, gone.Guid);
        var present = member.ProdRestrictRC.Select(feature => feature.Guid).ToHashSet();
        foreach (var added in features.Where(feature => !present.Contains(feature.Guid)).OrderBy(feature => feature.Guid))
            yield return Reference(MoStemMsaProdRestrictOperationKinds.AddRefProdRestrict, memberId, added.Guid);
    }

    private static OperationEnvelope Reference(string kind, CanonicalId member, Guid feature) => new(CanonicalId.Mint(), kind,
        target: member, after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(feature).Value }),
        rationale: Rationale);

    private static IEnumerable<OperationEnvelope> SetResultClass(LcmCache cache, IMoCompoundRule rule, EditCompoundRuleIntent intent)
    {
        var output = rule switch
        {
            IMoExoCompound exo => exo.ToMsaOA,
            IMoEndoCompound endo => endo.OverridingMsaOA,
            _ => null,
        } ?? throw new InvalidOperationException($"'{ConstructName}': the rule has no result analysis to hold an inflection class.");
        var outputId = CanonicalId.FromGuid(output.Guid);
        if (intent.ClearResultInflectionClass)
        {
            if (output.InflectionClassRA is not null)
                yield return new OperationEnvelope(CanonicalId.Mint(), MoStemMsaInflectionClassOperationKinds.ClearInflectionClass,
                    target: outputId, after: JsonSerializer.SerializeToElement(new { }), rationale: Rationale);
            yield break;
        }
        var category = CompoundRule.OutputCategory(rule) ?? throw new CompoundRuleRefusal(
            RefusalCodes.CompoundRuleInvalidInflectionClass,
            "The rule has no category for the compound, so there is no category to take an inflection class from.");
        var wanted = CompoundRule.ResolveClass(cache, intent.ResultInflectionClass!.Value, category);
        if (output.InflectionClassRA?.Guid != wanted.Guid)
            yield return new OperationEnvelope(CanonicalId.Mint(), MoStemMsaInflectionClassOperationKinds.SetInflectionClass,
                target: outputId, after: JsonSerializer.SerializeToElement(new { @ref = CanonicalId.FromGuid(wanted.Guid).Value }),
                rationale: Rationale);
    }
}
