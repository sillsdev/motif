using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Reordering an entry's top-level senses and placing new senses directly before or after an existing one.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ReorderSensesComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _verb;

    public ReorderSensesComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _verb = AddCategory(_cache, "Verb");
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private (CanonicalId Entry, CanonicalId Sense1, CanonicalId Sense2) SeedTwoSenseEntry()
    {
        var created = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "fara", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "to attempt", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _verb))));
        var entryId = Created(created, LexDbEntriesOperationKinds.Create);
        var sense1Id = Created(created, LexEntrySensesOperationKinds.Create);
        var second = ApplyOps(_cache, AddSenseComposer.Build(_cache, new(entryId, "to set out", Anal(_cache))));
        var sense2Id = Created(second, LexEntrySensesOperationKinds.Create);
        return (entryId, sense1Id, sense2Id);
    }

    [Fact]
    public void ReorderingPreservesSenseIdsExamplesSubsensesAndApprovedAnalysisLink()
    {
        var (entryId, sense1Id, sense2Id) = SeedTwoSenseEntry();
        CanonicalId exampleId = default;
        CanonicalId subsenseId = default;
        CanonicalId bundleId = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var sense2 = Get<ILexSense>(_cache, sense2Id);
            var example = _cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create();
            sense2.ExamplesOS.Add(example);
            example.Example.set_String(_cache.DefaultVernWs, "fara burt");
            exampleId = Id(example);

            var subsense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            sense2.SensesOS.Add(subsense);
            subsense.Gloss.set_String(_cache.DefaultAnalWs, "to depart");
            subsenseId = Id(subsense);

            var wordform = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wordform.Form.set_String(_cache.DefaultVernWs, "fara");
            var analysis = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = _cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.SenseRA = sense2;
            bundle.MsaRA = sense2.MorphoSyntaxAnalysisRA;
            bundle.MorphRA = Get<ILexEntry>(_cache, entryId).LexemeFormOA;
            bundleId = Id(bundle);
        });

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            entry = entryId.Value,
            senses = new[] { sense2Id.Value, sense1Id.Value },
            expectedSenses = new[] { sense1Id.Value, sense2Id.Value },
        }));
        var intent = ReorderSensesIntentParser.Parse(json.RootElement);
        var operations = ReorderSensesComposer.Build(_cache, intent);
        Assert.Single(operations);
        Assert.Equal(LexEntrySensesMoveOperationKinds.MoveSenses, operations[0].Kind);

        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.Single(dryRun.ExpectedEffects);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person);

        var entry = Get<ILexEntry>(_cache, entryId);
        Assert.Equal([sense2Id.ToGuid(), sense1Id.ToGuid()], entry.SensesOS.Select(s => s.Guid));
        Assert.Equal("to set out", entry.SensesOS[0].Gloss.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal("to attempt", entry.SensesOS[1].Gloss.get_String(_cache.DefaultAnalWs).Text);
        Assert.Equal(exampleId.ToGuid(), Assert.Single(entry.SensesOS[0].ExamplesOS).Guid);
        Assert.Equal(subsenseId.ToGuid(), Assert.Single(entry.SensesOS[0].SensesOS).Guid);
        Assert.Equal(sense2Id.ToGuid(), Get<IWfiMorphBundle>(_cache, bundleId).SenseRA.Guid);

        // Calling again with the already-current order is a no-op.
        Assert.Empty(ReorderSensesComposer.Build(_cache, new(entryId, [sense2Id, sense1Id])));
    }

    [Fact]
    public void ReorderingRefusesMissingExtraDuplicateWrongEntryAndStaleOrder()
    {
        var (entryId, sense1Id, sense2Id) = SeedTwoSenseEntry();
        var other = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "ganga", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "to walk", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _verb))));
        var otherSenseId = Created(other, LexEntrySensesOperationKinds.Create);

        // Missing sense.
        Assert.Throws<InvalidOperationException>(() =>
            ReorderSensesComposer.Build(_cache, new(entryId, [sense1Id])));

        // Extra sense from another entry.
        Assert.Throws<InvalidOperationException>(() =>
            ReorderSensesComposer.Build(_cache, new(entryId, [sense1Id, sense2Id, otherSenseId])));

        // Duplicate sense.
        Assert.Throws<InvalidOperationException>(() =>
            ReorderSensesComposer.Build(_cache, new(entryId, [sense1Id, sense1Id])));

        // Wrong entry's sense substituted.
        Assert.Throws<InvalidOperationException>(() =>
            ReorderSensesComposer.Build(_cache, new(entryId, [sense1Id, otherSenseId])));

        // Stale expectedSenses guard.
        Assert.Throws<InvalidOperationException>(() =>
            ReorderSensesComposer.Build(_cache, new(entryId, [sense2Id, sense1Id], [sense2Id, sense1Id])));
    }

    [Fact]
    public void AddSenseAcceptsBeforeAndAfterPlacementAndRefusesInvalidAnchors()
    {
        var (entryId, sense1Id, sense2Id) = SeedTwoSenseEntry();
        var ws = Anal(_cache);

        var firstOp = ApplyOps(_cache, AddSenseComposer.Build(_cache,
            new(entryId, "to go", ws, Before: sense1Id)));
        var firstId = Created(firstOp, LexEntrySensesOperationKinds.Create);

        var middleOp = ApplyOps(_cache, AddSenseComposer.Build(_cache,
            new(entryId, "to travel", ws, After: sense1Id)));
        var middleId = Created(middleOp, LexEntrySensesOperationKinds.Create);

        var entry = Get<ILexEntry>(_cache, entryId);
        Assert.Equal([firstId.ToGuid(), sense1Id.ToGuid(), middleId.ToGuid(), sense2Id.ToGuid()],
            entry.SensesOS.Select(s => s.Guid));

        Assert.Throws<ContractParseException>(() => AddSenseIntentParser.Parse(JsonDocument.Parse(
            JsonSerializer.Serialize(new
            {
                entry = entryId.Value,
                gloss = "both",
                analysisWs = ws,
                before = sense1Id.Value,
                after = sense2Id.Value,
            })).RootElement));

        var other = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(
            "hlaupa", Vern(_cache), MorphType(MoMorphTypeTags.kguidMorphStem), "to run", ws,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, _verb))));
        var otherSenseId = Created(other, LexEntrySensesOperationKinds.Create);
        Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(entryId, "bad", ws, Before: otherSenseId)));

        // After on the last sense appends cleanly.
        var tailOp = ApplyOps(_cache, AddSenseComposer.Build(_cache,
            new(entryId, "to journey", ws, After: sense2Id)));
        var tailId = Created(tailOp, LexEntrySensesOperationKinds.Create);
        Assert.Equal(tailId.ToGuid(), entry.SensesOS[^1].Guid);

        // Referencing a subsense as before/after is refused.
        CanonicalId subsenseId = default;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var subsense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            Get<ILexSense>(_cache, sense1Id).SensesOS.Add(subsense);
            subsense.Gloss.set_String(_cache.DefaultAnalWs, "sub");
            subsenseId = Id(subsense);
        });
        Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(entryId, "bad-before", ws, Before: subsenseId)));
        Assert.Throws<InvalidOperationException>(() =>
            AddSenseComposer.Build(_cache, new(entryId, "bad-after", ws, After: subsenseId)));
    }

    [Fact]
    public void ReorderingThreeSensesChainsDependenciesAndAppliesMultiMoveSequence()
    {
        var (entryId, sense1Id, sense2Id) = SeedTwoSenseEntry();
        var third = ApplyOps(_cache, AddSenseComposer.Build(_cache, new(entryId, "to depart", Anal(_cache))));
        var sense3Id = Created(third, LexEntrySensesOperationKinds.Create);

        var operations = ReorderSensesComposer.Build(_cache, new(entryId, [sense3Id, sense2Id, sense1Id]));
        Assert.True(operations.Count >= 2);
        Assert.Empty(operations[0].DependsOn);
        for (var i = 1; i < operations.Count; i++)
            Assert.Contains(operations[i].DependsOn!, dep => dep.OperationId == operations[i - 1].OperationId);

        ApplyOps(_cache, operations);
        Assert.Equal([sense3Id.ToGuid(), sense2Id.ToGuid(), sense1Id.ToGuid()],
            Get<ILexEntry>(_cache, entryId).SensesOS.Select(s => s.Guid));
    }
}
