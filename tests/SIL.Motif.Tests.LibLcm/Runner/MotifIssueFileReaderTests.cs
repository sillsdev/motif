using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Projection;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class MotifIssueFileReaderTests : IDisposable
{
    private const string V = "1.0";
    private readonly string _root = MachineScope.UniqueScratch("motif-issue-file-reader-");

    public MotifIssueFileReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string NewProject()
    {
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.ServiceLocator.WritingSystemManager.GetOrSet("he", out var rightToLeft);
                rightToLeft.RightToLeftScript = true;
                cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Add(rightToLeft);
                cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Add(rightToLeft);
            });
            MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache);
        }
        return NewLangProjFixture.FwDataPath(_root);
    }

    [Fact]
    public void TheFileGivesTheTreeTheOpenProjectGives()
    {
        var project = RichProject();

        var fromFile = MotifIssueFileReader.TryRead(project);

        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(project);
        var fromCache = MotifIssueReader.Read(cache);
        Assert.Equal(fromCache.All.Select(Json), fromFile!.All.Select(Json));
        Assert.Equal(fromCache.Roots.Select(node => node.Guid), fromFile.Roots.Select(node => node.Guid));
        Assert.Equal(fromCache.Findings.Select(Json), fromFile.Findings.Select(Json));
        var written = string.Join("\n", fromFile.All.SelectMany(node => node.Discussion).Select(paragraph => paragraph.Markdown));
        foreach (var path in new[] { "/lexicon/", "/lists/Places/Coast/Harbour", "/grammar/phonological-rules/", "/objects/" })
            Assert.True(written.Contains(path, StringComparison.Ordinal), path + " in " + written);
        Assert.Contains(fromFile.All, node => node.Status == "done");
        Assert.Contains(fromFile.All, node => node.Children.Count > 0);
        Assert.Contains(fromFile.All, node => node.SeeAlso.Count > 0);
        Assert.Contains(fromFile.Findings, finding => finding.Kind == MotifIssueFindingKinds.DuplicateNumber);
        Assert.Contains(fromFile.Findings, finding => finding.Kind == MotifIssueFindingKinds.ParentLoop);
        Assert.Contains("https://example.org/", string.Join("\n", fromFile.All.SelectMany(node => node.Description).Select(p => p.Markdown)),
            StringComparison.Ordinal);
    }

    [Fact]
    public void AHalfWrittenFileIsRefused()
    {
        var project = NewProject();
        var bytes = File.ReadAllBytes(project);
        File.WriteAllBytes(project, bytes[..(bytes.Length / 2)]);

        Assert.Throws<SavedProjectChangedException>(() => MotifIssueFileReader.TryRead(project));
        var listed = IssueCommands.List(new ListIssuesRequest(project, V));
        Assert.Equal("change.project-saving", listed.Refusal?.Code);
        Assert.Null(IssueCommands.TryReadTree(Located(project)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileTheReaderIsNotSureOfIsReadAsTheOpenProjectReadsIt(bool doubled)
    {
        var project = NewProject();
        Assert.True(IssueCommands.Add(new AddIssueRequest(project, V, "One", Intent: "An intent"), TestActors.Person).Succeeded);
        var paragraph = new Regex("<rt class=\"StTxtPara\".*?</rt>\\r?\\n", RegexOptions.Singleline);
        var text = File.ReadAllText(project);
        Assert.Matches(paragraph, text);
        File.WriteAllText(project, paragraph.Replace(text, match => doubled ? match.Value + match.Value : "", 1));

        Assert.Null(MotifIssueFileReader.TryRead(project));
        Assert.Equal(Outcome(() =>
        {
            using var cache = new FwDataProjectLoader().LoadCache(project);
            return MotifIssueReader.Read(cache);
        }), Outcome(() => IssueCommands.TryReadTree(Located(project))));
    }

    private static ProjectLocator Located(string project) => ProjectStoreCommand.LocateProject(project).Value!;

    // Either the tree, or that there is none: a command shows nothing for a project that cannot be read.
    private static string Outcome(Func<MotifIssueTree?> read)
    {
        try { return read() is { } tree ? string.Join("\n", tree.All.Select(Json)) : "unreadable"; }
        catch (Exception) { return "unreadable"; }
    }

    [Fact]
    public void AProjectOpenElsewhereIsStillRead()
    {
        var project = NewProject();
        Assert.True(IssueCommands.Add(new AddIssueRequest(project, V, "One"), TestActors.Person).Succeeded);
        using var held = new FwDataProjectLoader().LoadCache(project);

        Assert.Equal("One", Assert.Single(IssueCommands.List(new ListIssuesRequest(project, V)).Value!.Items).Title);
    }

    [Fact]
    public void AProjectWithoutItsWritingSystemStoreIsRefused()
    {
        var project = NewProject();
        Directory.Delete(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore"), recursive: true);

        Assert.Throws<ProjectWritingSystemsUnavailableException>(() => MotifIssueFileReader.TryRead(project));
    }

    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);

    private string RichProject()
    {
        var project = NewProject();
        var targets = new List<Guid>();
        var loader = new FwDataProjectLoader();
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project)))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var vernacular = cache.DefaultVernWs;
                for (var homograph = 1; homograph <= 2; homograph++)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create();
                    entry.LexemeFormOA = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA.Form.set_String(vernacular, TsStringUtils.MakeString("caf\u00e9", vernacular));
                    entry.HomographNumber = homograph;
                    targets.Add(entry.Guid);
                }
                var cited = services.GetInstance<ILexEntryFactory>().Create();
                cited.CitationForm.set_String(vernacular, TsStringUtils.MakeString("mot", vernacular));
                targets.Add(cited.Guid);
                var locations = cache.LangProject.LocationsOA;
                locations.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Places", cache.DefaultAnalWs));
                var parent = services.GetInstance<ICmLocationFactory>().Create();
                locations.PossibilitiesOS.Add(parent);
                parent.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Coast", cache.DefaultAnalWs));
                var child = services.GetInstance<ICmLocationFactory>().Create();
                parent.SubPossibilitiesOS.Add(child);
                child.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Harbour", cache.DefaultAnalWs));
                targets.Add(child.Guid);
                targets.Add(locations.Guid);
                var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
                rule.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Nasal assimilation", cache.DefaultAnalWs));
                targets.Add(rule.Guid);
                targets.Add(cache.LangProject.LexDbOA.Guid);
                targets.Add(Guid.NewGuid());
            });
            loader.Save(cache, project);
        }

        var links = string.Join(" ", targets.Select((target, i) =>
            $"[link {i}](silfw://localhost/link?database=this$&tool=lexiconEdit&guid={target}&tag=)"));
        var rich = "First **bold** and *slanted* caf\u00e9 with [una palabra]{ws=es}, [un mot]{ws=fr} and \\_marks\\_.\n\nSecond paragraph.";
        var scripts = "NFCMARK [\u05e9\u05dc\u05d5\u05dd]{ws=he} \U0001D538\U0001F600 and [a site](https://example.org/a?x=1&y=2).";
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Scripts NFCMARK", Intent: scripts, Scope: "NFCMARK"), TestActors.Person));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Epic caf\u00e9", Intent: rich), TestActors.Person));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Child", Intent: "- a list item", Parent: "BI-1", Scope: "nouns",
            WordSet: "ws1", Words: ["wato"], Effect: "gain", Rung: 2, Guide: "gdr-4", Labels: ["area:noun"],
            BlockedBy: ["pangloss#891"], Cites: ["Black 3.1"], Question: true), TestActors.Person));
        Ok(IssueCommands.Add(new AddIssueRequest(project, V, "Closed"), TestActors.Person));
        Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", links), TestActors.Person));
        Ok(IssueCommands.Comment(new CommentIssueRequest(project, V, "BI-1", rich), TestActors.Agent));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", NeedsDecision: "owner", Question: rich), TestActors.Person));
        Ok(IssueCommands.Link(new LinkIssueRequest(project, V, "BI-2", BlockedBy: "BI-3"), TestActors.Person));
        Ok(IssueCommands.Close(new CloseIssueRequest(project, V, "BI-3", Done: true, Interpretation: "closed by hand"), TestActors.Person));

        HandMadeRecords(project);
        var saved = File.ReadAllText(project);
        Assert.Contains("NFCMARK", saved, StringComparison.Ordinal);
        File.WriteAllText(project, saved.Replace("NFCMARK", "\u00e9 \u212b", StringComparison.Ordinal));
        return project;
    }

    // What a person can make of the records in FieldWorks, where Motif's shapes are not kept.
    private void HandMadeRecords(string project)
    {
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var records = cache.LangProject.ResearchNotebookOA.RecordsOC;
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            void Field(IRnGenericRec record, string name, string value) => cache.DomainDataByFlid.SetString(record.Hvo,
                metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == name),
                TsStringUtils.MakeString(value, cache.DefaultAnalWs));
            IRnGenericRec Make(string number)
            {
                var record = services.GetInstance<IRnGenericRecFactory>().Create();
                records.Add(record);
                if (number.Length > 0) Field(record, MotifIssueSchema.NumberField, number);
                return record;
            }
            var plain = Make("");
            plain.Title = TsStringUtils.MakeString("A field note", cache.DefaultAnalWs);
            var bare = Make("1");
            var typed = Make("x7");
            typed.Title = TsStringUtils.MakeString("  typed by hand  ", cache.DefaultVernWs);
            typed.DescriptionOA = services.GetInstance<IStTextFactory>().Create();
            var empty = services.GetInstance<IStTxtParaFactory>().Create();
            typed.DescriptionOA.ParagraphsOS.Add(empty);
            var styled = services.GetInstance<IStTxtParaFactory>().Create();
            typed.DescriptionOA.ParagraphsOS.Add(styled);
            var text = TsStringUtils.MakeIncStrBldr();
            text.SetIntPropValues((int)FwTextPropType.ktptWs, 0, cache.DefaultAnalWs);
            text.Append("Closure (done): by hand, ");
            text.SetIntPropValues((int)FwTextPropType.ktptBold, (int)FwTextPropVar.ktpvEnum, (int)FwTextToggleVal.kttvForceOn);
            text.Append(" ");
            styled.Contents = text.GetString();
            var rules = TsStringUtils.MakePropsBldr();
            rules.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, "Block Quote");
            styled.StyleRules = rules.GetTextProps();
            Field(typed, MotifIssueSchema.DataField, "not a pair");
            Field(typed, MotifIssueSchema.ParentField, "nobody");
            var under = services.GetInstance<IRnGenericRecFactory>().Create();
            typed.SubRecordsOS.Add(under);
            Field(under, MotifIssueSchema.NumberField, "40");
            typed.SeeAlsoRC.Add(plain);
            typed.SeeAlsoRC.Add(bare);
            var first = Make("50");
            var second = Make("51");
            Field(first, MotifIssueSchema.ParentField, second.Guid.ToString());
            Field(second, MotifIssueSchema.ParentField, first.Guid.ToString());
        });
        loader.Save(cache, project);
    }

    private static void Ok(CommandOutcome<IssueResponse> outcome) =>
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);

    [Fact]
    public void ListingAndShowingIssuesLoadNoProject()
    {
        var project = NewProject();
        Assert.True(IssueCommands.Add(new AddIssueRequest(project, V, "One", Intent: "An *intent*"), TestActors.Person).Succeeded);
        var loads = 0;
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            var list = IssueCommands.List(new ListIssuesRequest(project, V));
            var shown = IssueCommands.Show(new ShowIssueRequest(project, V, "BI-1"));

            Assert.Equal("One", Assert.Single(list.Value!.Items).Title);
            Assert.Equal("An *intent*", shown.Value!.Item.Intent);
        }
        finally { BaselineReadCache.LoadedForTests.Value = null; }

        Assert.Equal(0, loads);
    }

    [Fact]
    public void AHeldProjectFileRefusesAsProjectBusy()
    {
        var project = NewProject();
        using var held = new FileStream(project, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Throws<ProjectFileHeldException>(() => MotifIssueFileReader.TryRead(project));
        var listed = IssueCommands.List(new ListIssuesRequest(project, V));
        var shown = IssueCommands.Show(new ShowIssueRequest(project, V, "BI-1"));

        Assert.False(listed.Succeeded);
        Assert.Equal(RefusalCodes.ProjectBusy, listed.Refusal?.Code);
        Assert.Equal(FailureReason.Busy, listed.Refusal?.Reason);
        Assert.True(FailureEnvelope.IsRetrySafe(listed.Refusal!.Reason));
        Assert.False(shown.Succeeded);
        Assert.Equal(RefusalCodes.ProjectBusy, shown.Refusal?.Code);
        Assert.Equal(FailureReason.Busy, shown.Refusal?.Reason);
        Assert.True(FailureEnvelope.IsRetrySafe(shown.Refusal!.Reason));
        Assert.Null(IssueCommands.TryReadTree(Located(project)));
    }
}
