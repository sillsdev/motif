using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComposeCommandTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string CreateRuleKind = "grammar/phPhonData/createPhonRules";

    private static ComposeStepRequest Step(string verb, object intent, string? label = null) =>
        new(verb, JsonSerializer.SerializeToElement(intent), label, null);

    [Fact]
    public void OneStepLeavesTheDraftExactlyAsComposeIntentDoes()
    {
        var setup = PrepareFeatures();
        var structures = new List<string>();
        foreach (var draft in new[] { "by-intent", "by-compose" })
        {
            Assert.True(ProposalCommands.New(new(setup.Path, Version, draft, "one step"), TestActors.Person).Succeeded);
            var structure = ProposalCommands.ComposeIntent(new ComposeIntentRequest(setup.Path, Version, draft,
                "compose-author-feature-structure", JsonSerializer.Serialize(new { msa = setup.StemMsa })), TestActors.Person);
            Assert.True(structure.Succeeded, structure.Refusal?.Message);
            structures.Add(structure.Value!.CreatedObjects.Single().Id);
        }
        var intent = new { featStruc = structures[0], feature = setup.Feature };
        var single = ProposalCommands.ComposeIntent(new(setup.Path, Version, "by-intent", "compose-author-feature-value",
            JsonSerializer.Serialize(intent)), TestActors.Person);
        var composed = ProposalCommands.Compose(new(setup.Path, Version, "by-compose",
            [Step("compose-author-feature-value", new { featStruc = structures[1], feature = setup.Feature })],
            null), TestActors.Person);

        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var only = Assert.Single(composed.Value!.Intents);
        Assert.Equal("compose-author-feature-value", only.Verb);
        Assert.Equal(single.Value!.ComposerName, only.ComposerName);
        Assert.Equal(single.Value.Operations.Select(operation => operation.Kind),
            only.Operations.Select(operation => operation.Kind));
        Assert.Equal(single.Value.OperationCount, composed.Value.OperationCount);
        Assert.Equal(Normalized(setup.Path, "by-intent"), Normalized(setup.Path, "by-compose"));
    }

    [Fact]
    public void ALaterStepNamesAnEarlierRuleByItsLabel()
    {
        var (path, phoneme) = StartDraft("labelled");
        var rule = (string name, object? placement) => new Dictionary<string, object?>
        {
            ["name"] = name,
            ["direction"] = "simultaneous",
            ["input"] = new[] { new { phoneme } },
            ["output"] = new[] { new { phoneme } },
            ["left"] = new[] { new { phoneme } },
            ["right"] = new[] { new { phoneme } },
            ["placement"] = placement,
        }.Where(pair => pair.Value is not null).ToDictionary();

        var composed = ProposalCommands.Compose(new(path, Version, "labelled",
        [
            Step("compose-author-phonological-rule", rule("first", null), "r1"),
            Step("compose-author-phonological-rule", rule("second", new { after = "@r1" }), "r2"),
        ], null), TestActors.Person);

        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var creates = composed.Value!.Intents.Select(intent =>
            Assert.Single(intent.Operations, operation => operation.Kind == CreateRuleKind)).ToArray();
        var stored = ReadDraft(path, "labelled").Operations.Where(operation => operation.Kind == CreateRuleKind).ToArray();
        Assert.Contains(creates[0].OperationId, stored[1].DependsOn);
    }

    [Fact]
    public void RemovalAndNewStepsHappenTogetherOrNotAtAll()
    {
        var (path, _) = StartDraft("atomic");
        var extra = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "atomic",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "z", representations = new[] { "z" } })), TestActors.Person);
        Assert.True(extra.Succeeded, extra.Refusal?.Message);
        var removable = extra.Value!.Operations.Select(operation => operation.OperationId).ToArray();
        var before = ReadDraft(path, "atomic").Operations.Select(operation => operation.OperationId).ToArray();
        var (revisionBefore, jsonBefore) = StoredDraft(path, "atomic");

        var refused = ProposalCommands.Compose(new(path, Version, "atomic",
        [
            Step("compose-author-phoneme", new { name = "y", representations = new[] { "y" } }),
            Step("compose-author-phoneme", new { name = "a", representations = new[] { "a" } }),
        ], removable), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("Intent 1 (compose-author-phoneme)", refused.Refusal!.Message);
        Assert.Equal(before, ReadDraft(path, "atomic").Operations.Select(operation => operation.OperationId));
        var (revisionAfter, jsonAfter) = StoredDraft(path, "atomic");
        Assert.Equal(revisionBefore, revisionAfter);
        Assert.Equal(jsonBefore, jsonAfter);

        var done = ProposalCommands.Compose(new(path, Version, "atomic",
            [Step("compose-author-phoneme", new { name = "y", representations = new[] { "y" } })], removable), TestActors.Person);

        Assert.True(done.Succeeded, done.Refusal?.Message);
        var after = ReadDraft(path, "atomic").Operations.Select(operation => operation.OperationId).ToArray();
        Assert.Empty(after.Intersect(removable));
        Assert.Equal(before.Except(removable).Count() + done.Value!.Intents.Single().Operations.Count, after.Length);
        Assert.Equal(after.Length, done.Value.OperationCount);
    }

    [Fact]
    public void ASecondEditOfOneObjectInOneRequestIsRefusedWhateverPrefixSpellsItsId()
    {
        var setup = PrepareSlot();
        foreach (var second in new[] { setup.Slot, CanonicalId.FromGuid(setup.SlotGuid, "other-").Value })
        {
            var draft = "twice-" + second.Length;
            Assert.True(ProposalCommands.New(new(setup.Path, Version, draft, "twice"), TestActors.Person).Succeeded);
            var (revision, json) = StoredDraft(setup.Path, draft);

            var refused = ProposalCommands.Compose(new(setup.Path, Version, draft,
                [Step("compose-edit-affix-slot", SlotEdit(setup.Slot)), Step("compose-edit-affix-slot", SlotEdit(second))],
                null), TestActors.Person);

            Assert.False(refused.Succeeded);
            Assert.Contains("already edits the same target", refused.Refusal!.Message);
            Assert.Equal((revision, json), StoredDraft(setup.Path, draft));
        }
    }

    [Fact]
    public void ALaterRequestReplacesTheEarlierEditOfTheSameObjectWhateverPrefixSpellsItsId()
    {
        var setup = PrepareSlot();
        Assert.True(ProposalCommands.New(new(setup.Path, Version, "replace", "replace"), TestActors.Person).Succeeded);
        var first = ProposalCommands.Compose(new(setup.Path, Version, "replace",
            [Step("compose-edit-affix-slot", SlotEdit(setup.Slot))], null), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var firstIds = first.Value!.Intents.Single().Operations.Select(operation => operation.OperationId).ToArray();

        var second = ProposalCommands.Compose(new(setup.Path, Version, "replace",
            [Step("compose-edit-affix-slot", SlotEdit(CanonicalId.FromGuid(setup.SlotGuid, "other-").Value, expectedOptional: true))], null), TestActors.Person);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        var document = ReadDraft(setup.Path, "replace");
        Assert.Equal(1, second.Value!.OperationCount);
        Assert.Equal(second.Value.Intents.Single().Operations.Select(operation => operation.OperationId),
            document.Operations.Select(operation => operation.OperationId));
        Assert.Empty(document.Operations.Select(operation => operation.OperationId).Intersect(firstIds));
        Assert.Single(document.ComposerProvenance);
    }

    [Fact]
    public void RemovingAnOperationAndReAddingItsSlotInOneCallIsNotASlotConflict()
    {
        var setup = PrepareSlot();
        Assert.True(ProposalCommands.New(new(setup.Path, Version, "readd", "readd"), TestActors.Person).Succeeded);
        var first = ProposalCommands.Compose(new(setup.Path, Version, "readd",
            [Step("compose-edit-affix-slot", SlotEdit(setup.Slot))], null), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var removed = first.Value!.Intents.Single().Operations.Select(operation => operation.OperationId).ToArray();

        var again = ProposalCommands.Compose(new(setup.Path, Version, "readd",
            [Step("compose-edit-affix-slot", SlotEdit(setup.Slot))], removed), TestActors.Person);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        var stored = ReadDraft(setup.Path, "readd").Operations.Select(operation => operation.OperationId).ToArray();
        Assert.Empty(stored.Intersect(removed));
        Assert.Equal(again.Value!.Intents.Single().Operations.Select(operation => operation.OperationId), stored);
    }

    [Fact]
    public void RemovedOperationsLeaveNoComposerProvenanceBehind()
    {
        var (path, _) = StartDraft("provenance");
        var extra = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "provenance",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "z", representations = new[] { "z" } })), TestActors.Person);
        Assert.True(extra.Succeeded, extra.Refusal?.Message);
        var removable = extra.Value!.Operations.Select(operation => operation.OperationId).ToArray();
        Assert.Equal(2, ReadDraft(path, "provenance").ComposerProvenance.Count);

        var done = ProposalCommands.Compose(new(path, Version, "provenance",
            [Step("compose-author-phoneme", new { name = "y", representations = new[] { "y" } })], removable), TestActors.Person);

        Assert.True(done.Succeeded, done.Refusal?.Message);
        var provenance = ReadDraft(path, "provenance").ComposerProvenance;
        Assert.Equal(2, provenance.Count);
        Assert.DoesNotContain(provenance, entry => removable.Any(id =>
            entry.GetProperty("operationIds").EnumerateArray().Any(listed => listed.GetString() == id)));
    }

    [Fact]
    public void ComposeCallAndPositionAreTheSameForTwoIdenticalComposeRuns()
    {
        var (first, _) = StartDraft("stable");
        var (second, _) = StartDraft("stable");
        var again = ProposalCommands.ComposeIntent(new ComposeIntentRequest(first, Version, "stable",
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "b", representations = new[] { "b" } })), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);

        Assert.Equal([0], Replay(second));
        Assert.Equal([0, 10], Replay(first));
    }

    private static int[] Replay(string path) => ReadDraft(path, "stable").ComposerProvenance
        .Select(entry => entry.GetProperty("composeCall").GetInt32() * 10 + entry.GetProperty("position").GetInt32()).ToArray();

    private static object SlotEdit(string target, bool expectedOptional = false, bool optional = true) =>
        new { target, expectedOptional, optional };

    private sealed record SlotFixture(string Path, string Slot, Guid SlotGuid);

    private SlotFixture PrepareSlot()
    {
        using var cache = pristine.NewScratch();
        var category = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        IMoInflAffixSlot slot = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            category.AffixSlotsOC.Add(slot);
            slot.Name.set_String(cache.DefaultAnalWs, "slot");
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path, CanonicalId.FromGuid(slot.Guid).Value, slot.Guid);
    }

    private static (string Revision, string Json) StoredDraft(string path, string name)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var json = new ProposalRepository(database).GetDraft(name).ProposalJson!;
        return (DraftRevision.Compute(json), json);
    }

    [Fact]
    public void AnUnknownRemovedOperationRefusesTheWholeCall()
    {
        var (path, _) = StartDraft("bad-remove");
        var before = ReadDraft(path, "bad-remove").Operations.Select(operation => operation.OperationId).ToArray();

        var refused = ProposalCommands.Compose(new(path, Version, "bad-remove",
            [Step("compose-author-phoneme", new { name = "y", representations = new[] { "y" } })],
            [CanonicalId.Mint().Value]), TestActors.Person);

        Assert.Equal("operation.invalid-id", refused.Refusal?.Code);
        Assert.Equal(before, ReadDraft(path, "bad-remove").Operations.Select(operation => operation.OperationId));
    }

    [Theory]
    [InlineData("not-a-verb", "not a verb a batch can run")]
    public void AnUnknownVerbIsRefusedWithItsIndex(string verb, string expected)
    {
        var (path, _) = StartDraft("unknown-verb");

        var refused = ProposalCommands.Compose(new(path, Version, "unknown-verb", [Step(verb, new { })], null), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains(expected, refused.Refusal!.Message);
        Assert.Equal("0", refused.Refusal.Facts["intentIndex"]);
    }

    [Fact]
    public void ACallNeedsAtLeastOneStep()
    {
        var (path, _) = StartDraft("no-steps");

        var refused = ProposalCommands.Compose(new(path, Version, "no-steps", [], null), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
    }

    [Fact]
    public void StepsParseFromJsonWithLabelsAndCitationsAndRefuseUnknownProperties()
    {
        var steps = ComposeStepRequest.ParseList(
            """[{"verb":"compose-author-phoneme","intent":{"name":"a"},"as":"x","cite":{"source":"Grammar","locator":"3"}}]""");

        var step = Assert.Single(steps);
        Assert.Equal("compose-author-phoneme", step.Verb);
        Assert.Equal("x", step.As);
        Assert.Equal("Grammar", step.Cite!.Source);
        Assert.Throws<InvalidOperationException>(() => ComposeStepRequest.ParseList("""[{"verb":"v","intent":{},"extra":1}]"""));
        Assert.Throws<InvalidOperationException>(() => ComposeStepRequest.ParseList("""{"verb":"v"}"""));
        Assert.Throws<InvalidOperationException>(() => ComposeStepRequest.ParseList("""[{"intent":{}}]"""));
    }

    private (string Path, string Phoneme) StartDraft(string draft)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Compose"), TestActors.Person).Succeeded);
        var phoneme = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "a", representations = new[] { "a" } })), TestActors.Person);
        Assert.True(phoneme.Succeeded, phoneme.Refusal?.Message);
        return (path, phoneme.Value!.Operations.Single(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!);
    }

    private sealed record Fixture(string Path, string StemMsa, string Feature);

    private Fixture PrepareFeatures()
    {
        using var cache = pristine.NewScratch();
        var anal = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var featureOps = AuthorInflectionFeatureComposer.Build(cache, new("synthetic-nc", anal, [new("seven")]));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in featureOps)
                OperationHandlerRegistry.Resolve(operation.Kind, "compose command fixture")
                    .ApplyAndCaptureEffect(cache, operation, []);
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return new(cache.ProjectId.Path,
            CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexSenseRepository>()
                .GetObject(pristine.Seed.FirstSenseId).MorphoSyntaxAnalysisRA.Guid).Value,
            featureOps.Single(operation => operation.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value.Value);
    }

    private static DraftDocument ReadDraft(string path, string name)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(name).ProposalJson!);
    }

    // Minted identities differ between Drafts, so each is replaced by its first-appearance order.
    private static string Normalized(string path, string draft)
    {
        var document = ReadDraft(path, draft);
        var text = JsonSerializer.Serialize(new { document.Operations, ComposerProvenance = ReplayProvenance.Without(document.ComposerProvenance) });
        var tokens = document.Operations
            .SelectMany(operation => new[] { operation.OperationId, operation.EntityId, operation.Target })
            .OfType<string>().Distinct().Select((id, index) => (id, token: $"#{index}"));
        foreach (var (id, token) in tokens)
            text = text.Replace(id, token, StringComparison.Ordinal);
        return text;
    }
}
