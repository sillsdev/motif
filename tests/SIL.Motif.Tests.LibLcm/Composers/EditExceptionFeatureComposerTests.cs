using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Renaming and describing an exception feature in place while keeping its id and uses intact.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class EditExceptionFeatureComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _noun;
    private readonly CanonicalId _featureId;
    private readonly CanonicalId _stemMsaId;
    private readonly CanonicalId _ruleId;
    private readonly CanonicalId _rhsId;

    public EditExceptionFeatureComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _noun = AddCategory(_cache, "Noun");

        if (_cache.LangProject.MorphologicalDataOA.ProdRestrictOA is null)
        {
            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                _cache.LangProject.MorphologicalDataOA.ProdRestrictOA =
                    _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                _cache.LangProject.MorphologicalDataOA.ProdRestrictOA.ItemClsid = CmPossibilityTags.kClassId;
            });
        }

        var authored = ApplyOps(_cache, AuthorExceptionFeatureComposer.Build(
            _cache, new("no oblique doubling", Anal(_cache), "no-obl")));
        _featureId = Created(authored, CmPossibilityListPossibilitiesOperationKinds.Create);

        var entry = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "ka", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "house", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _noun))));
        _stemMsaId = Created(entry, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        ApplyOps(_cache, EditExceptionFeaturesComposer.Build(_cache, new(_stemMsaId, [_featureId])));

        // Attach the same feature to a phonological rule branch so both stem and rule uses are checked.
        CanonicalId ruleId = default;
        CanonicalId rhsId = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var phonData = _cache.LangProject.PhonologicalDataOA;
            phonData.PhonRuleFeatsOA ??= _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var wrapper = _cache.ServiceLocator.GetInstance<IPhPhonRuleFeatFactory>().Create();
            phonData.PhonRuleFeatsOA.PossibilitiesOS.Add(wrapper);
            wrapper.ItemRA = Get<ICmPossibility>(_cache, _featureId);

            var rule = _cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            phonData.PhonRulesOS.Add(rule);
            rule.Name.set_String(_cache.DefaultAnalWs, "doubling");
            var rhs = rule.RightHandSidesOS.FirstOrDefault() ?? _cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            if (!rule.RightHandSidesOS.Contains(rhs)) rule.RightHandSidesOS.Add(rhs);
            rhs.ExclRuleFeatsRC.Add(wrapper);
            ruleId = Id(rule);
            rhsId = Id(rhs);
        });
        _ruleId = ruleId;
        _rhsId = rhsId;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void RenamingAndDescribingKeepsIdAndBothUses()
    {
        var ws = Anal(_cache);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = _featureId.Value,
            ws,
            expectedName = "no oblique doubling",
            name = "no consonant doubling",
            abbreviation = "no-cd",
            description = "Skips consonant doubling in oblique and plural stems.",
        }));
        var intent = EditExceptionFeatureIntentParser.Parse(json.RootElement);
        var operations = EditExceptionFeatureComposer.Build(_cache, intent);

        Assert.Equal(3, operations.Count);
        Assert.Equal(CmPossibilityNameOperationKinds.SetName, operations[0].Kind);
        Assert.Equal(CmPossibilityAbbreviationOperationKinds.SetAbbreviation, operations[1].Kind);
        Assert.Equal(TextRichStringOperationKinds.Set, operations[2].Kind);
        Assert.All(operations, op => Assert.Equal(_featureId, op.Target));

        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(3, dryRun.ExpectedEffects.Count);

        var related = EditExceptionFeatureComposer.ReadAffectedUsers(_cache, intent);
        Assert.Contains(related, item => item.Id == _stemMsaId.Value);
        Assert.Contains(related, item => item.Kind == "PhSegRuleRHS" && item.Id == _rhsId.Value);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person);

        var feature = Get<ICmPossibility>(_cache, _featureId);
        Assert.Equal("no consonant doubling".Normalize(NormalizationForm.FormD),
            feature.Name.get_String(_cache.DefaultAnalWs).Text.Normalize(NormalizationForm.FormD));
        Assert.Equal("no-cd".Normalize(NormalizationForm.FormD),
            feature.Abbreviation.get_String(_cache.DefaultAnalWs).Text.Normalize(NormalizationForm.FormD));
        Assert.Equal("Skips consonant doubling in oblique and plural stems.".Normalize(NormalizationForm.FormD),
            feature.Description.get_String(_cache.DefaultAnalWs).Text.Normalize(NormalizationForm.FormD));

        Assert.Contains(Get<IMoStemMsa>(_cache, _stemMsaId).ProdRestrictRC, item => item.Guid == _featureId.ToGuid());
        Assert.Contains(Get<IPhSegRuleRHS>(_cache, _rhsId).ExclRuleFeatsRC,
            item => item.ItemRA?.Guid == _featureId.ToGuid());
        Assert.Equal(_ruleId, Id(Get<IPhSegRuleRHS>(_cache, _rhsId).Owner));
    }

    [Fact]
    public void ClearingAbbreviationAndDescriptionWorksAndNoOpsWhenUnchanged()
    {
        var ws = Anal(_cache);
        var same = EditExceptionFeatureComposer.Build(_cache, new(_featureId, ws, "no oblique doubling",
            Name: "no oblique doubling", Abbreviation: "no-obl", Description: ""));
        Assert.Empty(same);

        ApplyOps(_cache, EditExceptionFeatureComposer.Build(_cache, new(_featureId, ws, "no oblique doubling",
            Description: "Initial note.")));
        Assert.Equal("Initial note.",
            Get<ICmPossibility>(_cache, _featureId).Description.get_String(_cache.DefaultAnalWs).Text);

        var clear = EditExceptionFeatureComposer.Build(_cache, new(_featureId, ws, "no oblique doubling",
            Abbreviation: "", Description: "   "));
        Assert.Equal(2, clear.Count);
        Assert.Equal(CmPossibilityAbbreviationOperationKinds.ClearAbbreviation, clear[0].Kind);
        Assert.Equal(TextRichStringOperationKinds.Set, clear[1].Kind);
        ApplyOps(_cache, clear);

        var feature = Get<ICmPossibility>(_cache, _featureId);
        Assert.True(string.IsNullOrEmpty(feature.Abbreviation.get_String(_cache.DefaultAnalWs).Text));
        Assert.True(string.IsNullOrEmpty(feature.Description.get_String(_cache.DefaultAnalWs).Text));
    }

    [Fact]
    public void RefusesStaleNameDuplicateNameUnknownWsBlankNameNonFeatureAndMissingEdits()
    {
        var ws = Anal(_cache);
        var other = Created(ApplyOps(_cache, AuthorExceptionFeatureComposer.Build(
            _cache, new("loanword", ws))), CmPossibilityListPossibilitiesOperationKinds.Create);
        Assert.NotEqual(_featureId, other);

        Assert.Throws<ContractParseException>(() =>
            EditExceptionFeatureIntentParser.Parse(JsonDocument.Parse(
                JsonSerializer.Serialize(new { target = _featureId.Value, ws, expectedName = "no oblique doubling" })).RootElement));

        Assert.Throws<InvalidOperationException>(() =>
            EditExceptionFeatureComposer.Build(_cache, new(_featureId, ws, "wrong name", Name: "renamed")));

        Assert.Throws<InvalidOperationException>(() =>
            EditExceptionFeatureComposer.Build(_cache, new(_featureId, ws, "no oblique doubling", Name: "loanword")));

        Assert.Throws<InvalidOperationException>(() =>
            EditExceptionFeatureComposer.Build(_cache, new(_featureId, "zz-nonexistent", "no oblique doubling", Name: "renamed")));

        Assert.Throws<InvalidOperationException>(() =>
            EditExceptionFeatureComposer.Build(_cache, new(_featureId, ws, "no oblique doubling", Name: "   ")));

        Assert.Throws<InvalidOperationException>(() =>
            EditExceptionFeatureComposer.Build(_cache, new(_noun, ws, "Noun", Name: "Renamed Noun")));
    }
}
