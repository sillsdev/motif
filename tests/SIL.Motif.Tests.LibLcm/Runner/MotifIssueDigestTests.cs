using System;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class MotifIssueDigestTests : IDisposable
{
    private static readonly Guid FirstIssue = Guid.Parse("00000000-0000-0000-0000-000000004201");
    private static readonly Guid SecondIssue = Guid.Parse("00000000-0000-0000-0000-000000004202");
    private static readonly Guid OrdinaryRecord = Guid.Parse("00000000-0000-0000-0000-000000004203");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-issue-digest-" + Guid.NewGuid().ToString("N"));

    public MotifIssueDigestTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void AProjectWithoutIssuesDigestsTheSameBeforeAndAfterTheSchemaIsCreated()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        var before = BaselineSemanticDigest.Compute(cache);
        var idsBefore = new System.Collections.Generic.List<string>(); // DIAG
        BaselineSemanticDigest.Compute(cache, default, o => idsBefore.Add(o.CanonicalId.Value + o.GetHashCode()));

        MotifIssueSchema.Create(cache);
        var idsAfter = new System.Collections.Generic.List<string>();
        BaselineSemanticDigest.Compute(cache, default, o => idsAfter.Add(o.CanonicalId.Value + o.GetHashCode()));
        Assert.Equal("", string.Join(",", System.Linq.Enumerable.Except(idsAfter, idsBefore)) + "|" + string.Join(",", System.Linq.Enumerable.Except(idsBefore, idsAfter)));

        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ABlankProjectKeepsItsPinnedDigest()
    {
        using var first = NewLangProjFixture.CreateCache(_root);
        var digest = BaselineSemanticDigest.Compute(first);

        Assert.Equal(PinnedBlankProjectDigest, digest);
    }

    [Fact]
    public void CreatingEditingMovingAndClosingIssuesLeavesTheDigestUnchanged()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        MotifIssueSchema.Create(cache);
        var before = BaselineSemanticDigest.Compute(cache);

        var first = AddIssue(cache, FirstIssue, "1", "First issue", parent: "");
        var second = AddIssue(cache, SecondIssue, "2", "Second issue", parent: FirstIssue.ToString());
        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));

        SetTitle(cache, first, "First issue, reworded");
        SetField(cache, second, MotifIssueSchema.ParentField, "");
        SetField(cache, second, MotifIssueSchema.PositionField, "0002");
        SetField(cache, second, MotifIssueSchema.StatusField, "done");
        SetField(cache, second, MotifIssueSchema.DataField, "closed: done");

        Assert.Equal(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void AnOrdinaryNotebookRecordStillMovesTheDigest()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        MotifIssueSchema.Create(cache);
        var record = AddRecord(cache, OrdinaryRecord, "Field notes");
        var before = BaselineSemanticDigest.Compute(cache);

        SetTitle(cache, record, "Field notes, revised");

        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Fact]
    public void ARecordOfTheIssueTypeWithoutTheReservedNumberStillMovesTheDigest()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);
        MotifIssueSchema.Create(cache);
        var record = AddRecord(cache, OrdinaryRecord, "Typed by hand");
        var before = BaselineSemanticDigest.Compute(cache);

        SetTitle(cache, record, "Typed by hand, revised");

        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    private static IRnGenericRec AddRecord(LcmCache cache, Guid id, string title)
    {
        IRnGenericRec record = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            record = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(id);
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(record);
            record.Title = TsStringUtils.MakeString(title, cache.DefaultAnalWs);
        });
        return record;
    }

    private static IRnGenericRec AddIssue(LcmCache cache, Guid id, string number, string title, string parent)
    {
        var record = AddRecord(cache, id, title);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            record.TypeRA = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>()
                .GetObject(MotifIssueSchema.RecordTypeGuid));
        SetField(cache, record, MotifIssueSchema.NumberField, number);
        SetField(cache, record, MotifIssueSchema.StatusField, "open");
        SetField(cache, record, MotifIssueSchema.ParentField, parent);
        SetField(cache, record, MotifIssueSchema.PositionField, "0001");
        return record;
    }

    private static void SetTitle(LcmCache cache, IRnGenericRec record, string title) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            record.Title = TsStringUtils.MakeString(title, cache.DefaultAnalWs));

    private static void SetField(LcmCache cache, IRnGenericRec record, string name, string value)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var flid = metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == name);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.DomainDataByFlid.SetString(record.Hvo, flid, TsStringUtils.MakeString(value, cache.DefaultAnalWs)));
    }

    private const string PinnedBlankProjectDigest = "PIN-ME";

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
