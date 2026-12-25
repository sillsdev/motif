using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.Samples;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Process allomorphs added to an entry whose lexeme form is already an affix process.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AuthorAffixProcessAllomorphComposerTests(
    PristineProjectFixture pristine,
    AuthorAffixProcessAllomorphComposerTests.SharedProcessAllomorphCache shared)
    : IClassFixture<AuthorAffixProcessAllomorphComposerTests.SharedProcessAllomorphCache>
{
    private const string Tag = "affix-process-allomorph-tests";
    private readonly CanonicalId _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);

    internal sealed record Phonology(IPhPhoneme P, IPhPhoneme M, IPhPhoneme N, IPhPhoneme A, IPhNCSegments Stops);

    /// <summary>One initialized project cache with baseline phonology reset between tests.</summary>
    public sealed class SharedProcessAllomorphCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialWordforms;
        private readonly HashSet<Guid> _initialProhibitions;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialSlots;
        private readonly HashSet<Guid> _initialInflectionClasses;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;
        private readonly HashSet<Guid> _initialBoundaryMarkers;
        private readonly HashSet<Guid> _initialMsFeatures;
        private readonly HashSet<Guid> _initialPhFeatures;
        private readonly HashSet<Guid> _initialResources;

        internal Phonology Seeded { get; }

        public SharedProcessAllomorphCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                Seeded = SeedPhonology(_cache);
                var data = _cache.LangProject.PhonologicalDataOA;
                var allPos = AllPartsOfSpeech(_cache).ToArray();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialWordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialProhibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = allPos.Select(item => item.Guid).ToHashSet();
                _initialSlots = allPos.SelectMany(pos => pos.AffixSlotsOC).Select(item => item.Guid).ToHashSet();
                _initialInflectionClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialBoundaryMarkers = data.PhonemeSetsOS.SelectMany(set => set.BoundaryMarkersOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialMsFeatures = _cache.LangProject.MsFeatureSystemOA.FeaturesOC
                    .Select(item => item.Guid).ToHashSet();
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

        // Post-order walk yields child categories before parents so deletion never orphans a parent first.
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
            var data = _cache.LangProject.PhonologicalDataOA;
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var rules = data.PhonRulesOS.Where(item => !_initialRules.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS.Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS
                .Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var prohibitions = _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC
                .Where(item => !_initialProhibitions.Contains(item.Guid)).ToArray();
            var wordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Where(item => !_initialWordforms.Contains(item.Guid)).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var slots = allPos.SelectMany(pos => pos.AffixSlotsOC)
                .Where(item => !_initialSlots.Contains(item.Guid)).ToArray();
            var classes = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflectionClasses.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();
            var markers = data.PhonemeSetsOS
                .SelectMany(set => set.BoundaryMarkersOC
                    .Where(marker => _initialPhonemeSets.Contains(set.Guid)
                        ? !_initialBoundaryMarkers.Contains(marker.Guid)
                        : marker.Guid != LangProjectTags.kguidPhRuleWordBdry &&
                          marker.Guid != LangProjectTags.kguidPhRuleMorphBdry))
                .ToArray();
            var msFeatures = _cache.LangProject.MsFeatureSystemOA.FeaturesOC
                .Where(item => !_initialMsFeatures.Contains(item.Guid)).ToArray();
            var phFeatures = _cache.LangProject.PhFeatureSystemOA.FeaturesOC
                .Where(item => !_initialPhFeatures.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();

            if (rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && prohibitions.Length == 0 && wordforms.Length == 0 &&
                entries.Length == 0 && slots.Length == 0 && classes.Length == 0 &&
                partsOfSpeech.Length == 0 && phonemes.Length == 0 && markers.Length == 0 &&
                msFeatures.Length == 0 && phFeatures.Length == 0 && resources.Length == 0)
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
                foreach (var item in prohibitions)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in wordforms)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in slots)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in classes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in partsOfSpeech)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phonemes)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in markers)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in msFeatures)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in phFeatures)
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

    [Fact]
    public void TheFirstAlternate_AppliesWithTheEntrysMorphTypeAndSurvivesReopen()
    {
        // Use a fresh cache because this test saves and reopens the project file on disk.
        using var cache = pristine.NewScratch();
        var phonology = SeedPhonology(cache);
        var entry = ProcessEntryDirect(cache, phonology);
        var entryObject = Get<ILexEntry>(cache, entry);
        var lexeme = entryObject.LexemeFormOA!.Guid;
        var counts = (entryObject.SensesOS.Count, entryObject.MorphoSyntaxAnalysesOC.Count,
            cache.LangProject.LexDbOA.Entries.Count());
        var before = SoundSystemSnapshots.Read(cache);

        var operations = AuthorAffixProcessAllomorphComposer.Build(cache, Intent(phonology, entry));
        Assert.Null(ProposalOperationSlotValidator.FindConflict(operations));
        var proposal = Proposal(operations.Reverse().ToArray());
        var dryRun = ScratchDryRun.Of(cache, proposal);
        Assert.Empty(SoundSystemSnapshots.Compare(before, SoundSystemSnapshots.Read(cache)));
        Assert.Equal(dryRun.Anchor.FootprintDigest, FootprintProbe.ComputeCurrentFootprintDigest(cache, proposal));
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, Tag, "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var reloaded = Get<ILexEntry>(cache, entry);
        var alternate = Assert.IsAssignableFrom<IMoAffixProcess>(Assert.Single(reloaded.AlternateFormsOS));
        Assert.Equal(Created(proposal, LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms).ToGuid(), alternate.Guid);
        Assert.Equal(reloaded.LexemeFormOA!.Guid, lexeme);
        Assert.Equal(((IMoAffixProcess)reloaded.LexemeFormOA).MorphTypeRA!.Guid, alternate.MorphTypeRA!.Guid);
        Assert.False(alternate.IsAbstract);
        Assert.Equal(new[] { "PhSimpleContextSeg", "PhVariable" }, alternate.InputOS.Select(part => part.ClassName));
        Assert.Equal(new[] { "MoInsertPhones", "MoInsertPhones", "MoInsertPhones", "MoCopyFromInput" },
            alternate.OutputOS.Select(part => part.ClassName));
        Assert.Equal(alternate.InputOS[1].Guid, Assert.Single(alternate.OutputOS.OfType<IMoCopyFromInput>()).ContentRA!.Guid);
        Assert.Equal(counts, (reloaded.SensesOS.Count, reloaded.MorphoSyntaxAnalysesOC.Count,
            cache.LangProject.LexDbOA.Entries.Count()));
        var after = SoundSystemSnapshots.Read(cache);
        Assert.Contains(SoundSystemSnapshots.Compare(before, after), effect => effect.CanonicalId == Id(alternate));
        new FwDataProjectLoader().SavePrivate(cache);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(cache.ProjectId.Path);
        Assert.Empty(SoundSystemSnapshots.Compare(after, SoundSystemSnapshots.Read(reopened)));
    }

    [Fact]
    public void AnAlternateMayChangeTheStemsLastSoundAndIsNotARepeatOfTheSamePartsReordered()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        var suffixing = Intent(phonology, entry) with
        {
            Input = [new("rest", Remaining: true), new("v", Phoneme: Id(phonology.A))],
            Output = [new(Copy: "rest"), new(Insert: [Id(phonology.M)])],
        };
        var first = AddAlternateDirect(cache, suffixing);
        var process = Get<IMoAffixProcess>(cache, first);
        Assert.Equal(new[] { "PhVariable", "PhSimpleContextSeg" }, process.InputOS.Select(part => part.ClassName));
        Assert.Equal(process.InputOS[0].Guid, Assert.Single(process.OutputOS.OfType<IMoCopyFromInput>()).ContentRA!.Guid);
        var placed = suffixing with { Placement = new Placement(first, null) };
        Refused(cache, placed, entry, "pattern");
        AddAlternateDirect(cache, placed with { Input = [suffixing.Input[1], suffixing.Input[0]] });
    }

    [Fact]
    public void ASecondAlternate_NeedsPlacementAndLandsWhereItIsPlaced()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        var first = AddAlternateDirect(cache, Intent(phonology, entry));
        var second = Intent(phonology, entry) with
        {
            Input = [new("c", Phoneme: Id(phonology.M)), new("rest", Remaining: true)],
            Placement = new Placement(first, null),
        };
        var third = second with
        {
            Input = [new("c", Phoneme: Id(phonology.N)), new("rest", Remaining: true)],
            Placement = new Placement(null, first),
        };
        var afterFirst = AddAlternateDirect(cache, second);
        var beforeFirst = AddAlternateDirect(cache, third);
        Assert.Equal(new[] { beforeFirst, first, afterFirst }.Select(id => id.ToGuid()),
            Get<ILexEntry>(cache, entry).AlternateFormsOS.Select(form => form.Guid));
        Assert.All(Get<ILexEntry>(cache, entry).AlternateFormsOS, form => Assert.IsAssignableFrom<IMoAffixProcess>(form));
    }

    [Fact]
    public void InflectionClassesLinkToTheNewProcessOnly()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        var inflectionClass = AddInflectionClassDirect(cache, _category, "Class 1");
        var alternate = AddAlternateDirect(cache, Intent(phonology, entry) with { InflectionClasses = [inflectionClass] });
        Assert.Equal([inflectionClass.ToGuid()],
            Get<IMoAffixProcess>(cache, alternate).InflectionClassesRC.Select(item => item.Guid));
        Assert.Empty(((IMoAffixProcess)Get<ILexEntry>(cache, entry).LexemeFormOA!).InflectionClassesRC);
        var foreign = AddInflectionClassDirect(cache, AddCategory(cache, "Other"), "Foreign");
        var failure = Assert.Throws<InvalidOperationException>(() => AuthorAffixProcessAllomorphComposer.Build(
            cache, Intent(phonology, entry, 2) with { InflectionClasses = [foreign], Placement = new Placement(alternate, null) }));
        Assert.Contains("inflection class", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryEntryRefusalNamesTheEntry()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var missing = CanonicalId.Mint();
        Refused(cache, Intent(phonology, missing), missing, "does not exist");
        var stem = AddStemDirect(cache, "tal", _category).Entry;
        Refused(cache, Intent(phonology, stem), stem, "stem");
        var noForm = AddPrefixDirect(cache, "pa", _category).Entry;
        Setup(cache, () => Get<ILexEntry>(cache, noForm).LexemeFormOA = null);
        Refused(cache, Intent(phonology, noForm), noForm, "no lexeme form");
        var entry = ProcessEntryDirect(cache, phonology);
        Refused(cache, Intent(phonology, entry) with { Placement = new Placement(CanonicalId.Mint(), null) }, entry, "first alternate form");
        var first = AddAlternateDirect(cache, Intent(phonology, entry));
        var second = Intent(phonology, entry, 2);
        Refused(cache, second, entry, "requires placement");
        Refused(cache, second with { Placement = new Placement(CanonicalId.Mint(), null) }, entry, "is not an alternate form of this entry");
        Refused(cache, Intent(phonology, entry) with { Placement = new Placement(first, null) }, entry, "already has");
        var noMsa = ProcessEntryDirect(cache, phonology);
        Setup(cache, () => Get<ILexEntry>(cache, noMsa).MorphoSyntaxAnalysesOC.Clear());
        Refused(cache, Intent(phonology, noMsa), noMsa, "no affix grammatical info");
    }

    [Fact]
    public void AProcessAllomorphIsAddedBesideAPlainLexemeFormAndAPlainAlternate()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var plain = AddPrefixDirect(cache, "pa", _category);
        var entry = Get<ILexEntry>(cache, plain.Entry);
        var lexeme = entry.LexemeFormOA!;
        var first = AddAlternateDirect(cache, Intent(phonology, plain.Entry));
        var plainAlternateOps = AuthorAlternateFormComposer.Build(cache,
            new AuthorAlternateFormIntent(plain.Entry, "pang", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix),
                Placement: new Placement(first, null)));
        SoundSystemComposerTests.ExecuteHandlers(cache, plainAlternateOps);
        var plainAlternate = Created(Proposal(plainAlternateOps), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var third = AddAlternateDirect(cache, Intent(phonology, plain.Entry, 3) with { Placement = new Placement(plainAlternate, null) });

        Assert.Equal(new[] { first, plainAlternate, third }.Select(id => id.ToGuid()), entry.AlternateFormsOS.Select(form => form.Guid));
        Assert.IsAssignableFrom<IMoAffixProcess>(entry.AlternateFormsOS[0]);
        Assert.IsAssignableFrom<IMoAffixAllomorph>(entry.AlternateFormsOS[1]);
        Assert.IsAssignableFrom<IMoAffixProcess>(entry.AlternateFormsOS[2]);
        Assert.Same(lexeme, entry.LexemeFormOA);
        Assert.IsAssignableFrom<IMoAffixAllomorph>(lexeme);
        Assert.Equal(lexeme.MorphTypeRA!.Guid, Get<IMoAffixProcess>(cache, first).MorphTypeRA!.Guid);
    }

    [Fact]
    public void AProcessEntryTakesAPlainAlternateAndAStemEntryStillRefusesAProcess()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        var first = AddAlternateDirect(cache, Intent(phonology, entry));
        var plainOps = AuthorAlternateFormComposer.Build(cache,
            new AuthorAlternateFormIntent(entry, "mw", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix),
                [AddEnvironment(cache, "after vowel")], Placement: new Placement(first, null)));
        SoundSystemComposerTests.ExecuteHandlers(cache, plainOps);
        var plain = Created(Proposal(plainOps), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        Assert.IsAssignableFrom<IMoAffixAllomorph>(Get<IMoForm>(cache, plain));
        var stem = AddStemDirect(cache, "tal", _category).Entry;
        Refused(cache, Intent(phonology, stem), stem, "stem");
        var wrongKind = Assert.Throws<InvalidOperationException>(() => AuthorAlternateFormComposer.Build(cache,
            new AuthorAlternateFormIntent(entry, "tal", Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem),
                Placement: new Placement(plain, null))));
        Assert.Contains("affix", wrongKind.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMultiPhoneInsertInAnExistingProcessMatchesTheOnePhoneStepsOfAnIntent()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        var process = (IMoAffixProcess)Get<ILexEntry>(cache, entry).LexemeFormOA!;
        var insert = process.OutputOS.OfType<IMoInsertPhones>().First();
        Setup(cache, () => insert.ContentRS.Add(phonology.A));
        Refused(cache, Intent(phonology, entry) with
        {
            Input = [new("a", Phoneme: Id(phonology.A)), new("rest", Remaining: true)],
            Output = [new(Insert: [Id(phonology.P)]), new(Insert: [Id(phonology.A)]), new(Insert: [Id(phonology.A)]), new(Copy: "a"), new(Copy: "rest")],
        }, entry, "already has");
    }

    [Fact]
    public void ADuplicateOfTheLexemeFormPatternIsRefused()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        var same = Intent(phonology, entry) with
        {
            Input = [new("a", Phoneme: Id(phonology.A)), new("rest", Remaining: true)],
            Output = [new(Insert: [Id(phonology.P), Id(phonology.A)]), new(Copy: "a"), new(Copy: "rest")],
        };
        Refused(cache, same, entry, "already has");
    }

    [Fact]
    public void ShapeAndReferenceFailuresAreRefusedBeforeAnyOperation()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var entry = ProcessEntryDirect(cache, phonology);
        Assert.Throws<InvalidOperationException>(() => AuthorAffixProcessAllomorphComposer.Build(cache,
            Intent(phonology, entry) with { Output = [new(Copy: "c"), new(Copy: "rest")] }));
        Assert.Throws<KeyNotFoundException>(() => AuthorAffixProcessAllomorphComposer.Build(cache,
            Intent(phonology, entry) with { Input = [new("c", Phoneme: CanonicalId.Mint()), new("rest", Remaining: true)] }));
        Assert.Throws<InvalidOperationException>(() => AuthorAffixProcessAllomorphComposer.Build(cache,
            Intent(phonology, entry) with { Output = [new(Copy: "gone"), new(Copy: "rest")] }));
    }

    [Fact]
    public void AChangeToTheEntryAfterDryRunDriftsTheFootprintUntilTheProposalIsRecomputed()
    {
        // Use a fresh cache because this test expects Apply to throw on a drifted footprint.
        using var cache = pristine.NewScratch();
        var phonology = SeedPhonology(cache);
        var entry = ProcessEntryDirect(cache, phonology);
        var proposal = Proposal(AuthorAffixProcessAllomorphComposer.Build(cache, Intent(phonology, entry)));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        AddAlternateDirect(cache, Intent(phonology, entry, 2));
        Assert.NotEqual(dryRun.Anchor.FootprintDigest, FootprintProbe.ComputeCurrentFootprintDigest(cache, proposal));
        Assert.ThrowsAny<Exception>(() => ProposalApplier.Apply(cache, proposal, dryRun.Anchor, Tag, "", SIL.Motif.Contract.Requests.ApplyModes.Person));
        var existing = Assert.Single(Get<ILexEntry>(cache, entry).AlternateFormsOS);
        var again = Proposal(AuthorAffixProcessAllomorphComposer.Build(cache,
            Intent(phonology, entry, 3) with { Placement = new Placement(Id(existing), null) }));
        ProposalApplier.Apply(cache, again, ScratchDryRun.Of(cache, again).Anchor, Tag, "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(2, Get<ILexEntry>(cache, entry).AlternateFormsOS.Count);
    }

    [Fact]
    public void InflectionClassesOnADerivationalProcessEntryAreRefusedNamingTheRestrictionComposer()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var inflectionClass = AddInflectionClassDirect(cache, _category, "Class 1");
        var entry = ProcessEntryDirect(cache, phonology, derivational: true);

        var failure = Assert.Throws<InvalidOperationException>(() =>
            AuthorAffixProcessAllomorphComposer.Build(cache, Intent(phonology, entry) with { InflectionClasses = [inflectionClass] }));

        Assert.Contains("derivational affix", failure.Message, StringComparison.Ordinal);
        Assert.Contains("compose-edit-derivational-affix-restriction", failure.Message, StringComparison.Ordinal);
        Assert.Contains("From Inflection Class", failure.Message, StringComparison.Ordinal);
        Assert.NotEmpty(AuthorAffixProcessAllomorphComposer.Build(cache, Intent(phonology, entry)));
    }

    [Fact]
    public void InflectionClassesRestrictTheInflectionalMsaOnAMixedEntry()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        var inflectionClass = AddInflectionClassDirect(cache, _category, "Class 1");
        var entry = ProcessEntryDirect(cache, phonology, derivational: true);
        Setup(cache, () =>
        {
            var inflectional = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            Get<ILexEntry>(cache, entry).MorphoSyntaxAnalysesOC.Add(inflectional);
            inflectional.PartOfSpeechRA = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>()
                .First(category => category.Guid == _category.ToGuid());
        });

        var operations = AuthorAffixProcessAllomorphComposer.Build(cache,
            Intent(phonology, entry) with { InflectionClasses = [inflectionClass] });

        var create = Assert.Single(operations, operation =>
            operation.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
        var classLink = Assert.Single(operations, operation =>
            operation.Kind == MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses);
        Assert.Equal(create.EntityId, classLink.Target);
        Assert.Equal(inflectionClass.Value, classLink.After!.Value.GetProperty("member").GetString());
    }

    [Fact]
    public void ABoundaryMarkerInputIsAcceptedAndADuplicateBoundaryPatternIsRefused()
    {
        var cache = shared.AcquireClean();
        var phonology = shared.Seeded;
        IPhBdryMarker marker = null!;
        Setup(cache, () =>
        {
            marker = cache.ServiceLocator.GetInstance<IPhBdryMarkerFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].BoundaryMarkersOC.Add(marker);
            marker.Name.set_String(cache.DefaultAnalWs, "Morpheme");
            marker.CodesOS.Add(cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create());
            marker.CodesOS[0].Representation.set_String(cache.DefaultVernWs, "+");
        });
        var entry = ProcessEntryDirect(cache, phonology);
        var withBoundary = Intent(phonology, entry) with
        {
            Input = [new("rest", Remaining: true), new("b", BoundaryMarker: Id(marker))],
            Output = [new(Copy: "rest"), new(Insert: [Id(phonology.M), Id(marker)])],
        };
        var alternate = AddAlternateDirect(cache, withBoundary);
        var process = Get<IMoAffixProcess>(cache, alternate);
        Assert.Equal(["PhVariable", "PhSimpleContextBdry"], process.InputOS.Select(part => part.ClassName));
        Assert.Equal(marker.Guid, ((IPhSimpleContextBdry)process.InputOS[1]).FeatureStructureRA!.Guid);
        Assert.Contains(process.OutputOS.OfType<IMoInsertPhones>().SelectMany(step => step.ContentRS),
            unit => unit.Guid == marker.Guid);
        Refused(cache, withBoundary with { Placement = new Placement(alternate, null) }, entry, "already has");
    }

    [Fact]
    public void ParserAcceptsOnlyTheClosedShape()
    {
        using var stream = typeof(CanonicalId).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.author-affix-process-allomorph.vectors.json");
        using var vectors = JsonDocument.Parse(stream!);
        using var schemaStream = typeof(CanonicalId).Assembly.GetManifestResourceStream(
            "SIL.Motif.Contract.Schemas.author-affix-process-allomorph.schema.json");
        using var schema = JsonDocument.Parse(schemaStream!);
        foreach (var vector in vectors.RootElement.GetProperty("vectors").EnumerateArray())
        {
            var input = vector.GetProperty("intent");
            var exception = Record.Exception(() => AuthorAffixProcessAllomorphIntentParser.Parse(input));
            if (vector.GetProperty("accept").GetBoolean()) Assert.Null(exception);
            else Assert.IsType<ContractParseException>(exception);
            if (vector.TryGetProperty("schemaAccept", out var schemaAccept))
                Assert.True(schemaAccept.GetBoolean() ==
                    (SampleJsonSchemaValidator.Validate(input, schema.RootElement).Count == 0), vector.GetProperty("name").GetString());
        }
    }

    private static void Refused(LcmCache cache, AuthorAffixProcessAllomorphIntent intent, CanonicalId entry, string reason)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => AuthorAffixProcessAllomorphComposer.Build(cache, intent));
        Assert.Contains(reason, failure.Message, StringComparison.Ordinal);
        Assert.Contains(entry.Value, failure.Message, StringComparison.Ordinal);
    }

    // Three distinct patterns on one entry; none repeats the entry's own lexeme-form pattern.
    private static AuthorAffixProcessAllomorphIntent Intent(Phonology phonology, CanonicalId entry, int variant = 1) => variant switch
    {
        1 => new(entry, [new("c", Phoneme: Id(phonology.P)), new("rest", Remaining: true)],
            [new(Insert: [Id(phonology.M), Id(phonology.A), Id(phonology.N)]), new(Copy: "rest")]),
        2 => new(entry, [new("c", NaturalClass: Id(phonology.Stops)), new("rest", Remaining: true)],
            [new(Insert: [Id(phonology.N)]), new(Copy: "rest")]),
        _ => new(entry, [new("c", Phoneme: Id(phonology.N)), new("rest", Remaining: true)],
            [new(Insert: [Id(phonology.M)]), new(Copy: "rest")]),
    };

    private CanonicalId ProcessEntryDirect(LcmCache cache, Phonology phonology, bool derivational = false)
    {
        var ops = AuthorAffixProcessComposer.Build(cache, new AuthorAffixProcessIntent(
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "PAN", Anal(cache),
            derivational
                ? new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _category, ToCategory: AddCategory(cache, "Adjective"))
                : new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, _category),
            [new("a", Phoneme: Id(phonology.A)), new("rest", Remaining: true)],
            [new(Insert: [Id(phonology.P), Id(phonology.A)]), new(Copy: "a"), new(Copy: "rest")]));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return Created(Proposal(ops), LexDbEntriesOperationKinds.Create);
    }

    private static CanonicalId AddAlternateDirect(LcmCache cache, AuthorAffixProcessAllomorphIntent intent)
    {
        var ops = AuthorAffixProcessAllomorphComposer.Build(cache, intent);
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return Created(Proposal(ops), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms);
    }

    private static CanonicalId AddInflectionClassDirect(LcmCache cache, CanonicalId category, string name)
    {
        var ops = AuthorInflectionClassComposer.Build(cache, new(category, name, Anal(cache)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        return Created(Proposal(ops), PartOfSpeechInflectionClassesOperationKinds.Create);
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddPrefixDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var ops = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        var proposal = Proposal(ops);
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) AddStemDirect(
        LcmCache cache, string form, CanonicalId category)
    {
        var ops = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category)));
        SoundSystemComposerTests.ExecuteHandlers(cache, ops);
        var proposal = Proposal(ops);
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static void Setup(LcmCache cache, Action action) => UndoableUnitOfWorkHelper.Do("setup", "setup",
        cache.ServiceLocator.GetInstance<IActionHandler>(), action);

    private static Phonology SeedPhonology(LcmCache cache)
    {
        IPhPhoneme p = null!, m = null!, n = null!, a = null!;
        IPhNCSegments stops = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
            if (set is null)
            {
                set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            }
            IPhPhoneme AddPhone(string representation)
            {
                var phone = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phone);
                phone.CodesOS.Clear();
                var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                phone.CodesOS.Add(code);
                code.Representation.set_String(cache.DefaultVernWs, representation);
                return phone;
            }
            p = AddPhone("p");
            m = AddPhone("m");
            n = AddPhone("n");
            a = AddPhone("a");
            stops = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(stops);
            stops.Abbreviation.set_String(cache.DefaultAnalWs, "Stop");
            stops.SegmentsRC.Add(p);
        });
        return new Phonology(p, m, n, a, stops);
    }
}
