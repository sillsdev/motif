using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Composed batches carry advisories for patterns that usually belong in a different model; never refusals.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ComposeAdvisoryTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private sealed record Project(string Path, string Vernacular, string Analysis, string[] Entries, string[] Stems,
        string? InflectionClass);

    private Project NewProject(string draft, int extraEntries = 0, bool withClass = false)
    {
        using var cache = pristine.NewScratch();
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var seeded = new[] { entries.GetObject(pristine.Seed.FirstEntryId), entries.GetObject(pristine.Seed.SecondEntryId) };
        var created = new List<ILexEntry>();
        IMoInflClass? inflectionClass = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var index = 0; index < extraEntries; index++)
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.Form.set_String(cache.DefaultVernWs, $"advised{index}");
                created.Add(entry);
            }
            if (!withClass) return;
            var category = seeded[0].MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().PartOfSpeechRA;
            inflectionClass = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(cache.DefaultAnalWs, "Lone class");
            foreach (var msa in seeded.Select(entry => entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First()))
                msa.PartOfSpeechRA = category;
        });
        var project = new Project(cache.ProjectId.Path,
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs),
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs),
            seeded.Concat(created).Select(entry => CanonicalId.FromGuid(entry.Guid).Value).ToArray(),
            seeded.Select(entry => CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().Guid).Value)
                .ToArray(),
            inflectionClass is null ? null : CanonicalId.FromGuid(inflectionClass.Guid).Value);
        new FwDataProjectLoader().Save(cache);
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(project.Path, Version, draft, "advisories"), TestActors.Person).Succeeded);
        return project;
    }

    private static string AddMsaBatch(Project project, IEnumerable<string> targets) => $$$"""
        {"intents":[
          {"verb":"compose-author-part-of-speech","as":"verb","intent":{"name":"Verb","abbreviation":"v","ws":"{{{project.Analysis}}}"}},
          {"verb":"compose-add-morphosyntax-analysis",
           "forEach":{"targets":[{{{string.Join(",", targets.Select(target => $"\"{target}\""))}}}]},
           "intent":{"entry":"{target.id}","msa":{"kind":"stem","category":"@verb"},"gloss":"verb use","analysisWs":"{{{project.Analysis}}}"}}
        ]}
        """;

    [Fact]
    public void FiveIntentsAddingTheSameAnalysisAreAdvisedTowardAClassOrAffix()
    {
        var project = NewProject("repeated", extraEntries: 3);

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "repeated", AddMsaBatch(project, project.Entries)), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.RepeatedCondition, advisory.Code);
        Assert.Equal([1, 2, 3, 4, 5], advisory.Intents);
        Assert.Contains("derivational affix", advisory.Message);
        Assert.Same(batch.Value.Advisories, batch.Value.Bounded(1).Advisories);
    }

    [Fact]
    public void FewerThanFiveRepeatsCarryNoAdvisory()
    {
        var project = NewProject("few");

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "few", AddMsaBatch(project, project.Entries)), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Null(batch.Value!.Advisories);
    }

    private static string SharedEnvironmentBatch(Project project, string environment, string? naturalClass = null) => $$$"""
        {"intents":[
          {"verb":"compose-author-phoneme","intent":{"name":"a","representations":["zz"]},"as":"ph"},
          {{{naturalClass ?? ""}}}
          {"verb":"compose-author-environment","as":"env","intent":{"name":"shared","left":[{{{environment}}}],"right":[]}},
          {"verb":"compose-author-alternate-form","forEach":{"targets":[{{{string.Join(",", project.Entries.Select(entry => $"\"{entry}\""))}}}]},
           "intent":{"entry":"{target}","form":"x","formWs":"{{{project.Vernacular}}}","morphType":"{{{CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value}}}","environments":["@env"]}}
        ]}
        """;

    [Fact]
    public void FiveFormsSharingALiteralEnvironmentAreAdvisedTowardANaturalClass()
    {
        var project = NewProject("literal", extraEntries: 3);

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "literal",
            SharedEnvironmentBatch(project, """{"phoneme":"@ph:phonemes"}""")), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.RepeatedCondition, advisory.Code);
        Assert.Equal(5, advisory.Intents.Count);
        Assert.Contains("natural class", advisory.Message);
    }

    [Fact]
    public void FormsSharingANaturalClassEnvironmentAreAlreadyTheModelAndCarryNoAdvisory()
    {
        var project = NewProject("classed", extraEntries: 3);

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "classed", SharedEnvironmentBatch(project,
            """{"naturalClass":"@nc"}""",
            """{"verb":"compose-author-natural-class","as":"nc","intent":{"name":"Zeds","abbreviation":"Z","members":["@ph:phonemes"]}},""")), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Null(batch.Value!.Advisories);
    }

    [Fact]
    public void AnEnvironmentThatSpellsOneWholeWordIsAdvisedTowardNaturalClasses()
    {
        var project = NewProject("word");

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "word", """
            {"intents":[
              {"verb":"compose-author-phoneme","intent":{"name":"a","representations":["zz"]},"as":"ph"},
              {"verb":"compose-author-environment","intent":{"name":"only zz","left":[{"boundary":"word"},{"phoneme":"@ph:phonemes"}],"right":[{"boundary":"word"}]}},
              {"verb":"compose-author-environment","intent":{"name":"after zz","left":[{"phoneme":"@ph:phonemes"}],"right":[]}}
            ]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.WholeWordEnvironment, advisory.Code);
        Assert.Equal([1], advisory.Intents);
        Assert.Contains("only zz", advisory.Message);
    }

    [Fact]
    public void ALiteralStemEnvironmentIsAdvisedWithoutFlaggingBoundariesClassesOrCombiningMarks()
    {
        var project = NewProject("literal-stem");

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "literal-stem", """
            {"intents":[
              {"verb":"compose-author-phoneme","intent":{"name":"na","representations":["ந"]},"as":"p1"},
              {"verb":"compose-author-phoneme","intent":{"name":"ta","representations":["ட"]},"as":"p2"},
              {"verb":"compose-author-phoneme","intent":{"name":"ka","representations":["க"]},"as":"ka"},
              {"verb":"compose-author-phoneme","intent":{"name":"virama","representations":["\u0BCD"]},"as":"virama"},
              {"verb":"compose-author-phoneme","intent":{"name":"longA","representations":["a\u02D0"]},"as":"longA"},
              {"verb":"compose-author-natural-class","intent":{"name":"C","abbreviation":"C","members":["@p1:phonemes"]},"as":"nc"},
              {"verb":"compose-author-environment","intent":{"name":"after na-ta","left":[{"phoneme":"@p1:phonemes"},{"phoneme":"@p2:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"split na-ta","left":[{"phoneme":"@p1:phonemes"}],"right":[{"phoneme":"@p2:phonemes"}]}},
              {"verb":"compose-author-environment","intent":{"name":"single na","left":[{"phoneme":"@p1:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"ka plus virama","left":[{"phoneme":"@ka:phonemes"},{"phoneme":"@virama:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"long a","left":[{"phoneme":"@longA:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"optional na then ta","left":[{"phoneme":"@p1:phonemes","optional":true},{"phoneme":"@p2:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"double na","left":[{"phoneme":"@p1:phonemes","minimum":2,"maximum":2}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"one or two na","left":[{"phoneme":"@p1:phonemes","minimum":1,"maximum":2}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"class then ta","left":[{"naturalClass":"@nc"},{"phoneme":"@p2:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"suffix boundary","left":[],"right":[{"phoneme":"@p1:phonemes"},{"phoneme":"@p2:phonemes"},{"boundary":"word"}]}},
              {"verb":"compose-author-environment","intent":{"name":"prefix boundary","left":[{"boundary":"word"},{"phoneme":"@p1:phonemes"},{"phoneme":"@p2:phonemes"}],"right":[]}},
              {"verb":"compose-author-environment","intent":{"name":"whole word","left":[{"boundary":"word"},{"phoneme":"@p1:phonemes"}],"right":[{"phoneme":"@p2:phonemes"},{"boundary":"word"}]}}
            ]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var literal = batch.Value!.Advisories!.Where(item => item.Code == ComposeAdvisoryCodes.LiteralStemEnvironment).ToArray();
        Assert.Equal(3, literal.Length);
        Assert.Equal([6], literal[0].Intents);
        Assert.Contains("after na-ta", literal[0].Message);
        Assert.Equal([7], literal[1].Intents);
        Assert.Contains("split na-ta", literal[1].Message);
        Assert.Equal([12], literal[2].Intents);
        Assert.Contains("double na", literal[2].Message);
        var wholeWord = Assert.Single(batch.Value.Advisories!, item => item.Code == ComposeAdvisoryCodes.WholeWordEnvironment);
        Assert.Equal([17], wholeWord.Intents);

        using var viramaDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"க"},{"phoneme":"\u0BCD"}],"right":[]}""");
        using var vowelSignDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"க"},{"phoneme":"\u0BBE"}],"right":[]}""");
        using var enclosingDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"a"},{"phoneme":"\u20DD"}],"right":[]}""");
        using var modifierLetterDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"a"},{"phoneme":"\u02D0"}],"right":[]}""");
        using var modifierSymbolDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"a"},{"phoneme":"\u02C6"}],"right":[]}""");
        using var optionalDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"a","optional":true},{"phoneme":"b"}],"right":[]}""");
        using var fixedRepeatDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"a","minimum":2,"maximum":2}],"right":[]}""");
        using var variableRepeatDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"a","minimum":1,"maximum":2}],"right":[]}""");
        using var twoConsonantsDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"ந"},{"phoneme":"\u0BCD"},{"phoneme":"ட"}],"right":[]}""");
        using var morphemeBoundaryDoc = System.Text.Json.JsonDocument.Parse("""{"left":[{"phoneme":"ந"},{"phoneme":"ட"},{"boundary":"morpheme"}],"right":[]}""");
        Assert.False(ProposalCommands.SpellsLiteralStem(viramaDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(vowelSignDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(enclosingDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(modifierLetterDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(modifierSymbolDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(optionalDoc.RootElement));
        Assert.True(ProposalCommands.SpellsLiteralStem(fixedRepeatDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(variableRepeatDoc.RootElement));
        Assert.True(ProposalCommands.SpellsLiteralStem(twoConsonantsDoc.RootElement));
        Assert.False(ProposalCommands.SpellsLiteralStem(morphemeBoundaryDoc.RootElement));
    }

    [Fact]
    public void AClassLeftWithOneStemIsAdvisedEvenWhenTheLastIntentAssignsIt()
    {
        var project = NewProject("lone", withClass: true);

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "lone", $$$"""
            {"intents":[{"verb":"compose-edit-stem-inflection-class",
              "intent":{"target":"{{{project.Stems[0]}}}","expectedInflectionClass":null,"inflectionClass":"{{{project.InflectionClass}}}"}}]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.OneStemInflectionClass, advisory.Code);
        Assert.Contains("Lone class", advisory.Message);
    }

    private (string Path, string Category) CompoundProject(string draft, bool stemName)
    {
        using var cache = pristine.NewScratch();
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        var category = entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().PartOfSpeechRA;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            if (!stemName) return;
            var name = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            category.StemNamesOC.Add(name);
            name.Name.set_String(cache.DefaultAnalWs, "Oblique");
            ((IMoStemAllomorph)entry.LexemeFormOA).StemNameRA = name;
        });
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        var id = CanonicalId.FromGuid(category.Guid).Value;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, draft, "compounds"), TestActors.Person).Succeeded);
        return (path, id);
    }

    private static string CompoundBatch(string category) => $$$"""
        {"intents":[{"verb":"compose-author-compound-rule","intent":{"kind":"endocentric","name":"N+N","left":"{{{category}}}","right":"{{{category}}}"}}]}
        """;

    [Fact]
    public void ACompoundRuleWhoseNonHeadCategoryHoldsAStemNamedFormIsAdvisedAboutTheWholeWordCheck()
    {
        var (path, category) = CompoundProject("named", stemName: true);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "named", CompoundBatch(category)), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.CompoundNonHeadStemName, advisory.Code);
        Assert.Equal([0], advisory.Intents);
        Assert.Contains("Compound rule 'N+N'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("stem name 'Oblique'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("whole compound word", advisory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACompoundAdvisoryDoesNotHideTheOneStemClassAdvisoryOfALaterIntent()
    {
        var (path, category) = CompoundProject("both", stemName: true);
        string stem, inflectionClass;
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            IMoInflClass made = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                made = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().PartOfSpeechRA.InflectionClassesOC.Add(made);
                made.Name.set_String(cache.DefaultAnalWs, "Lone class");
            });
            stem = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().Guid).Value;
            inflectionClass = CanonicalId.FromGuid(made.Guid).Value;
            new FwDataProjectLoader().Save(cache);
        }

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "both", $$$"""
            {"intents":[
              {"verb":"compose-author-compound-rule","intent":{"kind":"endocentric","name":"N+N","left":"{{{category}}}","right":"{{{category}}}"}},
              {"verb":"compose-edit-stem-inflection-class",
               "intent":{"target":"{{{stem}}}","expectedInflectionClass":null,"inflectionClass":"{{{inflectionClass}}}"}}]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Contains(batch.Value!.Advisories!, item => item.Code == ComposeAdvisoryCodes.CompoundNonHeadStemName);
        Assert.Contains(batch.Value.Advisories!, item => item.Code == ComposeAdvisoryCodes.OneStemInflectionClass);
    }

    [Fact]
    public void ACompoundRuleWithNoStemNamedFormInItsCategoriesCarriesNoAdvisory()
    {
        var (path, category) = CompoundProject("plain", stemName: false);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "plain", CompoundBatch(category)), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Null(batch.Value!.Advisories);
    }

    [Fact]
    public void AuthoringAnUnsegmentableOrDoubledViramaAlternateFormEmitsAnAdvisory()
    {
        var project = NewProject("unsegmentable");
        string morphType;
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault() ??
                    cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                if (!cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Contains(set))
                    cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
                foreach (var code in new[] { "a", "k", "\u0BCD" })
                {
                    var phoneme = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
                    set.PhonemesOC.Add(phoneme);
                    var rep = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                    phoneme.CodesOS.Add(rep);
                    rep.Representation.set_String(cache.DefaultVernWs, code);
                }
            });
            new FwDataProjectLoader().Save(cache);
        }

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "unsegmentable", $$$"""
            {"intents":[
              {"verb":"compose-author-alternate-form","intent":{"entry":"{{{project.Entries[0]}}}","morphType":"{{{morphType}}}","form":"ak\u0BCD\u0BCD","formWs":"{{{project.Vernacular}}}"}},
              {"verb":"compose-author-alternate-form","intent":{"entry":"{{{project.Entries[0]}}}","morphType":"{{{morphType}}}","form":"az","formWs":"{{{project.Vernacular}}}"}},
              {"verb":"compose-author-alternate-form","intent":{"entry":"{{{project.Entries[0]}}}","morphType":"{{{morphType}}}","form":"ak\u0BCD","formWs":"{{{project.Vernacular}}}"}}]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisories = batch.Value!.Advisories!.Where(item => item.Code == ComposeAdvisoryCodes.UnsegmentableForm).ToArray();
        Assert.Equal(2, advisories.Length);
        Assert.Contains(advisories, item => item.Intents.Contains(0) && item.Message.Contains("U+0BCD", StringComparison.Ordinal));
        Assert.Contains(advisories, item => item.Intents.Contains(1) && item.Message.Contains("cannot be segmented", StringComparison.Ordinal));
        Assert.DoesNotContain(advisories, item => item.Intents.Contains(2));
    }

    [Fact]
    public void EnglishGlossAndDefinitionDoNotTriggerUnsegmentableFormAdvisory()
    {
        var project = NewProject("entry-gloss");
        string morphType;
        string category;
        using (var cacheLease = ProjectApplyLease.TryAcquire(project.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project.Path, cacheLease))
        {
            morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;
            category = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                .GetObject(pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().PartOfSpeechRA.Guid).Value;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault() ??
                    cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                if (!cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Contains(set))
                    cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
                foreach (var code in new[] { "a", "k" })
                {
                    var phoneme = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
                    set.PhonemesOC.Add(phoneme);
                    var rep = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                    phoneme.CodesOS.Add(rep);
                    rep.Representation.set_String(cache.DefaultVernWs, code);
                }
            });
            new FwDataProjectLoader().Save(cache);
        }

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "entry-gloss", $$$"""
            {"intents":[
              {"verb":"compose-author-lexical-entry","intent":{"form":"ka","formWs":"{{{project.Vernacular}}}","morphType":"{{{morphType}}}","gloss":"used for","definition":"ADJ.ORIG","analysisWs":"{{{project.Analysis}}}","msa":{"kind":"stem","category":"{{{category}}}" } } },
              {"verb":"compose-author-lexical-entry","intent":{"form":"kz","formWs":"{{{project.Vernacular}}}","morphType":"{{{morphType}}}","gloss":"used for","analysisWs":"{{{project.Analysis}}}","msa":{"kind":"stem","category":"{{{category}}}" } } }]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisories = (batch.Value!.Advisories ?? []).Where(item => item.Code == ComposeAdvisoryCodes.UnsegmentableForm).ToArray();
        var only = Assert.Single(advisories);
        Assert.Equal([1], only.Intents);
        Assert.Contains("kz", only.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EditInflectionalAffixWithEmptySlotsWarnsAndNonEmptySlotsDoesNot()
    {
        string path, affixMsa, slotId;
        using (var cache = pristine.NewScratch())
        {
            IMoInflAffMsa msa = null!;
            IMoInflAffixSlot slot = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var category = services.GetInstance<IPartOfSpeechRepository>().AllInstances().First();
                slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(slot);
                slot.Name.set_String(cache.DefaultAnalWs, "Number");
                var entry = services.GetInstance<ILexEntryFactory>().Create(
                    services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix),
                    SIL.LCModel.Core.Text.TsStringUtils.MakeString("-s", cache.DefaultVernWs), "PL",
                    new SandboxGenericMSA { MsaType = MsaType.kInfl });
                msa = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().Single();
                msa.PartOfSpeechRA = category;
                msa.SlotsRC.Add(slot);
            });
            path = cache.ProjectId.Path;
            affixMsa = CanonicalId.FromGuid(msa.Guid).Value;
            slotId = CanonicalId.FromGuid(slot.Guid).Value;
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(ProposalCommands.New(new(path, Version, "empty-slots", "advisories"), TestActors.Person).Succeeded);

        var emptied = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "empty-slots",
                "compose-edit-inflectional-affix", $$$"""{"target":"{{{affixMsa}}}","expectedSlots":["{{{slotId}}}"],"slots":[]}"""),
            TestActors.Person);
        Assert.True(emptied.Succeeded, emptied.Refusal?.Message);
        var advisory = Assert.Single(emptied.Value!.Advisories!,
            item => item.Code == ComposeAdvisoryCodes.UnslottedInflectionalAffix);
        Assert.Contains("no slot", advisory.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("template", advisory.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("compose-delete-lexical-entry", advisory.Message, StringComparison.Ordinal);

        Assert.True(ProposalCommands.New(new(path, Version, "kept-slots", "advisories"), TestActors.Person).Succeeded);
        var kept = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "kept-slots",
                "compose-edit-inflectional-affix", $$$"""{"target":"{{{affixMsa}}}","expectedSlots":["{{{slotId}}}"],"slots":["{{{slotId}}}"]}"""),
            TestActors.Person);
        Assert.True(kept.Succeeded, kept.Refusal?.Message);
        Assert.DoesNotContain(kept.Value!.Advisories ?? [],
            item => item.Code == ComposeAdvisoryCodes.UnslottedInflectionalAffix);
    }

    [Fact]
    public void ATemplateComposedWithoutSlotsWarnsInTheComposeAnswer()
    {
        var project = NewProject("slotless");
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;

        var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(project.Path, Version, "slotless",
                "compose-author-affix-template", $$$"""
                {"category":"{{{category}}}","name":"Bare","ws":"{{{project.Analysis}}}",
                 "prefixSlots":[],"suffixSlots":[],"final":false}
                """), TestActors.Person);

        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.Single(composed.Value!.Advisories!, item => item.Code == GrammarFindingCodes.TemplateHasNoSlots);
    }

    [Fact]
    public void AClassWithTwoStemsCarriesNoAdvisory()
    {
        var project = NewProject("pair", withClass: true);

        var batch = ProposalCommands.ComposeBatch(new(project.Path, Version, "pair", $$$"""
            {"intents":[{"verb":"compose-edit-stem-inflection-class",
              "forEach":{"targets":["{{{project.Stems[0]}}}","{{{project.Stems[1]}}}"]},
              "intent":{"target":"{target}","expectedInflectionClass":null,"inflectionClass":"{{{project.InflectionClass}}}"}}]}
            """), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Null(batch.Value!.Advisories);
    }

    private (string Path, string Vernacular, string MorphType, string Entry, string LastAf, string Class1, string Class2, string Env)
        NewAffixFreeVariationProject(string name, bool afHasEnv = false, bool disjointClasses = false, bool bothEmpty = false)
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        var ws = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var morphType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
        ILexEntry entry = null!;
        IMoAffixAllomorph lastAf = null!;
        IMoInflClass class1 = null!, class2 = null!;
        IPhEnvironment env = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var category = services.GetInstance<IPartOfSpeechRepository>().AllInstances().First();
            class1 = services.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(class1);
            class1.Name.set_String(cache.DefaultAnalWs, "Class1");
            class2 = services.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(class2);
            class2.Name.set_String(cache.DefaultAnalWs, "Class2");

            var phonology = cache.LangProject.PhonologicalDataOA;
            var set = phonology.PhonemeSetsOS.FirstOrDefault() ?? services.GetInstance<IPhPhonemeSetFactory>().Create();
            if (!phonology.PhonemeSetsOS.Contains(set)) phonology.PhonemeSetsOS.Add(set);
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            var code = services.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(cache.DefaultVernWs, "a");

            env = services.GetInstance<IPhEnvironmentFactory>().Create();
            phonology.EnvironmentsOS.Add(env);
            env.Name.set_String(cache.DefaultAnalWs, "after a");
            env.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ a _", cache.DefaultAnalWs);

            entry = services.GetInstance<ILexEntryFactory>().Create(
                morphType, SIL.LCModel.Core.Text.TsStringUtils.MakeString("-ta", cache.DefaultVernWs), "PL",
                new SandboxGenericMSA { MsaType = MsaType.kInfl });
            var msa = entry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().Single();
            msa.PartOfSpeechRA = category;
            var lf = (IMoAffixAllomorph)entry.LexemeFormOA;
            lastAf = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(lastAf);
            lastAf.MorphTypeRA = morphType;
            lastAf.Form.set_String(cache.DefaultVernWs, "-da");
            if (!bothEmpty)
            {
                lf.InflectionClassesRC.Add(disjointClasses ? class2 : class1);
                lastAf.InflectionClassesRC.Add(class1);
            }
            if (afHasEnv) lastAf.PhoneEnvRC.Add(env);
        });
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        Assert.True(ProposalCommands.New(new(path, Version, name, "free-var"), TestActors.Person).Succeeded);
        return (path, ws,
            CanonicalId.FromGuid(morphType.Guid).Value,
            CanonicalId.FromGuid(entry.Guid).Value,
            CanonicalId.FromGuid(lastAf.Guid).Value,
            CanonicalId.FromGuid(class1.Guid).Value,
            CanonicalId.FromGuid(class2.Guid).Value,
            CanonicalId.FromGuid(env.Guid).Value);
    }

    [Fact]
    public void AppendingAlternateFormBetweenFreeVariationPairAdvisesSingleAndBatchCompose()
    {
        var p = NewAffixFreeVariationProject("fv-warn");
        var intent = $$$"""{"entry":"{{{p.Entry}}}","form":"-na","formWs":"{{{p.Vernacular}}}","morphType":"{{{p.MorphType}}}","inflectionClasses":["{{{p.Class2}}}"]}""";

        var single = ProposalCommands.ComposeIntent(new ComposeIntentRequest(p.Path, Version, "fv-warn", "compose-author-alternate-form", intent), TestActors.Person);
        Assert.True(single.Succeeded, single.Refusal?.Message);
        var advisory = Assert.Single(single.Value!.Advisories!,
            item => item.Code == ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation);
        Assert.Contains("will shadow", advisory.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(p.LastAf, advisory.Message, StringComparison.Ordinal);
        Assert.Contains("before", advisory.Message, StringComparison.Ordinal);

        Assert.True(ProposalCommands.New(new(p.Path, Version, "fv-batch", "free-var"), TestActors.Person).Succeeded);
        var batch = ProposalCommands.ComposeBatch(new(p.Path, Version, "fv-batch",
            $$$"""{"intents":[{"verb":"compose-author-alternate-form","intent":{{{intent}}}}]}"""), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.Single(batch.Value!.Advisories!,
            item => item.Code == ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation);
    }

    [Fact]
    public void EmptyClassFreeVariationPairWithDefaultPlacementGoesBeforeAfAndDoesNotWarn()
    {
        var p = NewAffixFreeVariationProject("fv-empty", bothEmpty: true);
        var intent = $$$"""{"entry":"{{{p.Entry}}}","form":"-na","formWs":"{{{p.Vernacular}}}","morphType":"{{{p.MorphType}}}","inflectionClasses":["{{{p.Class2}}}"]}""";

        var single = ProposalCommands.ComposeIntent(new ComposeIntentRequest(p.Path, Version, "fv-empty", "compose-author-alternate-form", intent), TestActors.Person);
        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.DoesNotContain(single.Value!.Advisories ?? [],
            item => item.Code == ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation);
    }

    [Theory]
    [InlineData("af-has-env")]
    [InlineData("disjoint-classes")]
    [InlineData("placed-before")]
    public void AlternateFormFreeVariationAdvisoryDoesNotFireWhenSafe(string scenario)
    {
        var p = NewAffixFreeVariationProject("fv-" + scenario,
            afHasEnv: scenario == "af-has-env",
            disjointClasses: scenario == "disjoint-classes");
        var placement = scenario == "placed-before"
            ? $$$""" ,"placement":{"before":"{{{p.LastAf}}}"}"""
            : "";
        var intent = $$$"""{"entry":"{{{p.Entry}}}","form":"-na","formWs":"{{{p.Vernacular}}}","morphType":"{{{p.MorphType}}}","inflectionClasses":["{{{p.Class2}}}"]{{{placement}}}}""";

        var single = ProposalCommands.ComposeIntent(new ComposeIntentRequest(p.Path, Version, "fv-" + scenario, "compose-author-alternate-form", intent), TestActors.Person);
        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.DoesNotContain(single.Value!.Advisories ?? [],
            item => item.Code == ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation);
    }

    [Fact]
    public void SameClassThreeWayFreeVariationDoesNotWarn()
    {
        var p = NewAffixFreeVariationProject("fv-three-way");
        var intent = $$$"""{"entry":"{{{p.Entry}}}","form":"-na","formWs":"{{{p.Vernacular}}}","morphType":"{{{p.MorphType}}}","inflectionClasses":["{{{p.Class1}}}"]}""";

        var single = ProposalCommands.ComposeIntent(new ComposeIntentRequest(p.Path, Version, "fv-three-way", "compose-author-alternate-form", intent), TestActors.Person);
        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.DoesNotContain(single.Value!.Advisories ?? [],
            item => item.Code == ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation);
    }

    [Fact]
    public void StemNameConditionedLastAlternateFormDoesNotWarn()
    {
        string path, ws, morphType, entryId;
        using (var cache = pristine.NewScratch())
        {
            var services = cache.ServiceLocator;
            ws = services.WritingSystems.DefaultVernacularWritingSystem.Id;
            var stemType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            ILexEntry entry = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var category = services.GetInstance<IPartOfSpeechRepository>().AllInstances().First();
                var featureSystem = cache.LangProject.MsFeatureSystemOA;
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                featureSystem.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "Number");
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, "Singular");
                var stemName = services.GetInstance<IMoStemNameFactory>().Create();
                category.StemNamesOC.Add(stemName);
                stemName.Name.set_String(cache.DefaultAnalWs, "SgStem");
                var region = services.GetInstance<IFsFeatStrucFactory>().Create();
                stemName.RegionsOC.Add(region);
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                region.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = feature;
                spec.ValueRA = value;

                entry = services.GetInstance<ILexEntryFactory>().Create(
                    stemType, SIL.LCModel.Core.Text.TsStringUtils.MakeString("kati", cache.DefaultVernWs), "house",
                    new SandboxGenericMSA { MsaType = MsaType.kStem });
                var lastAf = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(lastAf);
                lastAf.MorphTypeRA = stemType;
                lastAf.Form.set_String(cache.DefaultVernWs, "katu");
                lastAf.StemNameRA = stemName;
            });
            path = cache.ProjectId.Path;
            morphType = CanonicalId.FromGuid(stemType.Guid).Value;
            entryId = CanonicalId.FromGuid(entry.Guid).Value;
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(ProposalCommands.New(new(path, Version, "fv-stem-name", "free-var"), TestActors.Person).Succeeded);
        var intent = $$$"""{"entry":"{{{entryId}}}","form":"kato","formWs":"{{{ws}}}","morphType":"{{{morphType}}}"}""";

        var single = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "fv-stem-name", "compose-author-alternate-form", intent), TestActors.Person);
        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.DoesNotContain(single.Value!.Advisories ?? [],
            item => item.Code == ComposeAdvisoryCodes.AlternateFormBreaksFreeVariation);
    }
}
