using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComplexFormRefCreateBatchTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    private const string CreateKind = ComplexFormRefCreateOperationKinds.Create;

    [Fact]
    public void BatchedAndUnbatchedPathsMatchOnPersistedFieldsVirtualGettersNotificationsAndReload()
    {
        var ids = ScenarioIds.Create();
        var batchedResult = RunScenario(ids, batched: true);
        var unbatchedResult = RunScenario(ids, batched: false);

        AssertRefsEqual(unbatchedResult.Refs, batchedResult.Refs);
        AssertDictEqual(unbatchedResult.InSessionVirtuals, batchedResult.InSessionVirtuals);
        AssertRefsEqual(unbatchedResult.ReloadedRefs, batchedResult.ReloadedRefs);
        AssertDictEqual(unbatchedResult.ReloadedVirtuals, batchedResult.ReloadedVirtuals);
        AssertDictEqual(unbatchedResult.FinalVirtualNotifications, batchedResult.FinalVirtualNotifications);
    }

    [Fact]
    public void ApplyUndoAndRedoKeepIncomingRefsAndVirtualGettersExact()
    {
        using var cache = pristine.NewScratch();
        var ids = ScenarioIds.Create();
        SeedScenario(cache, ids);
        new FwDataProjectLoader().Save(cache);

        var beforeApply = ReadVirtuals(cache, ids);
        var proposal = new Proposal(
            new Dictionary<string, string> { ["lexical"] = "1.0" },
            CanonicalId.Mint(),
            null,
            BuildOperations(ids));

        var anchor = ScratchDryRun.Of(cache, proposal).Anchor;
        ProposalApplier.Apply(cache, proposal, anchor, "tester", "", ApplyModes.Person);

        var afterApply = ReadVirtuals(cache, ids);
        var afterApplyRefs = ReadRefs(cache, ids);
        Assert.NotEmpty(afterApplyRefs);
        Assert.Equal(3, afterApply["stem:ComplexFormEntries"].Length);
        Assert.Equal(3, afterApply["stem:AllSubentries"].Length);
        Assert.Equal(1, afterApply["sense:ComplexFormEntries"].Length);

        cache.ActionHandlerAccessor.Undo();
        Assert.Empty(ReadRefs(cache, ids));
        AssertDictEqual(beforeApply, ReadVirtuals(cache, ids));

        cache.ActionHandlerAccessor.Redo();
        AssertRefsEqual(afterApplyRefs, ReadRefs(cache, ids));
        AssertDictEqual(afterApply, ReadVirtuals(cache, ids));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckComponentRefusesComplexAndVariantCyclesWithMatchingRefusalCodes(bool batched)
    {
        using var cache = pristine.NewScratch();
        ILexEntry entryA = null!, entryB = null!, entryC = null!;
        ILexSense senseB = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            entryA = MakeEntry(cache, Guid.NewGuid(), "alpha");
            entryB = MakeEntry(cache, Guid.NewGuid(), "beta");
            entryC = MakeEntry(cache, Guid.NewGuid(), "gamma");
            senseB = MakeSense(cache, Guid.NewGuid(), entryB, "b-gloss");
        });

        var complexCycle = CreateComplexRefOp(entryA, entryB, CanonicalId.Mint());
        var first = CreateComplexRefOp(entryB, entryA, CanonicalId.Mint());
        RunInUow(cache, batched, () => ApplyOp(cache, first));
        var complexError = Assert.ThrowsAny<ProposalRefusalException>(() => RunInUow(cache, batched, () => ApplyOp(cache, complexCycle)));
        Assert.Equal(RefusalCodes.VariantCycle, complexError.Code);

        // Variant-bridged cycle: C is a variant of A, so adding C to A is refused like LibLCM.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var variantRef = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            entryC.EntryRefsOS.Add(variantRef);
            variantRef.RefType = LexEntryRefTags.krtVariant;
            variantRef.ComponentLexemesRS.Add(entryA);
        });
        var variantCycle = CreateComplexRefOp(entryA, entryC, CanonicalId.Mint());
        var variantError = Assert.ThrowsAny<ProposalRefusalException>(() => RunInUow(cache, batched, () => ApplyOp(cache, variantCycle)));
        Assert.Equal(RefusalCodes.VariantInvalidComponent, variantError.Code);

        // Sense-target variant cycle: entryB is a variant of senseB on entryB (use fresh entryD -> senseB).
        ILexEntry entryD = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            entryD = MakeEntry(cache, Guid.NewGuid(), "delta");
            var variantRef = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            entryD.EntryRefsOS.Add(variantRef);
            variantRef.RefType = LexEntryRefTags.krtVariant;
            variantRef.ComponentLexemesRS.Add(senseB);
        });
        var senseVariantCycle = CreateComplexRefOp(entryB, entryD, CanonicalId.Mint());
        var senseVariantError = Assert.ThrowsAny<ProposalRefusalException>(() => RunInUow(cache, batched, () => ApplyOp(cache, senseVariantCycle)));
        Assert.Equal(RefusalCodes.VariantInvalidComponent, senseVariantError.Code);
    }

    [Fact]
    public void CheckComponentHandlesDiamondDagWithoutExponentialTraversal()
    {
        using var cache = pristine.NewScratch();
        const int layers = 24;
        var entries = new List<ILexEntry>();
        ILexEntry root = null!, tip = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            root = MakeEntry(cache, Guid.NewGuid(), "root");
            entries.Add(root);
            var prevA = root;
            var prevB = root;
            for (var layer = 0; layer < layers; layer++)
            {
                var nextA = MakeEntry(cache, Guid.NewGuid(), $"a{layer}");
                var nextB = MakeEntry(cache, Guid.NewGuid(), $"b{layer}");
                Link(cache, nextA, LexEntryRefTags.krtComplexForm, prevA, prevB);
                Link(cache, nextB, LexEntryRefTags.krtVariant, prevA, prevB);
                prevA = nextA;
                prevB = nextB;
            }
            tip = MakeEntry(cache, Guid.NewGuid(), "tip");
            Link(cache, tip, LexEntryRefTags.krtComplexForm, prevA, prevB);
        });

        // Adding root as component of tip is valid (no cycle); adding tip as component of root is a cycle.
        var stopwatch = Stopwatch.StartNew();
        var cycleOp = CreateComplexRefOp(root, tip, CanonicalId.Mint());
        var error = Assert.ThrowsAny<ProposalRefusalException>(() => RunInUow(cache, batched: true, () => ApplyOp(cache, cycleOp)));
        stopwatch.Stop();

        output.WriteLine($"Diamond DAG ({layers} layers) cycle check: {stopwatch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(RefusalCodes.VariantCycle, error.Code);
    }

    [Fact]
    public void FiveHundredSharedComponentComplexFormsEmitOneConsolidatedVirtualFlushInBatch()
    {
        const int count = 500;
        using var cache = pristine.NewScratch();
        ILexEntry stem = null!;
        var complexForms = new List<ILexEntry>(count);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            stem = MakeEntry(cache, Guid.NewGuid(), "stem");
            for (var i = 0; i < count; i++)
                complexForms.Add(MakeEntry(cache, Guid.NewGuid(), $"cf-{i:D4}"));
        });

        var operations = complexForms
            .Select(entry => CreateComplexRefOp(entry, stem, CanonicalId.Mint(), includePrimary: true, includeShow: true))
            .ToArray();

        var spy = new VirtualNotifySpy(cache);
        var applySw = new Stopwatch();
        var flushSw = new Stopwatch();
        cache.DomainDataByFlid.AddNotification(spy);
        try
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                using var batch = DeferredWrites.Begin(cache);
                var touched = new List<CanonicalId>();
                applySw.Start();
                foreach (var op in operations)
                    ComplexFormRefCreateHandler.Instance.ApplyAndCaptureEffect(cache, op, touched);
                applySw.Stop();
                flushSw.Start();
                batch.Complete();
                flushSw.Stop();
            });
        }
        finally
        {
            cache.DomainDataByFlid.RemoveNotification(spy);
        }

        output.WriteLine(
            $"500 shared-component complex forms: apply={applySw.Elapsed.TotalMilliseconds:F1} ms, " +
            $"flush={flushSw.Elapsed.TotalMilliseconds:F1} ms, " +
            $"total={(applySw.Elapsed + flushSw.Elapsed).TotalMilliseconds:F1} ms, {spy.TotalEvents} virtual notifications");
        Assert.Equal(6, spy.TotalEvents);
        var entryRefRepo = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>();
        Assert.Equal(count, stem.ComplexFormEntries.Count());
        Assert.Equal(count, AllSubentriesOf(entryRefRepo, stem).Count());
        Assert.Equal(count, stem.VisibleComplexFormEntries.Count());
        Assert.Equal(count, stem.VisibleComplexFormBackRefs.Count());
        Assert.Empty(stem.ComplexFormsNotSubentries);
    }

    private ScenarioSnapshot RunScenario(ScenarioIds ids, bool batched)
    {
        var loader = new FwDataProjectLoader();
        string path;
        Dictionary<string, RefSnapshot> refs;
        Dictionary<string, Guid[]> inSessionVirtuals;
        Dictionary<string, Guid[]> finalVirtualNotifications;

        using (var cache = pristine.NewScratch())
        {
            path = cache.ProjectId.Path;
            SeedScenario(cache, ids);
            var spy = new VirtualNotifySpy(cache);
            var operations = BuildOperations(ids);

            cache.DomainDataByFlid.AddNotification(spy);
            try
            {
                RunInUow(cache, batched, () =>
                {
                    foreach (var op in operations) ApplyOp(cache, op);
                });
            }
            finally
            {
                cache.DomainDataByFlid.RemoveNotification(spy);
            }

            refs = ReadRefs(cache, ids);
            inSessionVirtuals = ReadVirtuals(cache, ids);
            finalVirtualNotifications = spy.Snapshot(ids);
            loader.Save(cache);
        }

        using var reloaded = loader.LoadCache(path);
        return new ScenarioSnapshot(
            refs,
            inSessionVirtuals,
            ReadRefs(reloaded, ids),
            ReadVirtuals(reloaded, ids),
            finalVirtualNotifications);
    }

    private static void SeedScenario(LcmCache cache, ScenarioIds ids)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var stem = MakeEntry(cache, ids.Stem, "stem");
            MakeSense(cache, ids.Sense, stem, "stem-sense");
            MakeEntry(cache, ids.Affix, "affix");
            var cf1 = MakeEntry(cache, ids.CfMulti, "zeta-multi");
            MakeEntry(cache, ids.CfSense, "alpha-sense");
            var cf3 = MakeEntry(cache, ids.CfDerivation, "mid-deriv");
            MakeEntry(cache, ids.CfShared, "beta-shared");

            // Add a VirtualOrdering on stem to exercise VO ordering parity without O(k^2) scans.
            var vo = cache.ServiceLocator.GetInstance<IVirtualOrderingFactory>().Create();
            vo.SourceRA = stem;
            vo.Field = "VisibleComplexFormEntries";
            vo.ItemsRS.Add(cf3);
            vo.ItemsRS.Add(cf1);
        });
    }

    private static OperationEnvelope[] BuildOperations(ScenarioIds ids)
    {
        var derivation = CanonicalId.FromGuid(LexEntryTypeTags.kguidLexTypDerivation);
        return
        [
            // Multi-component complex form with default ShowComplexFormsIn (components).
            new OperationEnvelope(ids.Op1, CreateKind,
                entityId: CanonicalId.FromGuid(ids.RefMulti), target: CanonicalId.FromGuid(ids.CfMulti),
                after: JsonSerializer.SerializeToElement(new
                {
                    complexTypes = Array.Empty<string>(),
                    components = new[] { CanonicalId.FromGuid(ids.Stem).Value, CanonicalId.FromGuid(ids.Affix).Value },
                    primaryLexemes = new[] { CanonicalId.FromGuid(ids.Stem).Value },
                    hideMinorEntry = false
                })),
            // Sense-component complex form with explicit ShowComplexFormsIn.
            new OperationEnvelope(ids.Op2, CreateKind,
                entityId: CanonicalId.FromGuid(ids.RefSense), target: CanonicalId.FromGuid(ids.CfSense),
                after: JsonSerializer.SerializeToElement(new
                {
                    complexTypes = Array.Empty<string>(),
                    components = new[] { CanonicalId.FromGuid(ids.Sense).Value, CanonicalId.FromGuid(ids.Affix).Value },
                    primaryLexemes = new[] { CanonicalId.FromGuid(ids.Sense).Value },
                    showComplexFormsIn = new[] { CanonicalId.FromGuid(ids.Sense).Value, CanonicalId.FromGuid(ids.Affix).Value },
                    hideMinorEntry = true
                })),
            // Derivation with primaryLexemes=[stem] and explicit empty showComplexFormsIn=[].
            new OperationEnvelope(ids.Op3, CreateKind,
                entityId: CanonicalId.FromGuid(ids.RefDerivation), target: CanonicalId.FromGuid(ids.CfDerivation),
                after: JsonSerializer.SerializeToElement(new
                {
                    complexTypes = new[] { derivation.Value },
                    components = new[] { CanonicalId.FromGuid(ids.Stem).Value },
                    primaryLexemes = new[] { CanonicalId.FromGuid(ids.Stem).Value },
                    showComplexFormsIn = Array.Empty<string>()
                })),
            // Non-primary shared component (tests ComplexFormsNotSubentries).
            new OperationEnvelope(ids.Op4, CreateKind,
                entityId: CanonicalId.FromGuid(ids.RefShared), target: CanonicalId.FromGuid(ids.CfShared),
                after: JsonSerializer.SerializeToElement(new
                {
                    complexTypes = Array.Empty<string>(),
                    components = new[] { CanonicalId.FromGuid(ids.Stem).Value },
                    primaryLexemes = Array.Empty<string>(),
                    showComplexFormsIn = new[] { CanonicalId.FromGuid(ids.Stem).Value }
                }))
        ];
    }

    private static void RunInUow(LcmCache cache, bool batched, Action action)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            if (!batched)
            {
                action();
                return;
            }
            using var batch = DeferredWrites.Begin(cache);
            action();
            batch.Complete();
        });
    }

    private static void ApplyOp(LcmCache cache, OperationEnvelope op) =>
        ComplexFormRefCreateHandler.Instance.ApplyAndCaptureEffect(cache, op, []);

    private static OperationEnvelope CreateComplexRefOp(ILexEntry owner, ILexEntry component, CanonicalId refId,
        bool includePrimary = false, bool includeShow = false) =>
        new(CanonicalId.Mint(), CreateKind, entityId: refId, target: CanonicalId.FromGuid(owner.Guid),
            after: JsonSerializer.SerializeToElement(new
            {
                complexTypes = Array.Empty<string>(),
                components = new[] { CanonicalId.FromGuid(component.Guid).Value },
                primaryLexemes = includePrimary ? new[] { CanonicalId.FromGuid(component.Guid).Value } : Array.Empty<string>(),
                showComplexFormsIn = includeShow ? new[] { CanonicalId.FromGuid(component.Guid).Value } : Array.Empty<string>()
            }));

    private static ILexEntry MakeEntry(LcmCache cache, Guid guid, string form)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(guid,
            cache.LangProject.LexDbOA);
        var lexForm = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.LexemeFormOA = lexForm;
        lexForm.Form.VernacularDefaultWritingSystem = TsStringUtils.MakeString(form, cache.DefaultVernWs);
        return entry;
    }

    private static ILexSense MakeSense(LcmCache cache, Guid guid, ILexEntry owner, string gloss)
    {
        var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(guid, owner);
        sense.Gloss.AnalysisDefaultWritingSystem = TsStringUtils.MakeString(gloss, cache.DefaultAnalWs);
        return sense;
    }

    private static void Link(LcmCache cache, ILexEntry owner, int refType, params ILexEntry[] components)
    {
        var ler = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
        owner.EntryRefsOS.Add(ler);
        ler.RefType = refType;
        var setProperty = typeof(LcmCache).Assembly.GetType("SIL.LCModel.ICmObjectInternal")!
            .GetMethod("SetProperty", [typeof(int), typeof(Guid[]), typeof(bool)])!;
        setProperty.Invoke(ler, [LexEntryRefTags.kflidComponentLexemes, components.Select(c => c.Guid).ToArray(), false]);
    }

    private static Dictionary<string, RefSnapshot> ReadRefs(LcmCache cache, ScenarioIds ids)
    {
        var repo = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var result = new Dictionary<string, RefSnapshot>(StringComparer.Ordinal);
        foreach (var (name, guid) in ids.Refs)
        {
            if (!repo.TryGetObject(guid, out var found) || found is not ILexEntryRef ler) continue;
            result[name] = new RefSnapshot(
                ler.RefType,
                ler.HideMinorEntry,
                ler.ComplexEntryTypesRS.Select(x => x.Guid).ToArray(),
                ler.ComponentLexemesRS.Select(x => x.Guid).ToArray(),
                ler.PrimaryLexemesRS.Select(x => x.Guid).ToArray(),
                ler.ShowComplexFormsInRS.Select(x => x.Guid).ToArray());
        }
        return result;
    }

    private static Dictionary<string, Guid[]> ReadVirtuals(LcmCache cache, ScenarioIds ids)
    {
        var repo = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var entryRepo = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var entryRefRepo = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>();
        var stem = (ILexEntry)repo.GetObject(ids.Stem);
        var affix = (ILexEntry)repo.GetObject(ids.Affix);
        var sense = (ILexSense)repo.GetObject(ids.Sense);

        return new(StringComparer.Ordinal)
        {
            ["stem:ComplexFormEntries"] = stem.ComplexFormEntries.Select(x => x.Guid).ToArray(),
            ["stem:Subentries"] = entryRepo.GetSubentries(stem).Select(x => x.Guid).ToArray(),
            ["stem:AllSubentries"] = AllSubentriesOf(entryRefRepo, stem).Select(x => x.Guid).Order().ToArray(),
            ["stem:VisibleComplexFormEntries"] = stem.VisibleComplexFormEntries.Select(x => x.Guid).ToArray(),
            ["stem:VisibleComplexFormBackRefs"] = stem.VisibleComplexFormBackRefs.Select(x => x.Guid).ToArray(),
            ["stem:ComplexFormsNotSubentries"] = stem.ComplexFormsNotSubentries.Select(x => x.Guid).ToArray(),
            ["stem:ReferringObjects"] = stem.ReferringObjects.OfType<ILexEntryRef>().Select(x => x.Guid).Order().ToArray(),
            ["affix:ComplexFormEntries"] = affix.ComplexFormEntries.Select(x => x.Guid).ToArray(),
            ["affix:Subentries"] = entryRepo.GetSubentries(affix).Select(x => x.Guid).ToArray(),
            ["affix:AllSubentries"] = AllSubentriesOf(entryRefRepo, affix).Select(x => x.Guid).Order().ToArray(),
            ["affix:VisibleComplexFormEntries"] = affix.VisibleComplexFormEntries.Select(x => x.Guid).ToArray(),
            ["affix:VisibleComplexFormBackRefs"] = affix.VisibleComplexFormBackRefs.Select(x => x.Guid).ToArray(),
            ["affix:ComplexFormsNotSubentries"] = affix.ComplexFormsNotSubentries.Select(x => x.Guid).ToArray(),
            ["sense:ComplexFormEntries"] = sense.ComplexFormEntries.Select(x => x.Guid).ToArray(),
            ["sense:Subentries"] = entryRepo.GetSubentries(sense).Select(x => x.Guid).ToArray(),
            ["sense:VisibleComplexFormEntries"] = entryRepo.GetVisibleComplexFormEntries(sense).Select(x => x.Guid).ToArray(),
            ["sense:VisibleComplexFormBackRefs"] = sense.VisibleComplexFormBackRefs.Select(x => x.Guid).ToArray(),
            ["sense:ComplexFormsNotSubentries"] = sense.ComplexFormsNotSubentries.Select(x => x.Guid).ToArray(),
        };
    }

    private static IEnumerable<ILexEntryRef> AllSubentriesOf(ILexEntryRefRepository repo, ILexEntry entry)
    {
        var all = new List<ICmObject>(entry.AllSenses.Count + 1) { entry };
        all.AddRange(entry.AllSenses);
        return repo.GetSubentriesOfEntryOrSense(all);
    }

    private sealed class VirtualNotifySpy(LcmCache cache) : IVwNotifyChange
    {
        private static readonly string[] Tracked =
        [
            "ComplexFormEntries",
            "Subentries",
            "AllSubentries",
            "VisibleComplexFormEntries",
            "VisibleComplexFormBackRefs",
            "ComplexFormsNotSubentries",
        ];

        private readonly Dictionary<(Guid Obj, string Field), Guid[]> _last = new();
        public int TotalEvents { get; private set; }

        public void PropChanged(int hvo, int tag, int ivMin, int cvIns, int cvDel)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(hvo, out var obj)) return;
            var field = cache.MetaDataCacheAccessor.GetFieldName(tag);
            if (!Tracked.Contains(field, StringComparer.Ordinal)) return;
            TotalEvents++;
            var sda = cache.DomainDataByFlid;
            var size = sda.get_VecSize(hvo, tag);
            var guids = new Guid[size];
            for (var i = 0; i < size; i++)
                guids[i] = cache.ServiceLocator.ObjectRepository.GetObject(sda.get_VecItem(hvo, tag, i)).Guid;
            _last[(obj.Guid, field)] = guids;
        }

        public Dictionary<string, Guid[]> Snapshot(ScenarioIds ids)
        {
            var names = new Dictionary<Guid, string>
            {
                [ids.Stem] = "stem",
                [ids.Affix] = "affix",
                [ids.Sense] = "sense",
            };
            var result = new Dictionary<string, Guid[]>(StringComparer.Ordinal);
            foreach (var ((obj, field), guids) in _last)
                if (names.TryGetValue(obj, out var label))
                    result[$"{label}:{field}"] = field == "AllSubentries" ? guids.Order().ToArray() : guids;
            return result;
        }
    }

    private static void AssertRefsEqual(Dictionary<string, RefSnapshot> expected, Dictionary<string, RefSnapshot> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, exp) in expected)
        {
            var act = actual[key];
            Assert.Equal(exp.RefType, act.RefType);
            Assert.Equal(exp.HideMinorEntry, act.HideMinorEntry);
            Assert.Equal(exp.ComplexEntryTypes, act.ComplexEntryTypes);
            Assert.Equal(exp.ComponentLexemes, act.ComponentLexemes);
            Assert.Equal(exp.PrimaryLexemes, act.PrimaryLexemes);
            Assert.Equal(exp.ShowComplexFormsIn, act.ShowComplexFormsIn);
        }
    }

    private static void AssertDictEqual(Dictionary<string, Guid[]> expected, Dictionary<string, Guid[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, exp) in expected)
            Assert.True(exp.SequenceEqual(actual[key]), $"Mismatch for '{key}': expected [{string.Join(",", exp)}], got [{string.Join(",", actual[key])}].");
    }

    private sealed record RefSnapshot(
        int RefType,
        int HideMinorEntry,
        Guid[] ComplexEntryTypes,
        Guid[] ComponentLexemes,
        Guid[] PrimaryLexemes,
        Guid[] ShowComplexFormsIn);

    private sealed record ScenarioSnapshot(
        Dictionary<string, RefSnapshot> Refs,
        Dictionary<string, Guid[]> InSessionVirtuals,
        Dictionary<string, RefSnapshot> ReloadedRefs,
        Dictionary<string, Guid[]> ReloadedVirtuals,
        Dictionary<string, Guid[]> FinalVirtualNotifications);

    private sealed record ScenarioIds(
        Guid Stem,
        Guid Sense,
        Guid Affix,
        Guid CfMulti,
        Guid CfSense,
        Guid CfDerivation,
        Guid CfShared,
        Guid RefMulti,
        Guid RefSense,
        Guid RefDerivation,
        Guid RefShared,
        CanonicalId Op1,
        CanonicalId Op2,
        CanonicalId Op3,
        CanonicalId Op4)
    {
        public (string Name, Guid Guid)[] Refs =>
        [
            ("multi", RefMulti),
            ("sense", RefSense),
            ("derivation", RefDerivation),
            ("shared", RefShared),
        ];

        public static ScenarioIds Create() => new(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            CanonicalId.Mint(), CanonicalId.Mint(), CanonicalId.Mint(), CanonicalId.Mint());
    }
}
