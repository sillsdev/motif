using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The label renames the Trial gate exempts are exempt from Readiness on the effects of a real Dry Run.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class LabelRenameReadinessTests(PristineProjectFixture pristine)
{
    private sealed record Grammar(LcmCache Cache, string Ws, Dictionary<string, CanonicalId> Ids);

    // One rule shows the unabbreviated natural class by name, with an alpha constraint on a feature.
    private Grammar Build()
    {
        var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        var ids = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ITsString Text(string text) => TsStringUtils.MakeString(text, cache.DefaultAnalWs);
            void Keep(string key, ICmObject item) => ids[key] = CanonicalId.FromGuid(item.Guid);
            var phonology = cache.LangProject.PhonologicalDataOA;

            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(cache.DefaultAnalWs, Text("Class"));
            inflectionClass.Abbreviation.set_String(cache.DefaultAnalWs, Text("Cl"));
            Keep("inflectionClass", inflectionClass);
            var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, Text("Slot"));
            Keep("slot", slot);
            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            pos.AffixTemplatesOS.Add(template);
            template.Name.set_String(cache.DefaultAnalWs, Text("Template"));
            Keep("template", template);
            var stemName = services.GetInstance<IMoStemNameFactory>().Create();
            pos.StemNamesOC.Add(stemName);
            stemName.Name.set_String(cache.DefaultAnalWs, Text("Stem"));
            stemName.Abbreviation.set_String(cache.DefaultAnalWs, Text("St"));
            Keep("stemName", stemName);

            var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            phonology.EnvironmentsOS.Add(environment);
            environment.Name.set_String(cache.DefaultAnalWs, Text("Environment"));
            Keep("environment", environment);
            var naturalClass = services.GetInstance<IPhNCSegmentsFactory>().Create();
            phonology.NaturalClassesOS.Add(naturalClass);
            naturalClass.Name.set_String(cache.DefaultAnalWs, Text("Vowels"));
            Keep("naturalClass", naturalClass);

            var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, Text("round"));
            Keep("feature", feature);
            var value = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            value.Name.set_String(cache.DefaultAnalWs, Text("plus"));
            Keep("value", value);
            var constraint = services.GetInstance<IPhFeatureConstraintFactory>().Create();
            phonology.FeatConstraintsOS.Add(constraint);
            constraint.FeatureRA = feature;

            IPhRegularRule Rule(string name)
            {
                var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
                phonology.PhonRulesOS.Add(rule);
                rule.Name.set_String(cache.DefaultAnalWs, Text(name));
                return rule;
            }
            var first = Rule("Harmony");
            var context = services.GetInstance<IPhSimpleContextNCFactory>().Create();
            first.StrucDescOS.Add(context);
            context.FeatureStructureRA = naturalClass;
            context.PlusConstrRS.Add(constraint);
            Keep("rule", first);
            Rule("Other");
        });
        return new Grammar(cache, services.WritingSystemManager.GetStrFromWs(cache.DefaultAnalWs), ids);
    }

    private static OperationEnvelope Set(Grammar grammar, string kind, string key, string text) =>
        new(CanonicalId.Mint(), kind, target: grammar.Ids[key],
            after: JsonSerializer.SerializeToElement(new { ws = grammar.Ws, text }));

    private static OperationEnvelope Clear(Grammar grammar, string kind, string key) =>
        new(CanonicalId.Mint(), kind, target: grammar.Ids[key],
            after: JsonSerializer.SerializeToElement(new { ws = grammar.Ws }));

    private static Proposal Of(params OperationEnvelope[] operations) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), [], operations);

    private static IReadOnlyList<ExpectedEffect> DryRun(Grammar grammar, Proposal proposal) =>
        ScratchDryRun.Of(grammar.Cache, proposal).ExpectedEffects;

    [Theory]
    [InlineData(MoInflClassNameOperationKinds.SetName, MoInflClassNameOperationKinds.ClearName, "inflectionClass")]
    [InlineData(MoInflClassAbbreviationOperationKinds.SetAbbreviation, MoInflClassAbbreviationOperationKinds.ClearAbbreviation, "inflectionClass")]
    [InlineData(MoInflAffixSlotNameOperationKinds.SetName, MoInflAffixSlotNameOperationKinds.ClearName, "slot")]
    [InlineData(MoStemNameNameOperationKinds.SetName, MoStemNameNameOperationKinds.ClearName, "stemName")]
    [InlineData(MoStemNameAbbreviationOperationKinds.SetAbbreviation, MoStemNameAbbreviationOperationKinds.ClearAbbreviation, "stemName")]
    [InlineData(PhEnvironmentNameOperationKinds.SetName, PhEnvironmentNameOperationKinds.ClearName, "environment")]
    [InlineData(PhNaturalClassNameOperationKinds.SetName, PhNaturalClassNameOperationKinds.ClearName, "naturalClass")]
    [InlineData(FsFeatDefnNameOperationKinds.SetName, FsFeatDefnNameOperationKinds.ClearName, "feature")]
    [InlineData(FsSymFeatValNameOperationKinds.SetName, FsSymFeatValNameOperationKinds.ClearName, "value")]
    public void ARealRenameAndARealClearAreReadinessExempt(string setKind, string clearKind, string key)
    {
        var grammar = Build();
        using var cache = grammar.Cache;

        foreach (var proposal in new[] { Of(Set(grammar, setKind, key, "Renamed")), Of(Clear(grammar, clearKind, key)) })
        {
            var effects = DryRun(grammar, proposal);
            Assert.True(OperationParseImpact.ExemptionReasonFor(proposal, effects) ==
                OperationParseImpact.MetadataExemptionReason,
                string.Join("; ", effects.Select(effect => effect.Field + " " +
                    string.Join(",", effect.Before.Values) + " -> " + string.Join(",", effect.After.Values))));
        }
    }

    [Fact]
    public void ANotationEffectThatNoRenameExplainsStillNeedsAnAssessment()
    {
        var grammar = Build();
        using var cache = grammar.Cache;
        var proposal = Of(
            Set(grammar, PhNaturalClassNameOperationKinds.SetName, "naturalClass", "Nasals"),
            Set(grammar, FsFeatDefnNameOperationKinds.SetName, "feature", "back"));
        var effects = DryRun(grammar, proposal);
        var notation = Assert.Single(effects, effect => effect.Field == PhonologicalRuleTextEffects.Field);
        Assert.NotEqual(notation.Before["notation"], notation.After["notation"]);
        Assert.Equal(OperationParseImpact.MetadataExemptionReason,
            OperationParseImpact.ExemptionReasonFor(proposal, effects));

        void Refused(ExpectedEffect replacement, params ExpectedEffect[] extra) => Assert.Null(
            OperationParseImpact.ExemptionReasonFor(proposal,
                [.. effects.Where(effect => effect != notation), replacement, .. extra]));

        var rewritten = new Dictionary<string, string>(notation.After) { ["notation"] = notation.After["notation"] + " x" };
        Refused(new(notation.CanonicalId, notation.Field, notation.Before, rewritten));
        Refused(notation, notation);
        var renamed = new Dictionary<string, string>(notation.After) { ["name"] = "Renamed" };
        Refused(new(notation.CanonicalId, notation.Field, notation.Before, renamed));
        Refused(new(notation.CanonicalId, notation.Field, new Dictionary<string, string>(), notation.After));

        // A rule's own rename is never exempt, since it can move the rule to another stratum.
        var ruleRename = Of([.. proposal.Operations,
            Set(grammar, PhSegmentRuleNameOperationKinds.SetName, "rule", "Renamed")]);
        Assert.Null(OperationParseImpact.ExemptionReasonFor(ruleRename, DryRun(grammar, ruleRename)));

        // The same notation change without the natural class rename has no cause the Proposal names.
        var featureOnly = Of(proposal.Operations[1]);
        Assert.Null(OperationParseImpact.ExemptionReasonFor(featureOnly,
            [.. DryRun(grammar, featureOnly).Where(effect => effect.Field != PhonologicalRuleTextEffects.Field), notation]));
    }
}
