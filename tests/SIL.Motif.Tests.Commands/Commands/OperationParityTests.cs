using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Trial and Apply run an operation's handler once each on copies of one project, so a handler that gives a new object a
/// random guid makes the two grammars differ and fails parity (#1793, #1802, #1808). Each sample here applies one operation to
/// two copies of the same saved project and compares the two through the digest the parity check uses.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class OperationParityTests(PristineProjectFixture pristine)
{
    /// <summary>Seeds the project, then builds the operations once so both copies get the same ids.</summary>
    private sealed record Sample(Action<LcmCache> Seed, Func<LcmCache, OperationEnvelope[]> Operations);

    private static OperationEnvelope Op(string kind, CanonicalId? target = null, CanonicalId? entity = null, object? after = null) =>
        new(CanonicalId.Mint(), kind, entityId: entity, target: target, after: after is null ? null : JsonSerializer.SerializeToElement(after));

    private static CanonicalId Id(ICmObject item) => CanonicalId.FromGuid(item.Guid);

    private static string[] Categories(LcmCache cache) => cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Select(item => Id(item).Value).ToArray();

    private static void SeedCategories(LcmCache cache)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.LangProject.PartsOfSpeechOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            foreach (var name in new[] { "Noun", "Verb" })
            {
                var category = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create(Guid.NewGuid(), list);
                category.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
            }
            cache.LangProject.MorphologicalDataOA ??= cache.ServiceLocator.GetInstance<IMoMorphDataFactory>().Create();
        });
    }

    private static OperationEnvelope CompoundRule(LcmCache cache, string kind, bool headLast)
    {
        var (noun, verb) = (Categories(cache)[0], Categories(cache)[1]);
        object after = kind == "endocentric"
            ? new { kind, left = noun, right = verb, headLast }
            : new { kind, left = noun, right = verb, result = noun };
        return Op(CompoundRuleCreateOperationKinds.Create, Id(cache.LangProject.MorphologicalDataOA), CanonicalId.Mint(), after);
    }

    private static void SeedEntry(LcmCache cache, bool withSense) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(Guid.NewGuid(), cache.LangProject.LexDbOA);
        entry.LexemeFormOA = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
        if (withSense) cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(Guid.NewGuid(), entry);
    });

    private static OperationEnvelope Listing(string kind, Dictionary<string, object> payload, LcmCache cache)
    {
        payload["listEntity"] = CanonicalId.Mint().Value;
        return Op(kind, Id(cache.LangProject), CanonicalId.Mint(), payload);
    }

    private static readonly Dictionary<string, Sample> Samples = new()
    {
        [GuideSourceOperationKinds.Create] = new(_ => { }, cache => [Listing(GuideSourceOperationKinds.Create, new()
        {
            ["kind"] = "grammar", ["kindEntity"] = CanonicalId.Mint().Value, ["title"] = "A Grammar", ["ws"] = "en",
            ["lines"] = new GuideSourceBlock("cli:person", "person", DateTimeOffset.UtcNow, new Dictionary<string, string> { ["citation"] = "c" }).Lines(),
        }, cache)]),
        [GdrSectionOperationKinds.Create] = new(_ => { }, cache => [Listing(GdrSectionOperationKinds.Create,
            new() { ["id"] = "GDR-1", ["title"] = "Title", ["ws"] = "en" }, cache)]),
        [ScriptureSourceOperationKinds.Create] = new(_ => { }, cache => [Listing(ScriptureSourceOperationKinds.Create,
            new() { ["id"] = "WEB", ["name"] = "Bible", ["versification"] = "English", ["context"] = "GEN", ["kind"] = "paratext" }, cache)]),
        [LexDbEntriesOperationKinds.Create] = new(_ => { }, cache => [Op(LexDbEntriesOperationKinds.Create, Id(cache.LangProject.LexDbOA), CanonicalId.Mint(), new { })]),
        ["lexical/lexEntry/createSenses"] = new(cache => SeedEntry(cache, false), cache => [Op("lexical/lexEntry/createSenses", Id(cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().First(entry => entry.SensesOS.Count == 0)), CanonicalId.Mint(), new { })]),
        ["lexical/lexSense/createExamples"] = new(cache => SeedEntry(cache, true), cache => [Op("lexical/lexSense/createExamples", Id(cache.ServiceLocator.GetInstance<ILexSenseRepository>().AllInstances().First(sense => sense.ExamplesOS.Count == 0)), CanonicalId.Mint(), new { text = new[] { new { ws = "en", text = "x" } } })]),
        [CompoundRuleCreateOperationKinds.Create + " endocentric"] = new(SeedCategories, cache => [CompoundRule(cache, "endocentric", true)]),
        [CompoundRuleCreateOperationKinds.Create + " exocentric"] = new(SeedCategories, cache => [CompoundRule(cache, "exocentric", true)]),
    };

    [Fact]
    public void DerivedGuidsAreStableForAParentAndRole() =>
        Assert.Equal(Guid.Parse("d8b8218b-22ff-8f6a-9fa4-86d4a260dd97"), CreateIdentity.Derived(Guid.Parse("11111111-2222-3333-4444-555555555555"), "left"));

    public static TheoryData<string> SampleNames => new(Samples.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(SampleNames))]
    public void ApplyingAnOperationToTwoCopiesOfOneProjectMakesTheSameGrammar(string name)
    {
        var sample = Samples[name];
        using var seeded = pristine.NewScratch();
        sample.Seed(seeded);
        new FwDataProjectLoader().SavePrivate(seeded);
        var saved = seeded.ProjectId.Path;
        var folder = Path.GetDirectoryName(saved)!;
        var copies = new[] { "trial", "apply" }.Select(role =>
        {
            var path = Path.Combine(folder, role + "-" + Guid.NewGuid().ToString("N") + ".fwdata");
            File.Copy(saved, path);
            return new FwDataProjectLoader().LoadScratchCache(path);
        }).ToArray();
        try
        {
            var operations = sample.Operations(copies[0]);
            foreach (var cache in copies)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    foreach (var operation in operations)
                        OperationHandlerRegistry.Resolve(operation.Kind, "test").ApplyAndCaptureEffect(cache, operation, []);
                });

            var differing = BaselineSemanticDigest.DifferingObjects(copies[0], copies[1], 20);
            Assert.Equal(BaselineSemanticDigest.Compute(copies[0]), BaselineSemanticDigest.Compute(copies[1]));
            Assert.Empty(differing);
        }
        finally
        {
            foreach (var cache in copies) cache.Dispose();
        }
    }
}
