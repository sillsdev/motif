using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Operations;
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
        foreach (var secret in secrets.Append("zzparenttitle").Append("zzkepttitle").Append("zzkeptdescription"))
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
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
    public void AKeptIssueAddedWithoutAParentPublishesCleanly()
    {
        Ok(IssueCommands.Add(new AddIssueRequest(Project, V, "zznoparent", Intent: "zznoparentintent", Labels: [Label]),
            TestActors.Person));

        var published = Publish(Label);

        Assert.Equal((0, 1), (published.LeftOut, published.Kept));
        Assert.Equal(["BI-1"], published.KeptIssues);
        Assert.Empty(published.ParentLeftOut);
        var checkedCopy = Check(Copy);
        Assert.Equal((1, 0, 0), (checkedCopy.IssueCount, checkedCopy.WithOtherFields, checkedCopy.UnnumberedRecords));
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
        Assert.Contains("MotifIssueData", onSource.Issues.Single(issue => issue.Id == "BI-2").OtherFields);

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
        Directory.CreateDirectory(Path.Combine(folder, "SharedSettings"));
        File.WriteAllText(Path.Combine(folder, "SharedSettings", "LexiconSettings.plsx"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><ProjectLexiconSettings />");
        File.WriteAllText(Path.Combine(folder, "SharedSettings", Environment.UserName + ".ulsx"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><UserLexiconSettings />");

        var published = Publish();

        Assert.Equal(0, published.LeftOut);
        var files = Files(Path.GetDirectoryName(Copy)!);
        Assert.Equal(published.CopiedFiles.Order(StringComparer.Ordinal), files);
        Assert.All(files, file => Assert.True(file == "copy.fwdata" || file == "SharedSettings/LexiconSettings.plsx" ||
            (file.StartsWith("WritingSystemStore/", StringComparison.Ordinal) && file.EndsWith(".ldml", StringComparison.Ordinal)), file));
        Assert.Contains("SharedSettings/LexiconSettings.plsx", files);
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
        var below = Path.Combine(Path.GetDirectoryName(Project)!, "public", "copy.fwdata");
        Assert.Equal("project.copy-same-project",
            ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, below), TestActors.Person).Refusal?.Code);
        Assert.False(Directory.Exists(Path.GetDirectoryName(below)!));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHomeFolderPathOrThisMachinesNameStopsThePublishAndLeavesNoCopy(bool path)
    {
        var secret = path ? "/home/zzme/notes.txt" : "seen on " + Environment.MachineName;
        Edit((cache, _) =>
        {
            var person = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(person);
            person.Title = Ts(cache, secret);
        });

        var refusal = Refused();

        Assert.Contains(path ? "a home folder path" : "as a word, which is this machine's name", refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)!));
    }

    [Theory]
    [InlineData(@"c:\users\zzme\a.wav")]
    [InlineData("/mnt/c/Users/zzme/a.wav")]
    [InlineData(@"D:\Users\zzme\a.wav")]
    [InlineData(@"\\zzserver\Users\zzme\a.wav")]
    [InlineData("/HOME/zzme/a.wav")]
    [InlineData("/export/home/zzme/a.wav")]
    [InlineData(@"\Users\zzme\a.wav")]
    [InlineData(@"D:\home\zzme\a.wav")]
    [InlineData("file:///C%3A/Users/zzme/a.wav")]
    public void AHomeFolderPathInAnySpellingIsRefused(string path)
    {
        AddPersonRecord(path);

        Assert.Contains("field Title of RnGenericRec record", Refused().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("zz:/{0}/{1}/a.wav")]
    [InlineData(@"see zz\{0}\{1}")]
    [InlineData("zz%2F{0}%2F{1}%2Fa.wav")]
    public void ThisUsersOwnFolderIsRefusedAfterAnyPrefix(string spelling)
    {
        var parts = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).TakeLast(2).ToArray();
        AddPersonRecord(string.Format(spelling, parts[0].ToUpperInvariant(), parts[^1]));

        Assert.Contains("holds a home folder path", Refused().Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("and/or /users/ guide")]
    [InlineData("https://example.org/users/zzme")]
    [InlineData("docs/home/zzpage")]
    public void WordsAboutUsersAreNoHomeFolder(string words)
    {
        AddPersonRecord(words);

        Publish();
    }

    [Fact]
    public void AMediaLinkIntoAHomeFolderSaysWhatToDo()
    {
        Edit((cache, _) =>
        {
            var folder = cache.ServiceLocator.GetInstance<ICmFolderFactory>().Create();
            cache.LangProject.PicturesOC.Add(folder);
            var file = cache.ServiceLocator.GetInstance<ICmFileFactory>().Create();
            folder.FilesOC.Add(file);
            file.InternalPath = "/home/zzme/zzpicture.png";
        });

        var message = Refused().Message;

        Assert.Contains("field InternalPath of CmFile record", message, StringComparison.Ordinal);
        Assert.Contains("remove the link", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"D:\zzaudio\a.wav")]
    [InlineData(@"\\zzserver\share\a.wav")]
    [InlineData("/mnt/d/zzaudio/a.wav")]
    [InlineData(@"\\\\\\\\zzserver\\\\zzshare\\\\a.wav")]
    public void AnotherAbsolutePathShipsAndIsListedWithItsRecord(string path)
    {
        AddPersonRecord(path);

        var paths = Assert.Single(Publish().Warnings, warning => warning.Kind == "absolute-path");

        Assert.Contains(paths.Places, place => place.StartsWith("field Title of RnGenericRec record", StringComparison.Ordinal) &&
            place.EndsWith(path, StringComparison.Ordinal));
    }

    [Fact]
    public void PeopleAndAPersonsLinkToALeftOutIssueAreListedBeforePublishing()
    {
        SeedTwoIssues(out _);
        Edit((cache, _) =>
        {
            var person = cache.ServiceLocator.GetInstance<ICmPersonFactory>().Create();
            (cache.LangProject.PeopleOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create())
                .PossibilitiesOS.Add(person);
            person.Name.set_String(cache.DefaultAnalWs, Ts(cache, "zzresearcher"));
            cache.LangProject.LinkedFilesRootDir = @"D:\zzlinked";
        });

        var warnings = Publish().Warnings.ToDictionary(warning => warning.Kind);

        Assert.Contains(warnings["person"].Places, place => place.EndsWith("zzresearcher", StringComparison.Ordinal));
        Assert.Equal(1, warnings["link-to-left-out-issue"].Count);
        var copy = File.ReadAllText(Copy);
        Assert.DoesNotContain("zzlinked", copy, StringComparison.Ordinal);
        Assert.Contains("%proj%", copy, StringComparison.Ordinal);
        Assert.Contains("zzlinked", File.ReadAllText(Project), StringComparison.Ordinal);
    }

    [Fact]
    public void MediaPathsAndJudgmentActorsAreListed()
    {
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(new FwDataProjectLoader().LoadCache(Project)))
        {
            HumanJudgmentFieldSchema.CreateMissing(cache);
            new FwDataProjectLoader().Save(cache, Project);
        }
        Edit((cache, _) =>
        {
            var folder = cache.ServiceLocator.GetInstance<ICmFolderFactory>().Create();
            cache.LangProject.PicturesOC.Add(folder);
            var file = cache.ServiceLocator.GetInstance<ICmFileFactory>().Create();
            folder.FilesOC.Add(file);
            file.InternalPath = "Pictures/zzpicture.png";
            var record = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(record);
            var field = cache.MetaDataCacheAccessor.GetFieldId(
                "RnGenericRec", HumanJudgmentFieldSchema.DataFieldName, false);
            cache.DomainDataByFlid.SetString(record.Hvo, field, Ts(cache, """{"actor":{"name":"zzactor"}}"""));
        });

        var published = Publish();
        var warnings = published.Warnings.ToDictionary(warning => warning.Kind);

        Assert.Equal(1, published.UnresolvedMediaLinks);
        Assert.Contains(warnings["media-path"].Places, place => place.EndsWith("zzpicture.png", StringComparison.Ordinal));
        Assert.Contains(warnings["motif-record"].Places, place => place.EndsWith("zzactor", StringComparison.Ordinal));
    }

    [Fact]
    public void AKeptDescriptionThatQuotesALeftOutTitleIsRefused()
    {
        SeedTwoIssues(out _);
        Edit((cache, issues) => issues["BI-2"].DescriptionOA.ParagraphsOS.OfType<IStTxtPara>().First().Contents =
            Ts(cache, "See ZZParentTitle first."));

        Assert.Contains("BI-2 quotes the title of BI-1", Refused(Label).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCheckFindsAClosingNoteAndADeadLinkInAKeptIssueByItself()
    {
        SeedTwoIssues(out _);
        Publish(Label);
        Edit(Copy, (cache, issues) =>
        {
            var paragraphs = issues["BI-2"].DescriptionOA.ParagraphsOS;
            var note = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            paragraphs.Add(note);
            note.Contents = Ts(cache, "Closure (done): zz");
            LinkFirstWords(cache, issues["BI-2"], "silfw://localhost/link?guid%3d" + Guid.NewGuid());
        });

        var issue = Assert.Single(Check(Copy).Issues);

        Assert.Contains("Description: a closing note", issue.OtherFields);
        Assert.Contains("a link to a record the file does not hold", issue.OtherFields);
    }

    [RequiresSymbolicLinkFact]
    public void ALinkIntoTheProjectFolderIsRefused()
    {
        var link = Path.Combine(_root, "zzlink");
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(Project)!);

        var outcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Path.Combine(link, "public", "copy.fwdata")), TestActors.Person);

        Assert.Equal("project.copy-same-project", outcome.Refusal?.Code);
    }

    [Fact]
    public void OnlyOnePublishHoldsAFolderAndNoneTakesOneThatHoldsWritingSystems()
    {
        var folder = Path.Combine(_root, "claimed");
        Directory.CreateDirectory(folder);
        using (var first = PublishFolderClaim.TryTake(folder))
        {
            Assert.NotNull(first);
            Assert.Null(PublishFolderClaim.TryTake(folder));
        }
        Directory.CreateDirectory(Path.Combine(folder, "WritingSystemStore"));
        Assert.Null(PublishFolderClaim.TryTake(folder));
    }

    private void AddPersonRecord(string title) => Edit((cache, _) =>
    {
        var person = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
        cache.LangProject.ResearchNotebookOA.RecordsOC.Add(person);
        person.Title = Ts(cache, title);
    });

    [Fact]
    public void AClosedIssueWithoutARecognisableClosingNoteIsRefused()
    {
        SeedTwoIssues(out _);
        Edit((cache, issues) =>
        {
            var note = issues["BI-2"].DescriptionOA.ParagraphsOS.OfType<IStTxtPara>()
                .Single(paragraph => paragraph.Contents.Text.StartsWith("Closure (", StringComparison.Ordinal));
            note.Contents = Ts(cache, "Closed by hand: zzclosingnote");
        });

        var refusal = Refused(Label);

        Assert.Contains("BI-2", refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)!));
    }

    [Fact]
    public void AKeptDescriptionThatLinksToALeftOutIssueIsRefused()
    {
        SeedTwoIssues(out _);
        Edit((cache, issues) => LinkFirstWords(cache, issues["BI-2"],
            "silfw://localhost/link?database%3dp%26tool%3dnotebookEdit%26guid%3d" + issues["BI-1"].Guid));

        var refusal = Refused(Label);

        Assert.Contains("BI-2 links to BI-1", refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)!));
    }

    [Fact]
    public void TheLinksOfAKeptIssueAreListedAndAnOpenProjectIsSaidToBeOpen()
    {
        SeedTwoIssues(out _);
        Edit((cache, issues) => LinkFirstWords(cache, issues["BI-2"], "https://example.org/zzpage"));
        File.WriteAllText(Project + ".lock", "");

        var published = Publish(Label);

        var links = Assert.Single(published.Links);
        Assert.Equal(("BI-2", "https://example.org/zzpage"), (links.Issue, Assert.Single(links.Targets)));
        Assert.True(published.FieldWorksOpen);
    }

    [Fact]
    public void ARecordTypedAsAnIssueWithoutIssueFieldsIsLeftOutAndCounted()
    {
        SeedTwoIssues(out _);
        Edit((cache, _) =>
        {
            var typed = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(typed);
            typed.Title = Ts(cache, "zztypedonly");
            typed.TypeRA = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().GetObject(MotifIssueSchema.RecordTypeGuid);
        });
        Assert.Equal(1, Check(Project).UnnumberedRecords);

        var published = Publish();

        Assert.Equal(3, published.LeftOut);
        Assert.DoesNotContain("zztypedonly", File.ReadAllText(Copy), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCheckReportsATranslationAndALabelListAddedToAPublishedCopy()
    {
        SeedTwoIssues(out _);
        Publish(Label);
        Guid record, paragraph;
        using (var cache = new FwDataProjectLoader().LoadCache(Copy))
        {
            record = Assert.Single(MotifIssueReader.Read(cache).All).Guid;
            paragraph = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(record)
                .DescriptionOA.ParagraphsOS.First().Guid;
        }
        InsertInElement(Copy, record, "<Custom name=\"MotifIssueData\"><Str><Run ws=\"en\">labels: zz</Run></Str></Custom>");
        InsertInElement(Copy, paragraph, $"<Translations><objsur guid=\"{Guid.NewGuid()}\" t=\"o\" /></Translations>");

        var issue = Assert.Single(Check(Copy).Issues);

        Assert.Contains("MotifIssueData", issue.OtherFields);
        Assert.Contains("Description: Translations", issue.OtherFields);
    }

    [Fact]
    public void TheCheckGivesEachTitleWithoutTheBlankLinesOfTheFile()
    {
        SeedTwoIssues(out _);

        Assert.Equal(["zzkepttitle BI-1", "zzparenttitle"], Check(Project).Issues.Select(issue => issue.Title).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheCheckRefusesIssueFieldsItCannotTrust()
    {
        var text = File.ReadAllText(Project);
        var at = text.IndexOf("<CustomField ", StringComparison.Ordinal);
        File.WriteAllText(Project, text.Insert(at, "<CustomField name=\"MotifIssueStatus\" class=\"RnGenericRec\" type=\"Integer\" />"));

        var outcome = ProjectPublishCommand.Check(new ProjectPublishCheckRequest(Project));

        Assert.Equal("project.publish-unsafe", outcome.Refusal?.Code);
        Assert.Contains("MotifIssueStatus", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    private Refusal Refused(string? label = null)
    {
        var outcome = ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, Copy, label), TestActors.Person);
        Assert.Equal("project.publish-unsafe", outcome.Refusal?.Code);
        return outcome.Refusal!;
    }

    private static void LinkFirstWords(LcmCache cache, IRnGenericRec issue, string target)
    {
        var paragraph = issue.DescriptionOA.ParagraphsOS.OfType<IStTxtPara>().First();
        var builder = paragraph.Contents.GetBldr();
        builder.SetStrPropValue(0, 2, (int)FwTextPropType.ktptObjData, (char)FwObjDataTypes.kodtExternalPathName + target);
        paragraph.Contents = builder.GetString();
    }

    private static void InsertInElement(string path, Guid element, string inner)
    {
        var text = File.ReadAllText(path);
        var start = Regex.Match(text, $"<rt [^>]*(?<![a-z])guid=\"{element}\"[^>]*>", RegexOptions.IgnoreCase);
        Assert.True(start.Success);
        File.WriteAllText(path, text.Insert(start.Index + start.Length, inner));
    }

    [Theory]
    [InlineData(CellarPropertyType.String)]
    [InlineData(CellarPropertyType.MultiString)]
    public void AHomeFolderSourcePathIsCutToItsFileNameInTheCopyOnly(CellarPropertyType type)
    {
        var item = Guid.Empty;
        var field = 0;
        Edit((cache, _) =>
        {
            field = ((IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor).AddCustomField(
                "CmPossibility", "MotifSourcePath", type, 0, "Path", WritingSystemServices.kwsAnal, Guid.Empty);
            var possibility = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            (cache.LangProject.GenreListOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create())
                .PossibilitiesOS.Add(possibility);
            item = possibility.Guid;
            var path = Ts(cache, "/home/zzperson/zz docs/zz file.docx");
            if (type == CellarPropertyType.String) cache.DomainDataByFlid.SetString(possibility.Hvo, field, path);
            else cache.DomainDataByFlid.SetMultiStringAlt(possibility.Hvo, field, cache.DefaultAnalWs, path);
        });
        var source = SourceHash();

        Publish();

        Assert.Equal(source, SourceHash());
        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        var held = copy.ServiceLocator.GetInstance<ICmPossibilityRepository>().GetObject(item);
        var flid = copy.MetaDataCacheAccessor.GetFieldId("CmPossibility", "MotifSourcePath", false);
        var data = copy.DomainDataByFlid;
        Assert.Equal("zz file.docx", type == CellarPropertyType.String
            ? data.get_StringProp(held.Hvo, flid).Text
            : data.get_MultiStringAlt(held.Hvo, flid, copy.DefaultAnalWs).Text);
    }

    [Fact]
    public void APathInASegmentNoteIsCutAndEveryOtherCharacterAndRunStays()
    {
        var note = Guid.Empty;
        Edit((cache, _) =>
        {
            var added = AddNote(cache);
            note = added.Guid;
            var builder = Ts(cache, NoteBefore).GetBldr();
            var bold = NoteBefore.IndexOf("zzjudgment", StringComparison.Ordinal);
            builder.SetIntPropValues(bold, bold + "zzjudgment".Length, (int)FwTextPropType.ktptBold,
                (int)FwTextPropVar.ktpvEnum, (int)FwTextToggleVal.kttvForceOn);
            added.Content.set_String(cache.DefaultAnalWs, builder.GetString());
            added.Content.set_String(cache.DefaultVernWs,
                TsStringUtils.MakeString(@"zzsee D:\zzaudio\zz.wav", cache.DefaultVernWs));
        });
        var runs = RunCount(Project, note);
        var source = SourceHash();

        Publish();

        Assert.Equal(source, SourceHash());
        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        var content = copy.ServiceLocator.GetInstance<INoteRepository>().GetObject(note).Content;
        var analysis = content.get_String(copy.DefaultAnalWs);
        Assert.Equal(NoteAfter, analysis.Text);
        Assert.Equal(runs, analysis.RunCount);
        var run = analysis.get_RunAt(NoteAfter.IndexOf("zzjudgment", StringComparison.Ordinal));
        Assert.Equal("zzjudgment", analysis.get_RunText(run));
        Assert.Equal((int)FwTextToggleVal.kttvForceOn,
            analysis.get_Properties(run).GetIntPropValues((int)FwTextPropType.ktptBold, out _));
        Assert.Equal("zzsee zz.wav", content.get_String(copy.DefaultVernWs).Text);
    }

    private const string NoteBefore = "zzprose first\u2028Source judgment: [" +
        "{\"file\": \"/home/zzperson/zz docs/zzone.docx\", \"judgment\": \"zzjudgment\", \"path\": [[null, null]]}, " +
        "{\"file\": \"C:\\\\Users\\\\zzperson\\\\zztwo.txt\"}, {\"file\": \"file:///home/zzperson/zzthree.txt\"}]" +
        "\u2028zzprose last, and/or more.";

    private const string NoteAfter = "zzprose first\u2028Source judgment: [" +
        "{\"file\": \"zzone.docx\", \"judgment\": \"zzjudgment\", \"path\": [[null, null]]}, " +
        "{\"file\": \"zztwo.txt\"}, {\"file\": \"zzthree.txt\"}]" +
        "\u2028zzprose last, and/or more.";

    [Fact]
    public void TheMessageAndANameAreCutFromEveryApplyRecordAndTheRecordStillReads()
    {
        var digest = new string('a', 64);
        Edit((cache, _) =>
        {
            foreach (var name in new[]
            {
                $"Motif|2|20260101T000000Z||{digest}|autonomous|zzmessage one | zzmessage two",
                $"Motif|2|20260101T000001Z|zzaccount|{digest}|person|zzmessage",
                $"Motif|2|20260101T000002Z|external-host|{digest}|autonomous|",
                $"Motif|1|20260101T000003Z|zzaccount|{digest}|zzmessage",
                "zzforeign resource",
            })
            {
                var resource = cache.ServiceLocator.GetInstance<ICmResourceFactory>().Create();
                cache.LangProject.LexDbOA.ResourcesOC.Add(resource);
                resource.Name = name;
                resource.Version = Guid.NewGuid();
            }
        });
        var source = SourceHash();

        Publish();

        Assert.Equal(source, SourceHash());
        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        Assert.Equal(new[]
        {
            $"Motif|1|20260101T000003Z||{digest}|",
            $"Motif|2|20260101T000000Z||{digest}|autonomous|",
            $"Motif|2|20260101T000001Z||{digest}|person|",
            $"Motif|2|20260101T000002Z|external-host|{digest}|autonomous|",
            "zzforeign resource",
        }, copy.LangProject.LexDbOA.ResourcesOC.Select(resource => resource.Name)
            .Where(name => name.StartsWith("Motif", StringComparison.Ordinal) || name.StartsWith("zz", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal));
        Assert.Equal(4, ProjectAppliedLog.ReadAll(copy).Count);
    }

    [Fact]
    public void ManyFaultsInOneFieldAreOneRefusalWithACountAndTheFirstTen()
    {
        for (var index = 0; index < 12; index++) AddPersonRecord($"/home/zzme/zz{index}.txt");

        var message = Refused().Message;

        Assert.Contains("field Title of RnGenericRec, 12 records", message, StringComparison.Ordinal);
        Assert.Equal(10, Regex.Matches(message, "[0-9a-f]{8}-[0-9a-f]{4}-").Count);
    }

    [Fact]
    public void TheCutListGivesEachKindsCountAndTenPlacesAndNothingCutStaysInTheFile()
    {
        var notes = new List<Guid>();
        Guid target = Guid.Empty;
        Edit((cache, _) =>
        {
            for (var index = 0; index < 12; index++)
            {
                var note = AddNote(cache);
                notes.Add(note.Guid);
                note.Content.set_String(cache.DefaultAnalWs, Ts(cache, $"zzsee /home/zzperson/zz{index}.txt"));
            }
            var person = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(person);
            target = person.Guid;
            var broken = cache.ServiceLocator.GetInstance<ICmResourceFactory>().Create();
            cache.LangProject.LexDbOA.ResourcesOC.Add(broken);
            broken.Name = "Motif|2|zzbrokenaccount zzbrokenmessage";
            broken.Version = Guid.NewGuid();
        });
        var written = ApplyWithNote(target, "zzaccount", "zzapplymessage");
        var source = SourceHash();

        var published = Publish();

        Assert.Equal(source, SourceHash());
        Assert.Equal(new[]
        {
            ("note-path", 12), ("apply-record-unreadable", 1), ("apply-note", 1), ("apply-message", 1), ("apply-user", 1),
        }, published.Cleaned.Select(cut => (cut.Kind, cut.Count)));
        var places = published.Cleaned[0].Places;
        Assert.Equal(10, places.Distinct().Count());
        Assert.Subset(notes.Select(note => $"field Content of Note record {note}").ToHashSet(), places.ToHashSet());
        Assert.Equal($"field Description of RnGenericRec record {written}", Assert.Single(published.Cleaned[2].Places));
        Assert.DoesNotContain(published.Warnings, warning => warning.Kind == "apply-note-unsure");

        var text = CommandTextRenderer.Render(CommandOutcome<ProjectPublishedResponse>.Success(published), asJson: false)
            .Output.ReplaceLineEndings("\n");
        var list = "  Cut from the copy only:\n" + string.Concat(published.Cleaned.Select(cut =>
            $"    {cut.Kind}: {cut.Count}\n" + string.Concat(cut.Places.Select(place => $"      {place}\n"))));
        Assert.Contains(list, text, StringComparison.Ordinal);

        var file = File.ReadAllText(Copy);
        var working = File.ReadAllText(Project);
        foreach (var secret in new[] { "zzperson", "zzaccount", "zzapplymessage", "zzbrokenaccount", "zzbrokenmessage" })
        {
            Assert.Contains(secret, working, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, file, StringComparison.Ordinal);
        }
        Assert.Contains("Receipt: Proposal ", file, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARecordThatOnlyLooksLikeAnApplyNoteIsLeftAndListed(bool keepsType)
    {
        var target = Guid.Empty;
        Edit((cache, _) =>
        {
            var person = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(person);
            target = person.Guid;
        });
        var written = ApplyWithNote(target, "", "zzapplymessage");
        Edit((cache, _) =>
        {
            var record = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().GetObject(written);
            if (!keepsType) record.TypeRA = null;
            else record.DescriptionOA.ParagraphsOS.RemoveAt(record.DescriptionOA.ParagraphsOS.Count - 2);
        });

        var published = Publish();

        Assert.DoesNotContain(published.Cleaned, cut => cut.Kind == "apply-note");
        var unsure = Assert.Single(published.Warnings, warning => warning.Kind == "apply-note-unsure");
        Assert.Equal($"field Description of RnGenericRec record {written}", Assert.Single(unsure.Places));
        Assert.Contains("Message: zzapplymessage", File.ReadAllText(Copy), StringComparison.Ordinal);
    }

    // A real Apply with a note, changing the title of one record; returns the note's record.
    private Guid ApplyWithNote(Guid target, string user, string message)
    {
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(Project));
        var records = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>();
        var before = records.AllInstances().Select(record => record.Guid).ToHashSet();
        using var after = JsonDocument.Parse(JsonSerializer.Serialize(
            new { ws = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id, text = "zzretitled" }));
        var operation = new OperationEnvelope(CanonicalId.Mint(), RnGenericRecTitleOperationKinds.Set,
            target: CanonicalId.FromGuid(target), after: after.RootElement.Clone());
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null,
            new[] { operation });
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, user, message,
            ApplyModes.Person, new ApplyNote("zznotetitle", "zzrationale"));
        loader.Save(cache, Project);
        return records.AllInstances().Single(record => !before.Contains(record.Guid)).Guid;
    }

    [Fact]
    public void AHomeFolderPathThatStaysInANoteRefusesThePublish()
    {
        var note = Guid.Empty;
        Edit((cache, _) =>
        {
            var added = AddNote(cache);
            note = added.Guid;
            added.Content.set_String(cache.DefaultAnalWs, Ts(cache, "zzfirst\u2028/home/zzperson"));
        });

        var message = Refused().Message;

        Assert.Contains($"field Content of Note record {note} holds a home folder path", message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhonemicTextIsNotListedAsAPath()
    {
        AddPersonRecord("zz /a:/e/ alternation");

        Assert.DoesNotContain(Publish().Warnings, warning => warning.Kind == "absolute-path");
    }

    [Theory]
    [InlineData("/Volumes/Macintosh HD/Users/zzme/x.txt")]
    [InlineData("/run/media/My Disk/Users/zzme/x.txt")]
    [InlineData(@"{""c"": ""see\u2028/home/zzme/zz.txt""}")]
    [InlineData("zz/home/hom/")]
    [InlineData("/home/zzme/zz.txt,/zzdir/zzother")]
    public void ATextThePatternsDoNotSettleIsPublishedAndListed(string text)
    {
        var note = AddNotes(text, 1)[0];

        var looked = Assert.Single(Publish().Warnings, warning => warning.Kind == "look-before-publishing");

        Assert.Equal((1, $"field Content of Note record {note}"), (looked.Count, Assert.Single(looked.Places)));
    }

    [Fact]
    public void TheTextsToLookAtAreCountedAndTenArePrinted()
    {
        AddNotes("zz/home/hom/", 12);

        var published = Publish();

        var looked = Assert.Single(published.Warnings, warning => warning.Kind == "look-before-publishing");
        Assert.Equal((12, 10), (looked.Count, looked.Places.Count));
        var text = CommandTextRenderer.Render(CommandOutcome<ProjectPublishedResponse>.Success(published), asJson: false).Output;
        Assert.Contains("look-before-publishing: 12", text, StringComparison.Ordinal);
        Assert.All(looked.Places, place => Assert.Contains(place, text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("zz/home/zz", 16_000)]
    public void ATextThatTakesTooLongToReadIsLeftAsItIsAndListed(string piece, int times)
    {
        var content = string.Concat(Enumerable.Repeat(piece, times));
        var note = AddLongNote(content);

        var looked = Assert.Single(Publish().Warnings, warning => warning.Kind == "look-before-publishing");

        Assert.Equal($"field Content of Note record {note}", Assert.Single(looked.Places));
        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        Assert.Equal(content, copy.ServiceLocator.GetInstance<INoteRepository>().GetObject(note).Content
            .get_String(copy.DefaultAnalWs).Text);
    }

    [Fact]
    public void ManyUnclosedOpeningQuotesAreReadInLinearTimeAndLeftAsTheyAre()
    {
        var content = string.Concat(Enumerable.Repeat("\u2018/data/zz ", 32_000));
        var note = AddLongNote(content);

        var published = Publish();

        Assert.DoesNotContain(published.Warnings, warning => warning.Kind == "look-before-publishing");
        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        Assert.Equal(content, copy.ServiceLocator.GetInstance<INoteRepository>().GetObject(note).Content
            .get_String(copy.DefaultAnalWs).Text);
    }

    // Bypass TsString creation for huge inputs to avoid minute-long LibLCM setup time.
    private Guid AddLongNote(string content)
    {
        const string marker = "zzlongnoteplaceholder";
        var note = AddNotes(marker, 1)[0];
        var xml = File.ReadAllText(Project);
        Assert.Contains(marker, xml, StringComparison.Ordinal);
        File.WriteAllText(Project, xml.Replace(marker, content, StringComparison.Ordinal));
        return note;
    }

    private List<Guid> AddNotes(string content, int count)
    {
        var notes = new List<Guid>();
        Edit((cache, _) =>
        {
            for (var index = 0; index < count; index++)
            {
                var note = AddNote(cache);
                notes.Add(note.Guid);
                note.Content.set_String(cache.DefaultAnalWs, Ts(cache, content));
            }
        });
        return notes;
    }

    private static INote AddNote(LcmCache cache)
    {
        var services = cache.ServiceLocator;
        var text = services.GetInstance<ITextFactory>().Create();
        text.ContentsOA = services.GetInstance<IStTextFactory>().Create();
        var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
        text.ContentsOA.ParagraphsOS.Add(paragraph);
        paragraph.Contents = TsStringUtils.MakeString("zzsentence", cache.DefaultVernWs);
        var segment = services.GetInstance<ISegmentFactory>().Create();
        paragraph.SegmentsOS.Add(segment);
        var note = services.GetInstance<INoteFactory>().Create();
        segment.NotesOS.Add(note);
        return note;
    }

    private int RunCount(string project, Guid note)
    {
        using var cache = new FwDataProjectLoader().LoadCache(project);
        return cache.ServiceLocator.GetInstance<INoteRepository>().GetObject(note).Content.get_String(cache.DefaultAnalWs).RunCount;
    }

    private string SourceHash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Project)));

    [Fact]
    public void ADeletedTextsOwnWordIsNowhereInThePublishedCopy()
    {
        var textId = Guid.Empty;
        var loader = new FwDataProjectLoader();
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(Project)))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var text = services.GetInstance<ITextFactory>().Create();
                text.ContentsOA = services.GetInstance<IStTextFactory>().Create();
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                text.ContentsOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString("zzheldoutword", cache.DefaultVernWs);
                var segment = paragraph.SegmentsOS.Count > 0 ? paragraph.SegmentsOS[0]
                    : services.GetInstance<ISegmentFactory>().Create(paragraph, 0, cache, Guid.NewGuid());
                segment.AnalysesRS.Add(services.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("zzheldoutword", cache.DefaultVernWs)));
                textId = text.Guid;
            });
            loader.Save(cache, Project);
            SIL.Motif.Tests.Composers.AffixTestSupport.ApplyOps(cache,
            [
                new OperationEnvelope(CanonicalId.Mint(), "texts/text/delete", null, CanonicalId.FromGuid(textId),
                    JsonSerializer.SerializeToElement(new { })),
            ]);
            loader.Save(cache, Project);
        }

        Publish();

        var published = Encoding.UTF8.GetString(File.ReadAllBytes(Copy));
        Assert.DoesNotContain("zzheldoutword", published, StringComparison.Ordinal);
        Assert.DoesNotContain(textId.ToString(), published, StringComparison.OrdinalIgnoreCase);
        Check(Copy);
        var records = Regex.Matches(published, "<rt [^>]*?guid=\"([^\"]+)\"").Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(Regex.Matches(published, "<objsur [^>]*?guid=\"([^\"]+)\""),
            match => Assert.Contains(match.Groups[1].Value, records));
    }

    [Fact]
    public void MotifDecisionTextsAreStrippedByDefaultWhileOrdinaryTextsStay()
    {
        var decisionId = Guid.Empty;
        var lostGenreId = SIL.Motif.Runner.Composers.MotifTextComposer.TextIdentity("zzlostsrc", 1).ToGuid();
        var ordinaryId = Guid.Empty;
        var corpusId = Guid.Empty;
        Edit((cache, _) =>
        {
            var shared = NewWord(cache, "zzsharedtextword");
            var onlyDecision = NewWord(cache, "zzonlydecisionword");
            var onlyLost = NewWord(cache, "zzonlylostword");
            var onlyOrdinary = NewWord(cache, "zzonlyordinaryword");

            var decision = NewText(cache, MotifGenre.DecisionsTitle("project", 1), onlyDecision, shared);
            decision.GenresRC.Add(MotifGenre.Ensure(cache, "test"));
            decisionId = decision.Guid;

            var lost = NewText(cache, MotifGenre.DecisionsTitle("zzlostsrc", 1), onlyLost, shared, lostGenreId);

            var ordinary = NewText(cache, "zzordinarytext", onlyOrdinary, shared);
            ordinaryId = ordinary.Guid;

            var corpus = NewText(cache, "zzmotifcorpustext", shared);
            corpus.GenresRC.Add(MotifCorpusGenre.Ensure(cache, "test"));
            corpusId = corpus.Guid;
        });
        var before = File.ReadAllBytes(Project);

        var published = Publish();

        Assert.Equal(2, published.StrippedTexts);
        var motifClean = Assert.Single(published.Cleaned, cut => cut.Kind == "motif-text");
        Assert.Equal(2, motifClean.Count);
        Assert.Contains($"Text record {decisionId}", motifClean.Places);
        Assert.Contains($"Text record {lostGenreId}", motifClean.Places);
        Assert.DoesNotContain(published.Cleaned, cut => cut.Kind == "excluded-text");

        var rendered = CommandTextRenderer.Render(CommandOutcome<ProjectPublishedResponse>.Success(published), asJson: false).Output;
        Assert.Contains("2 text(s) stripped.", rendered, StringComparison.Ordinal);

        Assert.Equal(before, File.ReadAllBytes(Project));
        var xml = Encoding.UTF8.GetString(File.ReadAllBytes(Copy));
        Assert.DoesNotContain(decisionId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(lostGenreId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("zzonlydecisionword", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("zzonlylostword", xml, StringComparison.Ordinal);
        Assert.Contains(ordinaryId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(corpusId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zzonlyordinaryword", xml, StringComparison.Ordinal);
        Assert.Contains("zzsharedtextword", xml, StringComparison.Ordinal);
        AssertNoDanglingObjSurs(xml);

        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        var remaining = copy.ServiceLocator.GetInstance<ITextRepository>().AllInstances().Select(text => text.Guid).ToHashSet();
        Assert.Equal(new[] { ordinaryId, corpusId }.OrderBy(id => id), remaining.OrderBy(id => id));
    }

    [Fact]
    public void ExcludeTextStripsByGuidAndTitleEvenWithPersonWorkAndSharedWords()
    {
        var byGuidId = Guid.Empty;
        var byTitleId = Guid.Empty;
        var keptId = Guid.Empty;
        var decisionId = Guid.Empty;
        Edit((cache, _) =>
        {
            var onlyExcluded = NewWord(cache, "zzonlyexcluded");
            var sharedExcluded = NewWord(cache, "zzsharedexcluded");
            var keptWord = NewWord(cache, "zzkeptword");

            var byGuid = NewText(cache, "sample bible_h", onlyExcluded, sharedExcluded);
            var seg = byGuid.ContentsOA.ParagraphsOS.OfType<IStTxtPara>().First().SegmentsOS.First();
            var note = cache.ServiceLocator.GetInstance<INoteFactory>().Create();
            seg.NotesOS.Add(note);
            note.Content.set_String(cache.DefaultAnalWs, "zzhumanprivate /home/zzaccount/secret.txt");
            byGuidId = byGuid.Guid;

            var byTitle = NewText(cache, "caf\u00e9 sample news_h".Normalize(NormalizationForm.FormD), sharedExcluded);
            byTitleId = byTitle.Guid;

            var kept = NewText(cache, "sample public", keptWord);
            keptId = kept.Guid;

            var decision = NewText(cache, MotifGenre.DecisionsTitle("project", 1), keptWord);
            decision.GenresRC.Add(MotifGenre.Ensure(cache, "test"));
            decisionId = decision.Guid;
        });
        var before = File.ReadAllBytes(Project);

        var outcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, ExcludeTexts: [byGuidId.ToString("D"), "CAF\u00c9 SAMPLE NEWS_H", decisionId.ToString("D")]),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var published = outcome.Value!;
        Assert.Equal(3, published.StrippedTexts);
        Assert.Equal(1, Assert.Single(published.Cleaned, cut => cut.Kind == "motif-text").Count);
        Assert.Equal(2, Assert.Single(published.Cleaned, cut => cut.Kind == "excluded-text").Count);

        Assert.Equal(before, File.ReadAllBytes(Project));
        var xml = Encoding.UTF8.GetString(File.ReadAllBytes(Copy));
        foreach (var secret in new[] { "zzonlyexcluded", "zzsharedexcluded", "zzhumanprivate", "sample bible_h", "news_h" })
            Assert.DoesNotContain(secret, xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(byGuidId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(byTitleId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(decisionId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(keptId.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zzkeptword", xml, StringComparison.Ordinal);
        AssertNoDanglingObjSurs(xml);

        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        var keptText = Assert.Single(copy.ServiceLocator.GetInstance<ITextRepository>().AllInstances());
        Assert.Equal(keptId, keptText.Guid);
    }

    [Fact]
    public void UnknownOrBlankExcludeTextRefusesAndWritesNothing()
    {
        Edit((cache, _) => NewText(cache, "sample public", NewWord(cache, "zzpublicword")));

        var unknown = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, ExcludeTexts: ["does-not-exist"]), TestActors.Person);
        Assert.False(unknown.Succeeded);
        Assert.Equal(RefusalCodes.ProjectInvalid, unknown.Refusal?.Code);
        Assert.Contains("does-not-exist", unknown.Refusal?.Message ?? "", StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)));

        var unknownWithDrop = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, ExcludeTexts: [Guid.NewGuid().ToString("D")], DropTexts: true),
            TestActors.Person);
        Assert.False(unknownWithDrop.Succeeded);
        Assert.Equal(RefusalCodes.ProjectInvalid, unknownWithDrop.Refusal?.Code);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)));

        var blank = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, ExcludeTexts: ["   "]), TestActors.Person);
        Assert.False(blank.Succeeded);
        Assert.Equal(RefusalCodes.ProjectInvalid, blank.Refusal?.Code);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)));
    }

    [Fact]
    public void DropTextsStripsEveryTextAndLeavesSourceUntouched()
    {
        var decisionId = Guid.Empty;
        var textAId = Guid.Empty;
        var textBId = Guid.Empty;
        Edit((cache, _) =>
        {
            var shared = NewWord(cache, "zzdropword");
            var decision = NewText(cache, MotifGenre.DecisionsTitle("project", 1), shared);
            decision.GenresRC.Add(MotifGenre.Ensure(cache, "test"));
            decisionId = decision.Guid;
            textAId = NewText(cache, "sample one", shared).Guid;
            textBId = NewText(cache, "sample two", shared).Guid;
        });
        var before = File.ReadAllBytes(Project);

        var outcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, DropTexts: true), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var published = outcome.Value!;
        Assert.Equal(3, published.StrippedTexts);
        Assert.Equal(1, Assert.Single(published.Cleaned, cut => cut.Kind == "motif-text").Count);
        Assert.Equal(2, Assert.Single(published.Cleaned, cut => cut.Kind == "excluded-text").Count);

        Assert.Equal(before, File.ReadAllBytes(Project));
        var xml = Encoding.UTF8.GetString(File.ReadAllBytes(Copy));
        foreach (var id in new[] { decisionId, textAId, textBId })
            Assert.DoesNotContain(id.ToString(), xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("zzdropword", xml, StringComparison.Ordinal);
        AssertNoDanglingObjSurs(xml);

        using var copy = new FwDataProjectLoader().LoadCache(Copy);
        Assert.Empty(copy.ServiceLocator.GetInstance<ITextRepository>().AllInstances());
    }

    [Fact]
    public void PrivateWordRefusesMatchesAcrossProjectAndLimitsPlacesToTenWithoutEchoing()
    {
        const string privateWord = "ZzAliceSecret";
        var folder = Path.GetDirectoryName(Project)!;
        Edit((cache, _) =>
        {
            // 1. Sense note (case-insensitive substring inside a longer word)
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.GeneralNote.set_String(cache.DefaultAnalWs, Ts(cache, "pre" + privateWord.ToLowerInvariant() + "post"));

            // 2. Text paragraph (case-insensitive uppercase)
            NewText(cache, "public title", NewWord(cache, "x" + privateWord.ToUpperInvariant() + "y"));

            // 3. Guide / Notebook paragraph + 9 more records => 12+ total places
            for (var i = 0; i < 10; i++)
            {
                var rec = cache.ServiceLocator.GetInstance<IRnGenericRecFactory>().Create(Guid.NewGuid());
                cache.LangProject.ResearchNotebookOA.RecordsOC.Add(rec);
                rec.Title = Ts(cache, $"guide {i}");
                rec.DescriptionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
                var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                rec.DescriptionOA.ParagraphsOS.Add(para);
                para.Contents = Ts(cache, $"Mentioned {privateWord} in paragraph {i}.");
            }
        });
        Directory.CreateDirectory(Path.Combine(folder, "SharedSettings"));
        File.WriteAllText(Path.Combine(folder, "SharedSettings", "LexiconSettings.plsx"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><ProjectLexiconSettings><Note>{privateWord}</Note></ProjectLexiconSettings>");
        File.WriteAllText(Path.Combine(folder, "WritingSystemStore", $"qaa-{privateWord.ToLowerInvariant()}.ldml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><ldml><identity><language type=\"qaa\"/></identity></ldml>");
        var sourceBefore = File.ReadAllBytes(Project);

        var publishOutcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, PrivateWords: [privateWord]), TestActors.Person);

        Assert.False(publishOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, publishOutcome.Refusal!.Code);
        Assert.DoesNotContain(privateWord, publishOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("holds a private word in ", publishOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("; the first 10: ", publishOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(10, CountListedPlaces(publishOutcome.Refusal.Message));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)));
        Assert.Equal(sourceBefore, File.ReadAllBytes(Project));

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Project, PrivateWords: [privateWord]));

        Assert.False(checkOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, checkOutcome.Refusal!.Code);
        Assert.DoesNotContain(privateWord, checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("holds a private word in ", checkOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("; the first 10: ", checkOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(10, CountListedPlaces(checkOutcome.Refusal.Message));
        Assert.Equal(sourceBefore, File.ReadAllBytes(Project));
    }

    [Fact]
    public void PrivateWordInSettingsCommentWritingSystemAndFileNameRefusesPublishAndCheck()
    {
        const string wordInComment = "ZzCommentName";
        const string wordInLdml = "ZzLdmlName";
        const string wordInDest = "ZzDestName";
        var folder = Path.GetDirectoryName(Project)!;
        Directory.CreateDirectory(Path.Combine(folder, "SharedSettings"));
        File.WriteAllText(Path.Combine(folder, "SharedSettings", "LexiconSettings.plsx"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><ProjectLexiconSettings><!-- {wordInComment} --><Path>/home/zzme/a.txt</Path></ProjectLexiconSettings>");
        File.WriteAllText(Path.Combine(folder, "WritingSystemStore", "qaa-x-zztest.ldml"),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?><ldml><identity><language type=\"qaa\"/></identity><comment>{wordInLdml}</comment></ldml>");

        var commentCheck = ProjectPublishCommand.Check(new ProjectPublishCheckRequest(Project, PrivateWords: [wordInComment]));
        Assert.False(commentCheck.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, commentCheck.Refusal!.Code);
        Assert.Contains("file 'SharedSettings/LexiconSettings.plsx', comment", commentCheck.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wordInComment, commentCheck.Refusal.Message, StringComparison.OrdinalIgnoreCase);

        var ldmlCheck = ProjectPublishCommand.Check(new ProjectPublishCheckRequest(Project, PrivateWords: [wordInLdml]));
        Assert.False(ldmlCheck.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, ldmlCheck.Refusal!.Code);
        Assert.Contains("file 'WritingSystemStore/qaa-x-zztest.ldml', element comment", ldmlCheck.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wordInLdml, ldmlCheck.Refusal.Message, StringComparison.OrdinalIgnoreCase);

        var settingsBoth = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, PrivateWords: [wordInComment, wordInLdml]), TestActors.Person);
        Assert.False(settingsBoth.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, settingsBoth.Refusal!.Code);
        Assert.Contains("holds a private word in 2 places", settingsBoth.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("holds a home folder path", settingsBoth.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wordInComment, settingsBoth.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wordInLdml, settingsBoth.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)));

        File.Delete(Path.Combine(folder, "SharedSettings", "LexiconSettings.plsx"));
        File.Delete(Path.Combine(folder, "WritingSystemStore", "qaa-x-zztest.ldml"));
        var namedCopy = Path.Combine(_root, "public", $"{wordInDest.ToLowerInvariant()}.fwdata");
        var destRefusal = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, namedCopy, PrivateWords: [wordInDest]), TestActors.Person);
        Assert.False(destRefusal.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, destRefusal.Refusal!.Code);
        Assert.Contains("the name of the file", destRefusal.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wordInDest, destRefusal.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.GetDirectoryName(namedCopy)));
    }

    [Fact]
    public void MultiplePrivateWordsIgnoreRemovedIssuesAndStrippedTextsAndSucceedWhenClean()
    {
        const string wordInIssue = "ZzIssueOnlyName";
        const string wordInMotifText = "ZzMotifTextOnlyName";
        const string wordAbsent = "ZzAbsentName";
        Ok(IssueCommands.Add(new AddIssueRequest(Project, V, $"issue mentioning {wordInIssue}", Intent: "hidden"),
            TestActors.Person));
        Edit((cache, _) =>
        {
            var decision = NewText(cache, MotifGenre.DecisionsTitle("project", 1), NewWord(cache, wordInMotifText));
            decision.GenresRC.Add(MotifGenre.Ensure(cache, "test"));
            NewText(cache, "public text", NewWord(cache, "zzpublicword"));
        });

        var publishOutcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, PrivateWords: [wordInIssue, wordInMotifText, wordAbsent]),
            TestActors.Person);

        Assert.True(publishOutcome.Succeeded, publishOutcome.Refusal?.Code + ": " + publishOutcome.Refusal?.Message);
        var published = publishOutcome.Value!;
        Assert.Null(published.PrivateWordsNote);
        var renderedPublish = CommandTextRenderer.Render(publishOutcome, asJson: false).Output;
        Assert.DoesNotContain("Names in notes and texts were not looked for", renderedPublish, StringComparison.Ordinal);

        var serializedResponse = JsonSerializer.Serialize(published);
        foreach (var word in new[] { wordInIssue, wordInMotifText, wordAbsent })
            Assert.DoesNotContain(word, serializedResponse, StringComparison.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(Copy)!, "*", SearchOption.AllDirectories))
        {
            var contents = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            foreach (var word in new[] { wordInIssue, wordInMotifText, wordAbsent })
                Assert.DoesNotContain(word, contents, StringComparison.OrdinalIgnoreCase);
        }

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Copy, PrivateWords: [wordInIssue, wordInMotifText, wordAbsent]));
        Assert.True(checkOutcome.Succeeded, checkOutcome.Refusal?.Code + ": " + checkOutcome.Refusal?.Message);
        Assert.Null(checkOutcome.Value!.PrivateWordsNote);
        var renderedCheck = CommandTextRenderer.Render(checkOutcome, asJson: false).Output;
        Assert.DoesNotContain("Names in notes and texts were not looked for", renderedCheck, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankOrWhitespacePrivateWordRefusesOnPublishAndCheck(string badWord)
    {
        var publishOutcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, PrivateWords: [badWord]), TestActors.Person);
        Assert.False(publishOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectInvalid, publishOutcome.Refusal!.Code);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Copy)));

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Project, PrivateWords: ["valid", badWord]));
        Assert.False(checkOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectInvalid, checkOutcome.Refusal!.Code);
    }

    [Fact]
    public void OmittingPrivateWordReportsOneLineNoteOnPublishAndCheck()
    {
        var publishOutcome = ProjectPublishCommand.Publish(new ProjectPublishRequest(Project, Copy), TestActors.Person);
        Assert.True(publishOutcome.Succeeded, publishOutcome.Refusal?.Code + ": " + publishOutcome.Refusal?.Message);
        var published = publishOutcome.Value!;
        Assert.Equal(ProjectPublishCommand.PrivateWordsOmittedNote, published.PrivateWordsNote);
        var publishText = CommandTextRenderer.Render(publishOutcome, asJson: false).Output;
        Assert.Single(publishText.Split('\n'), line => line.Contains("Names in notes and texts were not looked for", StringComparison.Ordinal));
        Assert.Contains("--private-word", published.PrivateWordsNote, StringComparison.Ordinal);

        var checkOutcome = ProjectPublishCommand.Check(new ProjectPublishCheckRequest(Copy));
        Assert.True(checkOutcome.Succeeded, checkOutcome.Refusal?.Code + ": " + checkOutcome.Refusal?.Message);
        var checkedCopy = checkOutcome.Value!;
        Assert.Equal(ProjectPublishCommand.PrivateWordsOmittedNote, checkedCopy.PrivateWordsNote);
        var checkText = CommandTextRenderer.Render(checkOutcome, asJson: false).Output;
        Assert.Single(checkText.Split('\n'), line => line.Contains("Names in notes and texts were not looked for", StringComparison.Ordinal));
        Assert.Contains("--private-word", checkedCopy.PrivateWordsNote, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivateWordMatchesAcrossNfcAndNfdForms()
    {
        Edit((cache, _) =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.GeneralNote.set_String(cache.DefaultAnalWs, Ts(cache, "Author: ZzJos\u00e9 and ZzMari\u0301a"));
        });

        var publishOutcome = ProjectPublishCommand.Publish(
            new ProjectPublishRequest(Project, Copy, PrivateWords: ["ZzJose\u0301"]), TestActors.Person);
        Assert.False(publishOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, publishOutcome.Refusal!.Code);
        Assert.Contains("holds a private word in 1 place", publishOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ZzJos\u00e9", publishOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ZzJose\u0301", publishOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Project, PrivateWords: ["ZzMar\u00eda"]));
        Assert.False(checkOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, checkOutcome.Refusal!.Code);
        Assert.Contains("holds a private word in 1 place", checkOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ZzMar\u00eda", checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ZzMari\u0301a", checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MultipleFilesWithPrivateWordInFileNameAreAllCounted()
    {
        const string word = "ZzMultiFile";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project)!, "WritingSystemStore", $"qaa-{word.ToLowerInvariant()}.ldml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><ldml><identity><language type=\"qaa\"/></identity></ldml>");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project)!, "WritingSystemStore", $"qab-{word.ToLowerInvariant()}.ldml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><ldml><identity><language type=\"qab\"/></identity></ldml>");

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Project, PrivateWords: [word]));

        Assert.False(checkOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, checkOutcome.Refusal!.Code);
        Assert.Contains("holds a private word in 2 places", checkOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(word, checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PrivateWordInMalformedOrMachineNamedFileNameIsNotEchoed()
    {
        const string word = "ZzBadXmlName";
        var badName = Environment.MachineName.Length >= 3
            ? $"qaa-{Environment.MachineName.ToLowerInvariant()}-{word.ToLowerInvariant()}.ldml"
            : $"qaa-{word.ToLowerInvariant()}.ldml";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Project)!, "WritingSystemStore", badName), "<broken");

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Project, PrivateWords: [word]));

        Assert.False(checkOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, checkOutcome.Refusal!.Code);
        Assert.Contains("cannot be read as XML", checkOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(word, checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);

        var scan = MotifPublicationScan.Read(
            [(Path.GetFileName(Project), Project), ("WritingSystemStore/" + badName, Path.Combine(Path.GetDirectoryName(Project)!, "WritingSystemStore", badName))],
            new HashSet<Guid>(), [word]);
        var combined = string.Join("; ", MotifScanRefusal.Grouped(scan.Refusals));
        Assert.DoesNotContain(word, combined, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PrivateWordInFwDataCommentPiAndUrlEncodedLinkIsRefused()
    {
        const string wordComment = "ZzFwComment";
        const string wordPi = "ZzFwPi";
        const string wordEncoded = "Zz Encoded";
        var xml = File.ReadAllText(Project);
        var insertAt = xml.IndexOf("<rt ", StringComparison.Ordinal);
        Assert.True(insertAt > 0);
        xml = xml.Insert(insertAt, $"<!-- {wordComment} --><?motif-note {wordPi}?>");
        var closeAt = xml.LastIndexOf("</languageproject>", StringComparison.Ordinal);
        Assert.True(closeAt > 0);
        xml = xml.Insert(closeAt,
            $"<rt class=\"RnGenericRec\" guid=\"{Guid.NewGuid():D}\"><Title><AUni ws=\"en\"><Run externalLink=\"https://example.org/Zz%20Encoded\">link</Run></AUni></Title></rt>");
        File.WriteAllText(Project, xml);

        var checkOutcome = ProjectPublishCommand.Check(
            new ProjectPublishCheckRequest(Project, PrivateWords: [wordComment, wordPi, wordEncoded]));

        Assert.False(checkOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectPublishUnsafe, checkOutcome.Refusal!.Code);
        Assert.Contains("holds a private word in 3 places", checkOutcome.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(wordComment, checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wordPi, checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Encoded", checkOutcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountListedPlaces(string message)
    {
        var marker = "; the first 10: ";
        var start = message.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expected '{marker}' in: {message}");
        var list = message[(start + marker.Length)..].TrimEnd('.');
        return list.Split("; ", StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static void AssertNoDanglingObjSurs(string xml)
    {
        var records = Regex.Matches(xml, "<rt [^>]*?guid=\"([^\"]+)\"").Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(Regex.Matches(xml, "<objsur [^>]*?guid=\"([^\"]+)\""),
            match => Assert.Contains(match.Groups[1].Value, records));
    }

    private static IWfiWordform NewWord(LcmCache cache, string form) =>
        cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(form, cache.DefaultVernWs));

    private static IText NewText(LcmCache cache, string title, params IWfiWordform[] words) =>
        NewText(cache, title, words, id: null);

    private static IText NewText(LcmCache cache, string title, IWfiWordform word, IWfiWordform word2, Guid id) =>
        NewText(cache, title, [word, word2], id);

    private static IText NewText(LcmCache cache, string title, IWfiWordform[] words, Guid? id)
    {
        var services = cache.ServiceLocator;
        var text = id is { } given ? services.GetInstance<ITextFactory>().Create(given) : services.GetInstance<ITextFactory>().Create();
        text.Name.set_String(cache.DefaultAnalWs, title);
        var contents = services.GetInstance<IStTextFactory>().Create();
        text.ContentsOA = contents;
        var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
        contents.ParagraphsOS.Add(paragraph);
        paragraph.Contents = TsStringUtils.MakeString(
            string.Join(" ", words.Select(word => word.Form.get_String(cache.DefaultVernWs).Text)), cache.DefaultVernWs);
        var segment = paragraph.SegmentsOS.Count > 0 ? paragraph.SegmentsOS[0]
            : services.GetInstance<ISegmentFactory>().Create(paragraph, 0, cache, Guid.NewGuid());
        foreach (var word in words) segment.AnalysesRS.Add(word);
        return text;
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

    private void Edit(Action<LcmCache, Dictionary<string, IRnGenericRec>> edit) => Edit(Project, edit);

    private void Edit(string project, Action<LcmCache, Dictionary<string, IRnGenericRec>> edit)
    {
        var loader = new FwDataProjectLoader();
        using var cache = FwDataProjectLoader.AdoptPrivateProject(loader.LoadCache(project));
        var records = cache.ServiceLocator.GetInstance<IRnGenericRecRepository>();
        var issues = MotifIssueReader.Read(cache).All.ToDictionary(node => node.DisplayId, node => records.GetObject(node.Guid));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => edit(cache, issues));
        loader.Save(cache, project);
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
