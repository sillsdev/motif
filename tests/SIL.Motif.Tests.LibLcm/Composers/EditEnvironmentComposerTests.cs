using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class EditEnvironmentComposerTests(
    PristineProjectFixture pristine,
    EditEnvironmentComposerTests.SharedEditEnvironmentCache shared)
    : IClassFixture<EditEnvironmentComposerTests.SharedEditEnvironmentCache>
{
    /// <summary>One initialized project cache with canonical boundary markers seeded once and reset per test.</summary>
    public sealed class SharedEditEnvironmentCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly Guid _seedEntryId;
        private readonly HashSet<Guid> _initialSeedAlternates;
        private readonly HashSet<Guid> _initialSeedStemEnvs;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialResources;

        public SharedEditEnvironmentCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                // Seed canonical PhonemeSetsOS[0] boundary markers once so Reset() is order-independent.
                SoundSystemComposerTests.ExecuteHandlers(_cache,
                    AuthorPhonemeComposer.Build(_cache, new("seed", ["seed"])));
                NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
                {
                    foreach (var phoneme in _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.ToArray())
                        phoneme.Delete();
                });

                _seedEntryId = pristine.Seed.FirstEntryId;
                var seedEntry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seedEntryId);
                _initialSeedAlternates = seedEntry.AlternateFormsOS.Select(item => item.Guid).ToHashSet();
                _initialSeedStemEnvs = (seedEntry.LexemeFormOA as IMoStemAllomorph)?.PhoneEnvRC
                    .Select(item => item.Guid).ToHashSet() ?? [];

                var data = _cache.LangProject.PhonologicalDataOA;
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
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

        private void Reset()
        {
            var seedEntry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seedEntryId);
            var seedStem = seedEntry.LexemeFormOA as IMoStemAllomorph;
            var extraAlternates = seedEntry.AlternateFormsOS
                .Where(item => !_initialSeedAlternates.Contains(item.Guid)).ToArray();
            var extraStemEnvs = seedStem?.PhoneEnvRC
                .Where(item => !_initialSeedStemEnvs.Contains(item.Guid)).ToArray() ?? [];

            var data = _cache.LangProject.PhonologicalDataOA;
            var rules = data.PhonRulesOS.Where(item => !_initialRules.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS.Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS.Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var extraPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var extraMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC
                    .Where(marker => _initialPhonemeSets.Contains(set.Guid)
                        ? !_initialBoundaryMarkers.Contains(marker.Guid)
                        : marker.Guid != LangProjectTags.kguidPhRuleWordBdry &&
                          marker.Guid != LangProjectTags.kguidPhRuleMorphBdry))
                .ToArray();
            var extraSets = data.PhonemeSetsOS
                .Where(item => !_initialPhonemeSets.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (extraAlternates.Length == 0 && extraStemEnvs.Length == 0 &&
                rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && extraPhonemes.Length == 0 &&
                extraMarkers.Length == 0 && extraSets.Length == 0 && resources.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                if (seedStem is { IsValidObject: true })
                {
                    foreach (var env in extraStemEnvs)
                        if (env.IsValidObject) seedStem.PhoneEnvRC.Remove(env);
                }
                foreach (var alt in extraAlternates)
                    if (alt.IsValidObject) alt.Delete();
                foreach (var item in rules)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in environments)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in contexts)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in naturalClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraPhonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraMarkers)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in extraSets)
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

    private static CanonicalId ComposeDirect(LcmCache cache, Func<IReadOnlyList<OperationEnvelope>> build)
    {
        var operations = build();
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        var created = operations.First(o => o.EntityId is not null && o.Kind is not
            (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or PhTerminalUnitCodesOperationKinds.Create));
        return created.EntityId!.Value;
    }

    private static CanonicalId Phoneme(LcmCache cache, string name, params string[] representations) =>
        ComposeDirect(cache, () => AuthorPhonemeComposer.Build(cache, new(name, representations)));

    private static CanonicalId Class(LcmCache cache, string name, string abbreviation, params CanonicalId[] members) =>
        ComposeDirect(cache, () => AuthorNaturalClassComposer.Build(cache, new(name, abbreviation, members, null)));

    private static IPhEnvironment Environment(LcmCache cache, CanonicalId id) =>
        (IPhEnvironment)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(id.ToGuid());

    private static CanonicalId Author(LcmCache cache, string name, EnvironmentContext[] left, EnvironmentContext[] right)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, AuthorEnvironmentComposer.Build(cache, new(name, left, right)));
        return CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Single(e => e.Name.BestAnalysisAlternative.Text == name).Guid);
    }

    private static string Text(LcmCache cache, CanonicalId id) => Environment(cache, id).StringRepresentation.Text;

    private static string Refusal(Action act) => Assert.Throws<InvalidOperationException>(act).Message;

    [Fact]
    public void ReplacesThePhonemeContextWithANaturalClassAndTheAllomorphKeepsItsLink()
    {
        var cache = shared.AcquireClean();
        var sign = Phoneme(cache, "-ā", "ா");
        var a = Phoneme(cache, "a", "a");
        var vowels = Class(cache, "Vowels", "V", a, sign);
        var environment = Author(cache, "after sign", [new(Phoneme: sign)], [new(Boundary: "word")]);
        var stem = (IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(pristine.Seed.FirstEntryId).LexemeFormOA!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => stem.PhoneEnvRC.Add(Environment(cache, environment)));
        var before = cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Count;

        var operations = EditEnvironmentComposer.Build(cache,
            new(environment, "/ ா _ #", [new(NaturalClass: vowels)], null));
        SoundSystemComposerTests.Execute(cache, operations);

        Assert.Single(operations);
        Assert.Equal("/ [V] _ #", Text(cache, environment));
        Assert.Equal(before, cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Count);
        Assert.Equal([environment.ToGuid()], stem.PhoneEnvRC.Select(item => item.Guid));
        Assert.Equal("after sign", Environment(cache, environment).Name.BestAnalysisAlternative.Text);
    }

    [Fact]
    public void EditsAnEnvironmentManyAllomorphsHoldInPlaceAndTheListingShowsBeforeAndAfterForEachUser()
    {
        var cache = shared.AcquireClean();
        var a = Phoneme(cache, "a", "a");
        var i = Phoneme(cache, "i", "i");
        var environment = Author(cache, "after a", [new(Phoneme: a)], [new(Boundary: "word")]);
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var stem = (IMoStemAllomorph)entry.LexemeFormOA!;
        IMoStemAllomorph alternate = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            alternate = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(alternate);
            alternate.MorphTypeRA = stem.MorphTypeRA;
            stem.PhoneEnvRC.Add(Environment(cache, environment));
            alternate.PhoneEnvRC.Add(Environment(cache, environment));
        });
        var intent = new EditEnvironmentIntent(environment, "/ a _ #", [new(Phoneme: i)], null);
        var count = cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Count;

        var users = EditEnvironmentComposer.ReadAffectedUsers(cache, intent);
        SoundSystemComposerTests.ExecuteHandlers(cache, EditEnvironmentComposer.Build(cache, intent));

        Assert.Equal(2, users.Count);
        Assert.All(users, user => Assert.Contains("becomes '/ i _ #'", user.Name));
        Assert.All(users, user => Assert.Contains("environment '/ a _ #'", user.Name));
        Assert.Equal("/ i _ #", Text(cache, environment));
        Assert.Equal(count, cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Count);
        Assert.Equal([environment.ToGuid()], stem.PhoneEnvRC.Select(item => item.Guid));
        Assert.Equal([environment.ToGuid()], alternate.PhoneEnvRC.Select(item => item.Guid));
    }

    [Fact]
    public void ReplacesTheRightSideAndKeepsTheLeftSideAsStored()
    {
        var cache = shared.AcquireClean();
        var t = Phoneme(cache, "t", "t");
        var a = Phoneme(cache, "a", "a");
        var i = Phoneme(cache, "i", "i");
        var environment = Author(cache, "t_a", [new(Phoneme: t)], [new(Phoneme: a)]);

        SoundSystemComposerTests.ExecuteHandlers(cache,
            EditEnvironmentComposer.Build(cache, new(environment, "/ t _ a", null, [new(Phoneme: i)])));

        Assert.Equal("/ t _ i", Text(cache, environment));
    }

    [Fact]
    public void ReplacesTheWholeRepresentationEvenWhenTheOldStringDoesNotParse()
    {
        var cache = shared.AcquireClean();
        var a = Phoneme(cache, "a", "a");
        var environment = Author(cache, "odd", [new(Phoneme: a)], []);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Environment(cache, environment).StringRepresentation = TsStringUtils.MakeString("/ zz(q)_", cache.DefaultVernWs));

        SoundSystemComposerTests.ExecuteHandlers(cache, EditEnvironmentComposer.Build(cache,
            new(environment, "/ zz(q)_", [new(Boundary: "word")], [new(Phoneme: a)])));

        Assert.Equal("/ # _ a", Text(cache, environment));
    }

    [Fact]
    public void ReportsTheAllomorphsThatHoldTheEnvironment()
    {
        var cache = shared.AcquireClean();
        var a = Phoneme(cache, "a", "a");
        var environment = Author(cache, "after a", [new(Phoneme: a)], []);
        var stem = (IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(pristine.Seed.FirstEntryId).LexemeFormOA!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => stem.PhoneEnvRC.Add(Environment(cache, environment)));

        var users = EditEnvironmentComposer.ReadAffectedUsers(cache, new(environment, "/ a _", [], null));

        Assert.Contains(users, user => user.Id == CanonicalId.FromGuid(stem.Guid).Value);
    }

    [Fact]
    public void RefusesWithStableNames()
    {
        var cache = shared.AcquireClean();
        var t = Phoneme(cache, "t", "t");
        var a = Phoneme(cache, "a", "a");
        var missing = CanonicalId.Mint();
        var environment = Author(cache, "t_a", [new(Phoneme: t)], [new(Phoneme: a)]);
        var lone = Author(cache, "lone", [new(Phoneme: t)], []);

        Assert.StartsWith(EditEnvironmentComposer.Empty,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "/ t _ a", null, null))));
        Assert.StartsWith(EditEnvironmentComposer.NotFound,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(missing, "x", [], null))));
        Assert.StartsWith(EditEnvironmentComposer.NotFound,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(t, "x", [], null))));
        Assert.StartsWith(EditEnvironmentComposer.Stale,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "/ q _ q", [new(Phoneme: a)], null))));
        Assert.StartsWith(EditEnvironmentComposer.Invalid,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "/ t _ a", [new(Phoneme: missing)], null))));
        Assert.StartsWith(EditEnvironmentComposer.Invalid,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "/ t _ a", [new(NaturalClass: missing)], null))));
        Assert.StartsWith(EditEnvironmentComposer.Invalid,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "/ t _ a", [new(Boundary: "morpheme")], null))));
        Assert.StartsWith(EditEnvironmentComposer.Invalid,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(lone, "/ t _", [], []))));
        Assert.StartsWith(EditEnvironmentComposer.Stale,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "t_a", [new(Phoneme: a)], null))));
        Assert.StartsWith(EditEnvironmentComposer.Unchanged,
            Refusal(() => EditEnvironmentComposer.Build(cache, new(environment, "/ t _ a", [new(Phoneme: t)], null))));
    }

    [Fact]
    public void RefusesToKeepASideThatDoesNotReadBackAndNamesWhatToDo()
    {
        var cache = shared.AcquireClean();
        var a = Phoneme(cache, "a", "a");
        var environment = Author(cache, "odd", [new(Phoneme: a)], []);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Environment(cache, environment).StringRepresentation = TsStringUtils.MakeString("/ a _ (q)", cache.DefaultVernWs));

        var message = Refusal(() => EditEnvironmentComposer.Build(cache,
            new(environment, "/ a _ (q)", [new(Boundary: "word")], null)));

        Assert.StartsWith(EditEnvironmentComposer.Unparseable, message);
        Assert.Contains("give both", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectedTextIgnoresUnicodeNormalizationFormButNotTheName()
    {
        var cache = shared.AcquireClean();
        var e = Phoneme(cache, "e", "e\u0301");
        var a = Phoneme(cache, "a", "a");
        var environment = Author(cache, "after e", [new(Phoneme: e)], []);

        var operations = EditEnvironmentComposer.Build(cache, new(environment, "/ \u00E9 _", null, [new(Phoneme: a)]));

        Assert.Single(operations);
        Assert.Contains("environment-edit-stale", Refusal(() =>
            EditEnvironmentComposer.Build(cache, new(environment, "after e", null, [new(Phoneme: a)]))));
    }

    [Fact]
    public void ParsesTheClosedIntentAndRejectsUnknownFields()
    {
        var id = CanonicalId.Mint().Value;
        var ok = EditEnvironmentIntentParser.Parse(System.Text.Json.JsonDocument.Parse(
            $$"""{"environment":"{{id}}","expectedText":"x","left":[{"boundary":"word"}]}""").RootElement);
        Assert.NotNull(ok.Left);
        Assert.Null(ok.Right);
        Assert.Throws<ContractParseException>(() => EditEnvironmentIntentParser.Parse(System.Text.Json.JsonDocument.Parse(
            $$"""{"environment":"{{id}}","expectedText":"x","name":"y"}""").RootElement));
    }
}
