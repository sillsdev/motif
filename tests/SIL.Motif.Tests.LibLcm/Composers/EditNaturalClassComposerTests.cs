using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class EditNaturalClassComposerTests(
    PristineProjectFixture pristine,
    EditNaturalClassComposerTests.SharedEditNaturalClassCache shared)
    : IClassFixture<EditNaturalClassComposerTests.SharedEditNaturalClassCache>
{
    /// <summary>One initialized project cache with canonical boundary markers seeded once and reset per test.</summary>
    public sealed class SharedEditNaturalClassCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly Dictionary<Guid, string> _initialNaturalClassNames;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialPhFeatures;
        private readonly HashSet<Guid> _initialResources;

        public SharedEditNaturalClassCache(PristineProjectFixture pristine)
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

                var data = _cache.LangProject.PhonologicalDataOA;
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialNaturalClassNames = data.NaturalClassesOS
                    .ToDictionary(item => item.Guid, item => item.Name.get_String(_cache.DefaultAnalWs).Text ?? string.Empty);
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
                _initialPhFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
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

        private void Reset()
        {
            var data = _cache.LangProject.PhonologicalDataOA;
            var rules = data.PhonRulesOS.Where(item => !_initialRules.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS.Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS
                .Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var markers = data.PhonemeSetsOS
                .SelectMany(set => set.BoundaryMarkersOC
                    .Where(marker => _initialPhonemeSets.Contains(set.Guid)
                        ? !_initialBoundaryMarkers.Contains(marker.Guid)
                        : marker.Guid != LangProjectTags.kguidPhRuleWordBdry &&
                          marker.Guid != LangProjectTags.kguidPhRuleMorphBdry))
                .ToArray();
            var phonemeSets = data.PhonemeSetsOS
                .Where(item => !_initialPhonemeSets.Contains(item.Guid)).ToArray();
            var phFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                .Where(item => !_initialPhFeatures.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();
            var renamedClasses = data.NaturalClassesOS
                .Where(item => _initialNaturalClassNames.TryGetValue(item.Guid, out var name) &&
                               (item.Name.get_String(_cache.DefaultAnalWs).Text ?? string.Empty) != name)
                .ToArray();

            if (rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && phonemes.Length == 0 && markers.Length == 0 &&
                phonemeSets.Length == 0 && phFeatures.Length == 0 && resources.Length == 0 &&
                renamedClasses.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in rules)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in environments)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in contexts)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in naturalClasses)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in markers)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phonemeSets)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phFeatures)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in resources)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in renamedClasses)
                    if (item.IsValidObject)
                        item.Name.set_String(_cache.DefaultAnalWs, _initialNaturalClassNames[item.Guid]);
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    [Fact]
    public void ReferenceNamesUseCanonicalDecompositionAndOrdinalCaseWithoutGuessing()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var naturalClass = CreateSegmentClass(cache, authored, "vówels", "V", [a]);
        Assert.Equal(naturalClass, EditNaturalClassComposer.ResolveNaturalClassReference(cache, "VO\u0301WELS"));
        Assert.Equal(naturalClass, EditNaturalClassComposer.ResolveNaturalClassReference(cache, "v"));
        var prefixed = CanonicalId.Parse("natural-class/" + naturalClass.Value);
        Assert.Equal(prefixed, EditNaturalClassComposer.ResolveNaturalClassReference(cache, prefixed.Value));
        foreach (var missing in new[] { "vów", " vówels ", "missing" })
        {
            var refused = Assert.Throws<InvalidOperationException>(() =>
                EditNaturalClassComposer.ResolveNaturalClassReference(cache, missing));
            Assert.Contains("was not found", refused.Message);
            Assert.Contains(naturalClass.Value, refused.Message);
        }
        var duplicate = CreateSegmentClass(cache, authored, "VÓWELS", "V2", [a]);
        var ambiguous = Assert.Throws<InvalidOperationException>(() =>
            EditNaturalClassComposer.ResolveNaturalClassReference(cache, "vo\u0301wels"));
        Assert.Contains("ambiguous", ambiguous.Message);
        Assert.Contains(naturalClass.Value, ambiguous.Message);
        Assert.Contains(duplicate.Value, ambiguous.Message);
        Assert.Contains("vo\u0301wels", ambiguous.Message.Normalize(System.Text.NormalizationForm.FormD),
            StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(JsonSerializer.SerializeToElement(
            new { target = "vówels", expectedMembers = new[] { a.Value }, members = new[] { a.Value } })));
    }

    [Fact]
    public void MissingReferenceBoundsFallbackButNotSuggestionsOrAmbiguousMatches()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var phoneme = CreatePhoneme(cache, authored, "a");
        var classes = Enumerable.Range(0, 13)
            .Select(index => CreateSegmentClass(cache, authored, $"class {index}", $"C{index}", [phoneme]))
            .ToArray();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            EditNaturalClassComposer.ResolveNaturalClassReference(cache, "absent"));

        Assert.Equal(12, classes.Count(id => refusal.Message.Contains(id.Value, StringComparison.Ordinal)));
        Assert.Contains("Total: 13", refusal.Message);
        Assert.Contains("motif_query(from=objects, where=class is natural_class)", refusal.Message);
        var suggestions = Assert.Throws<InvalidOperationException>(() =>
            EditNaturalClassComposer.ResolveNaturalClassReference(cache, "class"));
        Assert.All(classes, id => Assert.Contains(id.Value, suggestions.Message));
        Assert.DoesNotContain("Total:", suggestions.Message);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var naturalClass in cache.LangProject.PhonologicalDataOA.NaturalClassesOS)
                naturalClass.Name.set_String(cache.DefaultAnalWs, "shared name");
        });
        var ambiguous = Assert.Throws<InvalidOperationException>(() =>
            EditNaturalClassComposer.ResolveNaturalClassReference(cache, "shared name"));
        Assert.Contains("ambiguous", ambiguous.Message);
        Assert.All(classes, id => Assert.Contains(id.Value, ambiguous.Message));
        Assert.DoesNotContain("Total:", ambiguous.Message);
    }

    [Fact]
    public void EditsOnlyTheRequestedSegmentIdentities()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var b = CreatePhoneme(cache, authored, "b");
        var p = CreatePhoneme(cache, authored, "p");
        var naturalClass = CreateSegmentClass(cache, authored, "labials", "LAB", [a, b]);

        var operations = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [b, a], [p, a]));

        Assert.Equal(2, operations.Count);
        Assert.Equal(PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments,
            Assert.Single(operations, operation => operation.Kind == PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments).Kind);
        Assert.Equal(PhNCSegmentsSegmentsOperationKinds.AddRefSegments,
            Assert.Single(operations, operation => operation.Kind == PhNCSegmentsSegmentsOperationKinds.AddRefSegments).Kind);
        Assert.All(operations, operation => Assert.Equal(naturalClass, operation.Target));
        SoundSystemComposerTests.Execute(cache, operations);
        var segments = Assert.IsAssignableFrom<IPhNCSegments>(
            cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(naturalClass.ToGuid()));
        Assert.Equal(new[] { a.Value, p.Value }.Order(StringComparer.Ordinal),
            segments.SegmentsRC.Select(segment => CanonicalId.FromGuid(segment.Guid).Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ComparesMembersByGuidWhateverPrefixSpellsThem()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var b = CreatePhoneme(cache, authored, "b");
        var naturalClass = CreateSegmentClass(cache, authored, "labials", "LAB", [a, b]);
        var prefixedA = CanonicalId.FromGuid(a.ToGuid(), "seg-");
        var prefixedB = CanonicalId.FromGuid(b.ToGuid(), "seg-");

        var unchanged = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [prefixedB, prefixedA], [prefixedA, prefixedB]));
        var swapped = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [prefixedA, prefixedB], [prefixedA]));

        Assert.Empty(unchanged);
        var removal = Assert.Single(swapped);
        Assert.Equal(PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments, removal.Kind);
        Assert.Equal(b.ToGuid(), JsonSerializer.Deserialize<JsonElement>(removal.After!.Value.GetRawText())
            .GetProperty("member").GetString() is { } member ? CanonicalId.Parse(member).ToGuid() : Guid.Empty);
    }

    [Fact]
    public void RequiresNonemptyDistinctExpectedAndRequestedMembersAndRejectsStaleState()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var b = CreatePhoneme(cache, authored, "b");
        var naturalClass = CreateSegmentClass(cache, authored, "vowels", "V", [a, b]);

        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [], [a])));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [a, b], [])));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [a, a], [a])));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [a, b], [a, a])));
        var stale = Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [a], [a])));
        Assert.Contains("expected member list", stale.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefusesForeignPhonemesAndInPlaceFeatureClassConversion()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var segmentClass = CreateSegmentClass(cache, authored, "vowels", "V", [a]);
        IPhPhoneme foreign = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            foreign = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(foreign);
            foreign.Name.set_String(cache.DefaultVernWs, "x");
            var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
            foreign.CodesOS.Add(code);
            code.Representation.set_String(cache.DefaultVernWs, "x");
        });
        var pair = AddFeature(cache);
        var featureClassOperations = AuthorNaturalClassComposer.Build(cache,
            new AuthorNaturalClassIntent("voiced", "VOI", Features: [pair]));
        SoundSystemComposerTests.ExecuteHandlers(cache, featureClassOperations);
        var featureClass = featureClassOperations.Single(operation =>
            operation.Kind == PhPhonDataNaturalClassesOperationKinds.Create).EntityId!.Value;

        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(segmentClass, [a], [CanonicalId.FromGuid(foreign.Guid)])));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(featureClass, [a], [a])));
    }

    [Fact]
    public void ReportsEveryEnvironmentAndRuleThatUsesTheClass()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var b = CreatePhoneme(cache, authored, "b");
        var naturalClass = CreateSegmentClass(cache, authored, "labials", "LAB", [a, b]);
        var environment = ComposeDirect(cache, authored,
            () => AuthorEnvironmentComposer.Build(cache, new("after labial", [new(NaturalClass: naturalClass)], [])));
        SoundSystemComposerTests.ExecuteHandlers(cache, AuthorPhonologicalRuleComposer.Build(cache,
            new AuthorPhonologicalRuleIntent("labial context", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: a)], [new(Phoneme: b)], [new(NaturalClass: naturalClass)],
                [new(NaturalClass: naturalClass)])));

        var users = EditNaturalClassComposer.ReadAffectedUsers(cache,
            new EditNaturalClassIntent(naturalClass, [a, b], [a]));

        Assert.Equal(2, users.Count);
        Assert.Contains(users, user => user.Kind == "environment" && user.Id == environment.Value);
        Assert.Contains(users, user => user.Kind == "phonological-rule" && user.Name == "labial context");
    }

    [Fact]
    public void RelinksOnlyDeclaredUsersAndDependsOnReplacementCreation()
    {
        // Use a fresh cache because this test saves and disposes it before dry-running on a copy.
        using var cache = pristine.NewScratch();
        var operations = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, operations, "a");
        var b = CreatePhoneme(cache, operations, "b");
        var source = CreateSegmentClass(cache, operations, "source", "SRC", [a, b]);
        var selectedEnvironment = ComposeDirect(cache, operations,
            () => AuthorEnvironmentComposer.Build(cache, new("selected user", [new(NaturalClass: source)], [])));
        _ = ComposeDirect(cache, operations,
            () => AuthorEnvironmentComposer.Build(cache, new("retained user", [new(NaturalClass: source)], [])));
        var ruleOperations = AuthorPhonologicalRuleComposer.Build(cache,
            new AuthorPhonologicalRuleIntent("source context", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: a)], [new(Phoneme: b)], [new(NaturalClass: source)], [new(Phoneme: b)]));
        SoundSystemComposerTests.ExecuteHandlers(cache, ruleOperations);
        operations.AddRange(ruleOperations);
        var ruleContext = Assert.Single(ruleOperations, operation =>
            operation.Kind == PhSimpleContextNCFeatureStructureOperationKinds.SetFeatureStructure &&
            operation.After!.Value.GetProperty("ref").GetString() == source.Value).Target!.Value;
        var baselinePath = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        operations.Clear();
        var replacement = CreateSegmentClass(cache, operations, "replacement", "RPL", [a]);
        var replacementCreation = operations.Single(operation =>
            operation.Kind == PhPhonDataNaturalClassesOperationKinds.Create && operation.EntityId == replacement);
        var intent = new RelinkNaturalClassIntent(source, replacement, replacementCreation.OperationId,
            [new(selectedEnvironment, [new(NaturalClass: source)], [])], [ruleContext]);

        var users = EditNaturalClassComposer.ReadAffectedUsers(cache, source);
        Assert.Equal(3, users.Count);
        var relinks = RelinkNaturalClassComposer.Build(cache, intent);
        Assert.Equal(2, relinks.Count);
        Assert.All(relinks, operation => Assert.Contains(operation.DependsOn,
            dependency => dependency.OperationId == replacementCreation.OperationId));
        RelinkNaturalClassComposer.RequireEarlierCreation(operations, intent, relinks);
        Assert.Contains(relinks, operation => operation.Target == selectedEnvironment &&
            operation.Kind == PhEnvironmentStringRepresentationOperationKinds.Set);
        Assert.Contains(relinks, operation => operation.Target == ruleContext &&
            operation.Kind == PhSimpleContextNCFeatureStructureOperationKinds.SetFeatureStructure);

        operations.AddRange(relinks);
        cache.Dispose();
        using var dryScratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(baselinePath),
            "natural-class relink copy");
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, operations.ToArray());
        var dryRun = ProposalDryRunner.Run(dryScratch, proposal);

        Assert.NotEmpty(dryRun.ExpectedEffects);
    }

    [Fact]
    public void ParserRequiresCanonicalDistinctMemberListsAndRejectsUnknownProperties()
    {
        var a = CanonicalId.Mint().Value;
        var b = CanonicalId.Mint().Value;
        using var valid = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = CanonicalId.Mint().Value,
            expectedMembers = new[] { b, a },
            members = new[] { a, b },
        }));
        using var duplicate = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = CanonicalId.Mint().Value,
            expectedMembers = new[] { a, a },
            members = new[] { b },
        }));
        using var unknown = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = CanonicalId.Mint().Value,
            expectedMembers = new[] { a },
            members = new[] { b },
            convertSubtype = true,
        }));

        Assert.Equal(new[] { a, b }.Order(StringComparer.Ordinal), EditNaturalClassIntentParser.Parse(valid.RootElement)
            .ExpectedMembers!.Select(member => member.Value).Order(StringComparer.Ordinal));
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(duplicate.RootElement));
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(unknown.RootElement));
    }

    [Fact]
    public void AnUntouchedMemberWithoutACodeDoesNotBlockAnEditButIsWarnedAbout()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var ny = CreatePhoneme(cache, authored, "ny");
        var gh = CreatePhoneme(cache, authored, "gh");
        var naturalClass = CreateSegmentClass(cache, authored, "consonants", "C", [a, ny]);
        RemoveCodes(cache, ny);

        var intent = new EditNaturalClassIntent(naturalClass, [a, ny], [a, ny, gh]);
        var operations = EditNaturalClassComposer.Build(cache, intent);
        var added = Assert.Single(operations);
        Assert.Equal(PhNCSegmentsSegmentsOperationKinds.AddRefSegments, added.Kind);
        var warning = Assert.Single(EditNaturalClassComposer.ReadCodelessMemberWarnings(cache, intent));
        Assert.Equal(EditNaturalClassComposer.CodelessMemberKind, warning.Kind);
        Assert.Equal(ny.Value, warning.Id);
        Assert.Contains($"Phoneme '{ny.Value}'", warning.Name);
        Assert.Contains("consonants (C)", warning.Name);
        Assert.Contains("compose-edit-phoneme", warning.Name);
    }

    [Fact]
    public void AddingAPhonemeWithoutACodeIsRefusedNamingItAndTheFix()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var ny = CreatePhoneme(cache, authored, "ny");
        var naturalClass = CreateSegmentClass(cache, authored, "consonants", "C", [a]);
        RemoveCodes(cache, ny);

        var refusal = Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, [a], [a, ny])));
        Assert.Contains($"Phoneme '{ny.Value}'", refusal.Message);
        Assert.Contains(ny.Value, refusal.Message);
        Assert.Contains("Next: give it a code with compose-edit-phoneme", refusal.Message);
        Assert.Contains("\"representation\"", refusal.Message);
    }

    [Fact]
    public void RenameNaturalClassChangesNameOnlyAndRefusesDuplicateOrStaleNames()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var naturalClass = CreateSegmentClass(cache, authored, "Vowels", "V", [a]);
        _ = CreateSegmentClass(cache, authored, "Consonants", "C", [a]);
        var wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);

        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, Rename: new(wsTag, ExpectedName: "Wrong", Name: "HighVowels"))));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, Rename: new(wsTag, ExpectedName: "Vowels", Name: "Consonants"))));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, Rename: new(wsTag, ExpectedName: "Vowels", Name: "   "))));

        var ops = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(naturalClass, Rename: new(wsTag, ExpectedName: "Vowels", Name: "HighVowels")));
        var op = Assert.Single(ops);
        Assert.Equal(PhNaturalClassNameOperationKinds.SetName, op.Kind);
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);

        var stored = (IPhNCSegments)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(naturalClass.ToGuid());
        Assert.Equal("HighVowels", stored.Name.get_String(cache.DefaultAnalWs).Text);
        Assert.Equal("V", stored.Abbreviation.get_String(cache.DefaultAnalWs).Text);
        Assert.Empty(EditNaturalClassComposer.ReadCodelessMemberWarnings(cache,
            new EditNaturalClassIntent(naturalClass, Rename: new(wsTag, ExpectedName: "HighVowels", Name: "LowVowels"))));
    }

    [Fact]
    public void ChangingNaturalClassAbbreviationRewritesEnvironmentsAndRefusesDuplicatesOrAmbiguity()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var b = CreatePhoneme(cache, authored, "b");
        var vowels = CreateSegmentClass(cache, authored, "Vowels", "V", [a]);
        _ = CreateSegmentClass(cache, authored, "Consonants", "C", [b]);
        var envSimple = ComposeDirect(cache, authored, () => AuthorEnvironmentComposer.Build(cache,
            new("after-V", [new(NaturalClass: vowels)], [new(Boundary: "word")])));
        var envOther = ComposeDirect(cache, authored, () => AuthorEnvironmentComposer.Build(cache,
            new("after-C", [new(Phoneme: b)], [new(Boundary: "word")])));
        var wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);

        // Optional item environment containing the renamed abbreviation.
        var envOptional = ComposeDirect(cache, authored, () => AuthorEnvironmentComposer.Build(cache,
            new("opt-V", [new(NaturalClass: vowels, Minimum: 0, Maximum: 1)], [new(Phoneme: b)])));

        // Duplicate abbreviation and stale expectedAbbreviation are refused.
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "C"))));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "X", Abbreviation: "Vw"))));
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "bad abbrev"))));

        var intent = new EditNaturalClassIntent(vowels,
            Rename: new(wsTag, ExpectedName: "Vowels", Name: "Vocoids", ExpectedAbbreviation: "V", Abbreviation: "Vw"));
        var related = EditNaturalClassComposer.ReadRewrittenEnvironments(cache, intent);
        Assert.Equal(2, related.Count);
        Assert.All(related, item => Assert.Equal(NaturalClassRenameAuthoring.RewrittenEnvironmentKind, item.Kind));
        Assert.Contains(related, item => item.Id == envSimple.Value && item.Name.Contains("[Vw]", StringComparison.Ordinal));
        Assert.Contains(related, item => item.Id == envOptional.Value && item.Name.Contains("([Vw])", StringComparison.Ordinal));

        var ops = EditNaturalClassComposer.Build(cache, intent);
        Assert.Equal(4, ops.Count);
        Assert.Equal(PhNaturalClassNameOperationKinds.SetName, ops[0].Kind);
        var abbrevOp = ops[1];
        Assert.Equal(PhNaturalClassAbbreviationOperationKinds.SetAbbreviation, abbrevOp.Kind);
        Assert.All(ops.Skip(2), envOp =>
        {
            Assert.Equal(PhEnvironmentStringRepresentationOperationKinds.Set, envOp.Kind);
            Assert.Contains(envOp.DependsOn, dep => dep.OperationId == abbrevOp.OperationId);
        });

        SoundSystemComposerTests.ExecuteHandlers(cache, ops);

        var repo = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var storedClass = (IPhNCSegments)repo.GetObject(vowels.ToGuid());
        Assert.Equal("Vocoids", storedClass.Name.get_String(cache.DefaultAnalWs).Text);
        Assert.Equal("Vw", storedClass.Abbreviation.get_String(cache.DefaultAnalWs).Text);
        Assert.Equal("/ [Vw] _ #", ((IPhEnvironment)repo.GetObject(envSimple.ToGuid())).StringRepresentation.Text);
        Assert.Equal("/ ([Vw]) _ b", ((IPhEnvironment)repo.GetObject(envOptional.ToGuid())).StringRepresentation.Text);
        Assert.Equal("/ b _ #", ((IPhEnvironment)repo.GetObject(envOther.ToGuid())).StringRepresentation.Text);
    }

    [Fact]
    public void ChangingAbbreviationAndMembersTogetherSwapsLastMemberCleanly()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var b = CreatePhoneme(cache, authored, "b");
        var vowels = CreateSegmentClass(cache, authored, "Vowels", "V", [a]);
        var env = ComposeDirect(cache, authored, () => AuthorEnvironmentComposer.Build(cache,
            new("after-V", [new(NaturalClass: vowels)], [])));
        var wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);

        var ops = EditNaturalClassComposer.Build(cache, new EditNaturalClassIntent(
            vowels,
            ExpectedMembers: [a],
            Members: [b],
            Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "Vw")));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);

        var repo = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.Equal("/ [Vw] _", ((IPhEnvironment)repo.GetObject(env.ToGuid())).StringRepresentation.Text);
        Assert.Equal([b.ToGuid()], ((IPhNCSegments)repo.GetObject(vowels.ToGuid())).SegmentsRC.Select(s => s.Guid));
    }

    [Fact]
    public void NaturalClassRenameParserAcceptsOptionalSectionsAndRejectsIncompleteOnes()
    {
        using var renameOnly = JsonDocument.Parse(
            """{"target":"00000000-0000-0000-0000-000000000001","writingSystem":"en","expectedName":"","name":"Vowels"}""");
        var parsed = EditNaturalClassIntentParser.Parse(renameOnly.RootElement);
        Assert.Null(parsed.Members);
        Assert.Equal("", parsed.Rename!.ExpectedName);
        Assert.Equal("Vowels", parsed.Rename.Name);

        using var abbrevOnly = JsonDocument.Parse(
            """{"target":"00000000-0000-0000-0000-000000000001","writingSystem":"en","expectedAbbreviation":"V","abbreviation":"Vw"}""");
        var parsedAbbrev = EditNaturalClassIntentParser.Parse(abbrevOnly.RootElement);
        Assert.Equal("V", parsedAbbrev.Rename!.ExpectedAbbreviation);
        Assert.Equal("Vw", parsedAbbrev.Rename.Abbreviation);

        using var empty = JsonDocument.Parse("""{"target":"00000000-0000-0000-0000-000000000001"}""");
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(empty.RootElement));

        using var wsOnly = JsonDocument.Parse("""{"target":"00000000-0000-0000-0000-000000000001","writingSystem":"en"}""");
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(wsOnly.RootElement));

        using var missingWs = JsonDocument.Parse(
            """{"target":"00000000-0000-0000-0000-000000000001","expectedName":"Old","name":"New"}""");
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(missingWs.RootElement));

        using var missingExpected = JsonDocument.Parse(
            """{"target":"00000000-0000-0000-0000-000000000001","writingSystem":"en","name":"New"}""");
        Assert.Throws<ContractParseException>(() => EditNaturalClassIntentParser.Parse(missingExpected.RootElement));
    }

    [Fact]
    public void ChangingAbbreviationRefusesWhenMatchingEnvironmentCannotBeRewritten()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var vowels = CreateSegmentClass(cache, authored, "Vowels", "V", [a]);
        var wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
            env.Name.set_String(cache.DefaultAnalWs, SIL.LCModel.Core.Text.TsStringUtils.MakeString("unparseable", cache.DefaultAnalWs));
            env.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ [V] _ +", cache.DefaultVernWs);
        });

        var error = Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "Vw"))));
        Assert.Contains("cannot rewrite 1 environment", error.Message, StringComparison.Ordinal);
        Assert.Contains("/ [V] _ +", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangingAbbreviationRespectsFallbackWritingSystemPriority()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var wsEn = cache.DefaultAnalWs;
        var wsFr = 0;
        var wsDe = 0;
        var vowels = CanonicalId.Mint();
        var other = CanonicalId.Mint();
        var env = CanonicalId.Mint();
        SIL.LCModel.Core.WritingSystems.CoreWritingSystemDefinition? addedFr = null;
        SIL.LCModel.Core.WritingSystems.CoreWritingSystemDefinition? addedDe = null;
        try
        {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var manager = cache.ServiceLocator.WritingSystemManager;
            manager.GetOrSet("fr", out var frWs);
            manager.GetOrSet("de", out var deWs);
            wsFr = frWs.Handle;
            wsDe = deWs.Handle;
            var cur = cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems;
            if (!cur.Contains(frWs)) { cur.Add(frWs); addedFr = frWs; }
            if (!cur.Contains(deWs)) { cur.Add(deWs); addedDe = deWs; }

            var data = cache.LangProject.PhonologicalDataOA;
            var nc = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(nc);
            nc.Name.set_String(wsEn, SIL.LCModel.Core.Text.TsStringUtils.MakeString("Vowels", wsEn));
            // Default WS (en) is empty; higher-priority fallback fr holds "V" and lower-priority de also holds "V".
            nc.Abbreviation.set_String(wsFr, SIL.LCModel.Core.Text.TsStringUtils.MakeString("V", wsFr));
            nc.Abbreviation.set_String(wsDe, SIL.LCModel.Core.Text.TsStringUtils.MakeString("V", wsDe));
            nc.SegmentsRC.Add((IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(a.ToGuid()));
            vowels = CanonicalId.FromGuid(nc.Guid);

            var clashNc = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(clashNc);
            clashNc.Name.set_String(wsEn, SIL.LCModel.Core.Text.TsStringUtils.MakeString("Other", wsEn));
            clashNc.Abbreviation.set_String(wsEn, SIL.LCModel.Core.Text.TsStringUtils.MakeString("Vw", wsEn));
            clashNc.SegmentsRC.Add((IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(a.ToGuid()));
            other = CanonicalId.FromGuid(clashNc.Guid);

            var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(environment);
            environment.Name.set_String(wsEn, SIL.LCModel.Core.Text.TsStringUtils.MakeString("after-V", wsEn));
            environment.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ [V] _", cache.DefaultVernWs);
            env = CanonicalId.FromGuid(environment.Guid);
        });

        // Case A: editing lower-priority 'de' leaves BestAnalysisAlternative ("V" from 'fr') unchanged.
        var deOps = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new("de", ExpectedAbbreviation: "V", Abbreviation: "Vx")));
        Assert.Single(deOps);
        Assert.Equal(PhNaturalClassAbbreviationOperationKinds.SetAbbreviation, deOps[0].Kind);
        Assert.Empty(EditNaturalClassComposer.ReadRewrittenEnvironments(cache,
            new EditNaturalClassIntent(vowels, Rename: new("de", ExpectedAbbreviation: "V", Abbreviation: "Vx"))));
        SoundSystemComposerTests.ExecuteHandlers(cache, deOps);

        var repo = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.Equal("Vx", ((IPhNCSegments)repo.GetObject(vowels.ToGuid())).Abbreviation.get_String(wsDe).Text);
        Assert.Equal("V", ((IPhNCSegments)repo.GetObject(vowels.ToGuid())).Abbreviation.BestAnalysisAlternative.Text);
        Assert.Equal("/ [V] _", ((IPhEnvironment)repo.GetObject(env.ToGuid())).StringRepresentation.Text);

        // Case B: clear 'fr' so 'de' ("Vx") wins; editing empty 'fr' changes BestAnalysisAlternative.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IPhNCSegments)repo.GetObject(vowels.ToGuid())).Abbreviation.set_String(wsFr, null));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IPhEnvironment)repo.GetObject(env.ToGuid())).StringRepresentation =
                SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ [Vx] _", cache.DefaultVernWs));

        // Clash against 'other' ("Vw") via BestAnalysisAlternative must be caught even though 'fr' was empty.
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new("fr", ExpectedAbbreviation: "", Abbreviation: "Vw"))));

        // Non-clashing write to empty 'fr' rewrites "/ [Vx] _" to "/ [Vz] _" and applies cleanly.
        var frOps = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new("fr", ExpectedAbbreviation: "", Abbreviation: "Vz")));
        Assert.Equal(2, frOps.Count);
        Assert.Equal(PhEnvironmentStringRepresentationOperationKinds.Set, frOps[1].Kind);
        SoundSystemComposerTests.ExecuteHandlers(cache, frOps);
        Assert.Equal("Vz", ((IPhNCSegments)repo.GetObject(vowels.ToGuid())).Abbreviation.BestAnalysisAlternative.Text);
        Assert.Equal("/ [Vz] _", ((IPhEnvironment)repo.GetObject(env.ToGuid())).StringRepresentation.Text);
        }
        finally
        {
            if (addedFr is not null || addedDe is not null)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var cur = cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems;
                    if (addedDe is not null) cur.Remove(addedDe);
                    if (addedFr is not null) cur.Remove(addedFr);
                });
        }
    }

    [Fact]
    public void ChangingAbbreviationRewritesExactTokensHandlesSpacesRepeatsAndNormalization()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var vowels = CreateSegmentClass(cache, authored, "Vowels", "V", [a]);
        _ = CreateSegmentClass(cache, authored, "LongVowels", "VLong", [a]);
        _ = CreateSegmentClass(cache, authored, "HighVowels", "V-high", [a]);
        _ = CreateSegmentClass(cache, authored, "NfdClass", "a\u0301", [a]);
        var wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);

        // NFC clash against existing NFD abbreviation is refused.
        Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "\u00E1"))));

        var envPrefixId = CanonicalId.Mint();
        var envSpacedRepeatId = CanonicalId.Mint();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            var env1 = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(env1);
            env1.Name.set_String(cache.DefaultAnalWs, SIL.LCModel.Core.Text.TsStringUtils.MakeString("prefix", cache.DefaultAnalWs));
            env1.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ [VLong] _ [V-high]", cache.DefaultVernWs);
            envPrefixId = CanonicalId.FromGuid(env1.Guid);

            var env2 = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(env2);
            env2.Name.set_String(cache.DefaultAnalWs, SIL.LCModel.Core.Text.TsStringUtils.MakeString("spaced-repeat", cache.DefaultAnalWs));
            env2.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ [ V ] _ [V]", cache.DefaultVernWs);
            envSpacedRepeatId = CanonicalId.FromGuid(env2.Guid);
        });

        var ops = EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "Vw")));
        Assert.Equal(2, ops.Count);
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);

        var repo = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.Equal("/ [VLong] _ [V-high]", ((IPhEnvironment)repo.GetObject(envPrefixId.ToGuid())).StringRepresentation.Text);
        Assert.Equal("/ [Vw] _ [Vw]", ((IPhEnvironment)repo.GetObject(envSpacedRepeatId.ToGuid())).StringRepresentation.Text);
    }

    [Fact]
    public void ChangingAbbreviationRefusesMultiCodePhonemeRewriteAndDanglingTargetAbbreviation()
    {
        var cache = shared.AcquireClean();
        var authored = new List<OperationEnvelope>();
        var a = CreatePhoneme(cache, authored, "a");
        var p = ComposeDirect(cache, authored, () => AuthorPhonemeComposer.Build(cache, new("p", ["p", "ph"])));
        var vowels = CreateSegmentClass(cache, authored, "Vowels", "V", [a]);
        var wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var altEnvId = CanonicalId.Mint();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
            env.Name.set_String(cache.DefaultAnalWs, SIL.LCModel.Core.Text.TsStringUtils.MakeString("alt-code", cache.DefaultAnalWs));
            env.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ ph [V] _ #", cache.DefaultVernWs);
            altEnvId = CanonicalId.FromGuid(env.Guid);
        });

        var altError = Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "Vw"))));
        Assert.Contains("does not read back the same way", altError.Message, StringComparison.Ordinal);
        _ = p;

        // Replace alt-code env with a dangling [Vw] reference; renaming V -> Vw must refuse.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IPhEnvironment)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(altEnvId.ToGuid()))
                .StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ [Vw] _ #", cache.DefaultVernWs));
        var danglingError = Assert.Throws<InvalidOperationException>(() => EditNaturalClassComposer.Build(cache,
            new EditNaturalClassIntent(vowels, Rename: new(wsTag, ExpectedAbbreviation: "V", Abbreviation: "Vw"))));
        Assert.Contains("[Vw]", danglingError.Message, StringComparison.Ordinal);
    }

    private static void RemoveCodes(LcmCache cache, CanonicalId phoneme) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            ((IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(phoneme.ToGuid())).CodesOS.Clear());

    private static CanonicalId ComposeDirect(LcmCache cache, List<OperationEnvelope> all,
        Func<IReadOnlyList<OperationEnvelope>> build)
    {
        var operations = build();
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        all.AddRange(operations);
        var created = operations.First(o => o.EntityId is not null && o.Kind is not
            (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or PhTerminalUnitCodesOperationKinds.Create));
        return created.EntityId!.Value;
    }

    private static CanonicalId CreatePhoneme(LcmCache cache, List<OperationEnvelope> operations, string value) =>
        ComposeDirect(cache, operations,
            () => AuthorPhonemeComposer.Build(cache, new(value, [value])));

    private static CanonicalId CreateSegmentClass(LcmCache cache, List<OperationEnvelope> operations,
        string name, string abbreviation, IReadOnlyList<CanonicalId> members) =>
        ComposeDirect(cache, operations,
            () => AuthorNaturalClassComposer.Build(cache, new(name, abbreviation, members)));

    private static PhonologicalFeatureValue AddFeature(LcmCache cache)
    {
        PhonologicalFeatureValue pair = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            pair = new(CanonicalId.FromGuid(feature.Guid), CanonicalId.FromGuid(value.Guid));
        });
        return pair;
    }
}
