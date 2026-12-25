using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// FieldWorks holds a phoneme in three kinds of place: a segment natural class (<c>PhNCSegments.Segments</c>), a simple segment
/// context (<c>PhSimpleContextSeg.FeatureStructure</c>, which is a rule's input, output or environment and an affix process's input
/// part) and an inserted-phonemes step (<c>MoInsertPhones.Content</c>, an ordered sequence). A merge repoints every one, whichever
/// place or position in a step the source holds.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class MergePhonemeEveryPositionTests(MergePhonemeEveryPositionTests.SharedMergeCache shared)
    : IClassFixture<MergePhonemeEveryPositionTests.SharedMergeCache>
{
    /// <summary>One initialized project cache reset in memory before each test so composer checks avoid per-test file copies.</summary>
    public sealed class SharedMergeCache : IDisposable
    {
        private readonly LcmCache _cache;
        private readonly HashSet<Guid> _initialEntries;
        private readonly HashSet<Guid> _initialPartsOfSpeech;
        private readonly HashSet<Guid> _initialNaturalClasses;
        private readonly HashSet<Guid> _initialEnvironments;
        private readonly HashSet<Guid> _initialRules;
        private readonly HashSet<Guid> _initialContexts;
        private readonly HashSet<Guid> _initialPhonemeSets;
        private readonly HashSet<Guid> _initialPhonemes;

        public SharedMergeCache(PristineProjectFixture pristine)
        {
            _cache = pristine.NewScratch();
            try
            {
                var data = _cache.LangProject.PhonologicalDataOA;
                _initialEntries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                    .Select(item => item.Guid).ToHashSet();
                _initialPartsOfSpeech = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                    .Select(item => item.Guid).ToHashSet();
                _initialNaturalClasses = data.NaturalClassesOS.Select(item => item.Guid).ToHashSet();
                _initialEnvironments = data.EnvironmentsOS.Select(item => item.Guid).ToHashSet();
                _initialRules = data.PhonRulesOS.Select(item => item.Guid).ToHashSet();
                _initialContexts = data.ContextsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemeSets = data.PhonemeSetsOS.Select(item => item.Guid).ToHashSet();
                _initialPhonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
                    .Select(item => item.Guid).ToHashSet();
            }
            catch
            {
                if (!_cache.IsDisposed) _cache.Dispose();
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
            var contexts = data.ContextsOS.Where(item => !_initialContexts.Contains(item.Guid)).ToArray();
            var naturalClasses = data.NaturalClassesOS.Where(item => !_initialNaturalClasses.Contains(item.Guid)).ToArray();
            var environments = data.EnvironmentsOS.Where(item => !_initialEnvironments.Contains(item.Guid)).ToArray();
            var entries = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Where(item => !_initialEntries.Contains(item.Guid)).ToArray();
            var partsOfSpeech = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
                .Where(item => !_initialPartsOfSpeech.Contains(item.Guid)).ToArray();
            var extraPhonemeSets = data.PhonemeSetsOS.Where(item => !_initialPhonemeSets.Contains(item.Guid)).ToArray();
            var phonemes = data.PhonemeSetsOS
                .Where(set => _initialPhonemeSets.Contains(set.Guid))
                .SelectMany(set => set.PhonemesOC)
                .Where(item => !_initialPhonemes.Contains(item.Guid)).ToArray();

            if (rules.Length == 0 && contexts.Length == 0 && naturalClasses.Length == 0 &&
                environments.Length == 0 && entries.Length == 0 && partsOfSpeech.Length == 0 &&
                extraPhonemeSets.Length == 0 && phonemes.Length == 0)
                return;

            NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            {
                foreach (var item in rules) item.Delete();
                foreach (var item in contexts) item.Delete();
                foreach (var item in naturalClasses) item.Delete();
                foreach (var item in environments) item.Delete();
                foreach (var item in entries) item.Delete();
                foreach (var item in partsOfSpeech) item.Delete();
                // Keep any newly created phoneme set alive (with its standard boundary markers) and only clear its phonemes.
                foreach (var set in extraPhonemeSets)
                    foreach (var phoneme in set.PhonemesOC.ToArray())
                        phoneme.Delete();
                foreach (var item in phonemes) item.Delete();
            });
        }

        public void Dispose()
        {
            if (!_cache.IsDisposed) _cache.Dispose();
        }
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);

    private static CanonicalId ComposeDirect(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        var created = operations.First(o => o.EntityId is not null && o.Kind is not
            (PhPhonDataPhonemeSetsOperationKinds.Create or PhPhonemeSetBoundaryMarkersOperationKinds.Create or PhTerminalUnitCodesOperationKinds.Create));
        return created.EntityId!.Value;
    }

    private static IPhPhoneme Phoneme(LcmCache cache, string name) =>
        (IPhPhoneme)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(
            ComposeDirect(cache, AuthorPhonemeComposer.Build(cache, new(name, [name]))).ToGuid());

    private static IPartOfSpeech Category(LcmCache cache)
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

    // The composer writes one phoneme per inserted-phonemes step; the rest of each step is added after it.
    private static IMoInsertPhones[] Process(LcmCache cache, IPhPhoneme input, params IPhPhoneme[][] steps)
    {
        var intent = new AuthorAffixProcessIntent(CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphInfix), "AFX",
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs), new(LexicalEntryMsaKind.Unclassified, Id(Category(cache))),
            [new("c", Phoneme: Id(input)), new("rest", Remaining: true)],
            [new(Copy: "c"), .. steps.Select(step => new AffixProcessOutputStep(Insert: [Id(step[0])])), new(Copy: "rest")],
            "Synthetic process");
        var operations = AuthorAffixProcessComposer.Build(cache, intent);
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        var created = operations.Single(operation => operation.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm).EntityId!.Value;
        var process = (IMoAffixProcess)cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(created.ToGuid());
        var inserts = process.OutputOS.OfType<IMoInsertPhones>().ToArray();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var (insert, step) in inserts.Zip(steps))
                foreach (var phoneme in step.Skip(1))
                    insert.ContentRS.Add(phoneme);
        });
        return inserts;
    }

    private static Guid[] Content(IMoInsertPhones insert) => insert.ContentRS.Select(item => item.Guid).ToArray();

    public static TheoryData<int> SourcePositions => new() { 0, 1, 2 };

    [Theory]
    [MemberData(nameof(SourcePositions))]
    public void AnInsertStepKeepsItsOrderWhicheverPositionTheSourceHolds(int position)
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var b = Phoneme(cache, "b");
        var others = new[] { a, b };
        var insert = Process(cache, a, others.Take(position).Append(source).Concat(others.Skip(position)).ToArray()).Single();
        var expected = Content(insert).Select(guid => guid == source.Guid ? target.Guid : guid).ToArray();

        SoundSystemComposerTests.ExecuteHandlers(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        Assert.Equal(expected, Content(insert));
        Assert.Equal(position, insert.ContentRS.IndexOf(target));
    }

    [Fact]
    public void AnInsertStepThatHoldsOnlyTheSourceNamesTheTarget()
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var insert = Process(cache, Phoneme(cache, "a"), [source]).Single();

        SoundSystemComposerTests.ExecuteHandlers(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        Assert.Equal([target.Guid], Content(insert));
    }

    [Theory]
    [MemberData(nameof(SourcePositions))]
    public void AnInsertStepThatAlreadyHoldsTheTargetIsRefusedAtEveryPosition(int position)
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var others = new[] { a, target };
        Process(cache, a, others.Take(position).Append(source).Concat(others.Skip(position)).ToArray());

        var message = Assert.Throws<InvalidOperationException>(
            () => MergePhonemeComposer.Build(cache, new(Id(source), Id(target)))).Message;

        Assert.StartsWith(MergePhonemeComposer.InsertTwice, message);
    }

    [Fact]
    public void EveryPlaceTheSourceIsHeldNamesTheTargetAfterTheMerge()
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var b = Phoneme(cache, "b");
        var naturalClass = ComposeDirect(cache, AuthorNaturalClassComposer.Build(cache, new("Vowels", "V", [Id(a), Id(source)])));
        var ruleOperations = AuthorPhonologicalRuleComposer.Build(cache, new AuthorPhonologicalRuleIntent("o rule",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: Id(source))], [new(Phoneme: Id(source))],
            [new(Phoneme: Id(source))], [new(Phoneme: Id(source))]));
        SoundSystemComposerTests.ExecuteHandlers(cache, ruleOperations);
        var steps = Process(cache, source, [source, a, b], [a, source, b], [a, b, source]);
        var (first, middle, last) = (steps[0], steps[1], steps[2]);
        var process = (IMoAffixProcess)first.Owner;
        var sourceGuid = source.Guid;

        SoundSystemComposerTests.Execute(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.False(repository.TryGetObject(sourceGuid, out _));
        Assert.Contains(target, ((IPhNCSegments)repository.GetObject(naturalClass.ToGuid())).SegmentsRC);
        var rule = Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhRegularRule>());
        var contexts = rule.StrucDescOS.Concat(rule.RightHandSidesOS.SelectMany(rhs => new IPhPhonContext?[] { rhs.LeftContextOA, rhs.RightContextOA }
            .OfType<IPhPhonContext>())).Concat(rule.RightHandSidesOS.SelectMany(rhs => rhs.StrucChangeOS)).OfType<IPhSimpleContextSeg>().ToArray();
        Assert.True(contexts.Length >= 3, "input, left and right environment");
        Assert.All(contexts, context => Assert.Equal(target, context.FeatureStructureRA));
        Assert.Equal(target, ((IPhSimpleContextSeg)process.InputOS[0]).FeatureStructureRA);
        Assert.Equal([target.Guid, a.Guid, b.Guid], Content(first));
        Assert.Equal([a.Guid, target.Guid, b.Guid], Content(middle));
        Assert.Equal([a.Guid, b.Guid, target.Guid], Content(last));
    }

    [Fact]
    public void SeveralMergesOneAfterAnotherEachRepointThePositionTheyHold()
    {
        var cache = shared.AcquireClean();
        var t1 = Phoneme(cache, "u");
        var t2 = Phoneme(cache, "i");
        var t3 = Phoneme(cache, "e");
        var s1 = Phoneme(cache, "o");
        var s2 = Phoneme(cache, "y");
        var s3 = Phoneme(cache, "w");
        var insert = Process(cache, Phoneme(cache, "a"), [s1, s2, s3]).Single();

        foreach (var (source, target) in new[] { (s1, t1), (s2, t2), (s3, t3) })
            SoundSystemComposerTests.ExecuteHandlers(cache, MergePhonemeComposer.Build(cache, new(Id(source), Id(target))));

        Assert.Equal([t1.Guid, t2.Guid, t3.Guid], Content(insert));
    }
    [Fact]
    public void AnInsertStepThatHoldsTheSourceTwiceIsRefusedAsUnsupported()
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var insert = Process(cache, a, [a, source]).Single();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => insert.ContentRS.Add(source));

        var message = Assert.Throws<InvalidOperationException>(
            () => MergePhonemeComposer.Build(cache, new(Id(source), Id(target)))).Message;

        Assert.StartsWith(MergePhonemeComposer.Unsupported, message);
        Assert.Contains("more than once", message);
    }

    private static OperationEnvelope Replace(LcmCache cache, IPhPhoneme source, IPhPhoneme target) =>
        MergePhonemeComposer.Build(cache, new(Id(source), Id(target)))
            .Single(operation => operation.Kind == MoInsertPhonesReplaceOperationKinds.ReplaceRefContent);

    private static void Apply(LcmCache cache, OperationEnvelope operation) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationHandlerRegistry.Resolve(operation.Kind, "replace handler test").ApplyAndCaptureEffect(cache, operation, []));

    [Fact]
    public void TheReplaceHandlerRefusesAStepThatNoLongerHoldsTheMember()
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var b = Phoneme(cache, "b");
        var insert = Process(cache, a, [a, source, b]).Single();
        var replace = Replace(cache, source, target);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => insert.ContentRS.Remove(source));

        var message = Assert.Throws<InvalidOperationException>(() => Apply(cache, replace)).Message;

        Assert.Contains("no longer holds", message);
        Assert.Equal([a.Guid, b.Guid], Content(insert));
    }

    [Fact]
    public void TheReplaceHandlerRefusesAStepThatAlreadyHoldsTheReplacement()
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        var insert = Process(cache, a, [source, a]).Single();
        var replace = Replace(cache, source, target);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => insert.ContentRS.Add(target));

        var message = Assert.Throws<InvalidOperationException>(() => Apply(cache, replace)).Message;

        Assert.Contains("twice", message);
        Assert.Equal([source.Guid, a.Guid, target.Guid], Content(insert));
    }

    [Fact]
    public void AReplacementOfAPhonemeWithItselfIsRefusedWhenParsed()
    {
        var phoneme = CanonicalId.Mint().Value;
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new { member = phoneme, with = phoneme }));

        var message = Assert.Throws<ContractParseException>(() => MoInsertPhonesReplacePayload.Parse(payload.RootElement)).Message;

        Assert.Contains("replace nothing", message);
    }

    [Fact]
    public void TheMergeTakesEveryOperationIdFromTheInjectedMint()
    {
        var cache = shared.AcquireClean();
        var target = Phoneme(cache, "u");
        var source = Phoneme(cache, "o");
        var a = Phoneme(cache, "a");
        Process(cache, a, [a, source]);
        var minted = new List<CanonicalId>();
        Func<CanonicalId> Mint()
        {
            var next = 0;
            return () =>
            {
                var id = CanonicalId.FromGuid(new Guid(++next, 849, 0, new byte[8]));
                minted.Add(id);
                return id;
            };
        }

        var first = MergePhonemeComposer.Build(cache, new(Id(source), Id(target)), Mint());
        var firstMinted = minted.ToArray();
        minted.Clear();
        var second = MergePhonemeComposer.Build(cache, new(Id(source), Id(target)), Mint());

        Assert.Contains(first, operation => operation.Kind == MoInsertPhonesReplaceOperationKinds.ReplaceRefContent);
        Assert.All(first, operation => Assert.Contains(operation.OperationId, firstMinted));
        Assert.Equal(first.Select(operation => operation.OperationId), second.Select(operation => operation.OperationId));
    }
}
