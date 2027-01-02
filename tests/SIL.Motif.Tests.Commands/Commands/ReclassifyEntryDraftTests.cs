using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ReclassifyEntryDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Verb = "compose-reclassify-entry";

    [Fact]
    public void ReclassifyEntryIsRegisteredAsStepAndBatchComposer()
    {
        var descriptor = Assert.Single(ProposalCommands.ComposerDescriptors, composer => composer.Verb == Verb);
        Assert.False(descriptor.IsAgentTool);
        Assert.True(descriptor.InSteps);
        Assert.Contains(Verb, ProposalCommands.DraftComposers.Keys);
    }

    [Fact]
    public void BatchCreatesNewClassAndReclassifiesMultipleEntriesWithScopedDependencies()
    {
        var (path, categoryId, analWs, first, second) = SeedTwoListedEntries();
        const string draft = "migrate-listed";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Migrate entries to rule-based class"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, draft, Json(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-author-inflection-class",
                    @as = "ruleClass",
                    intent = new
                    {
                        category = Id(categoryId),
                        name = "RuleBased",
                        ws = analWs,
                    },
                },
                new
                {
                    verb = Verb,
                    intent = new
                    {
                        entry = Id(first.EntryId),
                        inflectionClass = "@ruleClass",
                        retireAllomorphs = new[] { Id(first.AltId) },
                    },
                },
                new
                {
                    verb = Verb,
                    intent = new
                    {
                        entry = Id(second.EntryId),
                        inflectionClass = "@ruleClass",
                        retireAllomorphs = new[] { Id(second.AltId) },
                    },
                },
            },
        })), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var proposal = ReadDraft(path, draft);
        var classCreate = Assert.Single(proposal.Operations,
            op => op.Kind == PartOfSpeechInflectionClassesOperationKinds.Create);
        var setClasses = proposal.Operations
            .Where(op => op.Kind == MoStemMsaInflectionClassOperationKinds.SetInflectionClass).ToArray();
        Assert.Equal(2, setClasses.Length);
        Assert.All(setClasses, op => Assert.Contains(op.DependsOn, dep => dep.OperationId == classCreate.OperationId));
        var removals = proposal.Operations
            .Where(op => op.Kind == AlternateFormRemoveOperationKinds.Remove).ToArray();
        Assert.Equal(2, removals.Length);
        Assert.All(removals, op => Assert.DoesNotContain(op.DependsOn, dep => dep.OperationId == classCreate.OperationId));

        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "reclassify preview");
        var dryRun = ProposalDryRunner.Run(scratch, proposal);
        using var cache = new FwDataProjectLoader().LoadCache(path);
        ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        Assert.True(repository.IsValidObjectId(first.EntryId));
        Assert.True(repository.IsValidObjectId(first.SenseId));
        Assert.True(repository.IsValidObjectId(first.MsaId));
        Assert.False(repository.IsValidObjectId(first.AltId));
        Assert.True(repository.IsValidObjectId(second.EntryId));
        Assert.True(repository.IsValidObjectId(second.SenseId));
        Assert.True(repository.IsValidObjectId(second.MsaId));
        Assert.False(repository.IsValidObjectId(second.AltId));
        Assert.Equal(classCreate.EntityId!.Value.ToGuid(),
            ((IMoStemMsa)repository.GetObject(first.MsaId)).InflectionClassRA.Guid);
        Assert.Equal(classCreate.EntityId!.Value.ToGuid(),
            ((IMoStemMsa)repository.GetObject(second.MsaId)).InflectionClassRA.Guid);
    }

    [Fact]
    public void TypedComposeIntentRefusesBadAllomorphWithoutChangingDraft()
    {
        var (path, _, _, first, _) = SeedTwoListedEntries();
        const string draft = "reclassify-refusal";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Check refusal"), TestActors.Person).Succeeded);

        var refused = ProposalCommands.ComposeIntent(new(path, Version, draft, Verb, Json(new
        {
            entry = Id(first.EntryId),
            inflectionClass = (string?)null,
            retireAllomorphs = new[] { Id(first.LexemeId) },
        })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ReclassifyEntryUnknownAllomorph, refused.Refusal!.Code);
        Assert.Empty(ReadDraft(path, draft).Operations);
    }

    private sealed record SeededEntry(Guid EntryId, Guid SenseId, Guid MsaId, Guid LexemeId, Guid AltId);

    private (string Path, Guid CategoryId, string AnalWs, SeededEntry First, SeededEntry Second) SeedTwoListedEntries()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var categoryId = pristine.Seed.PartOfSpeechId;
        var analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        SeededEntry first = null!;
        SeededEntry second = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var category = (IPartOfSpeech)services.GetInstance<ICmObjectRepository>().GetObject(categoryId);
            var listed = services.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(listed);
            listed.Name.set_String(cache.DefaultAnalWs, "Listed");
            var stemType = (IMoMorphType)services.GetInstance<ICmObjectRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
            var stemName = services.GetInstance<IMoStemNameFactory>().Create();
            category.StemNamesOC.Add(stemName);
            stemName.Name.set_String(cache.DefaultAnalWs, "ListedStem");

            SeededEntry Add(string form, string altForm)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = stemType;
                lexeme.Form.set_String(cache.DefaultVernWs, form);
                lexeme.StemNameRA = stemName;
                var alt = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alt);
                alt.MorphTypeRA = stemType;
                alt.Form.set_String(cache.DefaultVernWs, altForm);
                alt.StemNameRA = stemName;
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = category;
                msa.InflectionClassRA = listed;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, form);
                return new SeededEntry(entry.Guid, sense.Guid, msa.Guid, lexeme.Guid, alt.Guid);
            }

            first = Add("kati", "katia");
            second = Add("mali", "malia");
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (path, categoryId, analWs, first, second);
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static string Json(object value) => JsonSerializer.Serialize(value);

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
}
