using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// An alternate form with an environment is listed before the entry's lexeme form, and Hermit Crab blocks a later allomorph
/// wherever an earlier one's environment holds, so the Dry Run warns, naming the entry, both forms and the context.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AllomorphBlockWarningTests : IClassFixture<AllomorphBlockWarningTests.SharedAllomorphBlockCache>
{
    private readonly LcmCache _cache;
    private readonly ILexEntry _entry;
    private readonly ILexEntry _affix;

    /// <summary>One initialized project cache with the stem, phonemes and prefix seeded once and reset per test.</summary>
    public sealed class SharedAllomorphBlockCache : IDisposable
    {
        private const string InitialEntryForm = "wapo";
        private readonly LcmCache _cache;
        private readonly ILexEntry _entry;
        private readonly ILexEntry _affix;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialEntryAlts;
        private readonly HashSet<Guid> _initialAffixAlts;
        private readonly HashSet<Guid> _initialInflClasses;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialResources;

        public SharedAllomorphBlockCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                _entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
                {
                    _entry.LexemeFormOA!.Form.set_String(_cache.DefaultVernWs, InitialEntryForm);
                    var set = _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
                    if (set is null)
                    {
                        set = _cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                        _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
                    }
                    foreach (var representation in new[] { "w", "p", "o", "m", "n", "u" })
                    {
                        var phone = _cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
                        set.PhonemesOC.Add(phone);
                        phone.CodesOS.Clear();
                        var code = _cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                        phone.CodesOS.Add(code);
                        code.Representation.set_String(_cache.DefaultVernWs, representation);
                    }
                });
                var (affix, _, _) = AffixTestSupport.AddInflectionalPrefix(_cache, "a", CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId));
                _affix = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(affix.ToGuid());

                var allPos = AllPartsOfSpeech(_cache).ToArray();
                _initialEnvironments = _cache.LangProject.PhonologicalDataOA.EnvironmentsOS
                    .Select(item => item.Guid).ToHashSet();
                _initialEntryAlts = _entry.AlternateFormsOS.Select(item => item.Guid).ToHashSet();
                _initialAffixAlts = _affix.AlternateFormsOS.Select(item => item.Guid).ToHashSet();
                _initialInflClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                    .Select(item => item.Guid).ToHashSet();
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = allPos.Select(item => item.Guid).ToHashSet();
                _initialResources = _cache.LangProject.LexDbOA.ResourcesOC
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (LcmCache Cache, ILexEntry Entry, ILexEntry Affix) AcquireClean()
        {
            Reset();
            return (_cache, _entry, _affix);
        }

        private static IEnumerable<IPartOfSpeech> AllPartsOfSpeech(LcmCache cache)
        {
            static IEnumerable<IPartOfSpeech> Walk(IEnumerable<ICmPossibility> items)
            {
                foreach (var pos in items.OfType<IPartOfSpeech>())
                {
                    yield return pos;
                    foreach (var child in Walk(pos.SubPossibilitiesOS))
                        yield return child;
                }
            }
            return Walk(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS);
        }

        private void Reset()
        {
            var entryAlts = _entry.AlternateFormsOS.Where(item => !_initialEntryAlts.Contains(item.Guid)).ToArray();
            var affixAlts = _affix.AlternateFormsOS.Where(item => !_initialAffixAlts.Contains(item.Guid)).ToArray();
            var environments = _cache.LangProject.PhonologicalDataOA.EnvironmentsOS
                .Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var allPos = AllPartsOfSpeech(_cache).ToArray();
            var inflClasses = allPos.SelectMany(pos => pos.InflectionClassesOC)
                .Where(item => !_initialInflClasses.Contains(item.Guid)).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var partsOfSpeech = allPos.Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var resources = _cache.LangProject.LexDbOA.ResourcesOC
                .Where(item => !_initialResources.Contains(item.Guid)).ToArray();
            var resetEntryForm = _entry.LexemeFormOA!.Form.get_String(_cache.DefaultVernWs).Text != InitialEntryForm;
            var entryLexeme = _entry.LexemeFormOA as IMoStemAllomorph;
            var clearEntryEnv = entryLexeme is { PhoneEnvRC.Count: > 0 };
            var affixLexeme = _affix.LexemeFormOA as IMoAffixAllomorph;
            var clearAffixEnv = affixLexeme is { PhoneEnvRC.Count: > 0 };
            var clearAffixClasses = affixLexeme is { InflectionClassesRC.Count: > 0 };

            if (entryAlts.Length == 0 && affixAlts.Length == 0 && environments.Length == 0 &&
                inflClasses.Length == 0 && entries.Length == 0 && partsOfSpeech.Length == 0 &&
                resources.Length == 0 && !resetEntryForm && !clearEntryEnv &&
                !clearAffixEnv && !clearAffixClasses)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                if (clearEntryEnv) entryLexeme!.PhoneEnvRC.Clear();
                if (clearAffixEnv) affixLexeme!.PhoneEnvRC.Clear();
                if (clearAffixClasses) affixLexeme!.InflectionClassesRC.Clear();
                if (resetEntryForm) _entry.LexemeFormOA!.Form.set_String(_cache.DefaultVernWs, InitialEntryForm);
                foreach (var item in entryAlts)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in affixAlts)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in entries)
                    if (item.IsValidObject) item.Delete();
                foreach (var item in environments)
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

    public AllomorphBlockWarningTests(SharedAllomorphBlockCache shared)
    {
        (_cache, _entry, _affix) = shared.AcquireClean();
    }

    private IMoStemAllomorph AddAlternate(string text)
    {
        IMoStemAllomorph form = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            form = _cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            _entry.AlternateFormsOS.Add(form);
            form.MorphTypeRA = _entry.LexemeFormOA!.MorphTypeRA;
            form.Form.set_String(_cache.DefaultVernWs, text);
        });
        return form;
    }

    private IPhEnvironment AddEnvironment(string pattern)
    {
        IPhEnvironment environment = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            environment = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(pattern, _cache.DefaultVernWs);
        });
        return environment;
    }

    private void Link(IMoStemAllomorph form, IPhEnvironment environment) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => form.PhoneEnvRC.Add(environment));

    private static OperationEnvelope AddEnvironmentOp(IMoStemAllomorph form, IPhEnvironment environment) => new(CanonicalId.Mint(),
        MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv, target: CanonicalId.FromGuid(form.Guid),
        after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(environment.Guid).Value }));

    private IReadOnlyList<string> Warnings(IMoStemAllomorph touched, IPhEnvironment environment) =>
        ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                [AddEnvironmentOp(touched, environment)])).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    [Fact]
    public void AnAlternateWithAnEnvironmentBlocksTheUnconditionedFormWhereItHolds()
    {
        var alternate = AddAlternate("wepo");
        var warning = Assert.Single(Warnings(alternate, AddEnvironment("/ w _ po #")));

        Assert.Contains("'wepo'", warning, StringComparison.Ordinal);
        Assert.Contains("'wapo'", warning, StringComparison.Ordinal);
        Assert.Contains("'/ w _ po #'", warning, StringComparison.Ordinal);
        Assert.Contains(_entry.HeadWord.Text!, warning, StringComparison.Ordinal);
        Assert.Contains("same environment", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordFinalEnvironmentOnAnAlternateOfAVerbBlocksTheFullFormStem()
    {
        var alternate = AddAlternate("asil");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor,
            () => _entry.LexemeFormOA!.Form.set_String(_cache.DefaultVernWs, "asilim"));

        var warning = Assert.Single(Warnings(alternate, AddEnvironment("/ _ #")));

        Assert.Contains("'asilim'", warning, StringComparison.Ordinal);
        Assert.Contains("'/ _ #'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnconditionedAlternateListedFirstIsNamedAsTheBlocker()
    {
        AddAlternate("wapo2");
        var conditioned = AddAlternate("wepo");

        var warning = Assert.Single(Warnings(conditioned, AddEnvironment("/ w _ po #")));

        Assert.Contains("'wapo2' is listed before 'wepo' and has no environment", warning, StringComparison.Ordinal);
        Assert.Contains("every form after it", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnconditionedFormWithItsOwnAlternateSharingTheEnvironmentDoesNotWarn()
    {
        var environment = AddEnvironment("/ w _ po #");
        Link(AddAlternate("wapo"), environment);
        var alternate = AddAlternate("wepo");

        Assert.Empty(Warnings(alternate, environment));
    }

    [Fact]
    public void TheRecommendedFixAppliedAsAProposalDoesNotWarn()
    {
        var environment = AddEnvironment("/ w _ po #");
        var wepo = AddAlternate("wepo");
        Link(wepo, environment);
        var create = new OperationEnvelope(CanonicalId.Mint(), LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms,
            entityId: CanonicalId.Mint(), target: CanonicalId.FromGuid(_entry.Guid),
            placement: new Placement(CanonicalId.FromGuid(wepo.Guid), null), after: JsonSerializer.SerializeToElement(new
            {
                morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                ws = AffixTestSupport.Vern(_cache),
                text = "wapo",
            }));
        // Same environment written with different spacing is the same environment.
        var spaced = AddEnvironment("/  w _  po #");
        var link = new OperationEnvelope(CanonicalId.Mint(), MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
            target: create.EntityId, after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(spaced.Guid).Value }),
            dependsOn: [new(create.OperationId)]);

        var dryRun = ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, [create, link]));

        Assert.DoesNotContain(dryRun.ExpectedEffects, effect => effect.Field == "dryRunWarning");
    }

    [Fact]
    public void ALaterFormWithADifferentEnvironmentDoesNotWarnAboutThatForm()
    {
        var touched = AddAlternate("wepo");
        Link(AddAlternate("wipo"), AddEnvironment("/ _ m"));

        var warnings = Warnings(touched, AddEnvironment("/ _ n"));

        Assert.DoesNotContain(warnings, warning => warning.Contains("blocks the form 'wipo'", StringComparison.Ordinal));
    }

    private IMoAffixAllomorph AddAffixAlternate(string text, params IMoInflClass[] classes)
    {
        IMoAffixAllomorph form = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            form = _cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            _affix.AlternateFormsOS.Add(form);
            form.MorphTypeRA = _affix.LexemeFormOA!.MorphTypeRA;
            form.Form.set_String(_cache.DefaultVernWs, text);
            foreach (var item in classes) form.InflectionClassesRC.Add(item);
        });
        return form;
    }

    private IReadOnlyList<string> AffixWarnings(IMoAffixAllomorph touched, IPhEnvironment environment) =>
        ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                [new OperationEnvelope(CanonicalId.Mint(), MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
                    target: CanonicalId.FromGuid(touched.Guid),
                    after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(environment.Guid).Value }))])).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    [Fact]
    public void AFinalVowelAffixAlternateWithAnEnvironmentBlocksTheLexemeFormAffix()
    {
        var alternate = AddAffixAlternate("e");

        var warning = Assert.Single(AffixWarnings(alternate, AddEnvironment("/ w _ po #")));

        Assert.Contains("'e' is listed before 'a'", warning, StringComparison.Ordinal);
        Assert.Contains("'/ w _ po #'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAffixAlternateRestrictedToAnInflectionClassNamesTheClass()
    {
        var inflClass = AddInflectionClass("class 1");
        var alternate = AddAffixAlternate("e", inflClass);

        var warning = Assert.Single(AffixWarnings(alternate, AddEnvironment("/ w _ po #")));

        Assert.Contains("inflection class 'class 1'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void AFixWithOtherInflectionClassesDoesNotCoverAClassRestrictedBlocker()
    {
        var inflClass = AddInflectionClass("class 1");
        var environment = AddEnvironment("/ w _ po #");
        var blocker = AddAffixAlternate("e", inflClass);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => blocker.PhoneEnvRC.Add(environment));
        var fix = AddAffixAlternate("a", AddInflectionClass("class 2"));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => fix.PhoneEnvRC.Add(environment));

        // The fix has other classes, so it does not free-fluctuate with the blocker and the lexeme form stays blocked.
        Assert.Contains(AffixWarnings(blocker, environment), warning => warning.Contains("'e' is listed before 'a'",
            StringComparison.Ordinal));
    }

    [Fact]
    public void AffixFormsWithTwoEnvironmentsEachDoNotFreeFluctuate()
    {
        var one = AddEnvironment("/ w _ #");
        var two = AddEnvironment("/ u _ #");
        var blocker = AddAffixAlternate("e");
        var fix = AddAffixAlternate("a");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            blocker.PhoneEnvRC.Add(one);
            blocker.PhoneEnvRC.Add(two);
            fix.PhoneEnvRC.Add(one);
        });

        Assert.Contains(AffixWarnings(fix, two), warning => warning.Contains("'a' will be blocked by 'e'", StringComparison.Ordinal));
    }

    private IMoAffixAllomorph AddAffixAlternateWith(string text, IMoInflClass? inflClass, params IPhEnvironment[] environments)
    {
        var form = AddAffixAlternate(text);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            foreach (var environment in environments) form.PhoneEnvRC.Add(environment);
            if (inflClass is not null) form.InflectionClassesRC.Add(inflClass);
        });
        return form;
    }

    // Forms 'kiRa' then 'kinRa', one environment per letter; also each form's environments in loader order.
    private (IReadOnlyList<string> Warnings, IReadOnlyList<char> First, IReadOnlyList<char> Second) LeftContextPair(string first, string second)
    {
        var environments = first.Concat(second).Distinct().ToDictionary(letter => letter, letter => AddEnvironment($"/ {letter} _ #"));
        var earlier = AddAffixAlternateWith("kiRa", null, first.Select(letter => environments[letter]).ToArray());
        var later = AddAffixAlternate("kinRa");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            foreach (var letter in second.Take(second.Length - 1)) later.PhoneEnvRC.Add(environments[letter]);
        });
        var warnings = AffixWarnings(later, environments[second[^1]]);
        var root = MachineScope.Scratch("motif-allomorph-order", Guid.NewGuid().ToString("N"));
        try
        {
            using var stored = DryRunScratch.Adopt(new ScratchCacheFactory().CreateFromFileCopy(_cache.ProjectId.Path, root), "stored order");
            char[] Order(IMoAffixAllomorph form) => ((IMoAffixAllomorph)stored.PeekCache().ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(form.Guid)).PhoneEnvRC
                .Select(item => environments.First(pair => pair.Value.Guid == item.Guid).Key).ToArray();
            // The Dry Run appends the last environment of the second form; the first is read as stored.
            return (warnings, Order(earlier), second.ToArray());
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void TwoAlternatesWithTheSameSeveralEnvironmentsWarnThatTheLaterOneWillBeBlocked()
    {
        // fpc fc46a78 cell 'me' row rLEq: equal sets, A-g A-d B-g B-d; A-d splits A-g from B-g.
        var (warnings, _, _) = LeftContextPair("wu", "wu");

        var warning = Assert.Single(warnings, text => text.Contains("will be blocked by", StringComparison.Ordinal));
        Assert.Contains("'kinRa' will be blocked by 'kiRa' in at least one environment", warning, StringComparison.Ordinal);
        Assert.StartsWith(DryRunWarningMarkers.AlternateFormBlocked, warning, StringComparison.Ordinal);
        Assert.Contains("motif query forms", warning, StringComparison.Ordinal);
        Assert.Contains("motif compose-edit-allomorph-condition", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("never adjacent", warning, StringComparison.Ordinal);
        // The generic advice, to add a form with the same environment, is wrong here: the forms already share both.
        Assert.DoesNotContain(warnings, text => text.Contains("'kiRa' is listed before 'kinRa'", StringComparison.Ordinal));
    }

    [Fact]
    public void EqualSetsListedInOppositeOrderStillWarn()
    {
        // fpc fc46a78 cell 'me' row rLRv: A {g,d}, B {d,g}; B-g is blocked.
        var (warnings, _, _) = LeftContextPair("wu", "uw");

        Assert.Single(warnings, text => text.Contains("'kinRa' will be blocked by 'kiRa' in at least one environment", StringComparison.Ordinal));
    }

    [Fact]
    public void OverlappingSetsWarnExactlyWhenTheSharedEnvironmentIsNotLastOfTheFirstAndFirstOfTheSecond()
    {
        // fpc fc46a78 cell 'me' rows rLOv (B-d parses) and rLOr (B-d blocked); a collection is stored in guid order.
        var (warnings, first, second) = LeftContextPair("wu", "up");

        var adjacent = first[^1] == 'u' && second[0] == 'u';
        Assert.Equal(!adjacent, warnings.Any(text => text.Contains("'kiRa' is listed before 'kinRa'", StringComparison.Ordinal)));
        Assert.DoesNotContain(warnings, text => text.Contains("will be blocked by 'kiRa'", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoStemAlternatesWithTheSameSeveralEnvironmentsDoNotWarnBecauseEachIsOneAllomorph()
    {
        // fpc fc46a78 cell 'me': a stem form is one RootAllomorph, so an equal-set sibling free-fluctuates.
        var one = AddEnvironment("/ w _ #");
        var two = AddEnvironment("/ u _ #");
        var first = AddAlternate("wepo");
        Link(first, one);
        Link(first, two);
        var later = AddAlternate("wipo");
        Link(later, one);

        var warnings = Warnings(later, two);

        Assert.DoesNotContain(warnings, text => text.Contains("will be blocked by 'wepo'", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, text => text.Contains("before 'wipo'", StringComparison.Ordinal)
            || text.Contains("blocked by 'wipo'", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoAlternatesWithTheSameSingleEnvironmentDoNotWarnThatTheyCannotFreeFluctuate()
    {
        var one = AddEnvironment("/ w _ #");
        AddAffixAlternateWith("kiRa", null, one);
        var later = AddAffixAlternate("kinRa");

        var warnings = AffixWarnings(later, one);

        Assert.DoesNotContain(warnings, text => text.Contains("will be blocked by 'kiRa'", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoAlternatesWithDifferentConstraintsDoNotGetTheFreeFluctuationWarning()
    {
        var one = AddEnvironment("/ w _ #");
        var two = AddEnvironment("/ u _ #");
        AddAffixAlternateWith("kiRa", null, one, two);
        var later = AddAffixAlternate("kinRa", AddInflectionClass("class 1"));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => later.PhoneEnvRC.Add(one));

        var warnings = AffixWarnings(later, two);

        Assert.DoesNotContain(warnings, text => text.Contains("will be blocked by 'kiRa'", StringComparison.Ordinal));
    }

    private IReadOnlyList<string> ClassWarnings(IMoAffixAllomorph touched, IMoInflClass inflClass) =>
        ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                [new OperationEnvelope(CanonicalId.Mint(), MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses,
                    target: CanonicalId.FromGuid(touched.Guid),
                    after: JsonSerializer.SerializeToElement(new { member = CanonicalId.FromGuid(inflClass.Guid).Value }))])).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    [Fact]
    public void ABareAffixAlternateForOneClassBeforeADefaultFormDoesNotWarn()
    {
        var alternate = AddAffixAlternate("e");

        Assert.Empty(ClassWarnings(alternate, AddInflectionClass("class 1")));
    }

    [Fact]
    public void ABareAffixAlternateWithNoClassRestrictionStillWarns()
    {
        AddAffixAlternate("e");
        var lexemeForm = Assert.IsAssignableFrom<IMoAffixAllomorph>(_affix.LexemeFormOA);

        var warning = Assert.Single(ClassWarnings(lexemeForm, AddInflectionClass("class 1")));

        Assert.Contains("'e' is listed before 'a' and has no environment", warning, StringComparison.Ordinal);
        Assert.Contains("Black §3.1.4.1", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void NonAdjacentSameClassAffixAlternatesWarnThatTheyAreNotAdjacentAndCiteBlack()
    {
        var classOne = AddInflectionClass("class 1");
        var classTwo = AddInflectionClass("class 2");
        var first = AddAffixAlternate("pa", classOne);
        AddAffixAlternate("ta", classTwo);
        AddAffixAlternate("ka", classOne);

        var warnings = ClassWarnings(first, classOne);

        var warning = Assert.Single(warnings, item => item.Contains("'pa' is listed before 'ka'", StringComparison.Ordinal));
        Assert.Contains("not adjacent", warning, StringComparison.Ordinal);
        Assert.Contains("free-fluctuate", warning, StringComparison.Ordinal);
        Assert.Contains("Black §3.1.4.1", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void ASubclassOfARestrictedClassFluctuatesWithItsParentClassForm()
    {
        var parent = AddInflectionClass("parent");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var sub = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            parent.SubclassesOC.Add(sub);
            sub.Name.set_String(_cache.DefaultAnalWs, "sub");
        });
        var environment = AddEnvironment("/ w _ po #");
        var first = AddAffixAlternate("e", parent);
        var second = AddAffixAlternate("a", parent, parent.SubclassesOC.Single());
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            first.PhoneEnvRC.Add(environment);
            second.PhoneEnvRC.Add(environment);
        });

        Assert.DoesNotContain(AffixWarnings(first, environment), warning => warning.Contains("'a' will be blocked by 'e'", StringComparison.Ordinal));
    }

    [Fact]
    public void EnvironmentsThatDifferOnlyInSpacingAreTheSameEnvironment()
    {
        var first = AddAlternate("wepo");
        var second = AddAlternate("wapo");
        Link(second, AddEnvironment("/_#"));

        Assert.Empty(Warnings(first, AddEnvironment("/ _ #")));
    }

    [Fact]
    public void AnEnvironmentTheParserCannotReadIsDroppedAsTheLoaderDropsIt()
    {
        var alternate = AddAlternate("wepo");

        // Dropped by the loader, the alternate is unconditioned like the lexeme form, so the two free-fluctuate.
        Assert.Empty(Warnings(alternate, AddEnvironment("/ x+ _ #")));
    }

    private IMoInflClass AddInflectionClass(string name)
    {
        IMoInflClass inflClass = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var category = _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().AllInstances().First();
            inflClass = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(inflClass);
            inflClass.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return inflClass;
    }

    private IReadOnlyList<string> ComposedWarnings(string form, params IPhEnvironment[] environments)
    {
        var operations = SIL.Motif.Runner.Composers.AuthorAlternateFormComposer.Build(_cache,
            new SIL.Motif.Runner.Composers.AuthorAlternateFormIntent(CanonicalId.FromGuid(_entry.Guid), form,
                _cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
                CanonicalId.FromGuid(_entry.LexemeFormOA!.MorphTypeRA.Guid),
                environments.Length == 0 ? null : environments.Select(item => CanonicalId.FromGuid(item.Guid)).ToArray()));
        return ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                operations.ToArray())).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();
    }

    [Fact]
    public void ANewFormWithTheSameEnvironmentsAsASiblingWarnsWithDataOnly()
    {
        var environment = AddEnvironment("/ w _ po #");
        Link(AddAlternate("wapo"), environment);

        var warning = Assert.Single(ComposedWarnings("wepo", environment), item => item.Contains("the same environments as 'wapo'", StringComparison.Ordinal));

        Assert.Contains("'/ w _ po #'", warning, StringComparison.Ordinal);
        Assert.Contains("allomorph order decides which applies", warning, StringComparison.Ordinal);
        Assert.Contains("'wepo' (new)", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("Hermit Crab", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewFormWithASupersetOfASiblingsEnvironmentsNamesTheExtraOnes()
    {
        var one = AddEnvironment("/ w _ po #");
        var two = AddEnvironment("/ u _ #");
        Link(AddAlternate("wapo"), one);

        var warning = Assert.Single(ComposedWarnings("wepo", one, two), item => item.Contains("every environment of 'wapo'", StringComparison.Ordinal));

        Assert.Contains("also '/ u _ #'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewFormWithAnEnvironmentTheSiblingLacksDoesNotGetTheSameEnvironmentWarning()
    {
        var one = AddEnvironment("/ w _ po #");
        var two = AddEnvironment("/ u _ #");
        Link(AddAlternate("wapo"), one);

        Assert.DoesNotContain(ComposedWarnings("wepo", two), item => item.Contains("environments", StringComparison.Ordinal) &&
            item.Contains("allomorph order decides", StringComparison.Ordinal));
    }

    [Fact]
    public void ANewFormWithNoEnvironmentGetsNoSameEnvironmentWarning()
    {
        var one = AddEnvironment("/ w _ po #");
        Link(AddAlternate("wapo"), one);

        Assert.DoesNotContain(ComposedWarnings("wepo"), item => item.Contains("allomorph order decides", StringComparison.Ordinal));
    }
}
