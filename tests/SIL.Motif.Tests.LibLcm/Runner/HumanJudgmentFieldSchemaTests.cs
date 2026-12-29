using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class HumanJudgmentFieldSchemaTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-judgment-schema-");

    public HumanJudgmentFieldSchemaTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void CatalogConstantsAndPublicationTrackingMatchContract()
    {
        Assert.Equal("MotifJudgmentData", HumanJudgmentFieldSchema.DataFieldName);
        Assert.Equal("MotifJudgmentId", HumanJudgmentFieldSchema.IdFieldName);
        Assert.Equal("MotifHumanJudgment", HumanJudgmentFieldSchema.OldFormatFieldName);
        Assert.Equal("RnGenericRec", HumanJudgmentFieldSchema.DeclaringClass);
        Assert.Equal("MotifJudgmentData, MotifJudgmentId", HumanJudgmentFieldSchema.AllInternalNames);
        Assert.Equal(
            [
                (HumanJudgmentFieldSchema.DataFieldName, HumanJudgmentFieldSchema.DataUserLabel),
                (HumanJudgmentFieldSchema.IdFieldName, HumanJudgmentFieldSchema.IdUserLabel),
            ],
            HumanJudgmentFieldSchema.CurrentFields);
        Assert.True(HumanJudgmentFieldSchema.IsPublicationTrackedField("MotifJudgmentData"));
        Assert.True(HumanJudgmentFieldSchema.IsPublicationTrackedField("MotifHumanJudgment"));
        Assert.False(HumanJudgmentFieldSchema.IsPublicationTrackedField("MotifJudgmentId"));
        Assert.False(HumanJudgmentFieldSchema.IsPublicationTrackedField("OtherField"));
        Assert.False(HumanJudgmentFieldSchema.IsPublicationTrackedField(null));
    }

    [Fact]
    public void IsCompatibleValidatesEveryMetadataProperty()
    {
        var valid = new ReservedJudgmentFieldDefinition(
            100, HumanJudgmentFieldSchema.DataFieldName, "RnGenericRec", "String", true,
            WritingSystemServices.kwsAnal, 0, Guid.Empty);

        Assert.True(valid.IsCompatible);
        Assert.False((valid with { DeclaringClass = "LexEntry" }).IsCompatible);
        Assert.False((valid with { Type = "Integer" }).IsCompatible);
        Assert.False((valid with { IsCustom = false }).IsCompatible);
        Assert.False((valid with { WritingSystemSelector = WritingSystemServices.kwsVern }).IsCompatible);
        Assert.False((valid with { DestinationClass = 1 }).IsCompatible);
        Assert.False((valid with { ListRoot = Guid.NewGuid() }).IsCompatible);
    }

    [Fact]
    public void InspectCreateAndResolveCoverAllSchemaStates()
    {
        using (var cache = NewLangProjFixture.CreateCache(Path.Combine(_root, "lifecycle")))
        {
            Assert.Equal(HumanJudgmentFieldState.Missing, HumanJudgmentFieldSchema.Inspect(cache).State);
            Assert.False(HumanJudgmentFieldSchema.HasField(cache, HumanJudgmentFieldSchema.DataFieldName));
            Assert.Null(HumanJudgmentFieldSchema.TryFindSingleFieldId(cache, HumanJudgmentFieldSchema.IdFieldName));
            Assert.Throws<InvalidOperationException>(() =>
                HumanJudgmentFieldSchema.ResolveRequiredFieldId(cache, HumanJudgmentFieldSchema.DataFieldName));

            AddField(cache, "RnGenericRec", HumanJudgmentFieldSchema.DataFieldName,
                CellarPropertyType.String, WritingSystemServices.kwsAnal);
            Assert.Equal(HumanJudgmentFieldState.Missing, HumanJudgmentFieldSchema.Inspect(cache).State);

            HumanJudgmentFieldSchema.CreateMissing(cache);
            HumanJudgmentFieldSchema.CreateMissing(cache);
            var compatible = HumanJudgmentFieldSchema.Inspect(cache);
            Assert.Equal(HumanJudgmentFieldState.Compatible, compatible.State);
            Assert.Single(compatible.DataFields);
            Assert.Single(compatible.IdFields);
            Assert.Empty(compatible.OldFormatFields);
            Assert.Equal(compatible.DataFields[0].CacheFieldId,
                HumanJudgmentFieldSchema.ResolveRequiredFieldId(cache, HumanJudgmentFieldSchema.DataFieldName));
            Assert.Equal(compatible.IdFields[0].CacheFieldId,
                HumanJudgmentFieldSchema.TryFindSingleFieldId(cache, HumanJudgmentFieldSchema.IdFieldName));
        }

        using (var incompatible = NewLangProjFixture.CreateCache(Path.Combine(_root, "incompatible")))
        {
            AddField(incompatible, "RnGenericRec", HumanJudgmentFieldSchema.DataFieldName,
                CellarPropertyType.String, WritingSystemServices.kwsAnal);
            AddField(incompatible, "RnGenericRec", HumanJudgmentFieldSchema.IdFieldName,
                CellarPropertyType.Integer, WritingSystemServices.kwsAnal);

            Assert.Equal(HumanJudgmentFieldState.Incompatible, HumanJudgmentFieldSchema.Inspect(incompatible).State);
            Assert.Throws<InvalidOperationException>(() =>
                HumanJudgmentFieldSchema.ResolveRequiredFieldId(incompatible, HumanJudgmentFieldSchema.IdFieldName));
        }

        using (var ambiguous = NewLangProjFixture.CreateCache(Path.Combine(_root, "ambiguous")))
        {
            AddField(ambiguous, "RnGenericRec", HumanJudgmentFieldSchema.IdFieldName,
                CellarPropertyType.String, WritingSystemServices.kwsAnal);
            AddField(ambiguous, "LexEntry", HumanJudgmentFieldSchema.IdFieldName,
                CellarPropertyType.String, WritingSystemServices.kwsAnal);

            Assert.Equal(HumanJudgmentFieldState.Ambiguous, HumanJudgmentFieldSchema.Inspect(ambiguous).State);
            Assert.Null(HumanJudgmentFieldSchema.TryFindSingleFieldId(ambiguous, HumanJudgmentFieldSchema.IdFieldName));
            Assert.Throws<InvalidOperationException>(() =>
                HumanJudgmentFieldSchema.ResolveRequiredFieldId(ambiguous, HumanJudgmentFieldSchema.IdFieldName));
        }

        using (var oldFormat = NewLangProjFixture.CreateCache(Path.Combine(_root, "old-format")))
        {
            HumanJudgmentFieldSchema.CreateMissing(oldFormat);
            AddField(oldFormat, "RnGenericRec", HumanJudgmentFieldSchema.OldFormatFieldName,
                CellarPropertyType.String, WritingSystemServices.kwsAnal);

            Assert.Equal(HumanJudgmentFieldState.OldFormat, HumanJudgmentFieldSchema.Inspect(oldFormat).State);
            var error = Assert.Throws<InvalidOperationException>(() =>
                HumanJudgmentFieldSchema.ResolveRequiredFieldId(oldFormat, HumanJudgmentFieldSchema.DataFieldName));
            Assert.Equal(HumanJudgmentFieldSchema.OldFormatMessage, error.Message);
        }
    }

    private static void AddField(
        LcmCache cache, string ownerClass, string name, CellarPropertyType type, int selector)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            metadata.AddCustomField(ownerClass, name, type, 0, "label", selector, Guid.Empty));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
