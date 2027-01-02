using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>compose-author-lexical-entry</c> with components: a derived word that has a meaning of its own.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ComplexFormEntryTests(PristineProjectFixture pristine)
{
    internal const string Verb = "compose-author-lexical-entry";

    internal sealed record Project(string Path, string Vernacular, string Category, string Feature = "", string Value = "");

    private Project NewProject()
    {
        using var cache = pristine.NewScratch();
        Guid feature = default, value = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var system = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var nounClass = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(nounClass);
            var seven = services.GetInstance<IFsSymFeatValFactory>().Create();
            nounClass.ValuesOC.Add(seven);
            (feature, value) = (nounClass.Guid, seven.Guid);
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var project = new Project(cache.ProjectId.Path,
            cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value,
            CanonicalId.FromGuid(feature).Value, CanonicalId.FromGuid(value).Value);
        Assert.True(ProposalCommands.New(new(project.Path, "1.0", "a", "A"), TestActors.Person).Succeeded);
        return project;
    }

    private static JsonObject Entry(Project project, string form, string gloss, Guid morphType, string kind = "stem")
    {
        var msa = new JsonObject { ["kind"] = kind, ["category"] = project.Category };
        if (kind == "derivational") msa["toCategory"] = project.Category;
        return new JsonObject
        {
            ["form"] = form, ["formWs"] = project.Vernacular, ["morphType"] = CanonicalId.FromGuid(morphType).Value,
            ["gloss"] = gloss, ["analysisWs"] = "en", ["msa"] = msa,
        };
    }

    internal static JsonObject Derived(Project project, string form, bool isAbstract, params string[] components)
    {
        var intent = Entry(project, form, "meaning of " + form, MoMorphTypeTags.kguidMorphStem);
        intent["components"] = new JsonArray(components.Select(id => (JsonNode)id).ToArray());
        intent["abstract"] = isAbstract;
        return intent;
    }

    private static CommandOutcome<ComposedOperationsResponse> Compose(Project project, JsonObject intent) =>
        ProposalCommands.ComposeIntent(new(project.Path, "1.0", "a", Verb, intent.ToJsonString()), TestActors.Person);

    private static string Add(Project project, JsonObject intent)
    {
        var composed = Compose(project, intent);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        return composed.Value!.CreatedObjects.Single(item => item.Kind == LexDbEntriesOperationKinds.Create).Id;
    }

    private static string Constitute(Project project) =>
        Add(project, Entry(project, "constitute", "set up", MoMorphTypeTags.kguidMorphStem));

    private static string Ion(Project project) =>
        Add(project, Entry(project, "ion", "result of", MoMorphTypeTags.kguidMorphSuffix, "derivational"));

    private static void Apply(Project project)
    {
        Assert.True(DraftRationale.Write(project.Path, "1.0", "a", "Adds a derived word.").Succeeded);
        var finalized = DraftRationale.Finalize(new(project.Path, "1.0", "a"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(project.Path, "1.0", finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(project.Path, "1.0", finalized.Value!.ProposalId,
            TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private static ILexEntry Read(LcmCache cache, string id) =>
        cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(CanonicalId.Parse(id).ToGuid());

    [Fact]
    public void ADerivedWordWithTwoSensesAppliesWithItsLinksUnderItsStem()
    {
        var project = NewProject();
        var stem = Constitute(project);
        var suffix = Ion(project);
        var intent = Derived(project, "constitution", true, stem, suffix);
        intent.Remove("gloss");
        intent["senses"] = new JsonArray(
            new JsonObject { ["gloss"] = "founding law", ["definition"] = "the rules a state is founded on" },
            new JsonObject { ["gloss"] = "make-up" });
        var derived = Add(project, intent);

        Apply(project);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path);
        var entry = Read(cache, derived);
        Assert.Equal(["founding law", "make-up"], entry.SensesOS.Select(sense => sense.Gloss.AnalysisDefaultWritingSystem.Text));
        Assert.Equal("the rules a state is founded on", entry.SensesOS[0].Definition.AnalysisDefaultWritingSystem.Text);
        Assert.True(entry.LexemeFormOA.IsAbstract);
        var reference = Assert.Single(entry.EntryRefsOS);
        Assert.Equal(LexEntryRefTags.krtComplexForm, reference.RefType);
        var complexType = Assert.Single(reference.ComplexEntryTypesRS);
        Assert.Equal(LexEntryTypeTags.kguidLexTypDerivation, complexType.Guid);
        Assert.Equal([Read(cache, stem).Guid, Read(cache, suffix).Guid], reference.ComponentLexemesRS.Select(item => item.Guid));
        Assert.Equal([Read(cache, stem).Guid], reference.PrimaryLexemesRS.Select(item => item.Guid));
        Assert.Equal([Read(cache, stem).Guid], reference.ShowComplexFormsInRS.Select(item => item.Guid));

        foreach (var component in new[] { stem, suffix })
        {
            var queried = SubjectQueryCommand.Run(
                new SubjectQueryRequest(null, "entries", "file:" + project.Path, $"component has {component}",
                    "id,component,complex-form-type,abstract", Limit: 200), TestActors.Person);
            Assert.True(queried.Succeeded, queried.Refusal?.Message);
            var row = Assert.Single(queried.Value!["rows"]!.AsArray())!.AsObject();
            Assert.Equal(derived, row["id"]!.GetValue<string>());
            Assert.Equal([stem, suffix], row["component"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.Equal([complexType.Name.BestAnalysisAlternative.Text],
                row["complexFormType"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.True(row["abstract"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void AnInflectionalNounClassPrefixIsAComponentAndTheStemIsPrimary()
    {
        var project = NewProject();
        var prefix = Add(project, Entry(project, "ki", "class 7", MoMorphTypeTags.kguidMorphPrefix, "inflectional"));
        var stem = Constitute(project);
        var intent = Derived(project, "kiconstitute", false, prefix, stem);
        intent["complexFormType"] = "compound";
        var derived = Add(project, intent);

        Apply(project);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path);
        var entry = Read(cache, derived);
        Assert.False(entry.LexemeFormOA.IsAbstract);
        var reference = Assert.Single(entry.EntryRefsOS);
        Assert.Equal([Read(cache, prefix).Guid, Read(cache, stem).Guid], reference.ComponentLexemesRS.Select(item => item.Guid));
        Assert.Equal([Read(cache, stem).Guid], reference.PrimaryLexemesRS.Select(item => item.Guid));
    }

    [Fact]
    public void ADerivedStemTakesItsFeatureValuesInTheSameIntent()
    {
        var project = NewProject();
        var stem = Constitute(project);
        var intent = Derived(project, "constitution", true, stem);
        intent["msa"]!["inflFeats"] = new JsonArray(new JsonObject { ["feature"] = project.Feature, ["value"] = project.Value });
        var derived = Add(project, intent);

        Apply(project);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(project.Path);
        var msa = Assert.IsAssignableFrom<IMoStemMsa>(Assert.Single(Read(cache, derived).MorphoSyntaxAnalysesOC));
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(msa.MsFeaturesOA.FeatureSpecsOC));
        Assert.Equal((project.Feature, project.Value),
            (CanonicalId.FromGuid(spec.FeatureRA.Guid).Value, CanonicalId.FromGuid(spec.ValueRA.Guid).Value));
    }

    [Fact]
    public void AMissingAbstractIsRefusedAndSaysHowToChoose()
    {
        var project = NewProject();
        var intent = Derived(project, "constitution", true, Constitute(project));
        intent.Remove("abstract");

        var refused = Compose(project, intent);

        Assert.False(refused.Succeeded);
        Assert.Contains("'abstract' is required with 'components'", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("false when no rule builds the word", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoStemsOrNoneNeedThePrimaryNamed()
    {
        var project = NewProject();
        var stem = Constitute(project);
        var other = Add(project, Entry(project, "court", "court", MoMorphTypeTags.kguidMorphStem));
        var suffix = Ion(project);

        var two = Compose(project, Derived(project, "constitutecourt", true, stem, other));
        var none = Compose(project, Derived(project, "ionion", true, suffix));
        var named = Derived(project, "constitutecourt", true, stem, other);
        named["primary"] = other;

        Assert.Equal(RefusalCodes.VariantInvalidComponent, two.Refusal!.Code);
        Assert.Contains("2 of the components are stems", two.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("0 of the components are stems", none.Refusal!.Message, StringComparison.Ordinal);
        Add(project, named);
    }

    [Fact]
    public void TheSameComponentsAgainAreAWarningNamingTheEntry()
    {
        var project = NewProject();
        var stem = Constitute(project);
        var suffix = Ion(project);
        var first = Add(project, Derived(project, "constitution", true, stem, suffix));

        var again = Compose(project, Derived(project, "constitution", true, stem, suffix));

        Assert.True(again.Succeeded, again.Refusal?.Message);
        var advisory = Assert.Single(again.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.SameComponentsEntry, advisory.Code);
        Assert.Contains(first, advisory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAbstractEntryIsNoDuplicateOfAnEntryTheParserReads()
    {
        var project = NewProject();
        var stem = Constitute(project);
        var whole = Entry(project, "constitution", "meaning of constitution", MoMorphTypeTags.kguidMorphStem);
        var abstractWhole = Derived(project, "constitution", true, stem);
        var parsed = Derived(project, "constitution", false, stem);
        Add(project, abstractWhole);

        Add(project, whole);
        var repeat = Compose(project, parsed);

        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, repeat.Refusal!.Code);
    }

    [Fact]
    public void AnAbstractEntryFollowingAParsedOneIsNoDuplicate()
    {
        var project = NewProject();
        var stem = Constitute(project);
        Add(project, Entry(project, "constitution", "meaning of constitution", MoMorphTypeTags.kguidMorphStem));

        Add(project, Derived(project, "constitution", true, stem));
    }

    [Fact]
    public void RemovingAComponentNamesTheDerivedWordsLinkAsADependent()
    {
        var project = NewProject();
        var stem = Compose(project, Entry(project, "constitute", "set up", MoMorphTypeTags.kguidMorphStem)).Value!;
        var id = stem.Operations.Single(item => item.Kind == LexDbEntriesOperationKinds.Create);
        var derived = Compose(project, Derived(project, "constitution", true,
            stem.CreatedObjects.Single(item => item.Kind == LexDbEntriesOperationKinds.Create).Id, Ion(project)));
        Assert.True(derived.Succeeded, derived.Refusal?.Message);
        var link = derived.Value!.Operations.Single(item => item.Kind == ComplexFormRefCreateOperationKinds.Create);

        var refused = ProposalCommands.RemoveOperations(new(project.Path, "1.0", "a", [id.OperationId], Force: false), TestActors.Person);

        Assert.Equal("operation.invalid-dependency", refused.Refusal?.Code);
        Assert.Contains(link.OperationId, refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASenseIsAComponentAndItsStemEntryMakesItPrimary()
    {
        var project = NewProject();
        var stem = Compose(project, Entry(project, "constitute", "set up", MoMorphTypeTags.kguidMorphStem)).Value!;
        var sense = stem.CreatedObjects.Single(item => item.Kind == LexEntrySensesOperationKinds.Create).Id;

        Add(project, Derived(project, "constitution", true, sense, Ion(project)));
    }

    [Fact]
    public void AnUnknownComponentARootAndAnUnknownTypeAreRefused()
    {
        var project = NewProject();
        var stem = Constitute(project);
        var unknown = Derived(project, "constitution", true, CanonicalId.FromGuid(Guid.NewGuid()).Value);
        var root = Derived(project, "constitution", true, stem);
        root["morphType"] = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphRoot).Value;
        var type = Derived(project, "constitution", true, stem);
        type["complexFormType"] = "no such type";

        Assert.Equal(RefusalCodes.VariantInvalidComponent, Compose(project, unknown).Refusal!.Code);
        Assert.Contains("a complex form is not a root", Compose(project, root).Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(RefusalCodes.VariantInvalidType, Compose(project, type).Refusal!.Code);
    }
}

/// <summary>What the parser makes of a derived word composed with and without <c>abstract</c>.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ComplexFormEntryCheckTests
{
    // The new category has no template, so a form the parser reads parses bare and gives its word one more reading.
    [RealParserFact]
    public void AnAbstractDerivedWordGainsAndLosesNoReadingInCheck()
    {
        var (path, words) = CheckRealParserTests.Sample("synthetic-bantu");
        string vernacular, stem, prefix;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
            var entries = cache.LangProject.LexDbOA.Entries.OrderBy(entry => entry.Guid).ToArray();
            string First(Guid morphType) => CanonicalId.FromGuid(
                entries.First(entry => entry.LexemeFormOA?.MorphTypeRA?.Guid == morphType).Guid).Value;
            stem = First(MoMorphTypeTags.kguidMorphStem);
            prefix = First(MoMorphTypeTags.kguidMorphPrefix);
        }

        CheckResponse Check(string draft, bool isAbstract)
        {
            Assert.True(ProposalCommands.New(new(path, "0.1.0", draft, draft), TestActors.Person).Succeeded);
            var category = ProposalCommands.ComposeIntent(new(path, "0.1.0", draft, "compose-author-part-of-speech",
                JsonSerializer.Serialize(new { name = "Derived" + draft, abbreviation = draft, ws = "en" })), TestActors.Person);
            Assert.True(category.Succeeded, category.Refusal?.Message);
            var project = new ComplexFormEntryTests.Project(path, vernacular, category.Value!.CreatedObjects[0].Id);
            var composed = ProposalCommands.ComposeIntent(new(path, "0.1.0", draft, ComplexFormEntryTests.Verb,
                ComplexFormEntryTests.Derived(project, words[0], isAbstract, prefix, stem).ToJsonString()), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
            var checkedDraft = CheckCommand.Run(new CheckRequest(path, draft, words));
            Assert.True(checkedDraft.Succeeded, checkedDraft.Refusal?.Message);
            return checkedDraft.Value!;
        }

        var recorded = Check("abstract", true);
        var parsed = Check("parsed", false);

        Assert.Equal((0, 0, 0), (recorded.Gained.Total, recorded.Lost.Total, recorded.StoppedParsing.Total));
        Assert.NotEqual(0, parsed.Gained.Total);
    }

    // An unclassified affix attaches anywhere, and the stem's sense is named before the prefix that precedes it.
    [RealParserFact]
    public void ADerivedWordTheGrammarAlreadyBuildsIsWarnedAboutUnlessAbstract()
    {
        var (path, words) = CheckRealParserTests.Sample("synthetic-bantu");
        string vernacular, stemText, prefixText;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
            var forms = cache.LangProject.LexDbOA.Entries.OrderBy(entry => entry.Guid)
                .Select(entry => entry.LexemeFormOA).ToArray();
            string First(Guid morphType) => forms.First(form => form?.MorphTypeRA?.Guid == morphType)
                .Form.VernacularDefaultWritingSystem.Text;
            stemText = First(MoMorphTypeTags.kguidMorphStem);
            prefixText = First(MoMorphTypeTags.kguidMorphPrefix);
        }

        CheckResponse Check(string draft, bool isAbstract)
        {
            Assert.True(ProposalCommands.New(new(path, "0.1.0", draft, draft), TestActors.Person).Succeeded);
            ComposedOperationsResponse Compose(string verb, string intent)
            {
                var composed = ProposalCommands.ComposeIntent(new(path, "0.1.0", draft, verb, intent), TestActors.Person);
                Assert.True(composed.Succeeded, composed.Refusal?.Message);
                return composed.Value!;
            }
            var category = Compose("compose-author-part-of-speech",
                JsonSerializer.Serialize(new { name = "Built" + draft, abbreviation = draft, ws = "en" }));
            var project = new ComplexFormEntryTests.Project(path, vernacular, category.CreatedObjects[0].Id);
            JsonObject Entry(string form, Guid morphType, string kind) => new()
            {
                ["form"] = form, ["formWs"] = vernacular, ["morphType"] = CanonicalId.FromGuid(morphType).Value,
                ["gloss"] = draft + form, ["analysisWs"] = "en",
                ["msa"] = new JsonObject { ["kind"] = kind, ["category"] = project.Category },
            };
            var stem = Compose(ComplexFormEntryTests.Verb,
                Entry(stemText + stemText, MoMorphTypeTags.kguidMorphStem, "stem").ToJsonString());
            var prefix = Compose(ComplexFormEntryTests.Verb,
                Entry(prefixText, MoMorphTypeTags.kguidMorphPrefix, "unclassified").ToJsonString());
            var sense = stem.CreatedObjects.Single(item => item.Kind == LexEntrySensesOperationKinds.Create).Id;
            var affix = prefix.CreatedObjects.Single(item => item.Kind == LexDbEntriesOperationKinds.Create).Id;
            Compose(ComplexFormEntryTests.Verb, ComplexFormEntryTests.Derived(
                project, prefixText + stemText + stemText, isAbstract, sense, affix).ToJsonString());
            var checkedDraft = CheckCommand.Run(new CheckRequest(path, draft, [words[0]]));
            Assert.True(checkedDraft.Succeeded, checkedDraft.Refusal?.Message);
            return checkedDraft.Value!;
        }

        var parsed = Check("parsed", false);
        var recorded = Check("abstract", true);

        var warned = Assert.Single(parsed.AlreadyBuilt.Rows);
        Assert.Equal(prefixText + stemText + stemText, warned.Word);
        Assert.Equal(2, warned.Components.Count);
        Assert.Equal(recorded.Verdict, parsed.Verdict);
        Assert.Equal((0, 0), (recorded.AlreadyBuilt.Total, recorded.AlreadyBuiltNotTold.Total));
    }
}
