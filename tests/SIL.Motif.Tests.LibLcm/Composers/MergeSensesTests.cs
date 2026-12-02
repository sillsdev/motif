using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Sense merge: true duplicates merge through LibLCM, anything else is refused by field, and an entry merge can bring its duplicates along.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MergeSensesTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _category;

    public MergeSensesTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    // Two entries with one duplicate sense each, merged into one entry that holds both senses.
    private (CanonicalId Entry, CanonicalId Kept, CanonicalId Gone) EntryWithTwoDuplicateSenses(string form)
    {
        var survivor = AddStem(_cache, form, _category);
        var retired = AddStem(_cache, form, _category);
        var gone = Get<ILexEntry>(_cache, retired.Entry).SensesOS.Single().Guid;
        var kept = Get<ILexEntry>(_cache, survivor.Entry).SensesOS.Single().Guid;
        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(retired.Entry, survivor.Entry)));
        Assert.Equal(2, Get<ILexEntry>(_cache, survivor.Entry).SensesOS.Count);
        return (survivor.Entry, CanonicalId.FromGuid(kept), CanonicalId.FromGuid(gone));
    }

    [Fact]
    public void DuplicateSensesOfOneEntryMergeIntoOneAndTheMergeRecordsThePair()
    {
        var (entry, kept, gone) = EntryWithTwoDuplicateSenses("ra");
        var proposal = Proposal(MergeSensesComposer.Build(_cache, new(gone, kept)));

        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var effect = Assert.Single(dryRun.ExpectedEffects, e => e.Field == SnapshotFields.LexEntrySenses);
        Assert.Equal(kept.Value, effect.Recorded!.Value.GetProperty("senses").GetProperty(gone.Value).GetString());
        Assert.Contains("\"duplicate\":true", effect.Preview!.Value.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(2, Get<ILexEntry>(_cache, entry).SensesOS.Count);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "merge-senses-tests");

        var survivor = Assert.Single(Get<ILexEntry>(_cache, entry).SensesOS);
        Assert.Equal(kept.ToGuid(), survivor.Guid);
        Assert.False(Exists(_cache, gone));
    }

    [Fact]
    public void SensesWithDifferentAnalysesAreRefusedNamingTheField()
    {
        var stem = AddStem(_cache, "ra", _category);
        var prefix = AddInflectionalPrefix(_cache, "ra", _category);
        var gone = Get<ILexEntry>(_cache, prefix.Entry).SensesOS.Single().Guid;
        var kept = Get<ILexEntry>(_cache, stem.Entry).SensesOS.Single().Guid;
        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(prefix.Entry, stem.Entry)));

        var refused = Assert.Throws<InvalidOperationException>(() => MergeSensesComposer.Build(_cache,
            new(CanonicalId.FromGuid(gone), CanonicalId.FromGuid(kept))));

        Assert.Contains("MorphoSyntaxAnalysis", refused.Message, StringComparison.Ordinal);
        Assert.Contains("not duplicate senses", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADifferingGlossAndDefinitionAreEachNamedAndForceListsThemAllInTheDryRun()
    {
        var (entry, kept, gone) = EntryWithTwoDuplicateSenses("ba");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var sense = Get<ILexSense>(_cache, gone);
            sense.Gloss.set_String(_cache.DefaultAnalWs, "other gloss");
            sense.Definition.set_String(_cache.DefaultAnalWs, "other definition");
        });

        var refused = Assert.Throws<InvalidOperationException>(() => MergeSensesComposer.Build(_cache, new(gone, kept)));
        Assert.Contains("Gloss", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Definition", refused.Message, StringComparison.Ordinal);

        var proposal = Proposal(MergeSensesComposer.Build(_cache, new(gone, kept, Force: true)));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, e => e.Field == SnapshotFields.LexEntrySenses).Preview!.Value.GetRawText();
        Assert.Contains("\"forced\":true", preview, StringComparison.Ordinal);
        Assert.Contains("Gloss", preview, StringComparison.Ordinal);
        Assert.Contains("Definition", preview, StringComparison.Ordinal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "merge-senses-tests");
        Assert.Single(Get<ILexEntry>(_cache, entry).SensesOS);
    }

    [Fact]
    public void ASenseOfAnotherEntryOrItselfIsRefused()
    {
        var one = AddStem(_cache, "ra", _category);
        var two = AddStem(_cache, "ra", _category);
        var first = CanonicalId.FromGuid(Get<ILexEntry>(_cache, one.Entry).SensesOS.Single().Guid);
        var second = CanonicalId.FromGuid(Get<ILexEntry>(_cache, two.Entry).SensesOS.Single().Guid);
        Assert.Contains("different owner", Assert.Throws<InvalidOperationException>(() =>
            MergeSensesComposer.Build(_cache, new(first, second))).Message, StringComparison.Ordinal);
        Assert.Contains("itself", Assert.Throws<InvalidOperationException>(() =>
            MergeSensesComposer.Build(_cache, new(first, first))).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => MergeSensesComposer.Build(_cache, new(one.Entry, second)));
    }

    [Fact]
    public void MergingEntriesWithMergeDuplicateSensesLeavesOneSenseAndRecordsThePair()
    {
        var survivor = AddStem(_cache, "ra", _category);
        var retired = AddStem(_cache, "ra", _category);
        var gone = Get<ILexEntry>(_cache, retired.Entry).SensesOS.Single().Guid;
        var kept = Get<ILexEntry>(_cache, survivor.Entry).SensesOS.Single().Guid;
        var operations = MergeLexicalEntriesComposer.Build(_cache, new(retired.Entry, survivor.Entry, MergeDuplicateSenses: true));
        Assert.Equal([LexEntryMergeOperationKinds.Merge, LexSenseMergeOperationKinds.Merge], operations.Select(op => op.Kind));
        var proposal = Proposal(operations);

        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var recorded = dryRun.ExpectedEffects.Where(e => e.Recorded is not null).Select(e => e.Recorded!.Value).ToArray();
        Assert.Equal(CanonicalId.FromGuid(kept).Value,
            recorded.Single(item => item.GetProperty("senses").EnumerateObject().Any()).GetProperty("senses")
                .GetProperty(CanonicalId.FromGuid(gone).Value).GetString());
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "merge-senses-tests");

        Assert.False(Exists(_cache, retired.Entry));
        Assert.Equal(kept, Assert.Single(Get<ILexEntry>(_cache, survivor.Entry).SensesOS).Guid);
    }

    [Fact]
    public void ASenseThatIsNotADuplicateIsLeftAloneByMergeDuplicateSenses()
    {
        var survivor = AddStem(_cache, "ra", _category);
        var retired = AddStem(_cache, "ra", _category);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(_cache, retired.Entry).SensesOS.Single().Gloss.set_String(_cache.DefaultAnalWs, "distinct"));
        var operations = MergeLexicalEntriesComposer.Build(_cache, new(retired.Entry, survivor.Entry, MergeDuplicateSenses: true));
        Assert.Single(operations);
        ApplyOps(_cache, operations);
        Assert.Equal(2, Get<ILexEntry>(_cache, survivor.Entry).SensesOS.Count);
    }

    [Fact]
    public void MergingEntriesWithoutTheFlagKeepsBothSenses()
    {
        var survivor = AddStem(_cache, "ra", _category);
        var retired = AddStem(_cache, "ra", _category);
        var operations = MergeLexicalEntriesComposer.Build(_cache, new(retired.Entry, survivor.Entry));
        Assert.Single(operations);
        ApplyOps(_cache, operations);
        Assert.Equal(2, Get<ILexEntry>(_cache, survivor.Entry).SensesOS.Count);
    }

    [Fact]
    public void ASenseIntoItsOwnMergedAwaySurvivorInOneProposalIsRefusedAsOneChain()
    {
        var (_, kept, gone) = EntryWithTwoDuplicateSenses("ga");
        var first = MergeSensesComposer.Build(_cache, new(gone, kept));
        var second = MergeSensesComposer.Build(_cache, new(kept, gone));
        var refusal = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(_cache, Proposal([.. first, .. second])));
        Assert.Contains("same target, field, and member slot", refusal.Message, StringComparison.Ordinal);
    }
}
