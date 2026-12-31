using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Commands;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class DuplicateEntryTests(PristineProjectFixture pristine)
{
    private const string Verb = "compose-author-lexical-entry";

    private string NewProject(out string vernacular)
    {
        using var cache = pristine.NewScratch();
        vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        return cache.ProjectId.Path;
    }

    private static string Entry(string vernacular, string form, string gloss) => JsonSerializer.Serialize(new
    {
        form, formWs = vernacular, morphType = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, gloss, analysisWs = "en",
        msa = new { kind = "stem", category = "lookup:category:SeededNoun" },
    });

    [Fact]
    public void AnEntryAnotherDraftWouldAddIsRefusedAndNamesThatDraft()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(path, "1.0", "b", "B"), TestActors.Person).Succeeded);
        var first = ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again")), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var second = ProposalCommands.ComposeIntent(new(path, "1.0", "b", Verb, Entry(vern, "twice", "again")), TestActors.Person);

        Assert.False(second.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, second.Refusal!.Code);
        Assert.Equal("Draft 'a'", second.Refusal.Facts["origin"]);
        Assert.True(second.Refusal.Facts.ContainsKey("existingEntry"));
    }

    [Fact]
    public void ADifferentGlossIsAnotherEntry()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(path, "1.0", "b", "B"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again")), TestActors.Person).Succeeded);

        var other = ProposalCommands.ComposeIntent(new(path, "1.0", "b", Verb, Entry(vern, "twice", "other")), TestActors.Person);

        Assert.True(other.Succeeded, other.Refusal?.Message);
    }

    [Fact]
    public void AnEntryTheSameDraftAlreadyAddedIsRefused()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again")), TestActors.Person).Succeeded);

        var again = ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again")), TestActors.Person);

        Assert.False(again.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, again.Refusal!.Code);
        Assert.Equal("Draft 'a'", again.Refusal.Facts["origin"]);
    }

    [Fact]
    public void AnEntryTheProjectAlreadyHasIsRefusedAndNamesTheProject()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A"), TestActors.Person).Succeeded);

        var again = ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb,
            Entry(vern, SeededProject.FirstForm, SeededProject.FirstGloss)), TestActors.Person);

        Assert.False(again.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, again.Refusal!.Code);
        Assert.Equal("the project", again.Refusal.Facts["origin"]);
    }

    private sealed record Grammar(string Path, string Vernacular, string Category, string SlotA, string SlotB, string ClassA, string ClassB,
        string EnvironmentA, string EnvironmentB);

    private Grammar NewGrammar()
    {
        using var cache = pristine.NewScratch();
        var vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var services = cache.ServiceLocator;
        Guid[] slots = [], classes = [], environments = [];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var pos = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            slots = [.. Enumerable.Range(0, 2).Select(_ =>
            {
                var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                pos.AffixSlotsOC.Add(slot);
                return slot.Guid;
            })];
            classes = [.. Enumerable.Range(0, 2).Select(_ =>
            {
                var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
                pos.InflectionClassesOC.Add(inflectionClass);
                return inflectionClass.Guid;
            })];
            environments = [.. new[] { "/ _ a", "/ _ b" }.Select(text =>
            {
                var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
                cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
                environment.StringRepresentation = TsStringUtils.MakeString(text, cache.DefaultVernWs);
                return environment.Guid;
            })];
        });
        new FwDataProjectLoader().SavePrivate(cache);
        string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
        return new(cache.ProjectId.Path, vernacular, Id(pristine.Seed.PartOfSpeechId), Id(slots[0]), Id(slots[1]), Id(classes[0]), Id(classes[1]),
            Id(environments[0]), Id(environments[1]));
    }

    private static string Stem(Grammar grammar, string form, string gloss, string? inflectionClass = null, string? environment = null) =>
        JsonSerializer.Serialize(new
        {
            form, formWs = grammar.Vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, gloss, analysisWs = "en",
            msa = new { kind = "stem", category = grammar.Category, inflectionClass },
            environments = environment is null ? null : new[] { environment },
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    private static string Suffix(Grammar grammar, string form, string gloss, string slot) => JsonSerializer.Serialize(new
    {
        form, formWs = grammar.Vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix).Value, gloss, analysisWs = "en",
        msa = new { kind = "inflectional", category = grammar.Category, slots = new[] { slot } },
    });

    private static CommandOutcome<ComposedOperationsResponse> Compose(string path, string draft, string intent) =>
        ProposalCommands.ComposeIntent(new(path, "1.0", draft, Verb, intent), TestActors.Person);

    private static void NewDraft(string path, params string[] names)
    {
        foreach (var name in names) Assert.True(ProposalCommands.New(new(path, "1.0", name, name), TestActors.Person).Succeeded);
    }

    private static void AssertNearMatch(CommandOutcome<ComposedOperationsResponse> composed, string origin, string differs)
    {
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var advisory = Assert.Single(composed.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.NearDuplicateEntry, advisory.Code);
        Assert.Contains(origin, advisory.Message);
        Assert.Contains("differs in " + differs, advisory.Message);
    }

    private static string Affix(Grammar grammar, string kind) => JsonSerializer.Serialize(new
    {
        form = "na", formWs = grammar.Vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix).Value, gloss = "plural", analysisWs = "en",
        msa = new { kind, category = grammar.Category },
    });

    // Record import writes no features on a new stem, so a copy of a noun that holds some arrives without them.
    [Fact]
    public void ACopyOfAStemThatHoldsFeaturesIsStillRefusedWhenItStatesNone()
    {
        var grammar = NewGrammar();
        using (var cache = new FwDataProjectLoader().LoadCache(grammar.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var system = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                system.FeaturesOC.Add(feature);
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                form.Form.set_String(cache.DefaultVernWs, "kaun");
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = services.GetInstance<IPartOfSpeechRepository>().GetObject(CanonicalId.Parse(grammar.Category).ToGuid());
                msa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                msa.MsFeaturesOA.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = feature;
                spec.ValueRA = value;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, "eat");
            });
            new FwDataProjectLoader().SavePrivate(cache);
        }
        NewDraft(grammar.Path, "a");

        var copy = Compose(grammar.Path, "a", Stem(grammar, "kaun", "eat"));

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, copy.Refusal?.Code);
    }

    [Fact]
    public void AnUnclassifiedAffixIsNotARepeatOfAnInflectionalAffixWithNoSlots()
    {
        var grammar = NewGrammar();
        NewDraft(grammar.Path, "a", "b", "c");
        Assert.True(Compose(grammar.Path, "a", Affix(grammar, "inflectional")).Succeeded);

        AssertNearMatch(Compose(grammar.Path, "b", Affix(grammar, "unclassified")), "Draft 'a'", "kind");
        var same = Compose(grammar.Path, "c", Affix(grammar, "inflectional"));

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, same.Refusal!.Code);
    }

    [Fact]
    public void ANearMatchAdvisoryReachesTheCliTextAndTheJsonAnAgentReads()
    {
        var grammar = NewGrammar();
        NewDraft(grammar.Path, "a", "b");
        Assert.True(Compose(grammar.Path, "a", Affix(grammar, "inflectional")).Succeeded);
        var near = Compose(grammar.Path, "b", Affix(grammar, "unclassified"));

        var text = CommandTextRenderer.Render(near, asJson: false).Output;
        var json = CommandTextRenderer.Render(near, asJson: true).Output;

        Assert.Contains("Advisory " + ComposeAdvisoryCodes.NearDuplicateEntry, text);
        Assert.Contains("differs in kind", text);
        Assert.Contains(ComposeAdvisoryCodes.NearDuplicateEntry, json);
    }

    [Fact]
    public void AnEntryInAnotherSlotIsAWarningNamingTheOtherDraftAndTheSameSlotIsRefused()
    {
        var grammar = NewGrammar();
        NewDraft(grammar.Path, "a", "b", "c");
        Assert.True(Compose(grammar.Path, "a", Suffix(grammar, "na", "plural", grammar.SlotA)).Succeeded);

        AssertNearMatch(Compose(grammar.Path, "b", Suffix(grammar, "na", "plural", grammar.SlotB)), "Draft 'a'", "slots");
        var same = Compose(grammar.Path, "c", Suffix(grammar, "na", "plural", grammar.SlotA));

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, same.Refusal!.Code);
    }

    [Fact]
    public void AStemInAnotherInflectionClassIsAWarningAndTheSameClassIsRefused()
    {
        var grammar = NewGrammar();
        NewDraft(grammar.Path, "a", "b", "c");
        Assert.True(Compose(grammar.Path, "a", Stem(grammar, "kaun", "eat", grammar.ClassA)).Succeeded);

        AssertNearMatch(Compose(grammar.Path, "b", Stem(grammar, "kaun", "eat", grammar.ClassB)), "Draft 'a'", "inflection class");
        var same = Compose(grammar.Path, "c", Stem(grammar, "kaun", "eat", grammar.ClassA));

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, same.Refusal!.Code);
    }

    [Fact]
    public void AStemInAnotherEnvironmentIsAWarningAndTheSameEnvironmentIsRefused()
    {
        var grammar = NewGrammar();
        NewDraft(grammar.Path, "a", "b", "c");
        Assert.True(Compose(grammar.Path, "a", Stem(grammar, "kaun", "eat", environment: grammar.EnvironmentA)).Succeeded);

        AssertNearMatch(Compose(grammar.Path, "b", Stem(grammar, "kaun", "eat", environment: grammar.EnvironmentB)), "Draft 'a'", "environments");
        var same = Compose(grammar.Path, "c", Stem(grammar, "kaun", "eat", environment: grammar.EnvironmentA));

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, same.Refusal!.Code);
    }

    [Fact]
    public void AnInflectionFeatureThatDiffersIsAWarningAndTheSameFeatureIsRefused()
    {
        var path = NewProject(out var vern);
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        NewDraft(path, "a");
        var feature = ProposalCommands.ComposeIntent(new(path, "1.0", "a", "compose-author-inflection-feature", JsonSerializer.Serialize(new
        {
            name = "Case", ws = "en", values = new[] { new { name = "NOM" }, new { name = "GEN" } }, categories = new[] { category },
        })), TestActors.Person);
        Assert.True(feature.Succeeded, feature.Refusal?.Message);
        var featureId = feature.Value!.CreatedObjects.Single(item => item.Kind == FsFeatureSystemFeaturesOperationKinds.Create).Id;
        var values = feature.Value.CreatedObjects.Where(item => item.Kind == FsClosedFeatureValuesOperationKinds.Create).Select(item => item.Id).ToArray();
        string Suffix(string value) => JsonSerializer.Serialize(new
        {
            form = "n", formWs = vern, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix).Value, gloss = "case", analysisWs = "en",
            msa = new { kind = "inflectional", category, inflFeats = new[] { new { feature = featureId, value } } },
        });
        Assert.True(Compose(path, "a", Suffix(values[0])).Succeeded);

        var other = Compose(path, "a", Suffix(values[1]));
        var same = Compose(path, "a", Suffix(values[0]));

        AssertNearMatch(other, "Draft 'a'", "inflection features");
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, same.Refusal!.Code);
    }

    [Fact]
    public void AFormInAnotherNormalisationAndAPaddedGlossAreTheSameEntry()
    {
        var path = NewProject(out var vern);
        NewDraft(path, "a", "b");
        Assert.True(ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "r\u00e9d", "again")), TestActors.Person).Succeeded);

        var padded = ProposalCommands.ComposeIntent(new(path, "1.0", "b", Verb, Entry(vern, "re\u0301d", "  again ")), TestActors.Person);

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, padded.Refusal!.Code);
    }

    [Fact]
    public void AnEntryInStackedDraftsNamesTheDraftThatHasIt()
    {
        var path = NewProject(out var vern);
        NewDraft(path, "a", "b", "c");
        Assert.True(Compose(path, "a", Entry(vern, "one", "first")).Succeeded);
        Assert.True(Compose(path, "b", Entry(vern, "two", "second")).Succeeded);

        var again = Compose(path, "c", Entry(vern, "two", "second"));

        Assert.Equal("Draft 'b'", again.Refusal!.Facts["origin"]);
    }

    [Fact]
    public void AnEntryAProposalWouldAddIsRefusedAndNamesTheProposal()
    {
        var path = NewProject(out var vern);
        NewDraft(path, "a", "b");
        Assert.True(Compose(path, "a", Entry(vern, "twice", "again")).Succeeded);
        Assert.True(DraftRationale.Write(path, "1.0", "a", "Adds the root.").Succeeded);
        var finalized = DraftRationale.Finalize(new(path, "1.0", "a"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var again = Compose(path, "b", Entry(vern, "twice", "again"));

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, again.Refusal!.Code);
        Assert.Equal("Proposal " + finalized.Value!.ProposalId, again.Refusal.Facts["origin"]);
        var withdraw = $"withdraw --proposal {finalized.Value.ProposalId} --project <fwdata>";
        Assert.Equal(finalized.Value.ProposalId, again.Refusal.Facts["pendingProposal"]);
        Assert.Equal(withdraw, again.Refusal.Facts["withdrawCommand"]);
        Assert.Contains(withdraw, again.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusalNamesEveryExistingEntry()
    {
        var path = NewProject(out var vern);
        NewDraft(path, "a");
        var existing = Entry(vern, SeededProject.FirstForm, SeededProject.FirstGloss);

        var refused = Compose(path, "a", existing);

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, refused.Refusal!.Code);
        Assert.Contains(refused.Refusal.Facts["existingEntry"], refused.Refusal.Facts["existingEntries"]);
        Assert.False(refused.Refusal.Facts.ContainsKey("pendingProposal"));
        Assert.False(refused.Refusal.Facts.ContainsKey("withdrawCommand"));
        Assert.DoesNotContain("withdraw", refused.Refusal.Message, StringComparison.Ordinal);
    }

    private static CommandOutcome<ComposedBatchResponse> Batch(string path, params (string Verb, string Intent)[] intents) =>
        ProposalCommands.ComposeBatch(new(path, "1.0", "a", JsonSerializer.Serialize(new
        {
            intents = intents.Select(item => new { verb = item.Verb, intent = JsonDocument.Parse(item.Intent).RootElement }),
        })), TestActors.Person);

    [Fact]
    public void ABatchRefusesARepeatOfAnEntryItAddedEarlier()
    {
        var path = NewProject(out var vern);
        NewDraft(path, "a");

        var refused = Batch(path, (Verb, Entry(vern, "once", "first")), (Verb, Entry(vern, "twice", "again")),
            (Verb, Entry(vern, "twice", "again")));

        Assert.False(refused.Succeeded);
        Assert.Contains("Draft 'a'", refused.Refusal!.Message);
    }

    [Fact]
    public void ABatchFindsAnEntryUnderTheFormAnEarlierIntentGaveIt()
    {
        var path = NewProject(out var vern);
        NewDraft(path, "a");
        var rewrite = JsonSerializer.Serialize(new
        {
            foldStressMarks = false,
            entries = new[]
            {
                new
                {
                    entryGuid = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value, writingSystem = vern,
                    expectedForm = SeededProject.FirstForm, newForm = "renamed",
                },
            },
        });

        var refused = Batch(path, (Verb, Entry(vern, "once", "first")), ("compose-rewrite-lexeme-form", rewrite),
            (Verb, Entry(vern, "renamed", SeededProject.FirstGloss)));

        Assert.False(refused.Succeeded);
        Assert.Contains("the project", refused.Refusal!.Message + refused.Refusal.Facts.GetValueOrDefault("origin"));
    }

    // The merge names its survivor only as `into`, and hands it the lexeme form it lacked.
    [Fact]
    public void ABatchFindsAnEntryUnderTheFormAMergeGaveAnother()
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        var vern = services.WritingSystems.DefaultVernacularWritingSystem.Id;
        Guid survivor = default, merged = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            Guid Make(string? form, string gloss)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var allomorph = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = allomorph;
                allomorph.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                if (form is not null) allomorph.Form.set_String(cache.DefaultVernWs, form);
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, gloss);
                return entry.Guid;
            }
            survivor = Make(null, "survivor");
            merged = Make("kaun", "eat");
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var path = cache.ProjectId.Path;
        NewDraft(path, "a");
        var merge = JsonSerializer.Serialize(new
        {
            entry = CanonicalId.FromGuid(merged).Value, into = CanonicalId.FromGuid(survivor).Value,
        });

        var refused = Batch(path, (Verb, Entry(vern, "once", "first")), ("compose-merge-lexical-entries", merge),
            (Verb, Entry(vern, "kaun", "eat")));

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, refused.Refusal!.Code);
    }
}
