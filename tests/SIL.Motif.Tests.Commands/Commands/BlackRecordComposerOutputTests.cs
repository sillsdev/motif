using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The Black exemptions checked against what the real composers emit, not against hand-built operations.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class BlackRecordComposerOutputTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private sealed record Project(string Path, string Vernacular, string Analysis, string Category, string Class, string Stem, string Sense);

    private Project NewProject()
    {
        using var cache = pristine.NewScratch();
        IMoInflClass? inflectionClass = null;
        Guid stem = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            var msa = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();
            stem = msa.Guid;
            inflectionClass = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            msa.PartOfSpeechRA.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(cache.DefaultAnalWs, "Class A");
        });
        var project = new Project(cache.ProjectId.Path,
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs), cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs),
            CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value, CanonicalId.FromGuid(inflectionClass!.Guid).Value,
            CanonicalId.FromGuid(stem).Value, CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value);
        new FwDataProjectLoader().Save(cache);
        cache.Dispose();
        return project;
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static void Draft(Project project, string name) =>
        Assert.True(ProposalCommands.New(new(project.Path, Version, name, "Change " + name), TestActors.Person).Succeeded);

    private static void Compose(Project project, string draft, string verb, object intent)
    {
        var staged = ProposalCommands.ComposeIntent(new(project.Path, Version, draft, verb, Json(intent)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
    }

    private static CommandOutcome<BlackRecordResponse> Black(Project project, string draft, string category) =>
        ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(project.Path, Version, draft, NotApplicable: category, Reason: "Because"),
            TestActors.Person);

    private static string Kinds(Project project, string draft)
    {
        using var database = ProjectMotifDatabase.Open(project.Path);
        var document = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(draft).ProposalJson!);
        return string.Join(", ", document.Operations.Select(operation => $"{operation.Kind}[{operation.Target}->{operation.EntityId}]"));
    }

    private static CommandOutcome<ProposalFinalizedResponse> Finalize(Project project, string draft)
    {
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(project.Path, Version,
            ProposalCommands.Show(new ShowProposalRequest(project.Path, Version, draft), TestActors.Person).Value!.ProposalId, "Why.")).Succeeded);
        return ProposalCommands.Finalize(new FinalizeRequest(project.Path, Version, draft), TestActors.Person);
    }

    private static void AssertPasses(Project project, string draft, string category)
    {
        var black = Black(project, draft, category);
        Assert.True(black.Succeeded, black.Refusal?.Message + " :: " + Kinds(project, draft));
        var finalized = Finalize(project, draft);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
    }

    private static void AssertRefused(Project project, string draft, string category)
    {
        var black = Black(project, draft, category);
        Assert.False(black.Succeeded, "should be refused :: " + Kinds(project, draft));
        Assert.Equal("proposal.black-exemption-violated", black.Refusal!.Code);
    }

    [Fact]
    public void ANewEntryGivenAnExistingClassIsLexiconWork()
    {
        var project = NewProject();
        Draft(project, "entry");
        Compose(project, "entry", "compose-author-lexical-entry", new
        {
            form = "vitabu", formWs = project.Vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "books", analysisWs = project.Analysis, msa = new { kind = "stem", category = project.Category, inflectionClass = project.Class },
        });

        AssertPasses(project, "entry", BlackRecords.Lexicon);
    }

    [Fact]
    public void ReTaggingAnExistingStemsClassNeedsAMechanismRecord()
    {
        var project = NewProject();
        Draft(project, "retag");
        Compose(project, "retag", "compose-edit-stem-inflection-class",
            new { target = project.Stem, expectedInflectionClass = (string?)null, inflectionClass = project.Class });

        AssertRefused(project, "retag", BlackRecords.Lexicon);
        AssertRefused(project, "retag", BlackRecords.Senses);
        var mechanism = ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(project.Path, Version, "retag", Rung: 3, Section: "3.1",
            Tried: ["1:no category separates them", "2:no sound conditions it"]), TestActors.Person);
        Assert.True(mechanism.Succeeded, mechanism.Refusal?.Message);
        Assert.True(Finalize(project, "retag").Succeeded);
    }

    [Fact]
    public void ANewExceptionFeatureIsRefusedUnderALexiconExemptionWhoeverComposedIt()
    {
        var project = NewProject();
        Draft(project, "feature");
        Compose(project, "feature", "compose-author-exception-feature", new { name = "Loan stem", ws = project.Analysis, abbreviation = "loan" });

        AssertRefused(project, "feature", BlackRecords.Lexicon);
    }

    [Fact]
    public void ASenseAddedToAnEntryPassesTheSensesExemption()
    {
        var project = NewProject();
        Draft(project, "sense");
        Compose(project, "sense", "compose-add-sense", new
        {
            entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value, gloss = "a second meaning", analysisWs = project.Analysis,
        });

        AssertPasses(project, "sense", BlackRecords.Senses);
    }

    [Fact]
    public void AGlossEditPassesTheGlossesExemption()
    {
        var project = NewProject();
        Draft(project, "gloss");
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(project.Path, Version, "gloss", project.Sense, project.Analysis, "renamed"),
            TestActors.Person).Succeeded);

        AssertPasses(project, "gloss", BlackRecords.Glosses);
    }

    [Fact]
    public void ADeletedSensePassesTheCleanupExemptionButAGlossEditDoesNot()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid entryId = default, sense = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.Form.set_String(cache.DefaultVernWs, "tuig");
            var msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            foreach (var gloss in new[] { "year", "annual" })
            {
                var created = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(created);
                created.Gloss.set_String(cache.DefaultAnalWs, gloss);
                created.MorphoSyntaxAnalysisRA = msa;
                sense = created.Guid;
            }
        });
        var project = new Project(path, "", cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs), "", "", "", CanonicalId.FromGuid(sense).Value);
        new FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Draft(project, "tidy");
        Compose(project, "tidy", "compose-delete-sense", new { target = project.Sense, owner = CanonicalId.FromGuid(entryId).Value });

        AssertPasses(project, "tidy", BlackRecords.Cleanup);

        Draft(project, "tidy-gloss");
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, Version, "tidy-gloss", project.Sense, project.Analysis, "x"),
            TestActors.Person).Succeeded);
        AssertRefused(project, "tidy-gloss", BlackRecords.Cleanup);
    }

    [Theory]
    [InlineData("grammar/moInflAffixSlot/deleteSlot", true)]
    [InlineData("grammar/phRegularRule/removeRefOutput", true)]
    [InlineData("lexical/lexDb/retireEntries", true)]
    [InlineData("lexical/lexEntry/mergeEntries", false)]
    [InlineData("lexical/lexEntry/merge", true)]
    [InlineData("lexical/lexSense/setGloss", false)]
    [InlineData("lists/cmPossibility/setName", false)]
    [InlineData("grammar/moInflAffixSlot/setName", false)]
    public void CleanupAllowsExactlyTheRemoveRetireAndMergeVerbs(string kind, bool allowed) =>
        Assert.Equal(allowed, BlackRecords.RemovesOrMerges(kind));

    private static SIL.Motif.Commands.Store.DraftOperation Operation(string kind, string target, string? created = null) =>
        new() { OperationId = CanonicalId.Mint().Value, Kind = kind, Target = target, EntityId = created };

    private static BlackRecords.Violation? Check(string category, BlackRecords.GrammarListLookup? lists,
        params SIL.Motif.Commands.Store.DraftOperation[] operations)
    {
        var draft = new SIL.Motif.Commands.Store.DraftDocument { ProposalId = CanonicalId.Mint().Value };
        foreach (var operation in operations) draft.Operations.Add(operation);
        return BlackRecords.FirstViolation(new BlackRecordView(BlackRecords.NotApplicable, null, null, [], category, "Because", null),
            draft, lists);
    }

    [Theory]
    [InlineData("grammar/moStemMsa/setInflectionClass")]
    [InlineData("grammar/moStemMsa/clearInflectionClass")]
    [InlineData("grammar/moStemMsa/createMsFeatures")]
    [InlineData("grammar/moStemMsa/addRefProdRestrict")]
    [InlineData("grammar/moStemMsa/addRefSlots")]
    public void ReTaggingAnExistingStemIsRefusedButTaggingANewEntrysStemIsNot(string kind)
    {
        var entry = CanonicalId.Mint().Value;
        var stem = CanonicalId.Mint().Value;

        Assert.NotNull(Check(BlackRecords.Lexicon, null, Operation(kind, stem)));
        Assert.Null(Check(BlackRecords.Lexicon, null, Operation(BlackRecords.CreateEntryKind, CanonicalId.Mint().Value, entry),
            Operation("lexical/lexEntry/createMorphoSyntaxAnalyses", entry, stem), Operation(kind, stem)));
    }

    [Fact]
    public void APossibilityIsClassifiedByTheListThatOwnsIt()
    {
        var grammar = CanonicalId.Mint().Value;
        var other = CanonicalId.Mint().Value;
        var created = CanonicalId.Mint().Value;
        BlackRecords.GrammarListLookup lists = id => id == grammar ? true : id == other ? false : null;

        Assert.NotNull(Check(BlackRecords.Senses, lists, Operation("lists/cmPossibility/setName", grammar)));
        Assert.Null(Check(BlackRecords.Senses, lists, Operation("lists/cmPossibility/setName", other)));
        // An item the draft creates belongs to the list it was created in, for the edits that follow.
        Assert.Null(Check(BlackRecords.Senses, lists, Operation("lists/cmPossibilityList/createPossibilities", other, created),
            Operation("lists/cmPossibility/setName", created)));
        Assert.NotNull(Check(BlackRecords.Senses, lists, Operation("lists/cmPossibilityList/createPossibilities", grammar, created)));
    }

    [Theory]
    [InlineData("grammar/phPhonData/createPhonRules", true)]
    [InlineData("grammar/partOfSpeech/createInflectionClasses", true)]
    [InlineData("lexical/lexEntry/createAlternateForms", true)]
    [InlineData("lexical/lexDb/createEntries", false)]
    [InlineData("lexical/lexEntry/createSenses", false)]
    [InlineData("grammar/moInflAffixSlot/setName", false)]
    public void ABugFixMayNotCreateWhatTheLadderGoverns(string kind, bool refused) =>
        Assert.Equal(refused, Check(BlackRecords.BugFix, null,
            Operation(kind, CanonicalId.Mint().Value, CanonicalId.Mint().Value)) is not null);

    [Fact]
    public void ANewSourcePassesTheGuideExemption()
    {
        var project = NewProject();
        Draft(project, "source");
        Compose(project, "source", "compose-add-source", new
        {
            id = "stories", name = "Stories", kind = "corpus", path = "stories.txt", origin = "Field notes", licence = "Private",
        });

        AssertPasses(project, "source", BlackRecords.Guide);
    }

    [Fact]
    public void APublicationsOwnListDecidesItNotTheListsGroup()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid publication = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.LangProject.LexDbOA.PublicationTypesOA;
            var item = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(item);
            publication = item.Guid;
        });
        new FwDataProjectLoader().Save(cache);
        cache.Dispose();
        var project = new Project(path, "", "", "", "", "", "");
        Draft(project, "publication");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var document = ProposalCommands.DeserializeDraft(repository.GetDraft("publication").ProposalJson!);
            document.Operations.Add(Operation("lists/cmPossibility/setName", CanonicalId.FromGuid(publication).Value));
            repository.SaveDraft("publication", ProposalCommands.SerializeDraft(document));
        }

        var black = Black(project, "publication", BlackRecords.Senses);

        // No Baseline was captured, so the saved project answered.
        Assert.True(black.Succeeded, black.Refusal?.Message);
    }

    [Fact]
    public void CleanupReadsRealEnvironmentTextsFromTheProjectCache()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid allomorph = default, keep = default, duplicate = default, different = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            allomorph = entry.LexemeFormOA.Guid;
            var factory = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>();
            var envs = cache.LangProject.PhonologicalDataOA.EnvironmentsOS;
            IPhEnvironment MakeEnv(string pattern)
            {
                var env = factory.Create();
                envs.Add(env);
                env.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString(pattern, cache.DefaultVernWs);
                return env;
            }
            keep = MakeEnv("/ _ [Vw]").Guid;
            duplicate = MakeEnv("/ _ [Vw]").Guid;
            different = MakeEnv("/ _ [Cn]").Guid;
        });
        new FwDataProjectLoader().Save(cache);
        cache.Dispose();

        static SIL.Motif.Commands.Store.DraftOperation EnvOp(string kind, Guid target, Guid member) => new()
        {
            OperationId = CanonicalId.Mint().Value,
            Kind = kind,
            Target = CanonicalId.FromGuid(target).Value,
            After = new Dictionary<string, JsonElement>
            {
                ["member"] = JsonSerializer.SerializeToElement(CanonicalId.FromGuid(member).Value),
            },
        };

        var project = new Project(path, "", "", "", "", "", "");
        Draft(project, "env-dup");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var document = ProposalCommands.DeserializeDraft(repository.GetDraft("env-dup").ProposalJson!);
            document.Operations.Add(EnvOp("grammar/moStemAllomorph/removeRefPhoneEnv", allomorph, duplicate));
            document.Operations.Add(EnvOp("grammar/moStemAllomorph/addRefPhoneEnv", allomorph, keep));
            repository.SaveDraft("env-dup", ProposalCommands.SerializeDraft(document));
        }
        var ok = Black(project, "env-dup", BlackRecords.Cleanup);
        Assert.True(ok.Succeeded, ok.Refusal?.Message);

        Draft(project, "env-diff");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var document = ProposalCommands.DeserializeDraft(repository.GetDraft("env-diff").ProposalJson!);
            document.Operations.Add(EnvOp("grammar/moStemAllomorph/removeRefPhoneEnv", allomorph, duplicate));
            document.Operations.Add(EnvOp("grammar/moStemAllomorph/addRefPhoneEnv", allomorph, different));
            repository.SaveDraft("env-diff", ProposalCommands.SerializeDraft(document));
        }
        AssertRefused(project, "env-diff", BlackRecords.Cleanup);
    }

    [Fact]
    public void LexiconReadsRealStemAndAffixFormsFromTheProjectCache()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid stemForm = default, affixForm = default, stemType = default, affixType = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            stemForm = entry.LexemeFormOA.Guid;
            var morphTypes = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>();
            stemType = morphTypes.GetObject(MoMorphTypeTags.kguidMorphStem).Guid;
            affixType = morphTypes.GetObject(MoMorphTypeTags.kguidMorphSuffix).Guid;
            var affix = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(affix);
            affix.MorphTypeRA = morphTypes.GetObject(affixType);
            affixForm = affix.Guid;
        });
        new FwDataProjectLoader().Save(cache);
        cache.Dispose();

        static SIL.Motif.Commands.Store.DraftOperation FormOp(string kind, Guid target, string? key = null, Guid? value = null,
            Guid? entityId = null) => new()
        {
            OperationId = CanonicalId.Mint().Value,
            Kind = kind,
            Target = CanonicalId.FromGuid(target).Value,
            EntityId = entityId is { } id ? CanonicalId.FromGuid(id).Value : null,
            After = key is null || value is null
                ? new Dictionary<string, JsonElement>()
                : new Dictionary<string, JsonElement>
                {
                    [key] = JsonSerializer.SerializeToElement(CanonicalId.FromGuid(value.Value).Value),
                },
        };

        void SaveOps(Project project, string draftName, params SIL.Motif.Commands.Store.DraftOperation[] ops)
        {
            Draft(project, draftName);
            using var database = ProjectMotifDatabase.Open(path);
            var repository = new ProposalRepository(database);
            var document = ProposalCommands.DeserializeDraft(repository.GetDraft(draftName).ProposalJson!);
            foreach (var op in ops) document.Operations.Add(op);
            repository.SaveDraft(draftName, ProposalCommands.SerializeDraft(document));
        }

        var project = new Project(path, "", "", "", "", "", "");
        var unknownId = Guid.NewGuid();
        SaveOps(project, "stem-respell", FormOp("grammar/moForm/setForm", stemForm));
        Assert.True(Black(project, "stem-respell", BlackRecords.Lexicon).Succeeded);

        SaveOps(project, "affix-respell", FormOp("grammar/moForm/setForm", affixForm));
        AssertRefused(project, "affix-respell", BlackRecords.Lexicon);
        AssertRefused(project, "affix-respell", BlackRecords.Senses);
        AssertRefused(project, "affix-respell", BlackRecords.Glosses);
        AssertRefused(project, "affix-respell", BlackRecords.Guide);

        SaveOps(project, "stem-type-as-form", FormOp("grammar/moForm/setForm", stemType));
        AssertRefused(project, "stem-type-as-form", BlackRecords.Lexicon);

        SaveOps(project, "unknown-form", FormOp("grammar/moForm/setForm", unknownId));
        AssertRefused(project, "unknown-form", BlackRecords.Lexicon);

        SaveOps(project, "stem-to-stem-type", FormOp("grammar/moForm/editMorphType", stemForm, "morphType", stemType));
        Assert.True(Black(project, "stem-to-stem-type", BlackRecords.Lexicon).Succeeded);

        SaveOps(project, "stem-to-affix-type", FormOp("grammar/moForm/editMorphType", stemForm, "morphType", affixType));
        AssertRefused(project, "stem-to-affix-type", BlackRecords.Lexicon);

        SaveOps(project, "stem-to-unknown-type", FormOp("grammar/moForm/editMorphType", stemForm, "morphType", unknownId));
        AssertRefused(project, "stem-to-unknown-type", BlackRecords.Lexicon);

        SaveOps(project, "affix-to-affix-type", FormOp("grammar/moForm/editMorphType", affixForm, "morphType", affixType));
        AssertRefused(project, "affix-to-affix-type", BlackRecords.Lexicon);

        SaveOps(project, "stem-set-stem-type", FormOp("grammar/moForm/setMorphType", stemForm, "ref", stemType));
        Assert.True(Black(project, "stem-set-stem-type", BlackRecords.Lexicon).Succeeded);

        SaveOps(project, "stem-set-affix-type", FormOp("grammar/moForm/setMorphType", stemForm, "ref", affixType));
        AssertRefused(project, "stem-set-affix-type", BlackRecords.Lexicon);

        SaveOps(project, "stem-clear-type", FormOp("grammar/moForm/clearMorphType", stemForm));
        Assert.True(Black(project, "stem-clear-type", BlackRecords.Lexicon).Succeeded);

        SaveOps(project, "affix-clear-type", FormOp("grammar/moForm/clearMorphType", affixForm));
        AssertRefused(project, "affix-clear-type", BlackRecords.Lexicon);

        var newEntry = Guid.NewGuid();
        var newStemForm = Guid.NewGuid();
        SaveOps(project, "created-stem",
            FormOp(BlackRecords.CreateEntryKind, Guid.NewGuid(), entityId: newEntry),
            FormOp("lexical/lexEntry/createLexemeForm", newEntry, "morphType", stemType, entityId: newStemForm),
            FormOp("grammar/moForm/setForm", newStemForm));
        Assert.True(Black(project, "created-stem", BlackRecords.Lexicon).Succeeded);

        var newAffixEntry = Guid.NewGuid();
        var newAffixForm = Guid.NewGuid();
        SaveOps(project, "created-affix",
            FormOp(BlackRecords.CreateEntryKind, Guid.NewGuid(), entityId: newAffixEntry),
            FormOp("lexical/lexEntry/createLexemeForm", newAffixEntry, "morphType", affixType, entityId: newAffixForm),
            FormOp("grammar/moForm/setForm", newAffixForm));
        AssertRefused(project, "created-affix", BlackRecords.Lexicon);
    }

    [Fact]
    public void LexEntryInflTypeOperationsAreRefusedUnderLexiconAndBugFixExemptions()
    {
        Assert.True(BlackRecords.EditsGrammar("lexical/lexEntryInflType/create"));
        Assert.True(BlackRecords.EditsGrammar("lexical/lexEntryInflType/createInflFeats"));
        Assert.True(BlackRecords.EditsGrammar("lexical/lexEntryInflType/deleteInflFeats"));

        var target = CanonicalId.Mint().Value;
        Assert.NotNull(Check(BlackRecords.Lexicon, null, Operation("lexical/lexEntryInflType/create", target, CanonicalId.Mint().Value)));
        Assert.NotNull(Check(BlackRecords.Lexicon, null, Operation("lexical/lexEntryInflType/createInflFeats", target, CanonicalId.Mint().Value)));
        Assert.NotNull(Check(BlackRecords.Lexicon, null, Operation("lexical/lexEntryInflType/deleteInflFeats", target)));
        Assert.NotNull(Check(BlackRecords.BugFix, null, Operation("lexical/lexEntryInflType/create", target, CanonicalId.Mint().Value)));
        Assert.NotNull(Check(BlackRecords.BugFix, null, Operation("lexical/lexEntryInflType/createInflFeats", target, CanonicalId.Mint().Value)));
    }
}
