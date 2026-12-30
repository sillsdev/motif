using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class StemLinkEditorDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void StemNameIsAttachedToAStagedAllomorphWithDependenciesAndCitation()
    {
        var (path, vernacular, analysis, category) = Open();
        const string draft = "stem-name-link";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Attach a stem name"), TestActors.Person).Succeeded);
        var feature = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-inflection-feature", Json(new { name = "Tam", ws = analysis, values = new[] { new { name = "Tense", abbreviation = "tense" } } })), TestActors.Person));
        var featureId = feature.Operations.Single(op => op.Kind == "grammar/fsFeatureSystem/createFeatures").EntityId!;
        var valueId = feature.Operations.Single(op => op.Kind == "grammar/fsClosedFeature/createValues").EntityId!;
        var name = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-stem-name", Json(new
        {
            category, name = "KU", ws = analysis,
            regions = new[] { new[] { new { feature = featureId, value = valueId } } },
        })), TestActors.Person));
        var nameCreate = name.Operations.Single(op => op.Kind == PartOfSpeechStemNamesOperationKinds.Create);
        var entry = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-lexical-entry", Json(new
        {
            form = "kul", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "eat", analysisWs = analysis, msa = new { kind = "stem", category },
        })), TestActors.Person));
        var formCreate = entry.Operations.Single(op => op.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        var formId = formCreate.EntityId!;

        var before = DraftBytes(path, draft);
        var mismatch = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-edit-stem-allomorph-stem-name",
            Json(new { target = formId, expectedStemName = nameCreate.EntityId, stemName = nameCreate.EntityId })), TestActors.Person);
        Assert.False(mismatch.Succeeded);
        Assert.Contains("differs from the expected stem name", mismatch.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(before, DraftBytes(path, draft));

        var foreignCategory = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-part-of-speech", Json(new { name = "Other", ws = analysis })), TestActors.Person));
        var foreignId = foreignCategory.Operations.Single(op => op.EntityId is not null).EntityId!;
        var foreignName = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-stem-name", Json(new
        {
            category = foreignId, name = "ELSEWHERE", ws = analysis,
            regions = new[] { new[] { new { feature = featureId, value = valueId } } },
        })), TestActors.Person));
        var foreignNameId = foreignName.Operations.Single(op => op.Kind == PartOfSpeechStemNamesOperationKinds.Create)
            .EntityId!;
        var beforeForeign = DraftBytes(path, draft);
        var foreign = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-edit-stem-allomorph-stem-name",
            Json(new { target = formId, expectedStemName = (string?)null, stemName = foreignNameId })), TestActors.Person);
        Assert.False(foreign.Succeeded);
        Assert.Contains("must belong to a stem category", foreign.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(beforeForeign, DraftBytes(path, draft));

        var batch = ProposalCommands.ComposeBatch(new(path, Version, draft, Json(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-edit-stem-allomorph-stem-name",
                    intent = new { target = formId, expectedStemName = (string?)null, stemName = nameCreate.EntityId },
                    citation = new { source = "Verb grammar", locator = "§ 5" },
                },
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var edit = Assert.Single(Assert.Single(batch.Value!.Intents).Operations);
        Assert.Equal(MoStemAllomorphStemNameOperationKinds.SetStemName, edit.Kind);

        var saved = Assert.Single(ReadDraft(path, draft).Operations, op => op.OperationId.Value == edit.OperationId);
        var dependencies = saved.DependsOn.Select(dependency => dependency.OperationId.Value).ToArray();
        Assert.Contains(nameCreate.OperationId, dependencies);
        Assert.Contains(formCreate.OperationId, dependencies);
        var citation = OperationCitation.FromProvenance(saved.Provenance);
        Assert.Equal(("Verb grammar", "§ 5"), (citation!.Source, citation.Locator));

        var again = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-edit-stem-allomorph-stem-name",
            Json(new { target = formId, expectedStemName = (string?)null, stemName = nameCreate.EntityId })), TestActors.Person);
        Assert.False(again.Succeeded);
    }

    [Fact]
    public void InflectionClassIsAttachedToAStagedStemAnalysisWithDependenciesAndCitation()
    {
        var (path, vernacular, analysis, category) = Open();
        const string draft = "stem-class-link";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Attach a class"), TestActors.Person).Succeeded);
        var cls = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-inflection-class", Json(new { category, name = "Class Seven", ws = analysis })), TestActors.Person));
        var classCreate = cls.Operations.Single(op => op.Kind == PartOfSpeechInflectionClassesOperationKinds.Create);
        var entry = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-lexical-entry", Json(new
        {
            form = "tabu", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "book", analysisWs = analysis, msa = new { kind = "stem", category },
        })), TestActors.Person));
        var msaCreate = entry.Operations.Single(op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create);

        var before = DraftBytes(path, draft);
        var mismatch = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-edit-stem-inflection-class",
            Json(new { target = msaCreate.EntityId, expectedInflectionClass = classCreate.EntityId, inflectionClass = (string?)null })), TestActors.Person);
        Assert.False(mismatch.Succeeded);
        Assert.Contains("differs from the expected inflection class", mismatch.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(before, DraftBytes(path, draft));

        var foreignCategory = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-part-of-speech", Json(new { name = "Other", ws = analysis })), TestActors.Person));
        var foreignId = foreignCategory.Operations.Single(op => op.EntityId is not null).EntityId!;
        var foreignClass = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-inflection-class", Json(new { category = foreignId, name = "Elsewhere", ws = analysis })), TestActors.Person));
        var foreignClassId = foreignClass.Operations.Single(op => op.EntityId is not null).EntityId!;
        var beforeForeign = DraftBytes(path, draft);
        var foreign = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-edit-stem-inflection-class",
            Json(new { target = msaCreate.EntityId, expectedInflectionClass = (string?)null, inflectionClass = foreignClassId })), TestActors.Person);
        Assert.False(foreign.Succeeded);
        Assert.Contains("must belong to the part of speech", foreign.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(beforeForeign, DraftBytes(path, draft));

        var batch = ProposalCommands.ComposeBatch(new(path, Version, draft, Json(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-edit-stem-inflection-class",
                    intent = new
                    {
                        target = msaCreate.EntityId, expectedInflectionClass = (string?)null,
                        inflectionClass = classCreate.EntityId,
                    },
                    citation = new { source = "Noun grammar", locator = "§ 3" },
                },
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var edit = Assert.Single(Assert.Single(batch.Value!.Intents).Operations);
        Assert.Equal(MoStemMsaInflectionClassOperationKinds.SetInflectionClass, edit.Kind);

        var saved = Assert.Single(ReadDraft(path, draft).Operations, op => op.OperationId.Value == edit.OperationId);
        var dependencies = saved.DependsOn.Select(dependency => dependency.OperationId.Value).ToArray();
        Assert.Contains(classCreate.OperationId, dependencies);
        Assert.Contains(msaCreate.OperationId, dependencies);
        var citation = OperationCitation.FromProvenance(saved.Provenance);
        Assert.Equal(("Noun grammar", "§ 3"), (citation!.Source, citation.Locator));
    }

    [Fact]
    public void TwoEditsOfOneStemAnalysisInOneBatchAreRefusedWhenAdded()
    {
        var (path, vernacular, analysis, category) = Open();
        const string draft = "stem-class-twice";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Attach a class twice"), TestActors.Person).Succeeded);
        var first = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-inflection-class", Json(new { category, name = "Class One", ws = analysis })), TestActors.Person));
        var firstId = first.Operations.Single(op => op.Kind == PartOfSpeechInflectionClassesOperationKinds.Create).EntityId!;
        var second = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-inflection-class", Json(new { category, name = "Class Two", ws = analysis })), TestActors.Person));
        var secondId = second.Operations.Single(op => op.Kind == PartOfSpeechInflectionClassesOperationKinds.Create).EntityId!;
        var entry = Compose(ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-lexical-entry", Json(new
        {
            form = "tabu", formWs = vernacular, morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            gloss = "book", analysisWs = analysis, msa = new { kind = "stem", category },
        })), TestActors.Person));
        var msa = entry.Operations.Single(op => op.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create).EntityId!;
        var before = DraftBytes(path, draft);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, draft, Json(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-edit-stem-inflection-class",
                    intent = new { target = msa, expectedInflectionClass = (string?)null, inflectionClass = firstId },
                },
                new
                {
                    verb = "compose-edit-stem-inflection-class",
                    intent = new { target = msa, expectedInflectionClass = firstId, inflectionClass = secondId },
                },
            },
        })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains("same slot", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.True(refused.Refusal.Facts.ContainsKey("existingOperationId"));
        Assert.True(refused.Refusal.Facts.ContainsKey("duplicateOperationId"));
        Assert.Equal(before, DraftBytes(path, draft));
    }

    [Fact]
    public void StemClassMoveWarnsOnConflictingMsFeaturesAndClearsWithOptionOrBatchRemoval()
    {
        var (path, clsA, clsB, msaId, stemFs, featId) = SeedStemAndClassAffix();

        const string warnDraft = "stem-class-warn";
        Assert.True(ProposalCommands.New(new(path, Version, warnDraft, "Warn"), TestActors.Person).Succeeded);
        var warn = ProposalCommands.ComposeIntent(new(path, Version, warnDraft, "compose-edit-stem-inflection-class",
            Json(new { target = msaId, expectedInflectionClass = clsA, inflectionClass = clsB })), TestActors.Person);
        Assert.True(warn.Succeeded, warn.Refusal?.Message);
        var advisory = Assert.Single(warn.Value!.Advisories!, item => item.Code == ComposeAdvisoryCodes.StemClassFeatureConflict);
        Assert.Contains("trait=valOne", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("ClassBeta", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("clearFeatures", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("compose-remove-feature-value", advisory.Message, StringComparison.Ordinal);

        const string clearDraft = "stem-class-clear";
        Assert.True(ProposalCommands.New(new(path, Version, clearDraft, "Clear"), TestActors.Person).Succeeded);
        var cleared = ProposalCommands.ComposeIntent(new(path, Version, clearDraft, "compose-edit-stem-inflection-class",
            Json(new { target = msaId, expectedInflectionClass = clsA, inflectionClass = clsB, clearFeatures = true })), TestActors.Person);
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Contains(cleared.Value!.Operations, op => op.Kind == MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures);
        Assert.DoesNotContain(cleared.Value.Advisories ?? [], item => item.Code == ComposeAdvisoryCodes.StemClassFeatureConflict);

        const string batchDraft = "stem-class-batch";
        Assert.True(ProposalCommands.New(new(path, Version, batchDraft, "Batch"), TestActors.Person).Succeeded);
        var batch = ProposalCommands.ComposeBatch(new(path, Version, batchDraft, Json(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-edit-stem-inflection-class",
                    intent = new { target = msaId, expectedInflectionClass = clsA, inflectionClass = clsB },
                },
                new
                {
                    verb = "compose-remove-feature-value",
                    intent = new { featStruc = stemFs, feature = featId },
                },
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.DoesNotContain(batch.Value!.Advisories ?? [], item => item.Code == ComposeAdvisoryCodes.StemClassFeatureConflict);
    }

    private (string Path, string ClassA, string ClassB, string StemMsa, string StemFs, string Feature) SeedStemAndClassAffix()
    {
        using var cache = pristine.NewScratch();
        var cat = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        IMoInflClass clsA = null!, clsB = null!;
        IFsClosedFeature feat = null!;
        IMoStemMsa stemMsa = null!;
        IFsFeatStruc stemFs = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var classFactory = cache.ServiceLocator.GetInstance<IMoInflClassFactory>();
            clsA = classFactory.Create();
            clsB = classFactory.Create();
            cat.InflectionClassesOC.Add(clsA);
            cat.InflectionClassesOC.Add(clsB);
            clsA.Name.set_String(cache.DefaultAnalWs, "ClassAlpha");
            clsB.Name.set_String(cache.DefaultAnalWs, "ClassBeta");

            feat = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feat);
            feat.Name.set_String(cache.DefaultAnalWs, "trait");
            var valFactory = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>();
            var valOne = valFactory.Create();
            var valTwo = valFactory.Create();
            feat.ValuesOC.Add(valOne);
            feat.ValuesOC.Add(valTwo);
            valOne.Name.set_String(cache.DefaultAnalWs, "valOne");
            valTwo.Name.set_String(cache.DefaultAnalWs, "valTwo");
            cat.InflectableFeatsRC.Add(feat);

            var entryFactory = cache.ServiceLocator.GetInstance<ILexEntryFactory>();
            var morphTypes = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>();
            var fsFactory = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>();
            var closedFactory = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>();

            var stemEntry = entryFactory.Create(morphTypes.GetObject(MoMorphTypeTags.kguidMorphStem),
                SIL.LCModel.Core.Text.TsStringUtils.MakeString("tala", cache.DefaultVernWs), "item",
                new SIL.LCModel.DomainServices.SandboxGenericMSA { MsaType = MsaType.kStem, MainPOS = cat });
            stemMsa = stemEntry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single();
            stemMsa.InflectionClassRA = clsA;
            stemFs = fsFactory.Create();
            stemMsa.MsFeaturesOA = stemFs;
            var stemSpec = closedFactory.Create();
            stemFs.FeatureSpecsOC.Add(stemSpec);
            stemSpec.FeatureRA = feat;
            stemSpec.ValueRA = valOne;

            var affixEntry = entryFactory.Create(morphTypes.GetObject(MoMorphTypeTags.kguidMorphPrefix),
                SIL.LCModel.Core.Text.TsStringUtils.MakeString("pa-", cache.DefaultVernWs), "pfx",
                new SIL.LCModel.DomainServices.SandboxGenericMSA { MsaType = MsaType.kInfl, MainPOS = cat });
            var affixMsa = affixEntry.MorphoSyntaxAnalysesOC.OfType<IMoInflAffMsa>().Single();
            var affixFs = fsFactory.Create();
            affixMsa.InflFeatsOA = affixFs;
            var affixSpec = closedFactory.Create();
            affixFs.FeatureSpecsOC.Add(affixSpec);
            affixSpec.FeatureRA = feat;
            affixSpec.ValueRA = valTwo;
            ((IMoAffixAllomorph)affixEntry.LexemeFormOA).InflectionClassesRC.Add(clsB);
        });
        new FwDataProjectLoader().Save(cache);
        return (cache.ProjectId.Path, CanonicalId.FromGuid(clsA.Guid).Value, CanonicalId.FromGuid(clsB.Guid).Value,
            CanonicalId.FromGuid(stemMsa.Guid).Value, CanonicalId.FromGuid(stemFs.Guid).Value, CanonicalId.FromGuid(feat.Guid).Value);
    }

    private (string Path, string Vernacular, string Analysis, string Category) Open()
    {
        using var cache = pristine.NewScratch();
        return (cache.ProjectId.Path, cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs),
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs),
            CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value);
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static ComposedOperationsResponse Compose(CommandOutcome<ComposedOperationsResponse> result)
    {
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }

    private static Proposal ReadDraft(string path, string draftName)
    {
        var result = ProjectStoreCommand.Run(path, Version, (database, _) =>
        {
            var document = ProposalCommands.DeserializeDraft(new ProposalRepository(database)
                .GetDraft(draftName).ProposalJson!);
            return CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(document)));
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }

    private static byte[] DraftBytes(string path, string draftName)
    {
        var result = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<string>.Success(new ProposalRepository(database).GetDraft(draftName).ProposalJson!));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return Encoding.UTF8.GetBytes(result.Value!);
    }
}
