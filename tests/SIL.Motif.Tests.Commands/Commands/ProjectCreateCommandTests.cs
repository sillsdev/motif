using System.Xml.Linq;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Generator;
using SIL.Motif.Host;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.WritingSystems;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectCreateCommandTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-project-create-");

    public ProjectCreateCommandTests() => Directory.CreateDirectory(_root);

    /// <summary>
    /// A created project reopens with the named writing systems, keeps an apostrophe inside a word, and holds an empty
    /// phoneme set with only FieldWorks' reserved boundary markers: no phonemes, entries or texts.
    /// </summary>
    [Fact]
    public void CreatesABlankProjectWithTheNamedWritingSystemsAndOnlyTheReservedMarkers()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            _root, "Kiswahili", "swh", "Kiswahili", "'", null));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var created = outcome.Value!;
        var expectedPath = Path.Combine(_root, "Kiswahili", "Kiswahili.fwdata");
        Assert.Equal(Path.GetFullPath(expectedPath), created.FwDataPath);
        Assert.Equal("swh", created.Vernacular);
        Assert.Equal("Kiswahili", created.VernacularName);
        Assert.Equal("Swa", created.VernacularAbbreviation);
        Assert.Equal(["'"], created.WordFormingCharacters);
        Assert.Equal("en", created.Analysis);
        // Offline, 'swh' stays 'swh'; an online SLDR lookup canonicalises it to 'sw' and writes sw.ldml instead.
        var store = Path.Combine(_root, "Kiswahili", "WritingSystemStore");
        Assert.True(File.Exists(Path.Combine(store, "swh.ldml")));
        Assert.False(File.Exists(Path.Combine(store, "sw.ldml")));

        using var cache = new FwDataProjectLoader().LoadScratchCopy(created.FwDataPath);
        var vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
        Assert.Equal("swh", vernacular.LanguageTag);
        Assert.Equal("swh", cache.LangProject.HomographWs);
        Assert.Equal(ActiveParserParameters.HermitCrab,
            ActiveParserParameters.Read(cache.LangProject.MorphologicalDataOA.ParserParameters));
        Assert.Equal("en", cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.LanguageTag);
        Assert.Single(cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems);
        Assert.Equal(["kwa'heri", "rafiki"], new WritingSystemWordTokeniser(vernacular).Tokenise("kwa'heri, rafiki."));

        var set = Assert.Single(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS);
        Assert.Empty(set.PhonemesOC);
        Assert.Equal(
            new[] { LangProjectTags.kguidPhRuleMorphBdry, LangProjectTags.kguidPhRuleWordBdry }.Order(),
            set.BoundaryMarkersOC.Select(marker => marker.Guid).Order());
        Assert.Equal(["#", "+"], set.BoundaryMarkersOC
            .Select(marker => marker.CodesOS.Single().Representation.get_String(cache.DefaultVernWs).Text).Order());
        Assert.Empty(cache.LangProject.LexDbOA.Entries);
        Assert.Empty(cache.LangProject.Texts);
    }

    /// <summary>Every list of FieldWorks' template is there, with its entries' ids, and none of its grammar.</summary>
    [Fact]
    public void ACreatedProjectHasEveryListOfTheTemplateAndNoneOfItsGrammar()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Lists", "qaa"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(outcome.Value!.FwDataPath);
        AssertHasTemplateLists(cache);
        Assert.Empty(Assert.Single(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS).PhonemesOC);
        Assert.Empty(cache.LangProject.PhonologicalDataOA.NaturalClassesOS);
        Assert.Empty(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS);
        Assert.NotEmpty(cache.LangProject.SemanticDomainListOA.PossibilitiesOS);
        Assert.NotEmpty(cache.LangProject.StylesOC);
    }

    [Fact]
    public void InitializingAddsOnlyTheListsAProjectLacksAltogether()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Lacking", "qaa"));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var path = outcome.Value!.FwDataPath;
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, lease))
        {
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.GenreListOA = null;
                cache.LangProject.DiscourseDataOA.ChartMarkersOA = null;
                cache.LangProject.LexDbOA.ReferencesOA = null;
                cache.LangProject.PeopleOA = null;
                cache.LangProject.RolesOA.PossibilitiesOS.Clear();
            });
            loader.Save(cache, path);
        }

        var initialized = ProjectInitializationCommand.Initialize(
            new ProjectInitializationRequest(path, ProjectInitializationCommand.ConfirmationPhrase),
            Path.Combine(_root, "worker"));

        Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
        Assert.Equal(["GenreList", "People", "References", "ChartMarkers"], initialized.Value!.ListsAdded);
        using var reopened = loader.LoadScratchCopy(path);
        Assert.Empty(reopened.LangProject.RolesOA.PossibilitiesOS);
        AssertHasTemplateLists(reopened, except: "Roles");
    }

    /// <summary>A name LibLCM would rewrite is kept as given, and nothing of the plain-named creation stays.</summary>
    [Theory]
    [InlineData("My Project's words")]
    [InlineData("Kiswahîli ŋ (draft) #2 [a;b]")]
    public void KeepsAProjectNameAsGiven(string name)
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, name, "qaa"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var folder = Path.Combine(_root, name);
        Assert.Equal(Path.Combine(folder, name + ".fwdata"), outcome.Value!.FwDataPath);
        Assert.False(Directory.Exists(Path.Combine(folder, FwDataProjectLoader.CreationStagingFolder)));
        Assert.DoesNotContain(FwDataProjectLoader.CreationStagingFolder, File.ReadAllText(outcome.Value.FwDataPath),
            StringComparison.Ordinal);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(outcome.Value.FwDataPath);
        AssertHasTemplateLists(cache);
        Assert.Equal(Path.Combine(folder, "LinkedFiles"), cache.LangProject.LinkedFilesRootDir);
    }

    [Fact]
    public void ACreationStoppedBeforeItsLastStepLeavesNoProjectAndTheNameCanBeUsedAgain()
    {
        var folder = Path.Combine(_root, "Stopped");
        var fwData = Path.Combine(folder, "Stopped.fwdata");
        Directory.CreateDirectory(folder);
        using (var lease = ProjectApplyLease.TryAcquire(fwData)!)
            Assert.Throws<OperationCanceledException>(() =>
                new StoppedBeforePublishLoader().CreateProject(fwData, "swh", "en", lease, _ => { }));
        Assert.False(File.Exists(fwData));
        Assert.True(Directory.Exists(Path.Combine(folder, FwDataProjectLoader.CreationStagingFolder)));

        var retry = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Stopped", "swh"));

        Assert.True(retry.Succeeded, retry.Refusal?.Message);
        Assert.False(Directory.Exists(Path.Combine(folder, FwDataProjectLoader.CreationStagingFolder)));
    }

    private sealed class StoppedBeforePublishLoader : FwDataProjectLoader
    {
        internal override void PublishProject(string stagedFwDataPath, string fwDataPath) =>
            throw new OperationCanceledException("Stopped before the project file moved into place.");
    }

    [Fact]
    public void AFailureInsideLibLcmCreationRemovesTheFolderSoTheNameCanBeRetried()
    {
        var request = new ProjectCreateRequest(_root, "Broken", "swh");

        var failed = ProjectCreateCommand.Create(request, new BrokenTemplateLoader());

        Assert.False(failed.Succeeded);
        Assert.Equal("project-create.failed", failed.Refusal!.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "Broken")));
        var retry = ProjectCreateCommand.Create(request);
        Assert.True(retry.Succeeded, retry.Refusal?.Message);
    }

    private sealed class BrokenTemplateLoader : FwDataProjectLoader
    {
        internal override void PrepareTemplates(string folder)
        {
            base.PrepareTemplates(folder);
            File.WriteAllText(Path.Combine(folder, "POS.xml"), "<LangProject><broken");
        }
    }

    /// <summary>A project made from a blank LibLCM project, as Motif made it before, gets every list it lacks.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("fr")]
    public void InitializingAnOlderMotifProjectAddsItsListsUnderTheTemplatesEnglishNames(string analysis)
    {
        var path = CreateAsMotifDidBefore("Older", analysis);

        var initialized = Initialize(path);

        Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
        var added = initialized.Value!.ListsAdded!;
        Assert.Equal(13, added.Count);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Empty(FieldWorksTemplate.MissingLists(cache));
        var english = cache.WritingSystemFactory.GetWsFromStr("en");
        Assert.Equal("Genres", cache.LangProject.GenreListOA.Name.get_String(english).Text);
        var lists = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances();
        foreach (var list in lists)
            foreach (var ws in list.Name.AvailableWritingSystemIds)
                Assert.DoesNotContain(list.Name.get_String(ws).Text,
                    new[] { "GenreList", "AffixCategories", "ChartMarkers", "ConstChartTempl", "TextMarkupTags", "TimeOfDay" });
        Assert.Contains("Added the FieldWorks lists it lacked: ", SIL.Motif.Cli.Rendering.CommandTextRenderer.Render(
            initialized, asJson: false).Output, StringComparison.Ordinal);
    }

    /// <summary>A created project has every domain of the template's list with its questions.</summary>
    [Fact]
    public void ACreatedProjectHasEverySemanticDomainWithItsQuestionsAndASenseCanTakeOne()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Domains", "swh"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains("CC BY-SA 4.0", SIL.Motif.Cli.Rendering.CommandTextRenderer.Render(
            outcome, asJson: false).Output, StringComparison.Ordinal);
        var expected = XDocument.Load(Path.Combine(FieldWorksTemplate.Folder, "SemDom.xml"))
            .Descendants("CmSemanticDomain")
            .ToDictionary(domain => Guid.Parse((string)domain.Attribute("guid")!),
                domain => domain.Elements("Questions").Elements("CmDomainQ").Count());
        Assert.True(expected.Count > 1700);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(outcome.Value!.FwDataPath);
        var domains = cache.ServiceLocator.GetInstance<ICmSemanticDomainRepository>().AllInstances()
            .ToDictionary(domain => domain.Guid);
        Assert.Equal(expected.Count, domains.Count);
        foreach (var (id, questions) in expected)
            Assert.Equal(questions, domains[id].QuestionsOS.Count);

        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.SemanticDomainsRC.Add(domains[Universe]);
            Assert.Equal([domains[Universe]], sense.SemanticDomainsRC.ToArray());
        });
    }

    [Fact]
    public void TheNoticeNamesTheLibLcmVersionTheListComesFrom()
    {
        var root = RepoPaths.FindRepoRoot();
        var version = XDocument.Load(Path.Combine(root, "SilVersions.props"))
            .Descendants("SilLCModelPackageVersion").Single().Value;

        Assert.Contains("SIL.LCModel " + version,
            File.ReadAllText(Path.Combine(root, "THIRD-PARTY-NOTICES.md")), StringComparison.Ordinal);
    }

    private static readonly Guid Universe = Guid.Parse("63403699-07C1-43F3-A47C-069D6E4316E5");

    [Fact]
    public void InitializingWithoutTheOptionLeavesTheSemanticDomainsOutAndSaysSo()
    {
        var path = CreateAsMotifDidBefore("NoDomains", "en");

        var first = Initialize(path);
        var again = Initialize(path);

        foreach (var initialized in new[] { first, again })
        {
            Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
            Assert.Contains("--add-semantic-domains", initialized.Value!.SemanticDomainsNote, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("SemanticDomainList", first.Value!.ListsAdded!);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.False(FieldWorksTemplate.HasSemanticDomains(cache));
    }

    [Fact]
    public void TheOptionFillsAnEmptySemanticDomainListOfAnInitializedProject()
    {
        var path = CreateAsMotifDidBefore("Empty", "fr");
        Assert.True(Initialize(path).Succeeded);

        var initialized = Initialize(path, addSemanticDomains: true);

        Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
        Assert.Equal(["SemanticDomainList"], initialized.Value!.ListsAdded);
        Assert.Contains("CC BY-SA 4.0", initialized.Value.SemanticDomainsNote, StringComparison.Ordinal);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Contains(cache.LangProject.SemanticDomainListOA.PossibilitiesOS, domain => domain.Guid == Universe);
    }

    [Fact]
    public void TheOptionLeavesAChangedFullListAndItsSensesAsTheyAre()
    {
        var created = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Full", "swh"));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var path = created.Value!.FwDataPath;
        var own = Guid.Empty;
        var sense = Guid.Empty;
        var count = 0;
        Change(path, cache =>
        {
            var english = cache.WritingSystemFactory.GetWsFromStr("en");
            var repository = cache.ServiceLocator.GetInstance<ICmSemanticDomainRepository>();
            var renamed = repository.GetObject(Universe);
            renamed.Name.set_String(english, "Our universe");
            own = AddOwnDomain(cache);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var added = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(added);
            added.SemanticDomainsRC.Add(renamed);
            sense = added.Guid;
            count = repository.Count;
        });

        var initialized = Initialize(path, addSemanticDomains: true);

        Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
        Assert.DoesNotContain("SemanticDomainList", initialized.Value!.ListsAdded ?? []);
        Assert.Contains("left them as they are", initialized.Value.SemanticDomainsNote, StringComparison.Ordinal);
        using var reopened = new FwDataProjectLoader().LoadScratchCopy(path);
        var domains = reopened.ServiceLocator.GetInstance<ICmSemanticDomainRepository>();
        Assert.Equal(count, domains.Count);
        Assert.True(reopened.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(own));
        Assert.Equal("Our universe", domains.GetObject(Universe).Name
            .get_String(reopened.WritingSystemFactory.GetWsFromStr("en")).Text);
        Assert.Equal([domains.GetObject(Universe)], reopened.ServiceLocator.GetInstance<ILexSenseRepository>()
            .GetObject(sense).SemanticDomainsRC.ToArray());
    }

    [Fact]
    public void TheOptionLeavesAPartlyFilledListAsItIs()
    {
        var path = CreateAsMotifDidBefore("Partly", "en");
        var own = Guid.Empty;
        Change(path, cache => own = AddOwnDomain(cache));

        var initialized = Initialize(path, addSemanticDomains: true);

        Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
        Assert.DoesNotContain("SemanticDomainList", initialized.Value!.ListsAdded!);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Equal([own], cache.LangProject.SemanticDomainListOA.PossibilitiesOS.Select(domain => domain.Guid));
    }

    private static Guid AddOwnDomain(LcmCache cache)
    {
        cache.LangProject.SemanticDomainListOA ??=
            cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
        var domain = cache.ServiceLocator.GetInstance<ICmSemanticDomainFactory>().Create();
        cache.LangProject.SemanticDomainListOA.PossibilitiesOS.Add(domain);
        return domain.Guid;
    }

    private void Change(string path, Action<LcmCache> change)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, lease);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => change(cache));
        loader.Save(cache, path);
    }

    [Fact]
    public void AFailureWhileAddingTheListsSavesNothing() =>
        AssertNotSaved(new ListFailureLoader());

    [Fact]
    public void AFailureSavingTheListsSavesNothing() =>
        AssertNotSaved(new SaveFailureLoader(saveFirst: false));

    [Fact]
    public void AFailureAfterTheSaveIsNotASuccessAndKeepsTheRecoveryCopy()
    {
        var path = CreateAsMotifDidBefore("Unsure", "en");

        var outcome = Initialize(path, new SaveFailureLoader(saveFirst: true));

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.outcome-unknown", outcome.Refusal!.Code);
        Assert.True(File.Exists(outcome.Refusal.Facts!["recoveryCopyPath"]));
    }

    private void AssertNotSaved(FwDataProjectLoader loader)
    {
        var path = CreateInitializedWithoutSomeLists("Unsaved");
        var original = File.ReadAllBytes(path);

        var outcome = Initialize(path, loader);

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.not-saved", outcome.Refusal!.Code);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    private string CreateInitializedWithoutSomeLists(string name)
    {
        var path = CreateAsMotifDidBefore(name, "en");
        var initialized = Initialize(path);
        Assert.True(initialized.Succeeded, initialized.Refusal?.Message);
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, lease);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.GenreListOA = null;
            cache.LangProject.PeopleOA = null;
        });
        loader.Save(cache, path);
        return path;
    }

    private CommandOutcome<ProjectInitializationResponse> Initialize(
        string path, FwDataProjectLoader? loader = null, bool addSemanticDomains = false) =>
        ProjectInitializationCommand.Initialize(
            new ProjectInitializationRequest(path, ProjectInitializationCommand.ConfirmationPhrase, addSemanticDomains),
            Path.Combine(_root, "worker"), loader);

    private string CreateAsMotifDidBefore(string name, string analysis)
    {
        var path = Path.Combine(_root, name, name + ".fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.CreateBlankProject(path, "qaa", analysis, lease);
        cache.ServiceLocator.WritingSystemManager.Save();
        loader.Save(cache, path);
        return path;
    }

    private sealed class ListFailureLoader : FwDataProjectLoader
    {
        internal override void AddMissingLists(LcmCache cache)
        {
            base.AddMissingLists(cache);
            throw new InvalidOperationException("Injected failure while adding the lists.");
        }
    }

    private sealed class SaveFailureLoader(bool saveFirst) : FwDataProjectLoader
    {
        public override void Save(LcmCache cache)
        {
            if (saveFirst) base.Save(cache);
            throw new IOException("Injected save failure.");
        }
    }

    // Reads the template file itself, so the comparison does not go through the code that copies it.
    private static void AssertHasTemplateLists(LcmCache cache, string? except = null)
    {
        var records = XDocument.Load(Path.Combine(FieldWorksTemplate.Folder, "NewLangProj.fwdata"))
            .Root!.Elements("rt").ToDictionary(record => (string)record.Attribute("guid")!);
        var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var lists = records.Values.Where(record => (string)record.Attribute("class")! == "CmPossibilityList").ToArray();
        Assert.Equal(31, lists.Length);
        foreach (var list in lists)
        {
            var field = records[(string)list.Attribute("ownerguid")!].Elements().Single(element =>
                element.Elements("objsur").Any(item => (string)item.Attribute("guid")! == (string)list.Attribute("guid")!));
            if (field.Name.LocalName == except) continue;
            Assert.True(objects.IsValidObjectId(Guid.Parse((string)list.Attribute("guid")!)), field.Name.LocalName);
            foreach (var item in list.Elements("Possibilities").Elements("objsur"))
                Assert.True(objects.IsValidObjectId(Guid.Parse((string)item.Attribute("guid")!)), field.Name.LocalName);
        }
    }

    [Fact]
    public void AWritingSystemFailureVerifyingTheNewProjectRemovesItsFolderSoTheSameNameCanBeRetried()
    {
        var request = new ProjectCreateRequest(_root, "NewProject", "swh");

        var failure = Assert.Throws<SIL.Motif.Projection.ProjectWritingSystemsUnavailableException>(() =>
            ProjectCreateCommand.Create(request, new WritingSystemFailsOnOpenLoader()));

        Assert.Contains("WritingSystemStore", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "NewProject")));
        var retry = ProjectCreateCommand.Create(request);
        Assert.True(retry.Succeeded, retry.Refusal?.Message);
    }

    // Creating writes the project; reopening it to verify fails as a project whose writing system cannot be loaded.
    private sealed class WritingSystemFailsOnOpenLoader : FwDataProjectLoader
    {
        public override LcmCache LoadCache(string fwDataFilePath, string? templatesFolder = null) =>
            throw SIL.Motif.Projection.ProjectWritingSystemsUnavailableException.MissingStore(fwDataFilePath);

        public override LcmCache LoadScratchCache(PrivateProjectCopy copy, string? templatesFolder = null) =>
            throw SIL.Motif.Projection.ProjectWritingSystemsUnavailableException.MissingStore(copy.FwDataPath);
    }

    [Fact]
    public void SetsVernacularAbbreviationAndPersistsNameAndAbbreviationForDisplay()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            _root, "NorthSami", "se", "North Sami", null, "en", "sme"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var created = outcome.Value!;
        Assert.Equal("se", created.Vernacular);
        Assert.Equal("North Sami", created.VernacularName);
        Assert.Equal("sme", created.VernacularAbbreviation);
        Assert.Equal("en", created.Analysis);

        var renderedCreated = SIL.Motif.Cli.Rendering.CommandTextRenderer.Render(outcome, asJson: false).Output;
        Assert.Contains("Vernacular: se (North Sami, sme)", renderedCreated, StringComparison.Ordinal);

        var store = Path.Combine(_root, "NorthSami", "WritingSystemStore");
        Assert.True(File.Exists(Path.Combine(store, "se.ldml")));
        Assert.False(File.Exists(Path.Combine(store, "sme.ldml")));

        using var cache = new FwDataProjectLoader().LoadScratchCopy(created.FwDataPath);
        var vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
        Assert.Equal("se", vernacular.LanguageTag);
        Assert.Equal("North Sami", vernacular.Language.Name);
        Assert.Equal("sme", vernacular.Abbreviation);
        Assert.Equal("North Sami", vernacular.DisplayLabel);

        var displays = WritingSystemDisplayReader.Read(cache);
        var displayed = Assert.Single(displays, ws => ws.Kind == WritingSystemKind.Vernacular);
        Assert.Equal("se", displayed.Id);
        Assert.Equal("North Sami", displayed.Name);
        Assert.Equal("sme", displayed.Abbreviation);

        var renderedWs = SIL.Motif.Cli.Rendering.CommandTextRenderer.Render(
            CommandOutcome<WritingSystemsResponse>.Success(new WritingSystemsResponse(true, displays)),
            asJson: false).Output;
        Assert.Contains("Vernacular 1: North Sami (se, sme) [default]", renderedWs, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesIso639ThreeTagToBcp47TagWithStandardNameAndIso3Abbreviation()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            _root, "NorthSamiIso3", "sme"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var created = outcome.Value!;
        Assert.Equal("se", created.Vernacular);
        Assert.Equal("Northern Sami", created.VernacularName);
        Assert.Equal("sme", created.VernacularAbbreviation);

        var store = Path.Combine(_root, "NorthSamiIso3", "WritingSystemStore");
        Assert.True(File.Exists(Path.Combine(store, "se.ldml")));
        Assert.False(File.Exists(Path.Combine(store, "sme.ldml")));

        using var cache = new FwDataProjectLoader().LoadScratchCopy(created.FwDataPath);
        var vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
        Assert.Equal("se", vernacular.LanguageTag);
        Assert.Equal("Northern Sami", vernacular.Language.Name);
        Assert.Equal("sme", vernacular.Abbreviation);
        Assert.Equal("Northern Sami", vernacular.DisplayLabel);

        var displays = WritingSystemDisplayReader.Read(cache);
        var renderedWs = SIL.Motif.Cli.Rendering.CommandTextRenderer.Render(
            CommandOutcome<WritingSystemsResponse>.Success(new WritingSystemsResponse(true, displays)),
            asJson: false).Output;
        Assert.Contains("Vernacular 1: Northern Sami (se, sme) [default]", renderedWs, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitVernacularAbbreviationOverridesIso639ThreeDefault()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            _root, "NorthSamiOverride", "sme", "North Sami", null, "en", "nsm"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var created = outcome.Value!;
        Assert.Equal("se", created.Vernacular);
        Assert.Equal("North Sami", created.VernacularName);
        Assert.Equal("nsm", created.VernacularAbbreviation);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(created.FwDataPath);
        var vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem;
        Assert.Equal("North Sami", vernacular.Language.Name);
        Assert.Equal("nsm", vernacular.Abbreviation);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\nb")]
    public void RefusesInvalidVernacularAbbreviationWithoutCreatingAnything(string abbreviation)
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            _root, "BadAbbr", "se", "North Sami", null, "en", abbreviation));

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectCreateInvalidAbbreviation, outcome.Refusal!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void RefusesIso639ThreeVernacularTagThatMatchesAnalysisTag()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            _root, "SameLang", "eng", null, null, "en"));

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectCreateInvalidWritingSystem, outcome.Refusal!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Theory]
    [InlineData("se", true, "se", null)]
    [InlineData("sme", true, "se", "sme")]
    [InlineData("SME", true, "se", "sme")]
    [InlineData("swh", true, "swh", null)]
    [InlineData("tam", true, "ta", "tam")]
    [InlineData("isl", true, "is", "isl")]
    [InlineData("tur", true, "tr", "tur")]
    [InlineData("eng", true, "en", "eng")]
    [InlineData("qaa", true, "qaa", null)]
    [InlineData("qaa-x-smk", true, "qaa-x-smk", null)]
    [InlineData("not a tag", false, "not a tag", null)]
    [InlineData("zzz", false, "zzz", null)]
    [InlineData("", false, "", null)]
    public void ResolvesWritingSystemTagsAndIso639ThreeFallbacks(
        string raw, bool expectedOk, string expectedTag, string? expectedIso3)
    {
        Assert.Equal(expectedOk, ProjectCreateCommand.TryResolveWritingSystemTag(raw, out var tag, out var iso3));
        Assert.Equal(expectedTag, tag);
        Assert.Equal(expectedIso3, iso3);
    }

    [Fact]
    public void DefaultsTheAnalysisWritingSystemToEnglishAndDeclaresNoExtraWordFormingCharacters()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Plain", "swh"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("en", outcome.Value!.Analysis);
        Assert.Empty(outcome.Value.WordFormingCharacters);
    }

    [Fact]
    public void ACreatedProjectHasTheListsOfAFieldWorksProject()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Listed", "swh"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(outcome.Value!.FwDataPath);
        Assert.NotNull(cache.LangProject.GenreListOA);
        Assert.NotNull(cache.LangProject.TextMarkupTagsOA);
        Assert.NotNull(cache.LangProject.RolesOA);
        Assert.NotNull(cache.LangProject.LexDbOA.ReferencesOA);
    }

    [Fact]
    public void CreatedProjectSetsHomographWsToVernacularSoCitationFormsDoNotAssignSpuriousNumbers()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Sample", "qaa", "Sample", null, "en"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(outcome.Value!.FwDataPath);
        Assert.Equal("qaa", cache.LangProject.HomographWs);

        var vernHandle = cache.DefaultVernWs;
        var entries = new List<ILexEntry>();
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var factory = cache.ServiceLocator.GetInstance<ILexEntryFactory>();
            foreach (var form in new[] { "alpha", "beta", "gamma" })
            {
                var entry = factory.Create();
                entry.CitationForm.set_String(vernHandle, form);
                entries.Add(entry);
            }
        });
        Assert.Equal([0, 0, 0], entries.Select(entry => entry.HomographNumber).ToArray());

        // Genuine homographs still receive 1 and 2.
        ILexEntry twin = null!;
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            twin = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            twin.CitationForm.set_String(vernHandle, "alpha");
        });
        Assert.Equal([1, 2], new[] { entries[0].HomographNumber, twin.HomographNumber });
        Assert.Equal([0, 0], new[] { entries[1].HomographNumber, entries[2].HomographNumber });
    }

    [Fact]
    public void NeverOverwritesAnExistingProjectFolder()
    {
        var existing = Path.Combine(_root, "Taken");
        Directory.CreateDirectory(existing);
        var marker = Path.Combine(existing, "keep.txt");
        File.WriteAllText(marker, "mine");

        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Taken", "swh"));

        Assert.False(outcome.Succeeded);
        Assert.Equal("project-create.exists", outcome.Refusal!.Code);
        Assert.Equal(["keep.txt"], Directory.GetFileSystemEntries(existing).Select(Path.GetFileName));
        Assert.Equal("mine", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData("", "swh", null, null, "project-create.invalid-name")]
    [InlineData("a/b", "swh", null, null, "project-create.invalid-name")]
    [InlineData("CON", "swh", null, null, "project-create.invalid-name")]
    [InlineData("ends.", "swh", null, null, "project-create.invalid-name")]
    [InlineData("Ok", "not a tag", null, null, "project-create.invalid-writing-system")]
    [InlineData("Ok", "swh", null, "not a tag", "project-create.invalid-writing-system")]
    [InlineData("Ok", "en", null, null, "project-create.invalid-writing-system")]
    [InlineData("Ok", "swh", "' ", null, "project-create.invalid-word-forming")]
    public void RefusesAnInvalidRequestWithoutCreatingAnything(
        string name, string vernacular, string? wordForming, string? analysis, string code)
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(_root, name, vernacular, null, wordForming, analysis));

        Assert.False(outcome.Succeeded);
        Assert.Equal(code, outcome.Refusal!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void RefusesAMissingParentFolder()
    {
        var outcome = ProjectCreateCommand.Create(new ProjectCreateRequest(
            Path.Combine(_root, "missing"), "Ok", "swh"));

        Assert.False(outcome.Succeeded);
        Assert.Equal("project-create.folder-not-found", outcome.Refusal!.Code);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Theory]
    [InlineData("'’", new[] { "'", "’" })]
    [InlineData("''", new[] { "'" })]
    [InlineData("", new string[0])]
    public void ReadsWordFormingCharactersOnePerCharacterWithoutDuplicates(string raw, string[] expected)
    {
        Assert.True(ProjectCreateCommand.TryReadWordForming(raw, out var characters, out _));
        Assert.Equal(expected, characters);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ACleanUpKeepsTheFolderAndFilesOfASecondCreateThatArrivesBetweenTheTwoSteps()
    {
        var folder = Path.Combine(_root, "Raced");
        Directory.CreateDirectory(folder);
        var fwData = Path.Combine(folder, "Raced.fwdata");
        File.WriteAllText(Path.Combine(folder, "partial.tmp"), "first create's leftover");
        var lease = ProjectApplyLease.TryAcquire(fwData)!;
        var second = Path.Combine(folder, "Second.fwdata");

        ProjectCreateCommand.EmptyUnderLease(folder);
        File.WriteAllText(second, "second create's project");
        ProjectCreateCommand.ReleaseAndRemoveIfEmpty(folder, lease);

        Assert.False(File.Exists(Path.Combine(folder, "partial.tmp")));
        Assert.Equal("second create's project", File.ReadAllText(second));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void ACleanUpOfAnEmptyFolderRemovesItAndTheLeaseFiles()
    {
        var folder = Path.Combine(_root, "Failed");
        Directory.CreateDirectory(folder);
        var lease = ProjectApplyLease.TryAcquire(Path.Combine(folder, "Failed.fwdata"))!;

        ProjectCreateCommand.EmptyUnderLease(folder);
        ProjectCreateCommand.ReleaseAndRemoveIfEmpty(folder, lease);

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task TwoCreatesOfOneNameAtOnceLeaveExactlyOneWorkingProject()
    {
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "Twice", "swh")))));

        Assert.Equal(1, outcomes.Count(outcome => outcome.Succeeded));
        Assert.All(outcomes.Where(outcome => !outcome.Succeeded),
            outcome => Assert.Contains(outcome.Refusal!.Code, new[] { "project-create.exists", "apply.in-progress" }));
        using var cache = new FwDataProjectLoader().LoadScratchCopy(Path.Combine(_root, "Twice", "Twice.fwdata"));
        Assert.Equal("swh", cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.LanguageTag);
    }

    [RequiresUnixFact]
    public void ACleanUpHoldsTheLeaseUntilLockFilesAreRemovedSoAConcurrentAcquirerCannotLoseItsLock()
    {
        var folder = Path.Combine(_root, "LockHeldUnderDelete");
        Directory.CreateDirectory(folder);
        var fwData = Path.Combine(folder, "LockHeldUnderDelete.fwdata");
        var lease = ProjectApplyLease.TryAcquire(fwData)!;
        ProjectApplyLease? racedBeforeDelete = null;

        ProjectCreateCommand.EmptyUnderLease(folder);
        ProjectCreateCommand.ReleaseAndRemoveIfEmpty(folder, lease, beforeLockFilesDeleted: () =>
        {
            racedBeforeDelete = ProjectApplyLease.TryAcquire(fwData);
        });

        try
        {
            Assert.Null(racedBeforeDelete);
            Assert.False(lease.IsHeld);
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            racedBeforeDelete?.Dispose();
        }
    }

    [RequiresUnixFact]
    public void ACleanUpPreservesANewCreatorThatEntersAfterLockUnlinkBeforeFolderDelete()
    {
        var folder = Path.Combine(_root, "RacedAfterUnlink");
        Directory.CreateDirectory(folder);
        var fwData = Path.Combine(folder, "RacedAfterUnlink.fwdata");
        var lease = ProjectApplyLease.TryAcquire(fwData)!;
        ProjectApplyLease? concurrent = null;

        ProjectCreateCommand.EmptyUnderLease(folder);
        ProjectCreateCommand.ReleaseAndRemoveIfEmpty(folder, lease, beforeLockFilesDeleted: null, afterLockFilesDeleted: () =>
        {
            concurrent = ProjectApplyLease.TryAcquire(fwData);
            File.WriteAllText(Path.Combine(folder, "Second.fwdata"), "second create");
        });

        try
        {
            Assert.NotNull(concurrent);
            Assert.True(Directory.Exists(folder));
            Assert.True(File.Exists(ProjectApplyLease.PathFor(fwData)));
            Assert.True(File.Exists(Path.Combine(folder, "Second.fwdata")));
            Assert.Null(ProjectApplyLease.TryAcquire(fwData));
        }
        finally
        {
            concurrent?.Dispose();
        }
    }

    [Fact]
    public void AVerificationFailureStillHoldsTheLeaseWhileVerificationAndCleanupRun()
    {
        var folder = Path.Combine(_root, "VerifyLease");
        var fwData = Path.Combine(folder, "VerifyLease.fwdata");
        var loader = new LeaseProbingLoader(fwData);

        Assert.Throws<SIL.Motif.Projection.ProjectWritingSystemsUnavailableException>(() =>
            ProjectCreateCommand.Create(new ProjectCreateRequest(_root, "VerifyLease", "swh"), loader));

        Assert.True(loader.ProbedDuringVerify);
        Assert.Null(loader.ConcurrentLeaseDuringVerify);
        Assert.False(Directory.Exists(folder));
    }

    private sealed class LeaseProbingLoader(string fwDataPath) : FwDataProjectLoader
    {
        public bool ProbedDuringVerify { get; private set; }
        public ProjectApplyLease? ConcurrentLeaseDuringVerify { get; private set; }

        public override LcmCache LoadCache(string fwDataFilePath, string? templatesFolder = null)
        {
            ProbedDuringVerify = true;
            ConcurrentLeaseDuringVerify = ProjectApplyLease.TryAcquire(fwDataPath);
            ConcurrentLeaseDuringVerify?.Dispose();
            throw SIL.Motif.Projection.ProjectWritingSystemsUnavailableException.MissingStore(fwDataFilePath);
        }
    }
}
