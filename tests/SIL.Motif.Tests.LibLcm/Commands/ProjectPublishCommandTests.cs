using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class ProjectPublishCommandTests : IDisposable
{
    private const string V = "1.0";
    private const string Label = "zzpubliclabel";
    private readonly string _root = MachineScope.UniqueScratch("motif-publish-");
    private string Project => NewLangProjFixture.FwDataPath(_root);
    private string Copy => Path.Combine(_root, "public", "copy.fwdata");

    public ProjectPublishCommandTests()
    {
        Directory.CreateDirectory(_root);
        using var cache = NewLangProjFixture.CreateCache(_root);
        MotifIssueSchema.Create(cache);
        new FwDataProjectLoader().Save(cache);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ByDefaultNoIssueTextOrReferenceIsLeftInTheFile()
    {
        var secrets = SeedTwoIssues(out var removedGuids);
        var before = File.ReadAllBytes(Project);
        var filesBefore = Files(Path.GetDirectoryName(Project)!);

        var published = Publish();

        Assert.Equal((2, 0), (published.LeftOut, published.Kept));
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(Copy));
        foreach (var secret in secrets) Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        foreach (var guid in removedGuids)
            Assert.DoesNotContain(guid.ToString(), text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zzpersontitle", text, StringComparison.Ordinal);
        Assert.Contains("zzpersondescription", text, StringComparison.Ordinal);
        Assert.Contains("zzlinkwords", text, StringComparison.Ordinal);
        Assert.Equal(1, published.LinksRemoved);
        Assert.Equal(before, File.ReadAllBytes(Project));
        Assert.Equal(filesBefore, Files(Path.GetDirectoryName(Project)!));
        Assert.Equal(0, Check(Copy).IssueCount);
    }

    [Fact]
    public void AKeptIssueHoldsOnlyNumberTitleStatusAndDescription()
    {
        var secrets = SeedTwoIssues(out _);

        var published = Publish(Label);

        Assert.Equal((1, 1), (published.LeftOut, published.Kept));
        Assert.Equal(["BI-2"], published.KeptIssues);
        Assert.Equal(["BI-2"], published.ParentLeftOut);
        var mention = Assert.Single(published.Mentions);
        Assert.Equal(("BI-2", "BI-1"), (mention.Issue, Assert.Single(mention.Names)));
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(Copy));
        foreach (var secret in secrets.Append("zzparenttitle"))
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.Contains("zzkepttitle BI-1", text, StringComparison.Ordinal);
        Assert.Contains("zzkeptdescription", text, StringComparison.Ordinal);

        var checkedCopy = Check(Copy);
        Assert.Equal((1, 0, 0), (checkedCopy.IssueCount, checkedCopy.WithOtherFields, checkedCopy.UnnumberedRecords));
        using var cache = new FwDataProjectLoader().LoadCache(Copy);
        var tree = MotifIssueReader.Read(cache);
        Assert.Empty(tree.Findings);
        var kept = Assert.Single(tree.Roots);
        Assert.Equal(("BI-2", "dropped"), (kept.DisplayId, kept.Status));
    }

    [Fact]
    public void AFieldThatIsNotOnTheKeptListStaysOutAndTheCheckNamesIt()
    {
        SeedTwoIssues(out _);
        Edit((cache, issues) =>
        {
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var added = metadata.AddCustomField("RnGenericRec", "LaterIssueField", CellarPropertyType.String, 0, "Later",
                WritingSystemServices.kwsAnal, Guid.Empty);
            cache.DomainDataByFlid.SetString(issues["BI-2"].Hvo, added, Ts(cache, "zzlaterfield"));
        });
        var onSource = Check(Project);
        Assert.Contains("LaterIssueField", onSource.Issues.Single(issue => issue.Id == "BI-2").OtherFields);
        Assert.Contains("closing note", onSource.Issues.Single(issue => issue.Id == "BI-2").OtherFields);

        Publish(Label);

        Assert.DoesNotContain("zzlaterfield", File.ReadAllText(Copy), StringComparison.Ordinal);
        Assert.Equal(0, Check(Copy).WithOtherFields);
    }

    [Fact]
    public void TheCopyFolderHoldsOnlyTheProjectAndItsWritingSystems()
    {
        var folder = Path.GetDirectoryName(Project)!;
        File.WriteAllText(Path.ChangeExtension(Project, ".motif.db"), "store");
        File.WriteAllText(Path.ChangeExtension(Project, ".motif.toml"), "settings");
        File.WriteAllText(Project + ".bak", "backup");
        Directory.CreateDirectory(Path.Combine(folder, "LinkedFiles"));
        File.WriteAllText(Path.Combine(folder, "LinkedFiles", "a.wav"), "sound");

        var published = Publish();

        Assert.Equal(0, published.LeftOut);
        var files = Files(Path.GetDirectoryName(Copy)!);
        Assert.Equal(published.CopiedFiles.Order(StringComparer.Ordinal), files);
        Assert.All(files, file => Assert.True(file == "copy.fwdata" || file.StartsWith("WritingSystemStore/", StringComparison.Ordinal) ||
            file.StartsWith("SharedSettings/", StringComparison.Ordinal), file));
    }

    [Fact]
    public void AFolderThatHoldsAnythingIsRefusedAndLeftAsItWas()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Copy)!);
        File.WriteAllText(Copy, "already here");

        var outcome = ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, Copy), TestActors.Person);

        Assert.Equal("project.copy-destination-exists", outcome.Refusal?.Code);
        Assert.Equal("already here", File.ReadAllText(Copy));
        Assert.Single(Files(Path.GetDirectoryName(Copy)!));
        var beside = Path.Combine(Path.GetDirectoryName(Project)!, "copy.fwdata");
        Assert.Equal("project.copy-same-project",
            ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, beside), TestActors.Person).Refusal?.Code);
    }

    [Fact]
    public void APersonsRecordBelowAnIssueIsRefusedAndNothingIsWritten()
    {
        SeedTwoIssues(out _);
        Edit((cache, issues) =>
            issues["BI-1"].SubRecordsOS.Add(cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid())));

        var outcome = ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, Copy), TestActors.Person);

        Assert.Equal("project.publish-unsafe", outcome.Refusal?.Code);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)!));
    }

    // BI-1 is the parent; BI-2 carries the label, is closed and names BI-1. A person's record points at BI-1.
    private List<string> SeedTwoIssues(out List<Guid> removedGuids)
    {
        Ok(IssueCommands.Add(new AddIssueRequest(Project, V, "zzparenttitle", Intent: "zzparentintent"), TestActors.Person));
        Ok(IssueCommands.Add(new AddIssueRequest(Project, V, "zzkepttitle BI-1", Intent: "zzkeptdescription", Parent: "BI-1",
            Scope: "zzscope", WordSet: "zzwordset", Words: ["zzsecretword"], Cites: ["zzcitation"], Labels: [Label, "zzotherlabel"]),
            TestActors.Person));
        Ok(IssueCommands.Comment(new CommentIssueRequest(Project, V, "BI-2", "zzcommentkept"), TestActors.Person));
        Ok(IssueCommands.Comment(new CommentIssueRequest(Project, V, "BI-1", "zzcommentparent"), TestActors.Person));
        Ok(IssueCommands.Link(new LinkIssueRequest(Project, V, "BI-2", NeedsDecision: "owner", Question: "zzquestion"), TestActors.Person));
        Ok(IssueCommands.Close(new CloseIssueRequest(Project, V, "BI-2", Drop: "zzclosingnote"), TestActors.Person));

        var parent = Guid.Empty;
        var owned = new List<Guid>();
        Edit((cache, issues) =>
        {
            parent = issues["BI-1"].Guid;
            owned = issues["BI-1"].AllOwnedObjects.Select(item => item.Guid).Append(parent).ToList();
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var data = metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == MotifIssueSchema.DataField);
            foreach (var (id, issue) in issues)
            {
                var held = cache.DomainDataByFlid.get_StringProp(issue.Hvo, data).Text;
                Assert.True(MotifIssueData.TryParse(held, out var parsed, out var problem), problem);
                var values = new Dictionary<string, string>(parsed.Values) { ["session"] = "zzsessionname", ["effect"] = "zzeffect" };
                if (id == "BI-2")
                {
                    values["rung"] = "3";
                    values["links"] = "found-during=zzproposallink";
                }
                cache.DomainDataByFlid.SetString(issue.Hvo, data, Ts(cache, MotifIssueData.Serialize(values)));
            }

            var person = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(person);
            person.Title = Ts(cache, "zzpersontitle");
            person.SeeAlsoRC.Add(issues["BI-1"]);
            person.DescriptionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            person.DescriptionOA.ParagraphsOS.Add(paragraph);
            var builder = Ts(cache, "zzpersondescription zzlinkwords").GetBldr();
            var at = builder.Text.IndexOf("zzlinkwords", StringComparison.Ordinal);
            builder.SetStrPropValue(at, builder.Length, (int)FwTextPropType.ktptObjData,
                (char)FwObjDataTypes.kodtExternalPathName + "silfw://localhost/link?database%3dp%26tool%3dnotebookEdit%26guid%3d" + parent);
            paragraph.Contents = builder.GetString();
        });
        removedGuids = owned;
        return
        [
            "zzparentintent", "zzscope", "zzwordset", "zzsecretword", "zzcitation", Label, "zzotherlabel", "zzcommentkept",
            "zzcommentparent", "zzquestion", "zzclosingnote", "zzsessionname", "zzeffect", "zzproposallink",
        ];
    }

    private void Edit(Action<LcmCache, Dictionary<string, IRnGenericRec>> edit)
    {
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(Project));
        var records = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>();
        var issues = MotifIssueReader.Read(cache).All.ToDictionary(node => node.DisplayId, node => records.GetObject(node.Guid));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => edit(cache, issues));
        loader.Save(cache, Project);
    }

    private static ITsString Ts(LcmCache cache, string text) => TsStringUtils.MakeString(text, cache.DefaultAnalWs);

    private static void Ok(CommandOutcome<IssueResponse> outcome) =>
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);

    private ProjectPublishedResponse Publish(string? label = null)
    {
        var outcome = ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, Copy, label), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static ProjectPublishCheckResponse Check(string project)
    {
        var outcome = ProjectPublishCommand.Check(new ProjectPublishCheckRequest(project));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static List<string> Files(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'))
        .Order(StringComparer.Ordinal).ToList();
}
