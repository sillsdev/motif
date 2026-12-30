using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Entry merge: what moves onto the surviving entry, what is repointed, and what is refused.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class MergeLexicalEntriesTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _category;

    public MergeLexicalEntriesTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void TheMergedEntryGoesAndItsSenseFormAndReferencesMoveToTheSurvivor()
    {
        var merged = AddStem(_cache, "tindog", _category);
        var survivor = AddStem(_cache, "tindug", _category);
        var other = AddStem(_cache, "bukid", _category);
        var mergedSense = Get<ILexEntry>(_cache, merged.Entry).SensesOS.Single().Guid;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var reference = _cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            Get<ILexEntry>(_cache, other.Entry).EntryRefsOS.Add(reference);
            reference.ComponentLexemesRS.Add(Get<ILexEntry>(_cache, merged.Entry));
        });
        var entries = _cache.LangProject.LexDbOA.Entries.Count();

        var operations = MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(merged.Entry, survivor.Entry));
        var operation = Assert.Single(operations);
        Assert.Equal(LexEntryMergeOperationKinds.Merge, operation.Kind);
        var proposal = Proposal(operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var effect = Assert.Single(dryRun.ExpectedEffects, e => e.Field == SnapshotFields.LexDbEntries);
        Assert.Equal(merged.Entry.Value, Assert.Single(effect.Before).Value);
        Assert.Empty(effect.After);
        var preview = effect.Preview!.Value.GetRawText();
        Assert.Contains("tindog", preview, StringComparison.Ordinal);
        Assert.Contains("tindug", preview, StringComparison.Ordinal);
        Assert.Equal(entries, _cache.LangProject.LexDbOA.Entries.Count());

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "merge-entry-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.Equal(entries - 1, _cache.LangProject.LexDbOA.Entries.Count());
        Assert.False(Exists(_cache, merged.Entry));
        var stays = Get<ILexEntry>(_cache, survivor.Entry);
        Assert.Equal(2, stays.SensesOS.Count);
        Assert.Contains(stays.SensesOS, sense => sense.Guid == mergedSense);
        Assert.Equal("tindug", stays.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text);
        var alternate = Assert.Single(stays.AlternateFormsOS);
        Assert.Equal(merged.Form.ToGuid(), alternate.Guid);
        Assert.Equal("tindog", alternate.Form.VernacularDefaultWritingSystem.Text);
        Assert.Equal(survivor.Entry.ToGuid(),
            Assert.Single(Get<ILexEntry>(_cache, other.Entry).EntryRefsOS.Single().ComponentLexemesRS).Guid);
        Assert.True(Exists(_cache, other.Entry));
    }

    [Fact]
    public void TheMergeRecordsWhichSurvivorObjectAbsorbedEachRetiredSenseMsaAndForm()
    {
        var retired = AddInflectionalPrefix(_cache, "ra", _category);
        var survivor = AddInflectionalPrefix(_cache, "ra", _category);
        var wordforms = _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().Count();

        var proposal = Proposal(MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(retired.Entry, survivor.Entry)));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var effect = Assert.Single(dryRun.ExpectedEffects, e => e.Field == SnapshotFields.LexDbEntries);

        Assert.Equal(wordforms, _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().Count());
        var recorded = effect.Recorded!.Value;
        Assert.Equal(retired.Entry.Value, recorded.GetProperty("entry").GetString());
        Assert.Equal(survivor.Entry.Value, recorded.GetProperty("into").GetString());
        Assert.Equal(survivor.Msa.Value, recorded.GetProperty("msas").GetProperty(retired.Msa.Value).GetString());
        Assert.Equal(survivor.Form.Value, recorded.GetProperty("allomorphs").GetProperty(retired.Form.Value).GetString());
        Assert.Empty(recorded.GetProperty("senses").EnumerateObject());
    }

    [Fact]
    public void AnEntryMergedIntoItselfIsRefusedByName()
    {
        var stem = AddStem(_cache, "tal", _category);
        var refused = Assert.Throws<InvalidOperationException>(() =>
            MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(stem.Entry, stem.Entry)));
        Assert.Contains("itself", refused.Message, StringComparison.Ordinal);
        Assert.Contains("tal", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANonEntryOrMissingIdIsRefused()
    {
        var stem = AddStem(_cache, "tal", _category);
        var other = AddStem(_cache, "bukid", _category);
        Assert.Throws<InvalidOperationException>(() =>
            MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(stem.Msa, other.Entry)));
        Assert.Throws<InvalidOperationException>(() =>
            MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(stem.Entry, other.Form)));
        Assert.Throws<InvalidOperationException>(() =>
            MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(stem.Entry, CanonicalId.Mint())));
    }

    [Fact]
    public void AStemCanMergeIntoAPrefixAndKeepBothForms()
    {
        var stem = AddStem(_cache, "tal", _category);
        var prefix = AddInflectionalPrefix(_cache, "tala", _category);

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(stem.Entry, prefix.Entry)));

        Assert.False(Exists(_cache, stem.Entry));
        var survivor = Get<ILexEntry>(_cache, prefix.Entry);
        Assert.Equal(prefix.Form.ToGuid(), survivor.LexemeFormOA.Guid);
        Assert.Equal(stem.Form.ToGuid(), Assert.Single(survivor.AlternateFormsOS).Guid);
        Assert.Equal("tal", survivor.AlternateFormsOS[0].Form.VernacularDefaultWritingSystem.Text);
        Assert.Equal("tala", survivor.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text);
    }

    [Fact]
    public void StemsWithDifferentMorphTypesCanMergeAndKeepBothForms()
    {
        var free = AddStem(_cache, "bukid", _category);
        var bound = AddStem(_cache, "bulan", _category);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(_cache, bound.Entry).LexemeFormOA.MorphTypeRA = _cache.ServiceLocator
                .GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphBoundStem));

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(free.Entry, bound.Entry)));

        Assert.False(Exists(_cache, free.Entry));
        var survivor = Get<ILexEntry>(_cache, bound.Entry);
        Assert.Equal(bound.Form.ToGuid(), survivor.LexemeFormOA.Guid);
        Assert.Equal(MoMorphTypeTags.kguidMorphBoundStem, survivor.LexemeFormOA.MorphTypeRA.Guid);
        Assert.Equal(free.Form.ToGuid(), Assert.Single(survivor.AlternateFormsOS).Guid);
        Assert.Equal(MoMorphTypeTags.kguidMorphStem, survivor.AlternateFormsOS[0].MorphTypeRA.Guid);
    }

    [Fact]
    public void EditingEntryTextAfterTheDryRunRefusesTheMerge()
    {
        var merged = AddStem(_cache, "bukid", _category);
        var survivor = AddStem(_cache, "bulan", _category);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            Get<ILexEntry>(_cache, merged.Entry).Comment.set_String(_cache.DefaultAnalWs, "Source note");
            Get<ILexEntry>(_cache, survivor.Entry).Comment.set_String(_cache.DefaultAnalWs, "Reviewed survivor note");
        });
        var proposal = Proposal(MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, survivor.Entry)));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(_cache, survivor.Entry).Comment.set_String(_cache.DefaultAnalWs, "New survivor note"));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "merge-entry-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(Exists(_cache, merged.Entry));
        Assert.Equal("New survivor note", Get<ILexEntry>(_cache, survivor.Entry).Comment.AnalysisDefaultWritingSystem.Text);
    }

    [Fact]
    public void DifferentEntryNotesAreJoinedWithoutLosingEitherText()
    {
        var merged = AddStem(_cache, "bukid", _category);
        var survivor = AddStem(_cache, "bulan", _category);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            Get<ILexEntry>(_cache, merged.Entry).Comment.set_String(_cache.DefaultAnalWs, "Source note");
            Get<ILexEntry>(_cache, survivor.Entry).Comment.set_String(_cache.DefaultAnalWs, "Survivor note");
        });

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, survivor.Entry)));

        var text = Get<ILexEntry>(_cache, survivor.Entry).Comment.AnalysisDefaultWritingSystem.Text;
        Assert.Contains("Source note", text, StringComparison.Ordinal);
        Assert.Contains("Survivor note", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AMergeStaysRefusedIfTheProjectChangesAfterCompose()
    {
        var merged = AddStem(_cache, "tindog", _category);
        var survivor = AddStem(_cache, "tindug", _category);
        var operations = MergeLexicalEntriesComposer.Build(_cache, new MergeLexicalEntriesIntent(merged.Entry, survivor.Entry));
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => Get<ILexEntry>(_cache, survivor.Entry).Delete());
        Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(_cache, Proposal(operations)));
    }
}
