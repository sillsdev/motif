using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>Pins what the Baseline's MSAs declare for a word's named morphemes: entry, class, slots and their templates.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class RegressionObjectResolverTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly SeededProject _seed;

    public RegressionObjectResolverTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _seed = pristine.Seed;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private static IReadOnlyList<string> Items(IEnumerable<RegressionDerivedSource> sources) =>
        sources.SelectMany(source => source.Items).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static IReadOnlyList<RegressionDerivedSource> Derive(LcmCache cache, string[] recorded,
        IReadOnlyList<RegressionDerivedSource>? previous = null, string publish = "p1") =>
        RegressionObjectResolver.Derive(cache, recorded, previous ?? [], publish);

    [Fact]
    public void AnAllomorphAndItsMsaNameTheOwningEntry()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        var msa = entry.MorphoSyntaxAnalysesOC.Single();

        var derived = Items(Derive(_cache, [$"allomorph:{_seed.FirstLexemeFormId:D}", $"msa:{msa.Guid:D}", "category:ignored"]));

        Assert.Contains($"entry:{entry.Guid:D}", derived);
        Assert.Equal(derived.Order(StringComparer.Ordinal), derived);
    }

    [Fact]
    public void AnAffixMsaDeclaresItsSlotsAndTheTemplatesThatHoldThem()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        IMoInflAffMsa? msa = null;
        IMoInflAffixSlot? slot = null;
        IMoInflAffixTemplate? template = null;
        IMoInflClass? inflectionClass = null;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var pos = _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().First();
            slot = _cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(slot);
            template = _cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            pos.AffixTemplatesOS.Add(template);
            template.SuffixSlotsRS.Add(slot);
            inflectionClass = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(inflectionClass);
            msa = _cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.SlotsRC.Add(slot);
        });

        var derived = Items(Derive(_cache, [$"msa:{msa!.Guid:D}"]));

        Assert.Contains($"slot-declared:{slot!.Guid:D}", derived);
        Assert.Contains($"template-declared:{template!.Guid:D}", derived);
        Assert.Contains($"entry:{entry.Guid:D}", derived);
    }

    [Fact]
    public void AGuidTheBaselineDoesNotHoldIsFlaggedUnresolvedAtThisPublishAndNeverDropped()
    {
        var missing = $"msa:{Guid.NewGuid():D}";

        var derived = Derive(_cache, [missing, "morpheme:not-a-guid", "category:ignored"]);

        Assert.Equal(
            new[] { (missing, "p1"), ("morpheme:not-a-guid", "p1") }.Order().ToArray(),
            derived.Select(source => (source.Source, source.UnresolvedAt!)).Order().ToArray());
        Assert.Empty(Items(derived));
    }

    [Fact]
    public void AnItemThatStopsResolvingKeepsItsEarlierObjectsAndTheFirstPublishItFailedAt()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        var msa = $"msa:{entry.MorphoSyntaxAnalysesOC.Single().Guid:D}";
        var first = Derive(_cache, [msa], null, "p1");
        Assert.Null(first.Single().UnresolvedAt);

        // A later Baseline that no longer holds the entry.
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => entry.Delete());
        var second = Derive(_cache, [msa], first, "p2");
        var third = Derive(_cache, [msa], second, "p3");

        Assert.Equal(first.Single().Items, third.Single().Items);
        Assert.NotEmpty(third.Single().Items);
        Assert.Equal("p2", third.Single().UnresolvedAt);
    }

    [Fact]
    public void APublishStoresTheObjectsForEveryWordDormantIncludedAndShowReadsThemWithoutABaseline()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        var msa = $"msa:{entry.MorphoSyntaxAnalysesOC.Single().Guid:D}";
        var root = Path.Combine(Path.GetTempPath(), "motif-regression-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var project = new ProjectLocator(Path.Combine(root, "project.fwdata"), "project");
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
            var regression = new RegressionSelectionRepository(database);
            regression.Create();
            regression.Add(new RegressionWordRecord("kitabu", "Active", "person", "ana", "2026-01-02T00:00:00Z", "kept", null, null, [msa, "morpheme:not-a-guid"], null));
            regression.Add(new RegressionWordRecord("vitabu", "Dormant", "person", "ana", "2026-01-02T00:00:00Z", "kept", "2026-01-03T00:00:00Z", "later", [msa], null));

            var rows = RegressionObjectsPublish.Prepare(database, _cache, "p1");
            using (var connection = database.OpenConnection())
            using (var transaction = connection.BeginTransaction())
            {
                RegressionObjectsPublish.Write(connection, transaction, rows);
                transaction.Commit();
            }

            var stored = regression.Get()!.Words.ToDictionary(word => word.Word);
            Assert.Contains($"entry:{entry.Guid:D}", Items(stored["vitabu"].DerivedObjects!));
            Assert.Contains($"entry:{entry.Guid:D}", Items(stored["kitabu"].DerivedObjects!));
            Assert.Equal(["morpheme:not-a-guid"], stored["kitabu"].DerivedObjects!.Where(source => source.UnresolvedAt is not null).Select(source => source.Source));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
