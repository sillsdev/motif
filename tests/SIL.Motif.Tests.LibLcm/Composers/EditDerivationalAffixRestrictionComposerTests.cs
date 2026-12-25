using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.Samples;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Restricting the input of a derivational affix through its grammatical info.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class EditDerivationalAffixRestrictionComposerTests(
    PristineProjectFixture pristine,
    EditDerivationalAffixRestrictionComposerTests.SharedDerivationalRestrictionCache shared)
    : IClassFixture<EditDerivationalAffixRestrictionComposerTests.SharedDerivationalRestrictionCache>
{
    private readonly LcmCache _cache = shared.AcquireClean();
    private readonly CanonicalId _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);

    /// <summary>One initialized project cache reset between tests so setup and refusals skip reopening.</summary>
    public sealed class SharedDerivationalRestrictionCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialSlots;
        private readonly HashSet<Guid> _initialInflectionClasses;
        private readonly bool _initialProdRestrictWasNull;
        private readonly HashSet<Guid> _initialProdRestrictFeatures;
        private readonly HashSet<Guid> _initialResources;

        public SharedDerivationalRestrictionCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                var allPos = AllPartsOfSpeech(_cache).ToArray();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = allPos.Select(item => item.Guid).ToHashSet();
                _initialSlots = allPos.SelectMany(pos => pos.AffixSlotsOC).Select(item => item.Guid).ToHashSet();
                _initialInflectionClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                    .Select(item => item.Guid).ToHashSet();
                var prodRestrict = _cache.LangProject.MorphologicalDataOA.ProdRestrictOA;
                _initialProdRestrictWasNull = prodRestrict is null;
                _initialProdRestrictFeatures = prodRestrict?.PossibilitiesOS
                    .Select(item => item.Guid).ToHashSet() ?? [];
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
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var morphology = _cache.LangProject.MorphologicalDataOA;
            var prodRestrict = morphology.ProdRestrictOA;
            var extraProdRestrict = prodRestrict?.PossibilitiesOS
                .Where(item => !_initialProdRestrictFeatures.Contains(item.Guid)).ToArray() ?? [];
            var dropProdRestrict = _initialProdRestrictWasNull && prodRestrict is not null;
            var slots = allPos.SelectMany(pos => pos.AffixSlotsOC)
                .Where(item => !_initialSlots.Contains(item.Guid)).ToArray();
            var classes = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflectionClasses.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (entries.Length == 0 && extraProdRestrict.Length == 0 && !dropProdRestrict &&
                slots.Length == 0 && classes.Length == 0 && partsOfSpeech.Length == 0 &&
                resources.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraProdRestrict)
                    if (item.IsValidObject) item.Delete();
                if (dropProdRestrict && morphology.ProdRestrictOA is { IsValidObject: true })
                    morphology.ProdRestrictOA = null;
                foreach (var item in slots)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in classes)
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

    private static Proposal ApplyDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = Proposal(operations);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "deriv-restriction-tests")
                    .ApplyAndCaptureEffect(cache, operation, []);
        });
        return proposal;
    }

    private static CanonicalId AddClassDirect(LcmCache cache, CanonicalId category, string name) =>
        Created(ApplyDirect(cache, AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddInflectionalPrefixDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(
            form, Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddStemDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(
            form, Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    [Fact]
    public void TheClassIsSetOnTheDerivationalInfoAndNothingElseChanges()
    {
        var inflectionClass = AddClassDirect(_cache, _category, "Class 1");
        var (entry, msa) = DerivationalPrefix("mi");
        var before = SoundSystemSnapshots.Read(_cache);

        var operations = EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromInflectionClass: inflectionClass));

        var operation = Assert.Single(operations);
        Assert.Equal(MoDerivAffMsaFromInflectionClassOperationKinds.SetFromInflectionClass, operation.Kind);
        Assert.Contains("EditDerivationalAffixRestriction", operation.Rationale!, StringComparison.Ordinal);
        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.Empty(SoundSystemSnapshots.Compare(before, SoundSystemSnapshots.Read(_cache)));
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "deriv-restriction-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var reloaded = Get<IMoDerivAffMsa>(_cache, msa);
        Assert.Equal(inflectionClass.ToGuid(), reloaded.FromInflectionClassRA!.Guid);
        Assert.Empty(Get<ILexEntry>(_cache, entry).AlternateFormsOS);
        Assert.Empty(Assert.IsAssignableFrom<IMoAffixAllomorph>(Get<ILexEntry>(_cache, entry).LexemeFormOA).InflectionClassesRC);
        Assert.Empty(reloaded.FromProdRestrictRC);
    }

    [Fact]
    public void TheClassCanBeReplacedAndExplicitlyClearedWhileOmissionLeavesItUnchanged()
    {
        var firstClass = AddClassDirect(_cache, _category, "Class 1");
        var secondClass = AddClassDirect(_cache, _category, "Class 2");
        var (_, msa) = DerivationalPrefix("mi");

        ApplyDirect(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromInflectionClass: firstClass)));
        Assert.Equal(firstClass.ToGuid(), Get<IMoDerivAffMsa>(_cache, msa).FromInflectionClassRA!.Guid);

        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromExceptionFeatures: [])));
        Assert.Equal(firstClass.ToGuid(), Get<IMoDerivAffMsa>(_cache, msa).FromInflectionClassRA!.Guid);

        var replace = EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromInflectionClass: secondClass));
        Assert.Equal(MoDerivAffMsaFromInflectionClassOperationKinds.SetFromInflectionClass,
            Assert.Single(replace).Kind);
        ApplyDirect(_cache, replace);
        Assert.Equal(secondClass.ToGuid(), Get<IMoDerivAffMsa>(_cache, msa).FromInflectionClassRA!.Guid);

        var clear = EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, ClearFromInflectionClass: true));
        var clearOperation = Assert.Single(clear);
        Assert.Equal(MoDerivAffMsaFromInflectionClassOperationKinds.ClearFromInflectionClass, clearOperation.Kind);
        Assert.Empty(clearOperation.After!.Value.EnumerateObject());
        ApplyDirect(_cache, clear);
        Assert.Null(Get<IMoDerivAffMsa>(_cache, msa).FromInflectionClassRA);
    }

    [Fact]
    public void ExceptionFeaturesAreReplacedAndUnchangedLinksAreSkipped()
    {
        var features = ExceptionFeatures("Irregular", "Loan", "Travel");
        var (_, msa) = DerivationalPrefix("mi");
        ApplyDirect(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromExceptionFeatures: [features[0], features[1]])));

        var operations = EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromExceptionFeatures: [features[0], features[2]]));

        var remove = Assert.Single(operations, operation =>
            operation.Kind == MoDerivAffMsaFromProdRestrictOperationKinds.RemoveRefFromProdRestrict);
        var add = Assert.Single(operations, operation =>
            operation.Kind == MoDerivAffMsaFromProdRestrictOperationKinds.AddRefFromProdRestrict);
        Assert.Equal(features[1].Value, remove.After!.Value.GetProperty("member").GetString());
        Assert.Equal(features[2].Value, add.After!.Value.GetProperty("member").GetString());
        Assert.Equal(msa, remove.Target);
        ApplyDirect(_cache, operations);
        Assert.Equal(new[] { features[0], features[2] }.OrderBy(id => id.Value, StringComparer.Ordinal),
            Get<IMoDerivAffMsa>(_cache, msa).FromProdRestrictRC.Select(item => Id(item)).OrderBy(id => id.Value, StringComparer.Ordinal));
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromExceptionFeatures: [features[0], features[2]])));
    }

    [Fact]
    public void ClassAndFeaturesTogetherLowerToOneSetAndOneAddPerFeature()
    {
        var inflectionClass = AddClassDirect(_cache, _category, "Class 1");
        var features = ExceptionFeatures("Irregular", "Loan");
        var (_, msa) = DerivationalPrefix("mi");

        var operations = EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, inflectionClass, features));

        Assert.Equal(1, operations.Count(operation => operation.Kind == MoDerivAffMsaFromInflectionClassOperationKinds.SetFromInflectionClass));
        Assert.Equal(2, operations.Count(operation => operation.Kind == MoDerivAffMsaFromProdRestrictOperationKinds.AddRefFromProdRestrict));
    }

    [Fact]
    public void AnEmptyExceptionFeatureSetRemovesEveryFeature()
    {
        var feature = Assert.Single(ExceptionFeatures("Irregular"));
        var (_, msa) = DerivationalPrefix("mi");
        ApplyDirect(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromExceptionFeatures: [feature])));

        var operations = EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromExceptionFeatures: []));

        var remove = Assert.Single(operations);
        Assert.Equal(MoDerivAffMsaFromProdRestrictOperationKinds.RemoveRefFromProdRestrict, remove.Kind);
        Assert.Equal(feature.Value, remove.After!.Value.GetProperty("member").GetString());
        ApplyDirect(_cache, operations);
        Assert.Empty(Get<IMoDerivAffMsa>(_cache, msa).FromProdRestrictRC);
    }

    [Fact]
    public void ARepeatOfTheCurrentRestrictionIsANoOp()
    {
        var inflectionClass = AddClassDirect(_cache, _category, "Class 1");
        var (_, msa) = DerivationalPrefix("mi");
        ApplyDirect(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromInflectionClass: inflectionClass)));

        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromInflectionClass: inflectionClass)));
    }

    [Fact]
    public void AnInflectionalInfoIsRefusedAndTheMessageNamesTheInflectionalEditor()
    {
        var (_, inflectionalMsa, _) = AddInflectionalPrefixDirect(_cache, "ku", _category);
        var inflectionClass = AddClassDirect(_cache, _category, "Class 1");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(inflectionalMsa, FromInflectionClass: inflectionClass)));

        Assert.Contains("not the derivational grammatical info", failure.Message, StringComparison.Ordinal);
        Assert.Contains("compose-edit-affix-inflection-classes", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InflectionalClassEditorRefusesADerivationalInfoAndNamesThisComposer()
    {
        var (entry, _) = DerivationalPrefix("mi");
        var form = Id(Get<ILexEntry>(_cache, entry).LexemeFormOA);

        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditAffixInflectionClassesComposer.Build(_cache, new(form, [], [])));

        Assert.Contains("compose-edit-derivational-affix-restriction", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InflectionalClassEditorRedirectsSeveralDerivationalMsasToThisComposer()
    {
        var (entryId, _) = DerivationalPrefix("mi");
        var entry = Get<ILexEntry>(_cache, entryId);
        var original = Assert.IsAssignableFrom<IMoDerivAffMsa>(Assert.Single(entry.MorphoSyntaxAnalysesOC));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var additional = _cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(additional);
            additional.FromPartOfSpeechRA = original.FromPartOfSpeechRA;
            additional.ToPartOfSpeechRA = original.ToPartOfSpeechRA;
        });
        var form = Id(entry.LexemeFormOA);

        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditAffixInflectionClassesComposer.Build(_cache, new(form, [], [])));

        Assert.Contains("compose-edit-derivational-affix-restriction", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("mixed", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AClassOfAnotherCategoryIsRefused()
    {
        var other = AddCategory(_cache, "Adjective");
        var foreign = AddClassDirect(_cache, other, "Adjective class");
        var (_, msa) = DerivationalPrefix("mi");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromInflectionClass: foreign)));

        Assert.Contains("does not belong to the category", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIdThatIsNotAnExceptionFeatureIsRefused()
    {
        var (_, msa) = DerivationalPrefix("mi");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromExceptionFeatures: [_category])));

        Assert.Contains("not one of the project's exception features", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIntentWithNeitherFieldIsRefusedByTheParserAndTheBuilder()
    {
        var (_, msa) = DerivationalPrefix("mi");
        using var json = JsonDocument.Parse($$"""{"msa":"{{msa.Value}}"}""");

        Assert.Throws<ContractParseException>(() => EditDerivationalAffixRestrictionIntentParser.Parse(json.RootElement));
        Assert.Throws<InvalidOperationException>(() => EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa)));
    }

    [Fact]
    public void ClearMustBeTrueAndCannotBeCombinedWithAReplacementClass()
    {
        var (_, msa) = DerivationalPrefix("mi");
        var inflectionClass = AddClassDirect(_cache, _category, "Class 1");
        Assert.Throws<InvalidOperationException>(() => EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, inflectionClass, ClearFromInflectionClass: true)));
        Assert.Throws<InvalidOperationException>(() => EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, ClearFromInflectionClass: false)));
    }

    [Fact]
    public void ParserAcceptsOnlyTheClosedShape()
    {
        using var stream = typeof(CanonicalId).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.edit-derivational-affix-restriction.vectors.json");
        using var vectors = JsonDocument.Parse(stream!);
        using var schemaStream = typeof(CanonicalId).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.edit-derivational-affix-restriction.schema.json");
        using var schema = JsonDocument.Parse(schemaStream!);
        foreach (var vector in vectors.RootElement.GetProperty("vectors").EnumerateArray())
        {
            var input = vector.GetProperty("intent");
            var exception = Record.Exception(() => EditDerivationalAffixRestrictionIntentParser.Parse(input));
            if (vector.GetProperty("accept").GetBoolean()) Assert.Null(exception);
            else Assert.IsType<ContractParseException>(exception);
            if (vector.TryGetProperty("schemaAccept", out var schemaAccept))
                Assert.True(schemaAccept.GetBoolean() ==
                    (SampleJsonSchemaValidator.Validate(input, schema.RootElement).Count == 0), vector.GetProperty("name").GetString());
        }
    }

    [Fact]
    public void TheToClassIsSetAndClearedOnTheDerivationalInfoAndOmissionLeavesItUnchanged()
    {
        var (_, msa) = DerivationalPrefix("mi");
        var derivedClass = AddClassDirect(_cache, _derivedCategory, "Derived class");

        var set = EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ToInflectionClass: derivedClass));

        var setOperation = Assert.Single(set);
        Assert.Equal(MoDerivAffMsaToInflectionClassOperationKinds.SetToInflectionClass, setOperation.Kind);
        ApplyDirect(_cache, set);
        Assert.Equal(derivedClass.ToGuid(), Get<IMoDerivAffMsa>(_cache, msa).ToInflectionClassRA!.Guid);
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ToInflectionClass: derivedClass)));
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromExceptionFeatures: [])));
        Assert.NotNull(Get<IMoDerivAffMsa>(_cache, msa).ToInflectionClassRA);

        var clear = EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ClearToInflectionClass: true));
        var clearOperation = Assert.Single(clear);
        Assert.Equal(MoDerivAffMsaToInflectionClassOperationKinds.ClearToInflectionClass, clearOperation.Kind);
        ApplyDirect(_cache, clear);
        Assert.Null(Get<IMoDerivAffMsa>(_cache, msa).ToInflectionClassRA);
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ClearToInflectionClass: true)));
    }

    [Fact]
    public void AToClassOfAnotherCategoryOrAnUnknownIdIsRefused()
    {
        var foreign = AddClassDirect(_cache, _category, "Source category class");
        var (_, msa) = DerivationalPrefix("mi");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ToInflectionClass: foreign)));
        Assert.Contains("does not belong to the category", failure.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ToInflectionClass: CanonicalId.Mint())));
    }

    [Fact]
    public void ToClassSetAndClearCannotBeCombinedAndParseAsClosedFields()
    {
        var (_, msa) = DerivationalPrefix("mi");
        var any = AddClassDirect(_cache, _derivedCategory, "Derived class");
        Assert.Throws<InvalidOperationException>(() => EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, ToInflectionClass: any, ClearToInflectionClass: true)));
        using var json = JsonDocument.Parse($$"""{"msa":"{{msa.Value}}","toInflectionClass":"{{any.Value}}"}""");
        Assert.Equal(any, EditDerivationalAffixRestrictionIntentParser.Parse(json.RootElement).ToInflectionClass);
        using var both = JsonDocument.Parse(
            $$"""{"msa":"{{msa.Value}}","toInflectionClass":"{{any.Value}}","clearToInflectionClass":true}""");
        Assert.Throws<ContractParseException>(() => EditDerivationalAffixRestrictionIntentParser.Parse(both.RootElement));
    }

    [Fact]
    public void ToExceptionFeaturesAreReplacedOnSeveralAffixesInOneIntent()
    {
        var first = DerivationalPrefix("mi").Msa;
        var second = DerivationalPrefix("ma").Msa;
        var third = DerivationalPrefix("mu").Msa;
        var features = ExceptionFeatures("Irregular", "Loan");
        ApplyDirect(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(third, ToExceptionFeatures: [features[1]])));

        var operations = EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(first, ToExceptionFeatures: [features[0]], AlsoMsas: [second, third]));

        Assert.Equal(4, operations.Count);
        Assert.Single(operations, op => op.Kind == MoDerivAffMsaToProdRestrictOperationKinds.RemoveRefToProdRestrict);
        Assert.Equal(3, operations.Count(op => op.Kind == MoDerivAffMsaToProdRestrictOperationKinds.AddRefToProdRestrict));
        ApplyDirect(_cache, operations);
        foreach (var msa in new[] { first, second, third })
        {
            var reloaded = Get<IMoDerivAffMsa>(_cache, msa);
            Assert.Equal(features[0].ToGuid(), Assert.Single(reloaded.ToProdRestrictRC).Guid);
            Assert.Empty(reloaded.FromProdRestrictRC);
        }
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(first, ToExceptionFeatures: [features[0]], AlsoMsas: [second, third])));
    }

    [Fact]
    public void FromFeaturesApplyToEveryNamedAffixAndARepeatedOrWrongKindOfAffixRefusesTheWholeIntent()
    {
        var first = DerivationalPrefix("mi").Msa;
        var second = DerivationalPrefix("ma").Msa;
        var features = ExceptionFeatures("Irregular");
        var stem = AddStemDirect(_cache, "kaun", _category);

        ApplyDirect(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(first, FromExceptionFeatures: [features[0]], AlsoMsas: [second])));
        Assert.Equal(features[0].ToGuid(), Assert.Single(Get<IMoDerivAffMsa>(_cache, second).FromProdRestrictRC).Guid);

        Assert.Contains("must not repeat", Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache,
                new(first, FromExceptionFeatures: [], AlsoMsas: [first]))).Message);
        Assert.Contains("not the derivational grammatical info", Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache,
                new(first, FromExceptionFeatures: [], AlsoMsas: [stem.Msa]))).Message);
        using var json = JsonDocument.Parse(
            $$"""{"msa":"{{first.Value}}","alsoMsas":["{{second.Value}}"],"toExceptionFeatures":[]}""");
        var parsed = EditDerivationalAffixRestrictionIntentParser.Parse(json.RootElement);
        Assert.Equal([second], parsed.AlsoMsas);
        Assert.Empty(parsed.ToExceptionFeatures!);
    }

    private CanonicalId _derivedCategory;

    private (CanonicalId Entry, CanonicalId Msa) DerivationalPrefix(string form)
    {
        var derived = _derivedCategory = AddCategory(_cache, "Adjective");
        var proposal = ApplyDirect(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form, Vern(_cache),
            MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, derived))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create));
    }

    private CanonicalId[] ExceptionFeatures(params string[] names)
    {
        var ids = new List<CanonicalId>();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var morphology = _cache.LangProject.MorphologicalDataOA;
            if (morphology.ProdRestrictOA is null)
                morphology.ProdRestrictOA = _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            foreach (var name in names)
            {
                var feature = _cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                morphology.ProdRestrictOA.PossibilitiesOS.Add(feature);
                feature.Name.set_String(_cache.DefaultAnalWs, name);
                ids.Add(Id(feature));
            }
        });
        return ids.ToArray();
    }
}
