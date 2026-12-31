using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Retargeting a compound member or an affix's part of speech, and deleting a compound rule, each list what they change.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class CompoundAndMsaRetargetTests : IClassFixture<CompoundAndMsaRetargetTests.SharedCompoundAndMsaCache>
{
    private readonly LcmCache _cache;

    /// <summary>One initialized project cache reset between tests so setup and edits avoid recreating it.</summary>
    public sealed class SharedCompoundAndMsaCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialProhibitions;
        private readonly HashSet<Guid> _initialCompoundRules;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialWordforms;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialInflectionClasses;
        private readonly HashSet<Guid> _initialResources;

        public SharedCompoundAndMsaCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                var allPos = AllPartsOfSpeech(_cache).ToArray();
                _initialProhibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                    .Select(item => item.Guid).ToHashSet();
                _initialCompoundRules = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS
                    .Select(item => item.Guid).ToHashSet();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialWordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = allPos.Select(item => item.Guid).ToHashSet();
                _initialInflectionClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal LcmCache AcquireClean()
        {
            Reset();
            return _cache;
        }

        private static IEnumerable<IPartOfSpeech> AllPartsOfSpeech(LcmCache cache)
        {
            static IEnumerable<IPartOfSpeech> Walk(IEnumerable<ICmPossibility> items)
            {
                foreach (var pos in items.OfType<IPartOfSpeech>())
                {
                    foreach (var child in Walk(pos.SubPossibilitiesOS))
                        yield return child;
                    yield return pos;
                }
            }
            return Walk(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS);
        }

        private void Reset()
        {
            var prohibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                .Where(item => !_initialProhibitions.Contains(item.Guid)).ToArray();
            var compoundRules = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS
                .Where(item => !_initialCompoundRules.Contains(item.Guid)).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var wordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Where(item => !_initialWordforms.Contains(item.Guid)).ToArray();
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var inflClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflectionClasses.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (prohibitions.Length == 0 && compoundRules.Length == 0 && entries.Length == 0 &&
                wordforms.Length == 0 && inflClasses.Length == 0 && partsOfSpeech.Length == 0 &&
                resources.Length == 0)
                return;

            // Delete referrers (prohibitions, compound rules, entries) before inflection classes and categories.
            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in prohibitions)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in compoundRules)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in wordforms)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in inflClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in partsOfSpeech)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in resources)
                    if (item.IsValidObject) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    public CompoundAndMsaRetargetTests(SharedCompoundAndMsaCache shared) => _cache = shared.AcquireClean();

    private static IReadOnlyList<string> Warnings(IEnumerable<ExpectedEffect> effects) => effects
        .Where(effect => effect.Field == ExpectedEffect.WarningField).Select(effect => effect.After["warning"]).ToArray();

    private static CanonicalId ExecuteSetup(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, string kind)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return Assert.Single(operations, operation => operation.Kind == kind).EntityId!.Value;
    }

    private CanonicalId AddSeededInflectionClass(CanonicalId category, string name) =>
        ExecuteSetup(_cache, AuthorInflectionClassComposer.Build(_cache, new(category, name, Anal(_cache))),
            PartOfSpeechInflectionClassesOperationKinds.Create);

    private (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddSeededInflectionalPrefix(string form, CanonicalId category)
    {
        var operations = AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form,
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category)));
        SoundSystemComposerTests.ExecuteHandlers(_cache, operations);
        return (Assert.Single(operations, op => op.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value,
            Assert.Single(operations, op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create).EntityId!.Value,
            Assert.Single(operations, op => op.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm).EntityId!.Value);
    }

    private (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddSeededStem(
        string form, CanonicalId category, CanonicalId? inflectionClass = null)
    {
        var operations = AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form,
            Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category, InflectionClass: inflectionClass)));
        SoundSystemComposerTests.ExecuteHandlers(_cache, operations);
        return (Assert.Single(operations, op => op.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value,
            Assert.Single(operations, op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create).EntityId!.Value,
            Assert.Single(operations, op => op.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm).EntityId!.Value);
    }

    private IMoEndoCompound NewRule(CanonicalId left, CanonicalId right, bool headLast = true, CanonicalId? resultClass = null)
    {
        SoundSystemComposerTests.ExecuteHandlers(_cache, AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, left, right, headLast, null, ResultInflectionClass: resultClass)));
        return (IMoEndoCompound)_cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Last();
    }

    [Fact]
    public void ARetargetedCompoundMemberIsAppliedAndTheDryRunListsTheCategoriesAndTheClassItStrands()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        var nounClass = AddSeededInflectionClass(noun, "N1");
        var rule = NewRule(noun, noun, resultClass: nounClass);
        var operations = EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(rule), null, null, RightPartOfSpeech: verb));
        var write = Assert.Single(operations);
        Assert.Equal(MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech, write.Kind);
        Assert.Equal(Id(rule.RightMsaOA), write.Target);

        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var warning = Assert.Single(Warnings(dryRun.ExpectedEffects));
        Assert.Contains("right member of compound rule", warning, StringComparison.Ordinal);
        Assert.Contains("from Noun to Verb", warning, StringComparison.Ordinal);
        Assert.Contains("result inflection class N1", warning, StringComparison.Ordinal);
        Assert.Equal(Get<IPartOfSpeech>(_cache, noun).Guid, rule.RightMsaOA.PartOfSpeechRA.Guid);

        ApplyOps(_cache, operations);
        Assert.Equal(Get<IPartOfSpeech>(_cache, verb).Guid, rule.RightMsaOA.PartOfSpeechRA.Guid);
        Assert.Equal(Get<IPartOfSpeech>(_cache, noun).Guid, rule.LeftMsaOA.PartOfSpeechRA.Guid);
    }

    [Fact]
    public void ARetargetThatMakesTwoRulesJoinTheSameCategoriesIsWarnedAboutAndAnUnchangedMemberStagesNothing()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        NewRule(noun, noun);
        var other = NewRule(noun, verb);

        Assert.Empty(EditCompoundRuleComposer.Build(_cache, new EditCompoundRuleIntent(Id(other), null, null, LeftPartOfSpeech: noun)));
        var operations = EditCompoundRuleComposer.Build(_cache, new EditCompoundRuleIntent(Id(other), null, null, RightPartOfSpeech: noun));

        Assert.Contains("now joins the same member categories", Assert.Single(Warnings(ScratchDryRun.Of(_cache, Proposal(operations)).ExpectedEffects)));
    }

    [Fact]
    public void ACompoundMemberCategoryThatIsNotAPartOfSpeechIsRefusedWithTheCreateCode()
    {
        var noun = AddCategory(_cache, "Noun");
        var rule = NewRule(noun, noun);
        var refusal = Assert.ThrowsAny<ProposalRefusalException>(() => EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(rule), null, null, LeftPartOfSpeech: CanonicalId.Mint())));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidCategory, refusal.Code);
    }

    [Fact]
    public void ACompoundEditNamingOnlyACategoryParsesAndAnEmptyOneStillNamesTheNewFields()
    {
        var target = CanonicalId.Mint().Value;
        var category = CanonicalId.Mint().Value;
        var intent = EditCompoundRuleIntentParser.Parse(JsonDocument.Parse(JsonSerializer.Serialize(new { target, leftPartOfSpeech = category })).RootElement);
        Assert.Equal(category, intent.LeftPartOfSpeech!.Value.Value);
        var empty = Assert.Throws<ContractParseException>(() =>
            EditCompoundRuleIntentParser.Parse(JsonDocument.Parse(JsonSerializer.Serialize(new { target })).RootElement));
        Assert.Contains("leftPartOfSpeech", empty.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInflectionalAffixIsRetargetedAndTheDryRunNamesTheCategoriesAndTheSensesThatUseIt()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        var (entry, msa, _) = AddSeededInflectionalPrefix("ni", noun);
        var operations = EditAffixPartOfSpeechComposer.Build(_cache, new(msa, noun, verb));
        var write = Assert.Single(operations);
        Assert.Equal(MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech, write.Kind);

        var warning = Assert.Single(Warnings(ScratchDryRun.Of(_cache, Proposal(operations)).ExpectedEffects));
        Assert.Contains("from Noun to Verb", warning, StringComparison.Ordinal);
        Assert.Contains("inflectional affix analysis", warning, StringComparison.Ordinal);
        Assert.Contains("sense(s) use it", warning, StringComparison.Ordinal);
        var sense = Get<ILexEntry>(_cache, entry).SensesOS.Single();
        Assert.Contains(Id(sense).Value, warning, StringComparison.Ordinal);

        ApplyOps(_cache, operations);
        Assert.Equal(Get<IPartOfSpeech>(_cache, verb).Guid, Get<IMoInflAffMsa>(_cache, msa).PartOfSpeechRA.Guid);
    }

    [Fact]
    public void ADerivationalAffixTakesTheNamedSideAndAnUnclassifiedAffixTakesNone()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        var (entry, _, _) = AddSeededInflectionalPrefix("ka", noun);
        IMoDerivAffMsa derivational = null!;
        IMoUnclassifiedAffixMsa unclassified = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            derivational = _cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Add(derivational);
            derivational.FromPartOfSpeechRA = Get<IPartOfSpeech>(_cache, noun);
            derivational.ToPartOfSpeechRA = Get<IPartOfSpeech>(_cache, noun);
            unclassified = _cache.ServiceLocator.GetInstance<IMoUnclassifiedAffixMsaFactory>().Create();
            Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Add(unclassified);
        });

        var to = Assert.Single(EditAffixPartOfSpeechComposer.Build(_cache, new(Id(derivational), noun, verb, "to")));
        Assert.Equal(MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech, to.Kind);
        var warning = Assert.Single(Warnings(ScratchDryRun.Of(_cache, Proposal([to])).ExpectedEffects),
            text => text.StartsWith("The part of speech of", StringComparison.Ordinal));
        Assert.Contains("to category", warning, StringComparison.Ordinal);
        ApplyOps(_cache, [to]);
        Assert.Equal(Get<IPartOfSpeech>(_cache, verb).Guid, derivational.ToPartOfSpeechRA.Guid);
        Assert.Equal(Get<IPartOfSpeech>(_cache, noun).Guid, derivational.FromPartOfSpeechRA.Guid);

        var from = Assert.Single(EditAffixPartOfSpeechComposer.Build(_cache, new(Id(derivational), noun, verb, "from")));
        Assert.Equal(MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech, from.Kind);
        var none = Assert.Single(EditAffixPartOfSpeechComposer.Build(_cache, new(Id(unclassified), null, verb)));
        Assert.Equal(MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech, none.Kind);
    }

    [Fact]
    public void ADerivationalAffixToCategoryIsLeftEmptyAndTheDryRunSaysTheBaseKeepsItsCategory()
    {
        var noun = AddCategory(_cache, "Noun");
        var (entry, _, _) = AddSeededInflectionalPrefix("ka", noun);
        IMoDerivAffMsa derivational = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            derivational = _cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Add(derivational);
            derivational.FromPartOfSpeechRA = Get<IPartOfSpeech>(_cache, noun);
            derivational.ToPartOfSpeechRA = Get<IPartOfSpeech>(_cache, noun);
        });

        var clear = Assert.Single(EditAffixPartOfSpeechComposer.Build(_cache, new(Id(derivational), noun, null, "to")));
        Assert.Equal(MoDerivAffMsaToPartOfSpeechOperationKinds.ClearToPartOfSpeech, clear.Kind);
        Assert.Single(Warnings(ScratchDryRun.Of(_cache, Proposal([clear])).ExpectedEffects),
            text => text.Contains("keeps the category of the word it attaches to", StringComparison.Ordinal));
        ApplyOps(_cache, [clear]);
        Assert.Null(derivational.ToPartOfSpeechRA);
        Assert.Equal(Get<IPartOfSpeech>(_cache, noun).Guid, derivational.FromPartOfSpeechRA.Guid);
        Assert.Empty(EditAffixPartOfSpeechComposer.Build(_cache, new(Id(derivational), null, null, "to")));
    }

    [Fact]
    public void ClearingAToCategoryNamesTheInflectionClassItDeletesAndHowToRemoveWhatStays()
    {
        var noun = AddCategory(_cache, "Noun");
        var toClass = AddSeededInflectionClass(noun, "G1/2");
        var (entry, _, _) = AddSeededInflectionalPrefix("ka", noun);
        IMoDerivAffMsa derivational = null!;
        ICmPossibility exception = null!;
        IFsClosedFeature feature = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var morphology = _cache.LangProject.MorphologicalDataOA;
            morphology.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            exception = services.GetInstance<ICmPossibilityFactory>().Create();
            morphology.ProdRestrictOA.PossibilitiesOS.Add(exception);
            feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            _cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(_cache.DefaultAnalWs, "number");
            var value = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            Get<IPartOfSpeech>(_cache, noun).InflectableFeatsRC.Add(feature);
            derivational = services.GetInstance<IMoDerivAffMsaFactory>().Create();
            Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Add(derivational);
            derivational.FromPartOfSpeechRA = Get<IPartOfSpeech>(_cache, noun);
            derivational.ToPartOfSpeechRA = Get<IPartOfSpeech>(_cache, noun);
            derivational.ToInflectionClassRA = Get<IMoInflClass>(_cache, toClass);
            derivational.ToMsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var specification = services.GetInstance<IFsClosedValueFactory>().Create();
            derivational.ToMsFeaturesOA.FeatureSpecsOC.Add(specification);
            specification.FeatureRA = feature;
            specification.ValueRA = value;
            derivational.ToProdRestrictRC.Add(exception);
        });

        var clear = EditAffixPartOfSpeechComposer.Build(_cache, new(Id(derivational), noun, null, "to"));
        var warnings = Warnings(ScratchDryRun.Of(_cache, Proposal(clear)).ExpectedEffects);
        Assert.Contains(warnings, text => text.Contains("dropped inflection class G1/2", StringComparison.Ordinal));
        var stays = Assert.Single(warnings, text => text.Contains("keeps the category", StringComparison.Ordinal));
        Assert.Contains("compose-remove-feature-value", stays, StringComparison.Ordinal);
        Assert.Contains(Id(derivational.ToMsFeaturesOA).Value, stays, StringComparison.Ordinal);
        Assert.Contains("empty toExceptionFeatures", stays, StringComparison.Ordinal);

        ApplyOps(_cache, clear);
        Assert.Null(derivational.ToInflectionClassRA);
        Assert.Single(derivational.ToMsFeaturesOA.FeatureSpecsOC);
        Assert.Single(derivational.ToProdRestrictRC);

        ApplyOps(_cache, RemoveFeatureValueComposer.Build(_cache,
            new(Id(derivational.ToMsFeaturesOA), Id(feature))));
        ApplyOps(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(Id(derivational), ToExceptionFeatures: [])));
        Assert.Empty(derivational.ToMsFeaturesOA.FeatureSpecsOC);
        Assert.Empty(derivational.ToProdRestrictRC);
    }

    [Fact]
    public void AnAffixRetargetRefusesAStemAMissingOrSurplusSideAndAStaleExpectedValueWithoutStagingAnything()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        var (_, stem, _) = AddSeededStem("baba", noun);
        var (entry, affix, _) = AddSeededInflectionalPrefix("ni", noun);
        IMoDerivAffMsa derivational = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            derivational = _cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            Get<ILexEntry>(_cache, entry).MorphoSyntaxAnalysesOC.Add(derivational);
        });

        string Message(EditAffixPartOfSpeechIntent intent) =>
            Assert.Throws<InvalidOperationException>(() => EditAffixPartOfSpeechComposer.Build(_cache, intent)).Message;
        Assert.Contains("compose-set-stem-part-of-speech", Message(new(stem, noun, verb)), StringComparison.Ordinal);
        Assert.Contains("give 'side'", Message(new(Id(derivational), null, verb)), StringComparison.Ordinal);
        Assert.Contains("leave out 'side'", Message(new(affix, noun, verb, "to")), StringComparison.Ordinal);
        Assert.Contains("not the expected none", Message(new(affix, null, verb)), StringComparison.Ordinal);
        Assert.Equal(Get<IPartOfSpeech>(_cache, noun).Guid, Get<IMoInflAffMsa>(_cache, affix).PartOfSpeechRA.Guid);
    }

    [Fact]
    public void TheAffixIntentParserIsClosedAndNeedsTheNullableExpectedValue()
    {
        var target = CanonicalId.Mint().Value;
        var category = CanonicalId.Mint().Value;
        EditAffixPartOfSpeechIntent Parse(object value) =>
            EditAffixPartOfSpeechIntentParser.Parse(JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement);
        Assert.Null(Parse(new { target, expectedPartOfSpeech = (string?)null, partOfSpeech = category }).ExpectedPartOfSpeech);
        Assert.Null(Parse(new { target, expectedPartOfSpeech = category, partOfSpeech = (string?)null, side = "to" }).PartOfSpeech);
        void Refuses(object value, string why) => Assert.Contains(why,
            Assert.Throws<ContractParseException>(() => Parse(value)).Message, StringComparison.Ordinal);
        Refuses(new { target, expectedPartOfSpeech = category, partOfSpeech = (string?)null, side = "from" }, "'to' category can be left empty");
        Refuses(new { target, expectedPartOfSpeech = category, partOfSpeech = (string?)null }, "'to' category can be left empty");
        Refuses(new { target, expectedPartOfSpeech = category, side = "to" }, "an identity or null");
        Assert.Equal("to", Parse(new { target, expectedPartOfSpeech = category, partOfSpeech = category, side = "to" }).Side);
        Assert.Throws<ContractParseException>(() => Parse(new { target, partOfSpeech = category }));
        Assert.Throws<ContractParseException>(() => Parse(new { target, expectedPartOfSpeech = category, partOfSpeech = category, side = "both" }));
        Assert.Throws<ContractParseException>(() => Parse(new { target, expectedPartOfSpeech = category, partOfSpeech = category, extra = 1 }));
    }

    [Fact]
    public void AStemMovedToAnotherCategoryHasTheClassItLostNamedInAStructuredDryRunWarning()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        var nounClass = AddSeededInflectionClass(noun, "G1/2");
        var (_, stem, _) = AddSeededStem("baba", noun, nounClass);
        var operations = SetStemPartOfSpeechComposer.Build(_cache, new(stem, noun, verb));

        var effect = Assert.Single(ScratchDryRun.Of(_cache, Proposal(operations)).ExpectedEffects,
            item => item.Field == ExpectedEffect.WarningField);
        Assert.Contains("inflection class G1/2", effect.After["warning"], StringComparison.Ordinal);
        var preview = effect.Preview!.Value;
        Assert.Equal("Noun", preview.GetProperty("before").GetProperty("name").GetString());
        Assert.Equal("Verb", preview.GetProperty("after").GetProperty("name").GetString());
        var lost = preview.GetProperty("dropped").EnumerateArray().Concat(preview.GetProperty("outside").EnumerateArray())
            .Single(item => item.GetProperty("kind").GetString() == "inflection class");
        Assert.Equal(nounClass.Value, lost.GetProperty("id").GetString());
    }

    [Fact]
    public void ADeletedCompoundRuleIsGoneAndTheDryRunListsWhatReferredToIt()
    {
        var noun = AddCategory(_cache, "Noun");
        var rule = NewRule(noun, noun);
        IMoMorphAdhocProhib prohibition = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            rule.Name.set_String(_cache.DefaultAnalWs, "N+N");
            prohibition = _cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
            prohibition.FirstMorphemeRA = rule.LeftMsaOA;
        });
        var operations = DeleteCompoundRuleComposer.Build(_cache, new(Id(rule), "N+N"));
        var write = Assert.Single(operations);
        Assert.Equal(CompoundRuleDeleteOperationKinds.Delete, write.Kind);

        var dryRun = ScratchDryRun.Of(_cache, Proposal(operations));
        var effect = Assert.Single(dryRun.ExpectedEffects, item => item.Field == ExpectedEffect.WarningField);
        Assert.Contains("Deleting compound rule 'N+N'", effect.After["warning"], StringComparison.Ordinal);
        Assert.Contains("Noun + Noun makes a Noun", effect.After["warning"], StringComparison.Ordinal);
        Assert.Contains(nameof(IMoMorphAdhocProhib).Substring(1), effect.After["warning"], StringComparison.Ordinal);
        Assert.Contains(Id(prohibition).Value, effect.Preview!.Value.GetProperty("objects").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()), StringComparer.Ordinal);
        Assert.Single(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS);

        ApplyOps(_cache, operations);
        Assert.Empty(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS);
    }

    [Fact]
    public void ARuleWithNoNameIsDeletedByWhatItJoinsAndAStaleNameOrANonRuleIsRefused()
    {
        var noun = AddCategory(_cache, "Noun");
        var verb = AddCategory(_cache, "Verb");
        var rule = NewRule(noun, verb, headLast: false);

        Assert.Contains("is 'Noun + Verb makes a Noun'", Assert.Throws<InvalidOperationException>(() =>
            DeleteCompoundRuleComposer.Build(_cache, new(Id(rule), "N+V"))).Message, StringComparison.Ordinal);
        Assert.Contains("is not a compound rule", Assert.Throws<InvalidOperationException>(() =>
            DeleteCompoundRuleComposer.Build(_cache, new(noun, "Noun"))).Message, StringComparison.Ordinal);

        var operations = DeleteCompoundRuleComposer.Build(_cache, new(Id(rule), "Noun + Verb makes a Noun"));
        ApplyOps(_cache, operations);
        Assert.Empty(_cache.LangProject.MorphologicalDataOA.CompoundRulesOS);
    }

    [Fact]
    public void AnUnreferencedCompoundRuleDeletionSaysNothingElseRefersToIt()
    {
        var noun = AddCategory(_cache, "Noun");
        var rule = NewRule(noun, noun);
        var operations = DeleteCompoundRuleComposer.Build(_cache,
            new(Id(rule), "Noun + Noun makes a Noun"));
        var warning = Assert.Single(Warnings(ScratchDryRun.Of(_cache, Proposal(operations)).ExpectedEffects));
        Assert.Contains("nothing else refers to it", warning, StringComparison.Ordinal);
    }
}
