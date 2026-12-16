using System;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class MotifIssueSchemaTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-issue-schema-" + Guid.NewGuid().ToString("N"));

    public MotifIssueSchemaTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ABlankProjectIsMissingTheSchemaUntilCreateRuns()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        Assert.Equal(MotifIssueSchemaState.Missing, MotifIssueSchema.Inspect(cache));

        MotifIssueSchema.Create(cache);

        Assert.Equal(MotifIssueSchemaState.Compatible, MotifIssueSchema.Inspect(cache));
        var type = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().GetObject(MotifIssueSchema.RecordTypeGuid);
        Assert.Same(cache.LangProject.ResearchNotebookOA.RecTypesOA, type.OwningList);
        Assert.Equal(["MotifIssueNumber", "MotifIssueStatus", "MotifIssueParent", "MotifIssuePos", "MotifIssueData"],
            MotifIssueSchema.Fields.Select(field => field.Name));
    }

    [Fact]
    public void CreateTwiceAddsNothing()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        MotifIssueSchema.Create(cache);
        var objects = cache.ServiceLocator.ObjectRepository.AllInstances().Count();
        var fields = ((IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor).GetFieldIds().Length;

        MotifIssueSchema.Create(cache);

        Assert.Equal(objects, cache.ServiceLocator.ObjectRepository.AllInstances().Count());
        Assert.Equal(fields, ((IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor).GetFieldIds().Length);
    }

    [Fact]
    public void CreateKeepsWhatAnotherMachineAlreadyCreated()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            metadata.AddCustomField("RnGenericRec", MotifIssueSchema.NumberField, CellarPropertyType.String, 0,
                "Number made elsewhere", WritingSystemServices.kwsAnal, Guid.Empty);
            var notebook = cache.LangProject.ResearchNotebookOA;
            notebook.RecTypesOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            cache.ServiceLocator.GetInstance<ICmPossibilityFactory>()
                .Create(MotifIssueSchema.RecordTypeGuid, notebook.RecTypesOA);
        });

        MotifIssueSchema.Create(cache);

        Assert.Equal(MotifIssueSchemaState.Compatible, MotifIssueSchema.Inspect(cache));
        Assert.Single(metadata.GetFieldIds(), flid => metadata.GetFieldName(flid) == MotifIssueSchema.NumberField);
        Assert.Single(cache.LangProject.ResearchNotebookOA.RecTypesOA.PossibilitiesOS,
            item => item.Guid == MotifIssueSchema.RecordTypeGuid);
    }

    [Fact]
    public void CreateMakesTheNotebookAndItsTypeListWhenAnOldProjectHasNone()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.ResearchNotebookOA = null);

        MotifIssueSchema.Create(cache);

        Assert.NotNull(cache.LangProject.ResearchNotebookOA?.RecTypesOA);
        Assert.Equal(MotifIssueSchemaState.Compatible, MotifIssueSchema.Inspect(cache));
    }

    [Fact]
    public void AReservedNameWithTheWrongSchemaIsIncompatible()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            metadata.AddCustomField("RnGenericRec", MotifIssueSchema.StatusField, CellarPropertyType.Integer, 0,
                "Wrong type", WritingSystemServices.kwsAnal, Guid.Empty));

        Assert.Equal(MotifIssueSchemaState.Incompatible, MotifIssueSchema.Inspect(cache));
    }

    [Fact]
    public void AReservedNameDefinedTwiceIsAmbiguous()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            metadata.AddCustomField("LexEntry", MotifIssueSchema.DataField, CellarPropertyType.String, 0,
                "Other class", WritingSystemServices.kwsAnal, Guid.Empty);
            metadata.AddCustomField("RnGenericRec", MotifIssueSchema.DataField, CellarPropertyType.String, 0,
                "Same class", WritingSystemServices.kwsAnal, Guid.Empty);
        });

        Assert.Equal(MotifIssueSchemaState.Ambiguous, MotifIssueSchema.Inspect(cache));
    }

    [Fact]
    public void TheFixedTypeGuidUsedByAnotherItemIsIncompatible()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var other = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            cache.LangProject.StatusOA = other;
            cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(MotifIssueSchema.RecordTypeGuid, other);
        });

        Assert.Equal(MotifIssueSchemaState.Incompatible, MotifIssueSchema.Inspect(cache));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
