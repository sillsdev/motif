using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// A sign vowel and its independent vowel are two phonemes with codes in two writing systems, one natural class, one rule and
/// environments that write the codes. Merging the sign into the vowel keeps every one of those valid; retiring a phoneme needs
/// that nothing uses it.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class MergeAndRetirePhonemeUsersTests(MergeAndRetirePhonemeUsersTests.SharedMergeAndRetireCache shared)
    : IClassFixture<MergeAndRetirePhonemeUsersTests.SharedMergeAndRetireCache>
{
    private const string SignScript = "ா";
    private const string VowelScript = "ஆ";
    private const string Pulli = "்";

    /// <summary>One initialized project cache with ta-Latn added once and reset between tests.</summary>
    public sealed class SharedMergeAndRetireCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly int _scriptWs;
        private readonly int _latinWs;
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

        public SharedMergeAndRetireCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                var add = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                    AddVernacularWritingSystemComposer.Build(_cache, new("ta-Latn", null)));
                ProposalApplier.Apply(_cache, add, ScratchDryRun.Of(_cache, add).Anchor, "motif-tests", "",
                    SIL.Motif.Contract.Requests.ApplyModes.Person);
                _scriptWs = _cache.DefaultVernWs;
                _latinWs = _cache.WritingSystemFactory.GetWsFromStr("ta-Latn");

                // Seed canonical PhonemeSetsOS[0] boundary markers once so Reset() is order-independent.
                SoundSystemComposerTests.ExecuteHandlers(_cache, AuthorPhonemeComposer.Build(_cache, new("seed", ["seed"])));
                NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
                {
                    foreach (var phoneme in _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.ToArray())
                        phoneme.Delete();
                });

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
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (LcmCache Cache, int Script, int Latin) AcquireClean()
        {
            Reset();
            return (_cache, _scriptWs, _latinWs);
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

            if (rules.Length == 0 && environments.Length == 0 && contexts.Length == 0 &&
                naturalClasses.Length == 0 && prohibitions.Length == 0 && wordforms.Length == 0 &&
                entries.Length == 0 && slots.Length == 0 && classes.Length == 0 &&
                partsOfSpeech.Length == 0 && phonemes.Length == 0 && markers.Length == 0 &&
                msFeatures.Length == 0 && phFeatures.Length == 0)
                return;

            // Keep newly created phoneme sets alive with standard boundary markers after clearing extras.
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
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private sealed record Fixture(LcmCache Cache, int Script, int Latin, IPhPhoneme Sign, IPhPhoneme Vowel, IPhPhoneme K,
        IPhPhoneme PulliPhoneme, IPhNCSegments Class, IPhSegmentRule Rule, IPhEnvironment SignEnvironment, IPhEnvironment PulliEnvironment);

    private Fixture Project()
    {
        var (cache, script, latin) = shared.AcquireClean();
        var services = cache.ServiceLocator;
        IPhPhoneme Make(IPhPhonemeSet set, string name, string scriptCode, string? latinCode)
        {
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            phoneme.Name.set_String(script, TsStringUtils.MakeString(name, script));
            var code = phoneme.CodesOS.FirstOrDefault() ?? services.GetInstance<IPhCodeFactory>().Create();
            if (code.Owner is null) phoneme.CodesOS.Add(code);
            code.Representation.set_String(script, TsStringUtils.MakeString(scriptCode, script));
            if (latinCode is not null) code.Representation.set_String(latin, TsStringUtils.MakeString(latinCode, latin));
            return phoneme;
        }
        IPhPhoneme sign = null!, vowel = null!, k = null!, pulli = null!;
        IPhNCSegments naturalClass = null!;
        IPhEnvironment signEnvironment = null!, pulliEnvironment = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            if (data.PhonemeSetsOS.Count == 0) data.PhonemeSetsOS.Add(services.GetInstance<IPhPhonemeSetFactory>().Create());
            var set = data.PhonemeSetsOS[0];
            vowel = Make(set, "vowel aa", VowelScript, "ā");
            sign = Make(set, "sign aa", SignScript, "ā");
            k = Make(set, "k", "க", "k");
            pulli = Make(set, "pulli", Pulli, null);
            naturalClass = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(naturalClass);
            naturalClass.Abbreviation.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("V", cache.DefaultAnalWs));
            naturalClass.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Vowels", cache.DefaultAnalWs));
            naturalClass.SegmentsRC.Add(sign);
            signEnvironment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(signEnvironment);
            signEnvironment.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("after sign", cache.DefaultAnalWs));
            signEnvironment.StringRepresentation = TsStringUtils.MakeString($"/ க {SignScript} _ #", script);
            pulliEnvironment = services.GetInstance<IPhEnvironmentFactory>().Create();
            data.EnvironmentsOS.Add(pulliEnvironment);
            pulliEnvironment.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("before pulli", cache.DefaultAnalWs));
            pulliEnvironment.StringRepresentation = TsStringUtils.MakeString($"/ _ {Pulli}", script);
        });
        var rule = ComposeRule(cache, sign, k);
        return new(cache, script, latin, sign, vowel, k, pulli, naturalClass, rule, signEnvironment, pulliEnvironment);
    }

    private static IPhSegmentRule ComposeRule(LcmCache cache, IPhPhoneme input, IPhPhoneme output)
    {
        var operations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("sign becomes k",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(input))], [new(Phoneme: Id(output))],
            [new(Phoneme: Id(output))], [new(Phoneme: Id(output))]));
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().Single();
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);

    private static string[] Codes(IPhPhoneme phoneme, int ws) =>
        phoneme.CodesOS.Select(code => code.Representation.get_String(ws)?.Text ?? string.Empty).ToArray();

    [Fact]
    public void MergingAUsedSignPhonemeIntoItsVowelMovesTheCodesRepointsTheUsersAndDropsTheDuplicate()
    {
        var f = Project();
        var cache = f.Cache;
        var phonemeCount = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Count;
        var signId = f.Sign.Guid;

        var users = MergePhonemeComposer.ReadAffectedUsers(cache, new(Id(f.Sign), Id(f.Vowel)));
        SoundSystemComposerTests.ExecuteHandlers(cache, MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));

        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(signId, out _));
        Assert.Equal(phonemeCount - 1, cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Count);
        Assert.Equal([VowelScript, SignScript], Codes(f.Vowel, f.Script));
        Assert.Equal(["ā", string.Empty], Codes(f.Vowel, f.Latin));
        Assert.Equal(f.Vowel, Assert.Single(f.Class.SegmentsRC));
        var contexts = f.Rule.StrucDescOS.OfType<IPhSimpleContextSeg>().ToArray();
        Assert.Contains(contexts, context => context.FeatureStructureRA == f.Vowel);
        Assert.DoesNotContain(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC, p => p.Guid == signId);
        Assert.Contains(users, item => item.Kind == "natural-class" && item.Id == Id(f.Class).Value);
        Assert.Contains(users, item => item.Kind == "rule" && item.Id == Id(f.Rule).Value);
        Assert.Contains(users, item => item.Kind == MergePhonemeComposer.CodesDroppedKind
            && item.Where!.Contains("ta-Latn: " + "\u0101".Normalize(System.Text.NormalizationForm.FormD)));
        Assert.Contains(users, item => item.Kind == MergePhonemeComposer.CodesMovedKind
            && item.Where!.Contains($"{cache.WritingSystemFactory.GetStrFromWs(f.Script)}: {SignScript}"));
    }

    [Fact]
    public void TheEnvironmentTextStaysAndEveryCodeInItResolvesToItsOwningPhoneme()
    {
        var f = Project();
        var cache = f.Cache;
        var before = f.SignEnvironment.StringRepresentation.Text;

        SoundSystemComposerTests.ExecuteHandlers(cache, MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));

        Assert.Equal(before, f.SignEnvironment.StringRepresentation.Text);
        var index = PhonemeEnvironmentSegmenter.Index(cache, f.Script, f.Script);
        var segmented = PhonemeEnvironmentSegmenter.Segment(cache, before, index);
        Assert.Null(segmented.Error);
        Assert.Equal([f.K, f.Vowel], segmented.Left.Where(piece => piece.Kind == "phoneme").Select(piece => piece.Phoneme));
    }

    [Fact]
    public void MergingAPhonemeIntoItselfIsRefused()
    {
        var f = Project();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            MergePhonemeComposer.Build(f.Cache, new(Id(f.Sign), Id(f.Sign))));

        Assert.StartsWith(MergePhonemeComposer.Same, refusal.Message);
    }

    [Fact]
    public void RetiringAnUnusedPhonemeRemovesIt()
    {
        var f = Project();
        var cache = f.Cache;
        SoundSystemComposerTests.ExecuteHandlers(cache, MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment));
        var pulliId = f.PulliPhoneme.Guid;

        SoundSystemComposerTests.ExecuteHandlers(cache, RetirePhonemeComposer.Build(cache, new(Id(f.PulliPhoneme))));

        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(pulliId, out _));
    }

    [Fact]
    public void RetiringAUsedPhonemeIsRefusedAndListsEveryUser()
    {
        var f = Project();

        var refusal = Assert.Throws<RetirePhonemeRefusal>(() => RetirePhonemeComposer.Build(f.Cache, new(Id(f.Sign))));

        Assert.Equal(RefusalCodes.PhonemeRetireInUse, refusal.Code);
        Assert.Contains(Id(f.Class).Value, refusal.Facts["objects"]);
        Assert.Contains("Next:", refusal.Message);
        Assert.Contains($"natural-class {Id(f.Class).Value} Vowels", refusal.Message);
        Assert.Contains($"rule {Id(f.Rule).Value} sign becomes k", refusal.Message);
        Assert.Contains($"environment {Id(f.SignEnvironment).Value} after sign", refusal.Message);
    }

    [Fact]
    public void ACodeThatOnlyAnEnvironmentStringWritesStillBlocksTheRetire()
    {
        var f = Project();

        var refusal = Assert.Throws<RetirePhonemeRefusal>(() => RetirePhonemeComposer.Build(f.Cache, new(Id(f.PulliPhoneme))));

        Assert.Equal(RefusalCodes.PhonemeRetireInUse, refusal.Code);
        Assert.Contains($"environment {Id(f.PulliEnvironment).Value} before pulli", refusal.Message);
        Assert.DoesNotContain("natural-class", refusal.Message);
    }

    [Fact]
    public void DropReferencesStagesEachRemovalAsAVisibleOperationAndThenRetires()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => f.Class.SegmentsRC.Add(f.K));
        var rule = AddRule(cache, "k after sign", input: f.K, output: f.K, left: [f.Sign, f.K], right: [f.K]);
        var signId = f.Sign.Guid;

        var operations = RetirePhonemeComposer.Build(cache, new(Id(f.Sign), DropReferences: true));
        var changes = RetirePhonemeComposer.DropChanges(cache, new(Id(f.Sign), DropReferences: true));

        Assert.Contains(operations, op => op.Kind == "grammar/phNCSegments/removeRefSegments" && op.Target == Id(f.Class));
        Assert.Contains(operations, op => op.Kind == "grammar/phEnvironment/setStringRepresentation" && op.Target == Id(f.SignEnvironment));
        Assert.Contains(operations, op => op.Kind == "grammar/phSegmentRule/deleteContexts");
        Assert.Equal("grammar/phPhonemeSet/deletePhonemes", operations[^1].Kind);
        SoundSystemComposerTests.Execute(cache, operations);

        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(signId, out _));
        Assert.Equal(f.K, Assert.Single(f.Class.SegmentsRC));
        var classChange = Assert.Single(changes, item => item.Kind == "natural-class-drops");
        Assert.Equal(Id(f.Class).Value, classChange.Id);
        Assert.Equal([$"[{SignScript} க]", "[க]"], classChange.Where);
        var ruleChange = Assert.Single(changes, item => item.Kind == "rule-drops");
        Assert.Equal(Id(rule).Value, ruleChange.Id);
        Assert.Contains("left context", ruleChange.Name);
        Assert.Equal(["க -> க / " + SignScript + " க _ க", "க -> க / க _ க"], ruleChange.Where!.Select(text => text.Replace("  ", " ")));
        var environmentChange = Assert.Single(changes, item => item.Kind == "environment-drops");
        Assert.Equal(Id(f.SignEnvironment).Value, environmentChange.Id);
        Assert.Equal([$"/ க {SignScript} _ #".Normalize(System.Text.NormalizationForm.FormD), "/ க _ #".Normalize(System.Text.NormalizationForm.FormD)],
            environmentChange.Where!.Select(text => text.Normalize(System.Text.NormalizationForm.FormD)));
        Assert.Equal("/ க _ #".Normalize(System.Text.NormalizationForm.FormD), f.SignEnvironment.StringRepresentation.Text);
        var read = PhonologicalRuleReader.Read(rule)!;
        Assert.Equal([Id(f.K)], read.Left.Select(context => context.Phoneme!.Value));
    }

    [Fact]
    public void DropReferencesDeletesARuleWhoseWholeInputIsThePhonemeAndListsItsTextBefore()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment);
            f.Class.SegmentsRC.Add(f.K);
        });
        var ruleId = f.Rule.Guid;

        var operations = RetirePhonemeComposer.Build(cache, new(Id(f.Sign), DropReferences: true));
        var changes = RetirePhonemeComposer.DropChanges(cache, new(Id(f.Sign), DropReferences: true));

        Assert.Contains(operations, op => op.Kind == "grammar/phPhonData/deletePhonRules" && op.Target == Id(f.Rule));
        var change = Assert.Single(changes, item => item.Kind == "rule-deletions");
        Assert.Equal(Id(f.Rule).Value, change.Id);
        Assert.Contains("sign becomes k", change.Name);
        Assert.Equal([$"{SignScript} -> க / க _ க"], change.Where);
        SoundSystemComposerTests.Execute(cache, operations);
        Assert.False(cache.ServiceLocator.ObjectRepository.TryGetObject(ruleId, out _));
    }

    [Fact]
    public void DropReferencesRefusesARuleWhoseContextWouldBeEmptyAndNamesIt()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment);
            f.Class.SegmentsRC.Add(f.K);
        });
        var rule = AddRule(cache, "k after sign", input: f.K, output: f.K, left: [f.Sign], right: [f.K]);

        var refusal = Assert.Throws<RetirePhonemeRefusal>(() =>
            RetirePhonemeComposer.Build(cache, new(Id(f.Sign), DropReferences: true)));

        Assert.Equal(RefusalCodes.PhonemeRetireDropRefused, refusal.Code);
        Assert.Contains(Id(rule).Value, refusal.Facts["objects"]);
        Assert.Contains("left context", refusal.Message);
        Assert.Contains("Next:", refusal.Message);
    }

    [Fact]
    public void DropReferencesRefusesAnEnvironmentWhoseSideWouldHoldOnlyBoundaries()
    {
        var f = Project();

        var refusal = Assert.Throws<RetirePhonemeRefusal>(() =>
            RetirePhonemeComposer.Build(f.Cache, new(Id(f.PulliPhoneme), DropReferences: true)));

        Assert.Equal(RefusalCodes.PhonemeRetireDropRefused, refusal.Code);
        Assert.Contains($"environment {Id(f.PulliEnvironment).Value} before pulli", refusal.Message);
        Assert.Contains("right side", refusal.Message);
    }

    [Fact]
    public void DropReferencesListsAnInputAndOutputItemDroppedFromAMultiItemSideWithTheRuleBeforeAndAfter()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment);
            f.Class.SegmentsRC.Add(f.K);
        });
        SoundSystemComposerTests.ExecuteHandlers(cache, AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("pair",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(f.Sign)), new(Phoneme: Id(f.K))],
            [new(Phoneme: Id(f.K)), new(Phoneme: Id(f.Sign))], [new(Phoneme: Id(f.K))], [new(Phoneme: Id(f.K))])));
        var rule = cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().Single();

        var changes = RetirePhonemeComposer.DropChanges(cache, new(Id(f.Sign), DropReferences: true));

        var change = Assert.Single(changes, item => item.Kind == "rule-drops");
        Assert.Equal(Id(rule).Value, change.Id);
        Assert.Contains("input", change.Name);
        Assert.Contains("output", change.Name);
        Assert.Equal([$"{SignScript} க -> க {SignScript} / க _ க", "க -> க / க _ க"], change.Where);
    }

    [Fact]
    public void DropReferencesRefusesANaturalClassLeftWithNoMembersAndNamesTheClassAndItsUsers()
    {
        var f = Project();
        var cache = f.Cache;
        IPhEnvironment user = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.PulliEnvironment);
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Remove(f.SignEnvironment);
            user = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(user);
            user.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("after vowels", cache.DefaultAnalWs));
            user.StringRepresentation = TsStringUtils.MakeString("/ [V] _", f.Script);
        });

        var refusal = Assert.Throws<RetirePhonemeRefusal>(() =>
            RetirePhonemeComposer.Build(cache, new(Id(f.Sign), DropReferences: true)));

        Assert.Equal(RefusalCodes.PhonemeRetireDropRefused, refusal.Code);
        Assert.Contains($"natural-class {Id(f.Class).Value}", refusal.Message);
        Assert.Contains("no members", refusal.Message);
        Assert.Contains($"environment {Id(user).Value}", refusal.Message);
    }

    [Fact]
    public void DropReferencesRefusesAndNamesAnAffixProcessThatUsesThePhoneme()
    {
        var cache = shared.AcquireClean().Cache;
        var used = AffixProcessPhoneme(cache, "z");
        var other = AffixProcessPhoneme(cache, "y");
        var intent = new AuthorAffixProcessIntent(CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphInfix), "AFX",
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs), new(LexicalEntryMsaKind.Unclassified, Id(AffixCategory(cache))),
            [new("c", Phoneme: Id(other)), new("rest", Remaining: true)],
            [new(Copy: "c"), new(Insert: [Id(used)]), new(Copy: "rest")], "Synthetic process");
        SoundSystemComposerTests.ExecuteHandlers(cache, AuthorAffixProcessComposer.Build(cache, intent));

        var refusal = Assert.Throws<RetirePhonemeRefusal>(() =>
            RetirePhonemeComposer.Build(cache, new(Id(used), DropReferences: true)));

        Assert.Equal(RefusalCodes.PhonemeRetireDropRefused, refusal.Code);
        Assert.Contains("affix-process", refusal.Facts["objects"]);
        Assert.Contains("affix process", refusal.Message);
    }

    private static IPhPhoneme AffixProcessPhoneme(LcmCache cache, string name)
    {
        var operations = AuthorPhonemeComposer.Build(cache, new(name, [name]));
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        var created = operations.First(o => o.EntityId is not null && o.Kind is not
            (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or PhTerminalUnitCodesOperationKinds.Create));
        return (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(created.EntityId!.Value.ToGuid());
    }

    private static IPartOfSpeech AffixCategory(LcmCache cache)
    {
        IPartOfSpeech category = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
            category.Name.set_String(cache.DefaultAnalWs, "Synthetic category");
        });
        return category;
    }

    private static IPhSegmentRule AddRule(LcmCache cache, string name, IPhPhoneme input, IPhPhoneme output,
        IReadOnlyList<IPhPhoneme> left, IReadOnlyList<IPhPhoneme> right)
    {
        var operations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent(name,
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(input))], [new(Phoneme: Id(output))],
            left.Select(item => new EnvironmentContext(Phoneme: Id(item))).ToArray(),
            right.Select(item => new EnvironmentContext(Phoneme: Id(item))).ToArray()));
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().Single(rule => rule.Name.BestAnalysisAlternative.Text == name);
    }

    private static IPhSegmentRule AddClassRule(LcmCache cache, string name, IPhPhoneme input, IPhNCSegments rightClass)
    {
        var operations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent(name,
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(input))], [new(Phoneme: Id(input))],
            [], [new EnvironmentContext(NaturalClass: Id(rightClass))]));
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>().Single(rule => rule.Name.BestAnalysisAlternative.Text == name);
    }

    private static IPhNCSegments AddClass(LcmCache cache, string name, params IPhPhoneme[] members)
    {
        IPhNCSegments created = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            created = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(created);
            created.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
            created.Abbreviation.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name[..2], cache.DefaultAnalWs));
            foreach (var member in members) created.SegmentsRC.Add(member);
        });
        return created;
    }

    [Fact]
    public void MergingAClassMemberIntoAVowelListsTheClassRulesAndWarnsThatTheClassNowListsAnotherClassMember()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule));
        AddClass(cache, "AllVowels", f.Vowel, f.K);
        var rule = AddClassRule(cache, "before a sign", f.K, f.Class);

        var related = MergePhonemeComposer.ReadAffectedUsers(cache, new(Id(f.Sign), Id(f.Vowel)));

        var user = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Equal(Id(rule).Value, user.Id);
        Assert.Equal([$"uses class 'Vowels': before [{SignScript}], after [{VowelScript}]"], user.Where);
        var warning = Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Equal(Id(f.Class).Value, warning.Id);
        Assert.Contains("1 rule(s) use it", warning.Name);
        Assert.Equal([$"{VowelScript} is also in 'AllVowels'"], warning.Where);
        Assert.NotEmpty(MergePhonemeComposer.Build(cache, new(Id(f.Sign), Id(f.Vowel))));
    }

    [Fact]
    public void MergingIntoAVowelNoOtherClassListsGivesNoGrowthWarning()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule));
        AddClassRule(cache, "before a sign", f.K, f.Class);

        var related = MergePhonemeComposer.ReadAffectedUsers(cache, new(Id(f.Sign), Id(f.Vowel)));

        Assert.DoesNotContain(related, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
        Assert.Single(related, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
    }

    [Fact]
    public void RetiringAClassMemberWithDropReferencesListsTheClassRulesBeforeAndAfterWithoutAGrowthWarning()
    {
        var f = Project();
        var cache = f.Cache;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => f.Class.SegmentsRC.Add(f.K));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(f.Rule));
        var rule = AddClassRule(cache, "before a sign", f.K, f.Class);

        var changes = RetirePhonemeComposer.DropChanges(cache, new(Id(f.Sign), DropReferences: true));

        var user = Assert.Single(changes, item => item.Kind == NaturalClassMembershipChanges.ClassUserRuleKind);
        Assert.Equal(Id(rule).Value, user.Id);
        Assert.Equal([$"uses class 'Vowels': before [{SignScript} க], after [க]"], user.Where);
        Assert.DoesNotContain(changes, item => item.Kind == NaturalClassMembershipChanges.ClassGrowsKind);
    }

    [Fact]
    public void TheRetireIntentParserIsClosed()
    {
        var phoneme = CanonicalId.Mint();
        Assert.Equal(new RetirePhonemeIntent(phoneme), RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}"}""").RootElement));
        Assert.Equal(new RetirePhonemeIntent(phoneme, true), RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}","dropReferences":true}""").RootElement));
        Assert.Throws<ContractParseException>(() => RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}","dropReferences":"yes"}""").RootElement));
        Assert.Throws<ContractParseException>(() => RetirePhonemeIntentParser.Parse(
            JsonDocument.Parse($$"""{"phoneme":"{{phoneme.Value}}","force":true}""").RootElement));
        Assert.Throws<ContractParseException>(() => RetirePhonemeIntentParser.Parse(JsonDocument.Parse("{}").RootElement));
    }
}
