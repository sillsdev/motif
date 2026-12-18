using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AuthorWordformTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Verb = "compose-author-wordform";

    [Fact]
    public void AWordformAndAMisspellingOfItAreStagedInOneDraftByFormAndWritingSystem()
    {
        var (path, ws) = Prepare();
        const string draft = "wordform-then-spelling";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic wordform"), TestActors.Person).Succeeded);

        var created = Compose(path, draft, Verb, new { form = "novaform", writingSystem = ws });
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var marked = Compose(path, draft, "compose-edit-analysis-decision", new
        {
            decision = "misspelled", wordform = $"lookup:wordform:novaform|{ws}",
            intendedForm = new { form = "novoform", writingSystem = ws },
        });
        Assert.True(marked.Succeeded, marked.Refusal?.Message);

        var operations = Envelopes(path, draft);
        var creation = Assert.Single(operations, operation => operation.Kind == LangProjectWordformsOperationKinds.Create);
        var spelling = Assert.Single(operations, operation => operation.Kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus);
        Assert.Equal(creation.EntityId, spelling.Target);
        Assert.Contains(creation.OperationId, spelling.DependsOn.Select(dependency => dependency.OperationId));
    }

    [Fact]
    public void ReplayingTheIntentOnASecondCopyGivesTheSameOperationAndDigest()
    {
        var (first, ws) = Prepare();
        var (second, _) = Prepare();
        var stored = new List<OperationEnvelope>();
        var digests = new List<string>();
        foreach (var path in new[] { first, second })
        {
            Assert.True(ProposalCommands.New(new(path, Version, "replay", "Synthetic replay"), TestActors.Person).Succeeded);
            var result = Compose(path, "replay", Verb, new { form = "novaform", writingSystem = ws });
            Assert.True(result.Succeeded, result.Refusal?.Message);
            stored.Add(Assert.Single(Envelopes(path, "replay")));
            digests.Add(IntentDigest.Compute(LoadProposal(path, "replay")));
        }

        Assert.Equal(stored[0].OperationId, stored[1].OperationId);
        Assert.Equal(stored[0].EntityId, stored[1].EntityId);
        Assert.Equal(stored[0].Target, stored[1].Target);
        Assert.Equal(stored[0].After!.Value.GetRawText(), stored[1].After!.Value.GetRawText());
        Assert.Equal(digests[0], digests[1]);
    }

    [Fact]
    public void CreatingAWordformTheProjectOrTheDraftAlreadyHoldsStagesNothing()
    {
        var (path, ws) = Prepare();
        const string draft = "existing-wordform";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic existing"), TestActors.Person).Succeeded);

        var inProject = Compose(path, draft, Verb, new { form = "sita", writingSystem = ws });
        Assert.True(inProject.Succeeded, inProject.Refusal?.Message);
        Assert.Equal(0, inProject.Value!.OperationCount);
        Assert.Empty(Envelopes(path, draft));

        Assert.True(Compose(path, draft, Verb, new { form = "novaform", writingSystem = ws }).Succeeded);
        var again = Compose(path, draft, Verb, new { form = "novaform", writingSystem = ws });
        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(1, again.Value!.OperationCount);
        Assert.Single(Envelopes(path, draft));
    }

    [Fact]
    public void InputThatIsNotNfdIsRefusedAsOtherComposeInputsAre()
    {
        var (path, ws) = Prepare();
        const string draft = "nfc-wordform";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic nfc"), TestActors.Person).Succeeded);

        var decomposed = Compose(path, draft, Verb, new { form = "cafe\u0301", writingSystem = ws });
        Assert.True(decomposed.Succeeded, decomposed.Refusal?.Message);

        var precomposed = Compose(path, draft, Verb, new { form = "caf\u00e9", writingSystem = ws });
        var spaced = Compose(path, draft, Verb, new { form = "two words", writingSystem = ws });
        var unknownWs = Compose(path, draft, Verb, new { form = "novaform", writingSystem = "zz-unknown-ws" });
        Assert.False(precomposed.Succeeded);
        Assert.False(spaced.Succeeded);
        Assert.False(unknownWs.Succeeded);
        Assert.Single(Envelopes(path, draft));
    }

    [Fact]
    public void ApplyingTheDraftThroughTheRealApplierStoresOneWordformWithTheDecision()
    {
        var (path, ws) = Prepare();
        const string draft = "apply-wordform";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic apply"), TestActors.Person).Succeeded);
        Assert.True(Compose(path, draft, Verb, new { form = "novaform", writingSystem = ws }).Succeeded);
        Assert.True(Compose(path, draft, Verb, new { form = "novaform", writingSystem = ws }).Succeeded);
        Assert.True(Compose(path, draft, "compose-edit-analysis-decision", new
        {
            decision = "misspelled", wordform = $"lookup:wordform:novaform|{ws}",
            intendedForm = new { form = "novoform", writingSystem = ws },
        }).Succeeded);
        var proposal = LoadProposal(path, draft);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var repository = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
        var before = repository.AllInstances().Count();
        using (var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "wordform"))
        {
            var dry = ProposalDryRunner.Run(scratch, proposal);
            ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        }

        Assert.Equal(before + 1, repository.AllInstances().Count());
        Assert.True(repository.TryGetObject(TsStringUtils.MakeString("novaform", cache.DefaultVernWs), out var stored));
        Assert.Equal(2, stored.SpellingStatus);
    }

    [Fact]
    public void OneBatchCreatesTheWordformAndNamesItByLookup()
    {
        var (path, ws) = Prepare();
        const string draft = "one-batch";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic batch"), TestActors.Person).Succeeded);

        var result = ProposalCommands.ComposeBatch(new(path, Version, draft, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = Verb, intent = new { form = "novaform", writingSystem = ws } },
                new
                {
                    verb = "compose-edit-analysis-decision",
                    intent = new
                    {
                        decision = "misspelled", wordform = $"lookup:wordform:novaform|{ws}",
                        intendedForm = new { form = "novoform", writingSystem = ws },
                    },
                },
            },
        })), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var operations = Envelopes(path, draft);
        var creation = Assert.Single(operations, operation => operation.Kind == LangProjectWordformsOperationKinds.Create);
        var spelling = Assert.Single(operations, operation => operation.Kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus);
        Assert.Equal(creation.EntityId, spelling.Target);
        Assert.Contains(creation.OperationId, spelling.DependsOn.Select(dependency => dependency.OperationId));
    }

    [Fact]
    public void AnAnalysisWritingSystemIsRefusedAndTheVernacularOnesAreNamed()
    {
        var (path, ws) = Prepare();
        const string draft = "analysis-ws";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Synthetic analysis ws"), TestActors.Person).Succeeded);
        string analysis;
        using (var cache = pristine.NewScratch()) analysis = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;
        Assert.NotEqual(ws, analysis);

        var refused = Compose(path, draft, Verb, new { form = "novaform", writingSystem = analysis });

        Assert.False(refused.Succeeded);
        Assert.Contains("vernacular", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains(ws, refused.Refusal.Message, StringComparison.Ordinal);
    }

    private (string Path, string Ws) Prepare()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("sita", cache.DefaultVernWs)));
        new FwDataProjectLoader().SavePrivate(cache);
        return (cache.ProjectId.Path, cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id);
    }

    private static CommandOutcome<ComposedBatchResponse> Compose(string path, string draft, string verb, object intent) =>
        ProposalCommands.ComposeBatch(new(path, Version, draft,
            JsonSerializer.Serialize(new { intents = new object[] { new { verb, intent } } })), TestActors.Person);

    private static Proposal LoadProposal(string path, string name)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var document = ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(name).ProposalJson!);
        return ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(document));
    }

    private static IReadOnlyList<OperationEnvelope> Envelopes(string path, string name) => LoadProposal(path, name).Operations;
}
