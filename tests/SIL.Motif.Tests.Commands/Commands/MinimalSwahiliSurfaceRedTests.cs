using System;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Cli;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class MinimalSwahiliSurfaceRedTests(PristineProjectFixture pristine)
{
    [Fact]
    public void LexicalEntryAcceptsTopLevelAffixClassesAndEnvironmentsThroughDraftCommand()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var formWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var analysisWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        cache.Dispose();

        const string version = "0.1.0";
        const string draft = "swahili-affix-surface";
        Assert.True(ProposalCommands.New(new(path, version, draft, "Author a conditioned prefix"), TestActors.Person).Succeeded);

        var inflectionClass = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, version, draft,
            "compose-author-inflection-class", JsonSerializer.Serialize(new { category, name = "1/2", ws = analysisWs })), TestActors.Person);
        Assert.True(inflectionClass.Succeeded, inflectionClass.Refusal?.Message);
        var classId = inflectionClass.Value!.Operations.Single(operation => operation.EntityId is not null).EntityId!;

        var phoneme = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, version, draft,
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "a", representations = new[] { "a" } })), TestActors.Person);
        Assert.True(phoneme.Succeeded, phoneme.Refusal?.Message);
        var phonemeId = phoneme.Value!.Operations.Single(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;
        var environment = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, version, draft,
            "compose-author-environment", JsonSerializer.Serialize(new
            {
                name = "after a",
                left = new[] { new { phoneme = phonemeId } },
                right = Array.Empty<object>(),
            })), TestActors.Person);
        Assert.True(environment.Succeeded, environment.Refusal?.Message);
        var environmentId = environment.Value!.Operations.Single(operation =>
            operation.Kind.EndsWith("/createEnvironments", StringComparison.Ordinal)).EntityId!;

        var entry = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, version, draft,
            "compose-author-lexical-entry", JsonSerializer.Serialize(new
            {
                form = "m",
                formWs,
                morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix).Value,
                gloss = "class 1/2",
                analysisWs,
                msa = new { kind = "inflectional", category },
                inflectionClasses = new[] { classId },
                environments = new[] { environmentId },
            })), TestActors.Person);

        Assert.True(entry.Succeeded, entry.Refusal?.Message);
        var operations = entry.Value!.Operations;
        Assert.Contains(operations, operation =>
            operation.Kind == MoAffixFormInflectionClassesOperationKinds.AddRefInflectionClasses);
        Assert.Contains(operations, operation =>
            operation.Kind == MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv);
    }

    [Fact]
    public void AlternateFormAuthoringIsAvailableInThePublicCommandAndCliCatalogs()
    {
        const string commandName = "compose-author-alternate-form";

        var command = Assert.Single(CommandCatalog.All, item => item.Name == commandName);
        Assert.Equal(CommandSurface.Released, command.Surface);
        Assert.Equal(AgentClass.Draft, command.Agent);
        Assert.NotNull(command.Cli);
    }
}
