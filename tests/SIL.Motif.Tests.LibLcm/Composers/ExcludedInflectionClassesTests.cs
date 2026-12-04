using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// HermitCrab loads every inflection class into one any-of group and excludes a word only when it carries every
/// named member (Machine MprFeatureSet.IsMatchExcluded), so a rule that excludes two or more classes excludes nothing.
/// The composers refuse such a set and the rule read shows each group's match type (motif#954).
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ExcludedInflectionClassesTests(PristineProjectFixture pristine)
{
    private static CanonicalId Phoneme(LcmCache cache, string text) =>
        CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
            .SelectMany(phoneme => phoneme.CodesOS.Select(code => (Code: code, Phoneme: phoneme)))
            .Single(pair => pair.Code.Representation.get_String(cache.DefaultVernWs)?.Text == text).Phoneme.Guid);

    private static CanonicalId NewRule(LcmCache cache) =>
        Created(ApplyOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("u becomes i between a and n",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Phoneme(cache, "u"))],
            [new(Phoneme: Phoneme(cache, "i"))], [new(Phoneme: Phoneme(cache, "a"))],
            [new(Phoneme: Phoneme(cache, "n"))]))), PhPhonDataPhonRulesOperationKinds.Create);

    private static (LcmCache Cache, CanonicalId Rule, CanonicalId A, CanonicalId B) Project(PristineProjectFixture pristine)
    {
        var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "u", "i", "a", "n");
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        return (cache, NewRule(cache), AddInflectionClass(cache, noun, "A"), AddInflectionClass(cache, noun, "B"));
    }

    private static ProposalRefusalException Refused(Action build) =>
        Assert.IsAssignableFrom<ProposalRefusalException>(Assert.ThrowsAny<Exception>(build));

    [Fact]
    public void EditingARuleToExcludeTwoClassesIsRefusedWithTheStableCode()
    {
        var (cache, rule, a, b) = Project(pristine);
        using var _ = cache;

        var refusal = Refused(() => EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [a, b])));

        Assert.Equal(RefusalCodes.PhonologicalRuleExcludedClassesAnyOf, refusal.Code);
        Assert.Contains("exclude nothing", refusal.Message);
        Assert.Contains("one exception feature", refusal.Message);
        Assert.Contains(a.Value, refusal.Facts["classes"]);
        Assert.Contains(b.Value, refusal.Facts["classes"]);
    }

    [Fact]
    public void AuthoringARuleThatExcludesTwoClassesIsRefusedAndOneClassIsAccepted()
    {
        var (cache, existing, a, b) = Project(pristine);
        using var _ = cache;
        AuthorPhonologicalRuleIntent Intent(params CanonicalId[] excluded) => new("u to i", PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: Phoneme(cache, "u"))], [], [], [],
            RightHandSides: [new([new(Phoneme: Phoneme(cache, "i"))], [new(Phoneme: Phoneme(cache, "a"))], [], ExcludedFeatures: excluded)],
            Placement: new Placement(existing, null));

        var refusal = Refused(() => AuthorPhonologicalRuleComposer.Build(cache, Intent(a, b)));
        Assert.Equal(RefusalCodes.PhonologicalRuleExcludedClassesAnyOf, refusal.Code);

        Assert.NotEmpty(AuthorPhonologicalRuleComposer.Build(cache, Intent(a)));
    }

    [Fact]
    public void EditingARuleWithGuardedOutcomesRefusesTwoExcludedClasses()
    {
        var (cache, rule, a, b) = Project(pristine);
        using var _ = cache;
        var current = PhonologicalRuleReader.Read(Get<IPhSegmentRule>(cache, rule))!;
        var outcome = current.Outcomes[0] with { ExcludedFeatures = [a, b] };

        var refusal = Refused(() => EditPhonologicalRuleComposer.Build(cache,
            new(rule, new PhonologicalRuleParts(RightHandSides: [outcome]),
                new PhonologicalRuleParts(RightHandSides: current.Outcomes))));

        Assert.Equal(RefusalCodes.PhonologicalRuleExcludedClassesAnyOf, refusal.Code);
    }

    [Fact]
    public void AClassWithASubclassCountsAsSeveralBecauseHermitCrabReadsItWithItsSubclasses()
    {
        var (cache, rule, a, _) = Project(pristine);
        using var _ = cache;
        var noun = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        ApplyOps(cache, AuthorInflectionClassComposer.Build(cache, new(noun, "A1", Anal(cache), Parent: a)));

        var refusal = Refused(() => EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [a])));

        Assert.Equal(RefusalCodes.PhonologicalRuleExcludedClassesAnyOf, refusal.Code);
        Assert.Contains("counts as 2 classes", refusal.Message);
    }

    [Fact]
    public void RequiringTwoClassesAndExcludingOneClassOrOneExceptionFeatureAreAllowed()
    {
        var (cache, rule, a, b) = Project(pristine);
        using var _ = cache;
        var feature = Created(ApplyOps(cache, AuthorExceptionFeatureComposer.Build(cache, new("Keep", Anal(cache), null))),
            CmPossibilityListPossibilitiesOperationKinds.Create);

        Assert.NotEmpty(EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, RequiredFeatures: [a, b])));
        Assert.NotEmpty(EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [a, feature])));
        Assert.NotEmpty(EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [feature])));
    }

    [Fact]
    public void TheRuleReadNamesEachGroupsMatchTypeAndFlagsAnExcludedGroupThatExcludesNoWord()
    {
        var (cache, rule, a, b) = Project(pristine);
        using var _ = cache;
        var feature = Created(ApplyOps(cache, AuthorExceptionFeatureComposer.Build(cache, new("Keep", Anal(cache), null))),
            CmPossibilityListPossibilitiesOperationKinds.Create);
        var rhs = ((IPhRegularRule)Get<IPhSegmentRule>(cache, rule)).RightHandSidesOS.Single();
        // The composers refuse this set, so a project from FieldWorks is the only way to meet it: stage it directly.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA!;
            foreach (var item in new[] { a, b, feature })
            {
                var wrapper = cache.ServiceLocator.GetInstance<IPhPhonRuleFeatFactory>().Create();
                list.PossibilitiesOS.Add(wrapper);
                wrapper.ItemRA = Get<ICmObject>(cache, item);
                rhs.ExclRuleFeatsRC.Add(wrapper);
            }
        });

        var groups = RuleFeatureGroups.Describe((IPhRegularRule)Get<IPhSegmentRule>(cache, rule));

        var classes = Assert.Single(groups, g => (string?)g!["group"] == RuleFeatureGroups.InflectionClasses)!;
        Assert.Equal("any", (string?)classes["matchType"]);
        Assert.Equal("excluded", (string?)classes["role"]);
        Assert.True((bool?)classes["excludesNoWord"]);
        var features = Assert.Single(groups, g => (string?)g!["group"] == RuleFeatureGroups.ExceptionFeatures)!;
        Assert.Equal("all", (string?)features["matchType"]);
        Assert.Null(features["excludesNoWord"]);
        Assert.Single(RuleFeatureGroups.Find(cache));
    }
}
