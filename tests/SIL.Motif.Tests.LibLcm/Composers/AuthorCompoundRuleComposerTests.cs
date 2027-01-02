using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AuthorCompoundRuleComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly IPartOfSpeech _noun;
    private readonly IPartOfSpeech _verb;

    public AuthorCompoundRuleComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _noun = NewCategory("Noun");
        _verb = NewCategory("Verb");
    }

    public void Dispose() { if (!_cache.IsDisposed) _cache.Dispose(); }

    [Fact]
    public void AnEndocentricRuleIsCreatedThroughDryRunAndApplyWithItsMembersAndTheRightHeadByDefault()
    {
        SeedStem("aaa", _noun);
        var proposal = Proposal(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, "N+N", Id(_noun), Id(_noun), true, null)));
        var dry = ScratchDryRun.Of(_cache, proposal);
        var effect = Assert.Single(dry.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoMorphDataCompoundRules, effect.Field);
        Assert.Empty(effect.Before);
        Assert.Single(effect.After);
        Assert.Equal("endocentric: Noun + Noun makes a Noun (the head's category); the right member is the head",
            effect.Preview!.Value.GetProperty("compounds").GetString());
        Assert.Empty(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS);

        Assert.StartsWith("Compound rule: endocentric:", Assert.Single(proposal.Operations).Rationale, StringComparison.Ordinal);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Contains(ProjectAppliedLog.ReadAll(_cache), record => record.ProposalId == proposal.ProposalId.ToGuid());

        var rule = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.True(rule.HeadLast);
        Assert.False(rule.Disabled);
        Assert.Equal(_noun.Guid, rule.LeftMsaOA.PartOfSpeechRA.Guid);
        Assert.Equal(_noun.Guid, rule.RightMsaOA.PartOfSpeechRA.Guid);
        Assert.NotNull(rule.OverridingMsaOA);
        Assert.Null(rule.OverridingMsaOA.PartOfSpeechRA);
        Assert.Equal("N+N", rule.Name.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal(CanonicalId.Parse(effect.After.Single().Value).ToGuid(), rule.Guid);
    }

    [Fact]
    public void ALeftHeadedRuleWithAResultOverrideKeepsBothAndSaysSo()
    {
        SeedStem("aaa", _noun);
        SeedStem("bbb", _verb);
        var proposal = Proposal(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_verb), Id(_noun), false, Id(_noun))));
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal("endocentric: Verb + Noun makes a Noun (overriding the head's category); the left member is the head",
            Assert.Single(dry.ExpectedEffects).Preview!.Value.GetProperty("compounds").GetString());
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var rule = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.False(rule.HeadLast);
        Assert.Equal(_verb.Guid, rule.LeftMsaOA.PartOfSpeechRA.Guid);
        Assert.Equal(_noun.Guid, rule.OverridingMsaOA.PartOfSpeechRA.Guid);
    }

    [Fact]
    public void AnExocentricRuleOwnsItsResultCategoryAndIsAppendedAfterAnExistingRule()
    {
        SeedStem("aaa", _noun);
        SeedStem("bbb", _verb);
        Apply(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null)));
        var proposal = Proposal(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Exocentric, null, Id(_verb), Id(_noun), true, Id(_noun))));
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal("exocentric: Verb + Noun makes a Noun; neither member is the head",
            Assert.Single(dry.ExpectedEffects).Preview!.Value.GetProperty("compounds").GetString());
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var rules = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS;
        Assert.Equal(2, rules.Count);
        var exo = Assert.IsAssignableFrom<IMoExoCompound>(rules[1]);
        Assert.Equal(_noun.Guid, exo.ToMsaOA.PartOfSpeechRA.Guid);
        Assert.Equal(_verb.Guid, exo.LeftMsaOA.PartOfSpeechRA.Guid);
        Assert.False(exo.Disabled);
    }

    [Fact]
    public void TheDryRunWarnsWhenNoEntryHasAStemInAMemberCategoryAndNotWhenOneDoes()
    {
        SeedStem("aaa", _noun);
        var warnings = Warnings(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_verb), true, null)));
        var warning = Assert.Single(warnings);
        Assert.Contains("right category 'Verb'", warning, StringComparison.Ordinal);
        SeedStem("bbb", _verb);
        Assert.Empty(Warnings(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_verb), true, null))));
    }

    [Fact]
    public void ADuplicateRuleAndAnUnknownCategoryAreRefusedWithTheirCodes()
    {
        SeedStem("aaa", _noun);
        Apply(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null)));
        Assert.Equal(RefusalCodes.CompoundRuleDuplicate, Code(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, "again", Id(_noun), Id(_noun), true, null))));
        Assert.Equal(RefusalCodes.CompoundRuleDuplicate, Code(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, Id(_noun)))));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), false, null)));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidCategory, Code(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), CanonicalId.Mint(), true, null))));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidCategory, Code(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Exocentric, null, Id(_noun), Id(_noun), true, Id(_cache.LangProject.MorphologicalDataOA)))));
    }

    [Fact]
    public void ARuleCreatedAfterTheDryRunInvalidatesIt()
    {
        var proposal = Proposal(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null)));
        var dry = ScratchDryRun.Of(_cache, proposal);
        Apply(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null)));
        Assert.ThrowsAny<Exception>(() => ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person));
    }

    [Fact]
    public void TheParserReadsTheClosedIntentAndRefusesWhatItCannotHold()
    {
        string Json(object value) => JsonSerializer.Serialize(value);
        AuthorCompoundRuleIntent Parse(object value) =>
            AuthorCompoundRuleIntentParser.Parse(JsonDocument.Parse(Json(value)).RootElement);
        var left = Id(_noun).Value;
        var right = Id(_verb).Value;
        Assert.True(Parse(new { kind = "endocentric", left, right }).HeadLast);
        Assert.False(Parse(new { kind = "endocentric", left, right, head = "left" }).HeadLast);
        Assert.Equal(right, Parse(new { kind = "exocentric", left, right, result = right }).Result!.Value.Value);
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "exocentric", left, right }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "exocentric", left, right, result = right, head = "left" }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left, right, head = "middle" }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "coordinate", left, right }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left, right, linker = "x" }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left }));
    }

    [Fact]
    public void MemberExceptionFeaturesAndAResultClassAreWrittenOnTheEndocentricRuleAndSaidInTheDryRun()
    {
        SeedStem("aaa", _noun);
        var (first, second) = NewFeatures("Compoundable", "Other");
        var nounClass = NewClass(_noun, "Class A");
        var proposal = Proposal(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, [Id(first)], [Id(second)], Id(nounClass))));
        var dry = ScratchDryRun.Of(_cache, proposal);
        var preview = Assert.Single(dry.ExpectedEffects).Preview!.Value;
        Assert.Equal("endocentric: Noun + Noun makes a Noun (the head's category); the right member is the head; a left stem " +
            "needs one of the exception features 'Compoundable'; a right stem needs one of the exception features 'Other'; " +
            "the compound takes inflection class 'Class A'", preview.GetProperty("compounds").GetString());
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var rule = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.Equal(first.Guid, Assert.Single(rule.LeftMsaOA.ProdRestrictRC).Guid);
        Assert.Equal(second.Guid, Assert.Single(rule.RightMsaOA.ProdRestrictRC).Guid);
        Assert.Equal(nounClass.Guid, rule.OverridingMsaOA.InflectionClassRA.Guid);
    }

    [Fact]
    public void AResultClassOnAnExocentricRuleIsWrittenOnItsResultAnalysis()
    {
        SeedStem("aaa", _verb);
        var verbClass = NewClass(_verb, "Class V");
        Apply(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Exocentric, null, Id(_noun), Id(_noun),
            true, Id(_verb), null, null, Id(verbClass))));
        var rule = Assert.IsAssignableFrom<IMoExoCompound>(Assert.Single(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.Equal(verbClass.Guid, rule.ToMsaOA.InflectionClassRA.Guid);
        Assert.Empty(rule.LeftMsaOA.ProdRestrictRC);
    }

    [Fact]
    public void AnUnknownFeatureAndAnUnknownOrForeignClassAreRefusedWithTheirCodes()
    {
        var (feature, _) = NewFeatures("Compoundable", "Other");
        var nounClass = NewClass(_noun, "Class A");
        var verbClass = NewClass(_verb, "Class V");
        AuthorCompoundRuleIntent Intent(IReadOnlyList<CanonicalId>? left = null, CanonicalId? resultClass = null) =>
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null, left, null, resultClass);
        Assert.Equal(RefusalCodes.CompoundRuleInvalidExceptionFeature,
            Code(() => AuthorCompoundRuleComposer.Build(_cache, Intent(left: [CanonicalId.Mint()]))));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidExceptionFeature,
            Code(() => AuthorCompoundRuleComposer.Build(_cache, Intent(left: [Id(_noun)]))));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidInflectionClass,
            Code(() => AuthorCompoundRuleComposer.Build(_cache, Intent(resultClass: CanonicalId.Mint()))));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidInflectionClass,
            Code(() => AuthorCompoundRuleComposer.Build(_cache, Intent(resultClass: Id(feature)))));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidInflectionClass,
            Code(() => AuthorCompoundRuleComposer.Build(_cache, Intent(resultClass: Id(verbClass)))));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache, Intent([Id(feature)], Id(nounClass))));
    }

    [Fact]
    public void TheDryRunWarnsWhenNoStemInAMemberCategoryCarriesTheMembersExceptionFeatures()
    {
        var stem = SeedStem("aaa", _noun);
        var (feature, _) = NewFeatures("Compoundable", "Other");
        var warning = Assert.Single(Warnings(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null,
            Id(_noun), Id(_noun), true, null, [Id(feature)], null, null))));
        Assert.Contains("carries any of the exception features 'Compoundable'", warning, StringComparison.Ordinal);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
                .First(msa => msa.Owner is ILexEntry && msa.PartOfSpeechRA?.Guid == stem.Guid).ProdRestrictRC.Add(feature));
        Assert.Empty(Warnings(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null,
            Id(_noun), Id(_noun), true, null, [Id(feature)], null, null))));
    }

    [Fact]
    public void ARuleWithDifferentMemberFeaturesOrClassIsNotADuplicate()
    {
        var (feature, _) = NewFeatures("Compoundable", "Other");
        var nounClass = NewClass(_noun, "Class A");
        Apply(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null,
            [Id(feature)], null, null)));
        Assert.Equal(RefusalCodes.CompoundRuleDuplicate, Code(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, "again", Id(_noun), Id(_noun), true, null, [Id(feature)], null, null))));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, null, null, null)));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, [Id(feature)], null, Id(nounClass))));
    }

    [Fact]
    public void TheParserReadsMemberFeaturesAndAResultClassAndRefusesAnEmptyOrRepeatingList()
    {
        string Json(object value) => JsonSerializer.Serialize(value);
        AuthorCompoundRuleIntent Parse(object value) =>
            AuthorCompoundRuleIntentParser.Parse(JsonDocument.Parse(Json(value)).RootElement);
        var left = Id(_noun).Value;
        var feature = CanonicalId.Mint().Value;
        var cls = CanonicalId.Mint().Value;
        var parsed = Parse(new { kind = "endocentric", left, right = left, leftExceptionFeatures = new[] { feature },
            rightExceptionFeatures = new[] { feature }, resultInflectionClass = cls });
        Assert.Equal(feature, Assert.Single(parsed.LeftExceptionFeatures!).Value);
        Assert.Equal(feature, Assert.Single(parsed.RightExceptionFeatures!).Value);
        Assert.Equal(cls, parsed.ResultInflectionClass!.Value.Value);
        Assert.Null(Parse(new { kind = "endocentric", left, right = left }).LeftExceptionFeatures);
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left, right = left, leftExceptionFeatures = Array.Empty<string>() }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left, right = left, leftExceptionFeatures = new[] { feature, feature } }));
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left, right = left, leftExceptionFeatures = new[] { "nope" } }));
    }

    [Fact]
    public void MemberInflectionFeaturesAreWrittenThroughDryRunAndApplyWithDerivedGuidsAndWarnings()
    {
        SeedStem("aaa", _noun);
        var (number, sg, pl) = NewClosedFeature("Number", "Sg", "Pl");
        var choices = new[] { new InflectionFeatureChoice(Id(number), Id(pl)) };
        var proposal = Proposal(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, "N+N",
            Id(_noun), Id(_noun), true, null, LeftFeatures: choices)));
        var dry = ScratchDryRun.Of(_cache, proposal);
        var preview = Assert.Single(dry.ExpectedEffects).Preview!.Value;
        Assert.Equal("endocentric: Noun + Noun makes a Noun (the head's category); the right member is the head; " +
            "a left stem has inflection features 'Number:Pl'", preview.GetProperty("compounds").GetString());
        var warnings = preview.GetProperty("warnings").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.Contains(warnings, text => text.Contains("left member's inflection features", StringComparison.Ordinal)
            && text.Contains("LT-22942", StringComparison.Ordinal) && text.Contains("divergence 142", StringComparison.Ordinal));
        var ruleId = CanonicalId.Parse(Assert.Single(dry.ExpectedEffects).After.Single().Value).ToGuid();
        var leftChoice = Assert.Single(preview.GetProperty("leftFeatures").EnumerateArray());
        Assert.Equal(Id(number).Value, leftChoice.GetProperty("feature").GetString());
        Assert.Equal(Id(pl).Value, leftChoice.GetProperty("value").GetString());

        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var rule = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.Equal(CreateIdentity.Derived(ruleId, "left-features"), rule.LeftMsaOA.MsFeaturesOA.Guid);
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(rule.LeftMsaOA.MsFeaturesOA.FeatureSpecsOC));
        Assert.Equal(CreateIdentity.Derived(ruleId, $"left-feature-{number.Guid:N}"), spec.Guid);
        Assert.Equal(number.Guid, spec.FeatureRA.Guid);
        Assert.Equal(pl.Guid, spec.ValueRA.Guid);
        Assert.Null(rule.RightMsaOA.MsFeaturesOA);

        // On the head member of an endocentric rule, the warning notes PanGloss ignores them.
        var headWarnings = Warnings(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null,
            Id(_noun), Id(_noun), true, null, RightFeatures: [new(Id(number), Id(sg))])));
        Assert.Contains(headWarnings, text => text.Contains("not an endocentric non-head", StringComparison.Ordinal)
            && text.Contains("side-features-ignored", StringComparison.Ordinal));

        // On an exocentric rule, either member is flagged as ignored by PanGloss.
        var exoWarnings = Warnings(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Exocentric, null,
            Id(_noun), Id(_noun), true, Id(_verb), LeftFeatures: choices)));
        Assert.Contains(exoWarnings, text => text.Contains("not an endocentric non-head", StringComparison.Ordinal)
            && text.Contains("side-features-ignored", StringComparison.Ordinal));
    }

    [Fact]
    public void ARuleWithDifferentMemberInflectionFeaturesIsNotADuplicateAndSameSetInDifferentOrderIs()
    {
        var (number, sg, pl) = NewClosedFeature("Number", "Sg", "Pl");
        var (gender, m, f) = NewClosedFeature("Gender", "M", "F");
        Apply(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, LeftFeatures: [new(Id(number), Id(sg)), new(Id(gender), Id(m))])));
        Assert.Equal(RefusalCodes.CompoundRuleDuplicate, Code(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, "reordered", Id(_noun), Id(_noun),
                true, null, LeftFeatures: [new(Id(gender), Id(m)), new(Id(number), Id(sg))]))));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, LeftFeatures: [new(Id(number), Id(pl)), new(Id(gender), Id(m))])));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, LeftFeatures: null)));
        Assert.NotEmpty(AuthorCompoundRuleComposer.Build(_cache, new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun),
            true, null, LeftFeatures: [new(Id(number), Id(sg)), new(Id(gender), Id(f))])));
    }

    [Fact]
    public void InvalidMemberInflectionFeaturesAreRejectedByComposerAndParser()
    {
        var (number, sg, _) = NewClosedFeature("Number", "Sg", "Pl");
        var (gender, _, f) = NewClosedFeature("Gender", "M", "F");
        Assert.Throws<InvalidOperationException>(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null,
                LeftFeatures: [new(Id(number), Id(f))])));
        Assert.Throws<InvalidOperationException>(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null,
                RightFeatures: [new(CanonicalId.Mint(), Id(sg))])));
        Assert.Throws<InvalidOperationException>(() => AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(_noun), Id(_noun), true, null,
                LeftFeatures: [new(Id(number), Id(sg)), new(Id(number), Id(sg))])));

        string Json(object value) => JsonSerializer.Serialize(value);
        AuthorCompoundRuleIntent Parse(object value) =>
            AuthorCompoundRuleIntentParser.Parse(JsonDocument.Parse(Json(value)).RootElement);
        var left = Id(_noun).Value;
        var parsed = Parse(new
        {
            kind = "endocentric", left, right = left,
            leftFeatures = new[] { new { feature = Id(number).Value, value = Id(sg).Value } },
            rightFeatures = new[] { new { feature = Id(gender).Value, value = Id(f).Value } },
        });
        Assert.Equal(Id(number).Value, Assert.Single(parsed.LeftFeatures!).Feature.Value);
        Assert.Equal(Id(f).Value, Assert.Single(parsed.RightFeatures!).Value.Value);
        Assert.Throws<ContractParseException>(() => Parse(new { kind = "endocentric", left, right = left, leftFeatures = Array.Empty<object>() }));
        Assert.Throws<ContractParseException>(() => Parse(new
        {
            kind = "endocentric", left, right = left,
            leftFeatures = new[] { new { feature = Id(number).Value, value = Id(sg).Value }, new { feature = Id(number).Value, value = Id(sg).Value } },
        }));
        Assert.Throws<ContractParseException>(() => Parse(new
        {
            kind = "endocentric", left, right = left,
            leftFeatures = new[] { new { feature = Id(number).Value, value = Id(sg).Value, extra = "x" } },
        }));
    }

    private (IFsClosedFeature Feature, IFsSymFeatVal First, IFsSymFeatVal Second) NewClosedFeature(
        string name, string first, string second)
    {
        IFsClosedFeature feature = null!;
        var values = new List<IFsSymFeatVal>();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var system = _cache.LangProject.MsFeatureSystemOA;
            feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(feature);
            feature.Name.set_String(_cache.DefaultAnalWs, name);
            foreach (var label in new[] { first, second })
            {
                var val = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(val);
                val.Name.set_String(_cache.DefaultAnalWs, label);
                values.Add(val);
            }
        });
        return (feature, values[0], values[1]);
    }

    private (ICmPossibility First, ICmPossibility Second) NewFeatures(string first, string second)
    {
        var made = new List<ICmPossibility>();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var morphology = _cache.LangProject.MorphologicalDataOA;
            morphology.ProdRestrictOA ??= _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            foreach (var name in new[] { first, second })
            {
                var feature = _cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                morphology.ProdRestrictOA.PossibilitiesOS.Add(feature);
                feature.Name.set_String(_cache.DefaultAnalWs, name);
                made.Add(feature);
            }
        });
        return (made[0], made[1]);
    }

    private IMoInflClass NewClass(IPartOfSpeech category, string name)
    {
        IMoInflClass inflectionClass = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            inflectionClass = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return inflectionClass;
    }

    private IReadOnlyList<string> Warnings(IReadOnlyList<OperationEnvelope> operations)
    {
        var preview = Assert.Single(ScratchDryRun.Of(_cache, Proposal(operations)).ExpectedEffects).Preview!.Value;
        return preview.TryGetProperty("warnings", out var warnings)
            ? warnings.EnumerateArray().Select(item => item.GetString()!).ToArray() : [];
    }

    private IPartOfSpeech NewCategory(string name)
    {
        IPartOfSpeech pos = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            pos = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return pos;
    }

    private IPartOfSpeech SeedStem(string form, IPartOfSpeech category)
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var stem = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            services.GetInstance<ILexEntryFactory>().Create(stem, TsStringUtils.MakeString(form, _cache.DefaultVernWs),
                "gloss " + form, new SandboxGenericMSA { MsaType = MsaType.kStem, MainPOS = category });
        });
        return category;
    }

    private void Apply(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Proposal(operations);
        ProposalApplier.Apply(_cache, proposal, ScratchDryRun.Of(_cache, proposal).Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    private static string Code(Action action) => Assert.ThrowsAny<ProposalRefusalException>(action).Code;
    private static CanonicalId Id(ICmObject item) => CanonicalId.FromGuid(item.Guid);
    private static Proposal Proposal(IReadOnlyList<OperationEnvelope> operations) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
}
