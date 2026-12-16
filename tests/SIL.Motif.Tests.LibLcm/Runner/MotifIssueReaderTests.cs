using System;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class MotifIssueReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-issue-reader-" + Guid.NewGuid().ToString("N"));

    public MotifIssueReaderTests() => Directory.CreateDirectory(_root);

    private static Guid G(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

    private LcmCache NewCache()
    {
        var cache = NewLangProjFixture.CreateCache(_root);
        MotifIssueSchema.Create(cache);
        return cache;
    }

    [Fact]
    public void AProjectWithoutTheSchemaHasNoIssues()
    {
        using var cache = NewLangProjFixture.CreateCache(_root);

        var tree = MotifIssueReader.Read(cache);

        Assert.Empty(tree.Roots);
        Assert.Empty(tree.Findings);
    }

    [Fact]
    public void AnOrdinaryRecordIsNotAnIssueEvenWithTheIssueType()
    {
        using var cache = NewCache();
        var record = Add(cache, 1, "Notes", number: "", typed: true);
        Assert.NotNull(record);

        Assert.Empty(MotifIssueReader.Read(cache).All);
    }

    [Fact]
    public void AnEpicHoldsItsChildrenInPositionOrder()
    {
        using var cache = NewCache();
        Add(cache, 1, "Epic", "1", pos: "0001");
        Add(cache, 2, "Second", "2", parent: G(1), pos: "0002");
        Add(cache, 3, "First", "3", parent: G(1), pos: "0001");

        var tree = MotifIssueReader.Read(cache);

        var epic = Assert.Single(tree.Roots);
        Assert.True(epic.IsEpic);
        Assert.Equal(["First", "Second"], epic.Children.Select(c => c.Title));
        Assert.Equal("BI-3", epic.Children[0].DisplayId);
        Assert.Empty(tree.Findings);
    }

    [Fact]
    public void AnIssueIsRecognisedByItsNumberWhateverItsType()
    {
        using var cache = NewCache();
        Add(cache, 1, "Retyped", "1", typed: false);

        Assert.Single(MotifIssueReader.Read(cache).Roots);
    }

    [Fact]
    public void ALoopInParentBreaksAtTheSameIssueEveryTimeAndIsReported()
    {
        using var cache = NewCache();
        Add(cache, 1, "A", "1", parent: G(2), pos: "0001");
        Add(cache, 2, "B", "2", parent: G(1), pos: "0001");
        Add(cache, 3, "Under B", "3", parent: G(2), pos: "0001");

        var tree = MotifIssueReader.Read(cache);

        var root = Assert.Single(tree.Roots);
        Assert.Equal("A", root.Title);
        Assert.Equal(["B"], root.Children.Select(c => c.Title));
        Assert.Equal(["Under B"], root.Children[0].Children.Select(c => c.Title));
        var finding = Assert.Single(tree.Findings);
        Assert.Equal(MotifIssueFindingCodes.ParentLoop, finding.Code);
        Assert.Equal(2, finding.Issues.Count);
        Assert.Equal(3, tree.All.Count);
        Assert.Equal(finding.Message, MotifIssueReader.Read(cache).Findings.Single().Message);
    }

    [Fact]
    public void AnIssueThatIsItsOwnParentShowsAtTheTopLevel()
    {
        using var cache = NewCache();
        Add(cache, 1, "Self", "1", parent: G(1));

        var tree = MotifIssueReader.Read(cache);

        Assert.Equal("Self", Assert.Single(tree.Roots).Title);
        Assert.Equal(MotifIssueFindingCodes.ParentLoop, Assert.Single(tree.Findings).Code);
    }

    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111")]
    [InlineData("not a guid")]
    public void AChildWhoseParentIsMissingShowsAtTheTopLevelWithAWarning(string parent)
    {
        using var cache = NewCache();
        Add(cache, 1, "Orphan", "1");
        SetField(cache, G(1), MotifIssueSchema.ParentField, parent);

        var tree = MotifIssueReader.Read(cache);

        Assert.Equal("Orphan", Assert.Single(tree.Roots).Title);
        Assert.Equal(MotifIssueFindingCodes.ParentMissing, Assert.Single(tree.Findings).Code);
    }

    [Fact]
    public void AParentThatIsAnOrdinaryRecordIsMissingToo()
    {
        using var cache = NewCache();
        Add(cache, 1, "Plain", number: "");
        Add(cache, 2, "Child", "2", parent: G(1));

        var tree = MotifIssueReader.Read(cache);

        Assert.Equal("Child", Assert.Single(tree.Roots).Title);
        Assert.Equal(MotifIssueFindingCodes.ParentMissing, Assert.Single(tree.Findings).Code);
    }

    [Fact]
    public void TiedAndMissingPositionsGiveAStableOrderAndAreReported()
    {
        using var cache = NewCache();
        Add(cache, 9, "Nine", "9", pos: "0001");
        Add(cache, 4, "Four", "4", pos: "0001");
        Add(cache, 7, "NoPos B", "8", pos: "");
        Add(cache, 6, "NoPos A", "7", pos: "");
        Add(cache, 1, "Early", "5", pos: "0000");

        var tree = MotifIssueReader.Read(cache);

        Assert.Equal(["Early", "Four", "Nine", "NoPos A", "NoPos B"], tree.Roots.Select(r => r.Title));
        Assert.Contains(tree.Findings, f => f.Code == MotifIssueFindingCodes.PositionTied);
        Assert.Contains(tree.Findings, f => f.Code == MotifIssueFindingCodes.PositionMissing);
    }

    [Fact]
    public void ADuplicateNumberKeepsTheEarlierRecordAndFlagsTheLaterOne()
    {
        using var cache = NewCache();
        var later = Add(cache, 1, "Later", "57");
        var earlier = Add(cache, 9, "Earlier", "57");
        SetCreated(cache, later, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc));
        SetCreated(cache, earlier, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        var tree = MotifIssueReader.Read(cache);

        Assert.Null(tree.All.Single(n => n.Title == "Earlier").NeedsRenumberFrom);
        Assert.Equal(57, tree.All.Single(n => n.Title == "Later").NeedsRenumberFrom);
        var finding = Assert.Single(tree.Findings, f => f.Code == MotifIssueFindingCodes.DuplicateNumber);
        Assert.Contains("was BI-57", finding.Message);
        Assert.Equal(2, tree.Roots.Count);
    }

    [Fact]
    public void ADuplicateNumberWithTheSameDateIsBrokenByGuid()
    {
        using var cache = NewCache();
        var when = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        SetCreated(cache, Add(cache, 8, "High guid", "5"), when);
        SetCreated(cache, Add(cache, 2, "Low guid", "5"), when);

        var tree = MotifIssueReader.Read(cache);

        Assert.Null(tree.All.Single(n => n.Title == "Low guid").NeedsRenumberFrom);
        Assert.Equal(5, tree.All.Single(n => n.Title == "High guid").NeedsRenumberFrom);
    }

    [Fact]
    public void ALookupByADuplicatedNumberIsAmbiguousAndAUniqueOneIsFound()
    {
        using var cache = NewCache();
        Add(cache, 1, "One", "5");
        Add(cache, 2, "Two", "5");
        Add(cache, 3, "Three", "6");

        var tree = MotifIssueReader.Read(cache);

        var ambiguous = tree.FindByNumber(5);
        Assert.Null(ambiguous.Issue);
        Assert.Equal("issue.ambiguous", ambiguous.RefusalCode);
        Assert.Equal(2, ambiguous.Candidates.Count);
        Assert.Equal("Three", tree.FindByNumber(6).Issue!.Title);
        Assert.Null(tree.FindByNumber(7).Issue);
        Assert.Null(tree.FindByNumber(7).RefusalCode);
    }

    [Fact]
    public void MalformedDataRefusesThatRecordByNameAndKeepsItsTextWithoutTouchingTheRest()
    {
        using var cache = NewCache();
        Add(cache, 1, "Good", "1");
        SetField(cache, G(1), MotifIssueSchema.DataField, "scope: a\nwords: b");
        Add(cache, 2, "Broken", "2");
        SetField(cache, G(2), MotifIssueSchema.DataField, "scope: a\nthis is not a pair\n");

        var tree = MotifIssueReader.Read(cache);

        var broken = tree.All.Single(n => n.Title == "Broken");
        Assert.Null(broken.Data);
        Assert.NotNull(broken.DataProblem);
        Assert.Equal("scope: a\nthis is not a pair\n", broken.RawData);
        Assert.Equal("b", tree.All.Single(n => n.Title == "Good").Data!.Values["words"]);
        var finding = Assert.Single(tree.Findings, f => f.Code == MotifIssueFindingCodes.DataMalformed);
        Assert.Contains("BI-2", finding.Message);
        Assert.Equal(2, tree.Roots.Count);
    }

    [Theory]
    [InlineData("scope: a\nscope: b")]
    [InlineData("Scope: a")]
    [InlineData(": a")]
    public void DataThatRepeatsOrMisnamesAKeyIsRefused(string data)
    {
        Assert.False(MotifIssueData.TryParse(data, out _, out var problem));
        Assert.NotEmpty(problem);
    }

    [Fact]
    public void EmptyDataIsValid()
    {
        Assert.True(MotifIssueData.TryParse("", out var data, out _));
        Assert.Empty(data.Values);
    }

    [Fact]
    public void ANumberThatIsNotDigitsIsReportedAndTheRecordIsKept()
    {
        using var cache = NewCache();
        Add(cache, 1, "Odd", "x7");

        var tree = MotifIssueReader.Read(cache);

        Assert.Equal(G(1).ToString(), Assert.Single(tree.Roots).DisplayId);
        Assert.Equal(MotifIssueFindingCodes.NumberInvalid, Assert.Single(tree.Findings).Code);
    }

    [Fact]
    public void ATwoCloneMergeLeavesEveryShapeAtOnceAndNothingIsDropped()
    {
        using var cache = NewCache();
        // Each clone filed BI-3, moved 2 and 5 under each other, and one deleted the parent of 6.
        Add(cache, 1, "Epic", "1", pos: "0001");
        Add(cache, 2, "Moved under 5", "2", parent: G(5), pos: "0001");
        Add(cache, 5, "Moved under 2", "5", parent: G(2), pos: "0001");
        Add(cache, 3, "Mine", "3", parent: G(1), pos: "0001");
        Add(cache, 4, "Theirs", "3", parent: G(1), pos: "0001");
        Add(cache, 6, "Child of the deleted", "6", parent: G(99), pos: "0001");

        var tree = MotifIssueReader.Read(cache);

        Assert.Equal(6, tree.All.Count);
        Assert.Equal(6, Count(tree.Roots));
        var codes = tree.Findings.Select(f => f.Code).ToHashSet();
        Assert.Contains(MotifIssueFindingCodes.ParentLoop, codes);
        Assert.Contains(MotifIssueFindingCodes.ParentMissing, codes);
        Assert.Contains(MotifIssueFindingCodes.DuplicateNumber, codes);
        Assert.Contains(MotifIssueFindingCodes.PositionTied, codes);
    }

    [Fact]
    public void TheIssueRecordTypeIsNotOfferedAsAJudgmentRecordTypeAndTheSavedProjectReadsBack()
    {
        var path = NewLangProjFixture.FwDataPath(_root);
        var loader = new FwDataProjectLoader();
        using (var cache = NewCache())
        {
            Add(cache, 1, "Epic", "1");
            Add(cache, 2, "Child", "2", parent: G(1));
            Add(cache, 3, "Twin", "2");
            loader.Save(cache);
        }

        var types = ParsimonyCommands.ListNotebookRecordTypes(new ListNotebookRecordTypesRequest(path, "0.1.0"));

        Assert.True(types.Succeeded, types.Refusal?.Message);
        Assert.DoesNotContain(types.Value!.RecordTypes, t => t.Name == MotifIssueSchema.RecordTypeName);
        using var reloaded = loader.LoadCache(path);
        var tree = MotifIssueReader.Read(reloaded);
        Assert.Equal(3, tree.All.Count);
        Assert.Contains(tree.Findings, f => f.Code == MotifIssueFindingCodes.DuplicateNumber);
    }

    private static int Count(IReadOnlyList<MotifIssueNode> nodes) => nodes.Sum(n => 1 + Count(n.Children));

    private IRnGenericRec Add(LcmCache cache, int guid, string title, string number = "", Guid? parent = null,
        string pos = "0001", bool typed = true)
    {
        IRnGenericRec record = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            record = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(G(guid));
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(record);
            record.Title = TsStringUtils.MakeString(title, cache.DefaultAnalWs);
            if (typed)
                record.TypeRA = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>()
                    .GetObject(MotifIssueSchema.RecordTypeGuid);
        });
        if (number.Length == 0) return record;
        SetField(cache, record, MotifIssueSchema.NumberField, number);
        SetField(cache, record, MotifIssueSchema.StatusField, "open");
        SetField(cache, record, MotifIssueSchema.ParentField, parent?.ToString() ?? "");
        SetField(cache, record, MotifIssueSchema.PositionField, pos);
        return record;
    }

    private static void SetCreated(LcmCache cache, IRnGenericRec record, DateTime when) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => record.DateCreated = when);

    private static void SetField(LcmCache cache, Guid guid, string name, string value) =>
        SetField(cache, cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(guid), name, value);

    private static void SetField(LcmCache cache, IRnGenericRec record, string name, string value)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var flid = metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == name);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.DomainDataByFlid.SetString(record.Hvo, flid, TsStringUtils.MakeString(value, cache.DefaultAnalWs)));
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
