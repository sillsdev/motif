using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A create that makes a list takes the list's identity from the staged payload, so Trial and Apply agree (#1793).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class StagedListIdentityTests(PristineProjectFixture pristine)
{
    private static object GuideSource(string? listEntity, CanonicalId kindEntity) => With(listEntity, new Dictionary<string, object>
    {
        ["kind"] = "grammar", ["kindEntity"] = kindEntity.Value, ["title"] = "A Grammar", ["ws"] = "en",
        ["lines"] = new GuideSourceBlock("cli:person", "person", DateTimeOffset.UtcNow, new Dictionary<string, string> { ["citation"] = "c" }).Lines(),
    });

    private static object GuideSection(string? listEntity) => With(listEntity, new Dictionary<string, object>
        { ["id"] = "GDR-1", ["title"] = "Title", ["ws"] = "en" });

    private static object ScriptureSource(string? listEntity) => With(listEntity, new Dictionary<string, object>
        { ["id"] = "WEB", ["name"] = "Bible", ["versification"] = "English", ["context"] = "GEN", ["kind"] = "paratext" });

    private static object With(string? listEntity, Dictionary<string, object> payload)
    {
        if (listEntity is not null) payload["listEntity"] = listEntity;
        return payload;
    }

    public static TheoryData<string> Sites => new() { GuideSourceOperationKinds.Create, GdrSectionOperationKinds.Create, ScriptureSourceOperationKinds.Create };

    private static object Payload(string kind, string? listEntity) => kind switch
    {
        GuideSourceOperationKinds.Create => GuideSource(listEntity, CanonicalId.Mint()),
        GdrSectionOperationKinds.Create => GuideSection(listEntity),
        _ => ScriptureSource(listEntity),
    };

    private static void Run(LcmCache cache, string kind, string? listEntity, CanonicalId entity)
    {
        var operation = new OperationEnvelope(CanonicalId.Mint(), kind, entityId: entity,
            target: CanonicalId.FromGuid(cache.LangProject.Guid), after: JsonSerializer.SerializeToElement(Payload(kind, listEntity)));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            OperationHandlerRegistry.Resolve(kind, "test").ApplyAndCaptureEffect(cache, operation, []));
    }

    private static Guid NewListGuid(LcmCache cache, Guid[] before) =>
        Assert.Single(cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances(), list => !before.Contains(list.Guid)).Guid;

    [Theory]
    [MemberData(nameof(Sites))]
    public void TrialAndApplyMakeTheListWithTheGuidTheChangeWasStagedWith(string kind)
    {
        var staged = CanonicalId.Mint();
        var entity = CanonicalId.Mint();
        var guids = new List<Guid>();
        for (var run = 0; run < 2; run++)
        {
            using var cache = pristine.NewScratch();
            var before = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Select(list => list.Guid).ToArray();
            Run(cache, kind, staged.Value, entity);
            guids.Add(NewListGuid(cache, before));
        }
        Assert.Equal([staged.ToGuid(), staged.ToGuid()], guids);
    }

    [Theory]
    [MemberData(nameof(Sites))]
    public void ADraftStagedWithoutAListGuidIsRefusedWithAMessageToStageItAgain(string kind)
    {
        using var cache = pristine.NewScratch();
        var exception = Assert.Throws<InvalidOperationException>(() => Run(cache, kind, null, CanonicalId.Mint()));
        // None of these has a change id in every Draft, so only remove-operations takes them all.
        Assert.Contains("'remove-operations --project <fwdata> --draft <draft> ", exception.Message);
        Assert.Contains("stage it again with", exception.Message);
    }
}
