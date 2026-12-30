using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AuthorTextDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void TextCallsReportCreatedIdsAndALaterCallDependsOnAnEarlierCallsWordform()
    {
        var (path, ws, wordform, analysis) = Prepare();
        const string draft = "authored-text";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic fixture text"), TestActors.Person).Succeeded);

        var first = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-text", JsonSerializer.Serialize(new
        {
            title = "Hadithi", ws,
            paragraphs = new[] { new { segments = new[] { new[] { "sita", "kitu" } } } },
        })), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Equal([LangProjectWordformsOperationKinds.Create, LangProjectTextsOperationKinds.Create],
            first.Value!.CreatedObjects.Select(created => created.Kind));
        var kitu = first.Value.CreatedObjects[0].Id;

        var second = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-text", JsonSerializer.Serialize(new
        {
            title = "Pili", ws,
            paragraphs = new[] { new { segments = new[] { new[] { "kitu", "sita" } } } },
        })), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal([LangProjectTextsOperationKinds.Create], second.Value!.CreatedObjects.Select(created => created.Kind));

        var decision = ProposalCommands.ComposeEditAnalysisDecision(new(path, Version, draft,
            JsonSerializer.Serialize(new { decision = "approve", analysis })), TestActors.Person);
        Assert.True(decision.Succeeded, decision.Refusal?.Message);
        var batched = ProposalCommands.ComposeBatch(new(path, Version, draft, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-edit-analysis-decision", intent = new { decision = "misspelled", wordform } },
            },
        })), TestActors.Person);
        Assert.True(batched.Succeeded, batched.Refusal?.Message);

        var authored = ReadDraft(path, draft).Operations;
        var createKitu = authored.Single(operation => operation.EntityId == kitu);
        var secondText = authored.Single(operation => operation.EntityId == second.Value.CreatedObjects[0].Id);
        Assert.Contains(createKitu.OperationId, secondText.DependsOn);
        Assert.Single(authored, operation => operation.Kind == LangProjectWordformsOperationKinds.Create);
    }

    [Fact]
    public void AReadingAddedAsUnknownReportsItsAnalysisAndLaterApprovalInTheSameDraftDependsOnIt()
    {
        var (path, _, wordform, _) = Prepare();
        const string draft = "reading-then-approve";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic reading decision"), TestActors.Person).Succeeded);
        string form, msa;
        using (var cache = pristine.NewScratch())
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            form = CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value;
            msa = CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value;
        }

        var added = ProposalCommands.ComposeEditAnalysisDecision(new(path, Version, draft, JsonSerializer.Serialize(
            new { decision = "add-reading", wordform, morphs = new[] { new { form, msa } } })), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var created = Assert.Single(added.Value!.CreatedObjects);
        Assert.Equal(WfiAnalysisOperationKinds.CreateAnalysis, created.Kind);

        var approved = ProposalCommands.ComposeEditAnalysisDecision(new(path, Version, draft,
            JsonSerializer.Serialize(new { decision = "approve", analysis = created.Id })), TestActors.Person);
        Assert.True(approved.Succeeded, approved.Refusal?.Message);

        var operations = ReadDraft(path, draft).Operations;
        var creation = operations.Single(operation => operation.EntityId == created.Id);
        var approval = operations.Single(operation => operation.Kind == WfiAnalysisOperationKinds.AddRefEvaluations);
        Assert.Equal(created.Id, approval.Target);
        Assert.Contains(creation.OperationId, approval.DependsOn);
    }

    [Fact]
    public void TranslationProseThatStartsWithLookupIsStoredAsText()
    {
        var (path, ws, _, _) = Prepare();
        const string draft = "translation-prose";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Translation prose"), TestActors.Person).Succeeded);
        var result = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-text", JsonSerializer.Serialize(new
        {
            title = "T", ws, paragraphs = new[] { new { segments = new[]
            {
                new { text = "sita.", freeTranslation = "lookup:entry:ordinary prose", literalTranslation = "lookup:sense:ordinary prose" },
            } } },
        })), TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var after = ReadDraft(path, draft).Operations.Single(op => op.Kind == LangProjectTextsOperationKinds.Create).After!;
        var segment = after["paragraphs"][0].GetProperty("segments")[0];
        Assert.Equal("lookup:entry:ordinary prose", segment.GetProperty("freeTranslation").GetString());
        Assert.Equal("lookup:sense:ordinary prose", segment.GetProperty("literalTranslation").GetString());
    }

    [Fact]
    public void RefusedTextIntentsLeaveTheDraftUnchanged()
    {
        var (path, ws, _, _) = Prepare();
        const string draft = "refused-text";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic refused text"), TestActors.Person).Succeeded);
        var before = ReadDraft(path, draft).Operations.Count;

        var unknownProperty = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-text", $$"""{"title":"T","ws":"{{ws}}","paragraphs":[{"segments":[["a"]]}],"extra":1}"""), TestActors.Person);
        var badDecision = ProposalCommands.ComposeEditAnalysisDecision(new(path, Version, draft,
            """{"decision":"approve"}"""), TestActors.Person);

        Assert.False(unknownProperty.Succeeded);
        Assert.False(badDecision.Succeeded);
        Assert.Equal(before, ReadDraft(path, draft).Operations.Count);
    }

    private (string Path, string Ws, string Wordform, string Analysis) Prepare()
    {
        using var cache = pristine.NewScratch();
        string wordform = null!, analysis = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var created = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("sita", cache.DefaultVernWs));
            var stored = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            created.AnalysesOC.Add(stored);
            wordform = CanonicalId.FromGuid(created.Guid).Value;
            analysis = CanonicalId.FromGuid(stored.Guid).Value;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (cache.ProjectId.Path, cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            wordform, analysis);
    }

    private static DraftDocument ReadDraft(string path, string name)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(name).ProposalJson!);
    }
}
