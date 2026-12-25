using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// An affix entry authored through <see cref="AuthorLexicalEntryComposer"/> can be restricted to inflection
/// classes and environments, and every refusal leaves the project untouched.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AuthorLexicalEntryRestrictionTests(
    PristineProjectFixture pristine,
    AuthorLexicalEntryRestrictionTests.SharedRestrictionCache shared)
    : IClassFixture<AuthorLexicalEntryRestrictionTests.SharedRestrictionCache>
{
    private CanonicalId Category => CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);

    /// <summary>One initialized project cache reset between tests so setup and refusals skip reopening.</summary>
    public sealed class SharedRestrictionCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialSlots;
        private readonly HashSet<Guid> _initialInflectionClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialResources;

        public SharedRestrictionCache(PristineProjectFixture pristine)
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
                _initialEnvironments = _cache.LangProject.PhonologicalDataOA.EnvironmentsOS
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
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var environments = _cache.LangProject.PhonologicalDataOA.EnvironmentsOS
                .Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var slots = allPos.SelectMany(pos => pos.AffixSlotsOC)
                .Where(item => !_initialSlots.Contains(item.Guid)).ToArray();
            var classes = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflectionClasses.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (entries.Length == 0 && environments.Length == 0 && slots.Length == 0 &&
                classes.Length == 0 && partsOfSpeech.Length == 0 && resources.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in environments)
                    if (item.IsValidObject) item.Delete();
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
                OperationHandlerRegistry.Resolve(operation.Kind, "restriction-tests")
                    .ApplyAndCaptureEffect(cache, operation, []);
        });
        return proposal;
    }

    private static CanonicalId AddClassDirect(LcmCache cache, CanonicalId category, string name) =>
        Created(ApplyDirect(cache, AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);

    private static AuthorLexicalEntryIntent Prefix(LcmCache cache, LexicalEntryMsa msa,
        IReadOnlyList<CanonicalId>? classes = null, IReadOnlyList<CanonicalId>? environments = null) =>
        new("m", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "CL1", Anal(cache), msa, null,
            classes, environments);

    private AuthorLexicalEntryIntent Stem(LcmCache cache, IReadOnlyList<CanonicalId>? classes = null,
        IReadOnlyList<CanonicalId>? environments = null) => new("tu", Vern(cache),
        MorphType(MoMorphTypeTags.kguidMorphStem), "person", Anal(cache),
        new LexicalEntryMsa(LexicalEntryMsaKind.Stem, Category), null, classes, environments);

    [Fact]
    public void ClassRestrictedPrefix_AppliesAndReadsBackAfterReload()
    {
        var cache = shared.AcquireClean();
        var class12 = AddClassDirect(cache, Category, "1/2");
        var environment = AddEnvironment(cache, "before vowel");
        var intent = Prefix(cache, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, Category), [class12], [environment]);
        var proposal = Proposal(AuthorLexicalEntryComposer.Build(cache, intent).Reverse().ToArray());
        var dryRun = ScratchDryRun.Of(cache, proposal);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "restriction-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var entryId = Created(proposal, LexDbEntriesOperationKinds.Create);
        var entry = Get<ILexEntry>(cache, entryId);
        var form = Assert.IsAssignableFrom<IMoAffixAllomorph>(entry.LexemeFormOA);
        Assert.Equal([class12.ToGuid()], form.InflectionClassesRC.Select(item => item.Guid));
        Assert.Equal([environment.ToGuid()], form.PhoneEnvRC.Select(item => item.Guid));
        Assert.Null(Assert.IsAssignableFrom<IMoInflAffMsa>(Assert.Single(entry.MorphoSyntaxAnalysesOC)).InflFeatsOA);
        var digest = BaselineSemanticDigest.Compute(cache);
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        var reloadedForm = Assert.IsAssignableFrom<IMoAffixAllomorph>(Get<ILexEntry>(reopened, entryId).LexemeFormOA);
        Assert.Equal([class12.ToGuid()], reloadedForm.InflectionClassesRC.Select(item => item.Guid));
        Assert.Equal([environment.ToGuid()], reloadedForm.PhoneEnvRC.Select(item => item.Guid));
        Assert.Equal(digest, BaselineSemanticDigest.Compute(reopened));
    }

    [Fact]
    public void EveryDependentOperationDeclaresTheCreateItTargets()
    {
        var cache = shared.AcquireClean();
        var class12 = AddClassDirect(cache, Category, "1/2");
        var environment = AddEnvironment(cache, "before vowel");
        var operations = AuthorLexicalEntryComposer.Build(cache,
            Prefix(cache, new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, Category), [class12], [environment]));
        var creators = operations.Where(operation => operation.EntityId is not null)
            .ToDictionary(operation => operation.EntityId!.Value);
        foreach (var operation in operations.Where(operation => operation.Target is { } target && creators.ContainsKey(target)))
            Assert.Contains(creators[operation.Target!.Value].OperationId,
                operation.DependsOn.Select(dependency => dependency.OperationId));
        Assert.Single(operations, operation => operation.Kind == MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses);
        Assert.Single(operations, operation => operation.Kind == MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv);
    }

    [Fact]
    public void AStemCanBeRestrictedToEnvironmentsButNotToClasses()
    {
        var cache = shared.AcquireClean();
        var environment = AddEnvironment(cache, "after vowel");
        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, Stem(cache, environments: [environment])));
        var form = Assert.IsAssignableFrom<IMoStemAllomorph>(
            Get<ILexEntry>(cache, Created(proposal, LexDbEntriesOperationKinds.Create)).LexemeFormOA);
        Assert.Equal([environment.ToGuid()], form.PhoneEnvRC.Select(item => item.Guid));

        var class12 = AddClassDirect(cache, Category, "1/2");
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            AuthorLexicalEntryComposer.Build(cache, Stem(cache, classes: [class12])));
        Assert.Contains("only an affix form takes 'inflectionClasses'", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ClassesFromAnAncestorCategoryAreAccepted_AndClassesOfAForeignCategoryAreRefused()
    {
        var cache = shared.AcquireClean();
        var parent = AddCategory(cache, "Parent");
        var child = Created(ApplyDirect(cache, AuthorPartOfSpeechComposer.Build(cache,
            new("Child", Anal(cache), Parent: parent))), CmPossibilitySubPossibilitiesOperationKinds.Create);
        var inherited = AddClassDirect(cache, parent, "inherited");
        var foreign = AddClassDirect(cache, Category, "foreign");
        var inflectional = new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, child);

        var proposal = ApplyDirect(cache, AuthorLexicalEntryComposer.Build(cache, Prefix(cache, inflectional, [inherited])));
        Assert.Single(Assert.IsAssignableFrom<IMoAffixAllomorph>(
            Get<ILexEntry>(cache, Created(proposal, LexDbEntriesOperationKinds.Create)).LexemeFormOA).InflectionClassesRC);

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            AuthorLexicalEntryComposer.Build(cache, Prefix(cache, inflectional, [foreign])));
        Assert.Contains("does not belong to the category or one of its ancestors", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectIntentsWithMalformedRestrictionsAreRefusedBeforeAnythingIsAuthored()
    {
        var cache = shared.AcquireClean();
        var class12 = AddClassDirect(cache, Category, "1/2");
        var environment = AddEnvironment(cache, "before vowel");
        var msa = new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, Category);
        var count = cache.LangProject.LexDbOA.Entries.Count();
        AuthorLexicalEntryIntent[] refused =
        [
            Prefix(cache, msa, [], null), Prefix(cache, msa, null, []), Prefix(cache, msa, [class12, class12]),
            Prefix(cache, msa, null, [environment, environment]), Prefix(cache, msa, [CanonicalId.Mint()]),
            Prefix(cache, msa, [environment]), Prefix(cache, msa, null, [class12]), Prefix(cache, msa with { InflectionClass = class12 }),
        ];
        foreach (var intent in refused)
            Assert.Throws<InvalidOperationException>(() => AuthorLexicalEntryComposer.Build(cache, intent));
        Assert.Equal(count, cache.LangProject.LexDbOA.Entries.Count());
    }

    [Theory]
    [InlineData("""{"inflectionClasses":[]}""")]
    [InlineData("""{"environments":[]}""")]
    [InlineData("""{"inflectionClasses":["CLASS","CLASS"]}""")]
    [InlineData("""{"environments":"ENV"}""")]
    [InlineData("""{"inflectionClasses":[1]}""")]
    [InlineData("""{"inflectionClass":"CLASS"}""")]
    [InlineData("""{"msaExtra":true}""")]
    public void IntentParser_RefusesMalformedTopLevelRestrictions(string extra)
    {
        var id = CanonicalId.Mint().Value;
        var original = BasePrefixJson(id, "\"kind\":\"inflectional\",\"category\":\"" + id + "\"");
        var json = original[..^1] + "," + extra.Trim('{', '}').Replace("CLASS", id).Replace("ENV", id) + "}";
        using var document = JsonDocument.Parse(json);

        Assert.ThrowsAny<Exception>(() => AuthorLexicalEntryIntentParser.Parse(document.RootElement));
    }

    [Fact]
    public void IntentParser_RefusesDeferredFeaturesAndReadsAValidRestriction()
    {
        var id = CanonicalId.Mint().Value;
        using var deferred = JsonDocument.Parse(BasePrefixJson(id,
            "\"kind\":\"inflectional\",\"category\":\"" + id + "\",\"inflectionFeatures\":[]"));
        Assert.ThrowsAny<Exception>(() => AuthorLexicalEntryIntentParser.Parse(deferred.RootElement));
        using var valid = JsonDocument.Parse($$$"""
            {"form":"m","formWs":"sw","morphType":"{{{id}}}","gloss":"CL1","analysisWs":"en",
             "inflectionClasses":["{{{id}}}"],"environments":["{{{id}}}"],
             "msa":{"kind":"inflectional","category":"{{{id}}}"}}
            """);
        var intent = AuthorLexicalEntryIntentParser.Parse(valid.RootElement);
        Assert.Equal([id], intent.InflectionClasses!.Select(item => item.Value));
        Assert.Equal([id], intent.Environments!.Select(item => item.Value));
    }

    [Fact]
    public void FailureAfterTheLastOperationRemovesTheWholeRestrictedEntry()
    {
        // Use a fresh cache so the injected failure rollback never poisons the shared fixture.
        using var cache = pristine.NewScratch();
        var class12 = AddClassDirect(cache, Category, "1/2");
        var proposal = Proposal(AuthorLexicalEntryComposer.Build(cache, Prefix(cache, new LexicalEntryMsa(
            LexicalEntryMsaKind.Inflectional, Category), [class12])));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var digest = BaselineSemanticDigest.Compute(cache);

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor,
            "restriction-tests", string.Empty, SIL.Motif.Contract.Requests.ApplyModes.Person, afterOperation: (index, _) =>
            {
                if (index == proposal.Operations.Count) throw new InvalidOperationException("injected after every write");
            }));

        Assert.Equal(digest, BaselineSemanticDigest.Compute(cache));
        Assert.All(proposal.Operations.Where(operation => operation.EntityId is not null),
            operation => Assert.False(Exists(cache, operation.EntityId!.Value)));
    }

    [Fact]
    public void ADerivationalAffixIsNotRestrictedByFormClassesBecauseTheParserIgnoresThem()
    {
        var cache = shared.AcquireClean();
        var class12 = AddClassDirect(cache, Category, "1/2");

        var failure = Assert.Throws<InvalidOperationException>(() => AuthorLexicalEntryComposer.Build(cache,
            Prefix(cache, new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, Category, Category), [class12])));

        Assert.Contains("compose-edit-derivational-affix-restriction", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("classes")]
    [InlineData("environments")]
    [InlineData("slots")]
    public void RestrictionsRefuseDuplicateDecodedIdentitiesEvenWhenSpelledDifferently(string field)
    {
        var cache = shared.AcquireClean();
        var classId = AddClassDirect(cache, Category, "class");
        var environment = AddEnvironment(cache, "environment");
        var slot = Created(ApplyDirect(cache, AuthorAffixSlotComposer.Build(cache,
            new(Category, "slot", Anal(cache), false))), PartOfSpeechAffixSlotsOperationKinds.Create);
        var msa = new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, Category);
        var intent = field switch
        {
            "classes" => Prefix(cache, msa, [classId, Alias(classId)]),
            "environments" => Prefix(cache, msa, environments: [environment, Alias(environment)]),
            _ => Prefix(cache, msa with { Slots = [slot, Alias(slot)] }),
        };
        Assert.Throws<InvalidOperationException>(() => AuthorLexicalEntryComposer.Build(cache, intent));
    }

    private static CanonicalId Alias(CanonicalId id)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var suffix = id.Suffix;
        var alternative = suffix[..^1] + alphabet[alphabet.IndexOf(suffix[^1]) + 1];
        var alias = CanonicalId.Parse("authored:" + alternative);
        Assert.Equal(id.ToGuid(), alias.ToGuid());
        return alias;
    }

    private static string BasePrefixJson(string id, string msa) => "{\"form\":\"m\",\"formWs\":\"sw\",\"morphType\":\"" + id +
        "\",\"gloss\":\"CL1\",\"analysisWs\":\"en\",\"msa\":{" + msa + "}}";
}
