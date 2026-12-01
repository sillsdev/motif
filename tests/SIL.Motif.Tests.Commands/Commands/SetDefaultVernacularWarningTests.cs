using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.WritingSystems;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SetDefaultVernacularWarningTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private static ComposeStepRequest Step(string verb, object intent, string label) =>
        new(verb, JsonSerializer.SerializeToElement(intent), label, null);

    [Fact]
    public void SwitchingToAWritingSystemWithNoFormsCountsWhatTheParserWillNotSee()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "warn", "Warn")).Succeeded);
        var composed = ProposalCommands.Compose(new(path, Version, "warn",
        [
            Step("compose-author-phoneme", new { name = "k", representations = new[] { "k" } }, "k"),
            Step("compose-add-vernacular-writing-system", new { ws = "ta-Latn", name = "Tamil (phonemic)" }, "add"),
            Step("compose-set-default-vernacular", new { ws = "ta-Latn" }, "default"),
        ], null));
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        var warning = Assert.Single(composed.Value!.Intents[^1].RelatedObjects ?? []);

        Assert.Equal(SetDefaultVernacularWarning.Kind, warning.Kind);
        Assert.Contains("1 phoneme codes", warning.Name, StringComparison.Ordinal);
        Assert.Contains("have no ta-Latn form", warning.Name, StringComparison.Ordinal);
        Assert.Contains("forms transduce", warning.Name, StringComparison.Ordinal);
        Assert.Empty(composed.Value.Intents[1].RelatedObjects ?? []);
    }

    [Fact]
    public void ATagTheProjectAlreadyDefaultsToDoesNotWarn()
    {
        using var cache = pristine.NewScratch();
        var current = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.First().Id;

        Assert.Empty(SetDefaultVernacularWarning.Read(cache, current));
    }
}

/// <summary>Runs alone because it uninitializes SLDR, which every other test's writing-system lookups share.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UninitializedSldrCollection
{
    public const string Name = "Uninitialized SLDR";
}

/// <summary>A Draft is finalized in a process that has opened no project cache, so SLDR is not initialized there.</summary>
[Collection(UninitializedSldrCollection.Name)]
public sealed class AddVernacularSlotKeyTests
{
    [Fact]
    public void TheAddWritingSystemSlotKeyNeedsNoSldr()
    {
        var operation = new OperationEnvelope(CanonicalId.Mint(), LangProjectVernacularWritingSystemOperationKinds.AddVernacular,
            target: CanonicalId.FromGuid(Guid.NewGuid()),
            after: JsonSerializer.SerializeToElement(new { ws = "ta-latn" }), rationale: "slot key");
        Sldr.Cleanup();
        try
        {
            var slot = Assert.Single(OperationSlotRegistry.Resolve(operation));
            Assert.Equal("ta-Latn", slot.Discriminator);
        }
        finally
        {
            Sldr.Initialize(offlineTestMode: true);
        }
    }
}
