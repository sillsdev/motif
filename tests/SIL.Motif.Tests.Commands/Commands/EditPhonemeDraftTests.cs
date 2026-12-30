using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class EditPhonemeDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void ComposeIntentStagesDigraphsOnAnEarlierStagedPhonemeAtomically()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "sounds", "Digraphs"), TestActors.Person).Succeeded);
        var phoneme = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "sounds",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "n", representations = new[] { "n" } })), TestActors.Person);
        Assert.True(phoneme.Succeeded, phoneme.Refusal?.Message);
        var id = Assert.Single(phoneme.Value!.Operations, o => o.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;

        var edited = ProposalCommands.ComposeIntent(new(path, Version, "sounds", "compose-edit-phoneme",
            JsonSerializer.Serialize(new { target = id, add = new[] { new { representation = "ng" } } })), TestActors.Person);

        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        Assert.Equal(phoneme.Value.OperationCount + 2, edited.Value!.OperationCount);
    }

    [Fact]
    public void ARefusedEditStagesNothingAndNamesTheRefusal()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "dup", "Digraphs"), TestActors.Person).Succeeded);
        var first = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "dup",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "n", representations = new[] { "n" } })), TestActors.Person);
        var id = Assert.Single(first.Value!.Operations, o => o.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "dup", "compose-edit-phoneme",
            JsonSerializer.Serialize(new { target = id, add = new[] { new { representation = "n" } } })), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("phoneme-representation-duplicate", refused.Refusal!.Message);
    }

    [Fact]
    public void ADuplicateRefusalNamesThePhonemeThatAlreadyOwnsTheRepresentation()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "owner", "Digraphs"), TestActors.Person).Succeeded);
        var owner = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "owner",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "ng-digraph", representations = new[] { "ng", "NG" } })), TestActors.Person);
        var ownerId = Assert.Single(owner.Value!.Operations, o => o.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;
        var other = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "owner",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "eng", representations = new[] { "\u014B" } })), TestActors.Person);
        var otherId = Assert.Single(other.Value!.Operations, o => o.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;

        var refused = ProposalCommands.ComposeIntent(new(path, Version, "owner", "compose-edit-phoneme",
            JsonSerializer.Serialize(new { target = otherId, add = new[] { new { representation = "ng" } } })), TestActors.Person);

        Assert.False(refused.Succeeded);
        var message = refused.Refusal!.Message;
        Assert.Contains("phoneme-representation-duplicate", message);
        Assert.Contains("'ng-digraph'", message);
        Assert.Contains(ownerId, message);
        Assert.Contains("'ng'", message);
        Assert.Contains("'NG'", message);
    }
}
