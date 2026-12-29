using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Commands;

/// <summary>Apply removes nothing its Dry Run did not list or the Proposal did not delete by name (ADR 0051).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class UnlistedRemovalTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void TheGrammaticalInfoASenseLeavesUnusedIsListedAndOtherwiseRefused()
    {
        var sense = Sense(Entry("pa"));
        IMoStemMsa msa = null!;
        NonUndo(() =>
        {
            msa = _cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            sense.Entry.MorphoSyntaxAnalysesOC.Add(msa);
            sense.MorphoSyntaxAnalysisRA = msa;
        });
        var id = msa.Guid;
        var proposal = Draft(Op(LexSenseMorphoSyntaxAnalysisOperationKinds.ClearMorphoSyntaxAnalysis, sense, new { }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        var listed = Assert.Single(dryRun.ExpectedEffects, effect => effect.Field == RemovedObjectViews.Field);
        Assert.Equal("MoStemMsa", listed.Before[CanonicalId.FromGuid(id).Value]);

        var refused = Assert.Throws<PreconditionRefusal>(() => Apply(proposal, dryRun, effects: null));
        Assert.Equal(PreconditionKind.UnlistedRemoval, refused.Kind);
        Assert.Contains(CanonicalId.FromGuid(id).Value, refused.Message);
        Assert.Contains("FieldWorks' library removes an entry's grammatical info", refused.Message);
        Assert.Contains($"grammatical info of entry 'pa' ({CanonicalId.FromGuid(id).Value})", refused.Message);
        Assert.Contains("Run a new Dry Run", refused.Message);
        Assert.True(msa.IsValidObject);
        Assert.Same(msa, sense.MorphoSyntaxAnalysisRA);

        Apply(proposal, dryRun, dryRun.ExpectedEffects);
        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
    }

    [Fact]
    public void ADeleteOperationNeedsNoListForWhatItNames()
    {
        var entry = Entry("pa");
        Sense(entry);
        var id = entry.Guid;
        var proposal = Draft(Op(LexEntryRemoveOperationKinds.Remove, entry,
            new { lexicon = CanonicalId.FromGuid(_cache.LangProject.LexDbOA.Guid).Value }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        Assert.DoesNotContain(dryRun.ExpectedEffects, effect => effect.Field == RemovedObjectViews.Field);
        Apply(proposal, dryRun, effects: null);

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
    }

    [Fact]
    public void DeletingAComplexFormsOnlyComponentLeavesItsLinkEmptyAndRemovesNothingElse()
    {
        var component = Entry("pa");
        var complex = Entry("papa");
        ILexEntryRef link = null!;
        NonUndo(() =>
        {
            link = _cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            complex.EntryRefsOS.Add(link);
            link.RefType = LexEntryRefTags.krtComplexForm;
            link.ComponentLexemesRS.Add(component);
        });
        var id = link.Guid;
        var named = component.Guid;

        // Motif's delete operations refuse a component that is still linked, so LibLCM deletes it here directly.
        NonUndo(() =>
        {
            component.Delete();
            Assert.Empty(RemovedObjects.Unlisted(_cache, RemovedObjects.Read(_cache), new HashSet<Guid> { named },
                new HashSet<Guid>()));
        });

        Assert.True(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
        Assert.Empty(link.ComponentLexemesRS);
    }

    [Fact]
    public void AMergeOfTwoEntriesAppliesWithWhatItsDryRunListed()
    {
        var merged = Entry("dog");
        var survivor = Entry("cat");
        foreach (var entry in new[] { merged, survivor })
        {
            var sense = Sense(entry);
            NonUndo(() =>
            {
                var msa = _cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                sense.MorphoSyntaxAnalysisRA = msa;
            });
        }
        var id = merged.Guid;
        var proposal = Draft(Op(LexEntryMergeOperationKinds.Merge, merged, new
        {
            lexicon = CanonicalId.FromGuid(_cache.LangProject.LexDbOA.Guid).Value,
            into = CanonicalId.FromGuid(survivor.Guid).Value,
            duplicateSensesLeft = Array.Empty<string>(),
        }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        Apply(proposal, dryRun, dryRun.ExpectedEffects);

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
    }

    [Fact]
    public void ARemovalBeyondTheListIsRefusedAndAKeptListedObjectIsNoted()
    {
        var entry = Entry("pa");
        var other = Entry("ku");
        var proposal = Draft(Op(LexEntryRemoveOperationKinds.Remove, entry,
            new { lexicon = CanonicalId.FromGuid(_cache.LangProject.LexDbOA.Guid).Value }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var listsMore = dryRun.ExpectedEffects.Append(new ExpectedEffect(proposal.ProposalId, RemovedObjectViews.Field,
            new Dictionary<string, string> { [CanonicalId.FromGuid(other.Guid).Value] = "LexEntry" },
            new Dictionary<string, string>())).ToArray();
        var anchor = dryRun.Anchor with { EffectDigest = ExpectedEffectSetDigest.Compute(listsMore) };

        ProposalApplier.BeforeRemovalCheckForTest.Value = cache => Sense(cache, other).Delete();
        try
        {
            Sense(other);
            var refused = Assert.Throws<PreconditionRefusal>(() => Apply(proposal, dryRun, dryRun.ExpectedEffects));
            Assert.Contains("sense (unnamed) of entry 'ku'", refused.Message);
        }
        finally { ProposalApplier.BeforeRemovalCheckForTest.Value = null; }

        var receipt = ProposalApplier.Apply(_cache, proposal, anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: listsMore);

        Assert.Contains("1 object(s) the Dry Run listed as removed were kept.", receipt.ResultNote);
        Assert.True(other.IsValidObject);
    }

    [Fact]
    public void AListedObjectRecreatedUnderItsOwnIdIsNotNotedAsKept()
    {
        var entry = Entry("pa");
        var sense = Sense(Entry("ku"));
        var example = Example(sense, Guid.NewGuid());
        var id = example.Guid;
        var proposal = Draft(Op(LexEntryRemoveOperationKinds.Remove, entry,
            new { lexicon = CanonicalId.FromGuid(_cache.LangProject.LexDbOA.Guid).Value }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var listsMore = dryRun.ExpectedEffects.Append(new ExpectedEffect(proposal.ProposalId, RemovedObjectViews.Field,
            new Dictionary<string, string> { [CanonicalId.FromGuid(id).Value] = "LexExampleSentence" },
            new Dictionary<string, string>())).ToArray();
        var anchor = dryRun.Anchor with { EffectDigest = ExpectedEffectSetDigest.Compute(listsMore) };

        ProposalApplier.BeforeRemovalCheckForTest.Value = cache =>
        {
            example.Delete();
            sense.ExamplesOS.Add(cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create(id));
        };
        try
        {
            var receipt = ProposalApplier.Apply(_cache, proposal, anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: listsMore);

            Assert.DoesNotContain("were kept", receipt.ResultNote);
        }
        finally { ProposalApplier.BeforeRemovalCheckForTest.Value = null; }
    }

    [Fact]
    public void ARemovalByAnAnswerIsRefusedAsTheAnswers()
    {
        var entry = Entry("pa");
        var marked = new OperationEnvelope(CanonicalId.Mint(), LexEntryRemoveOperationKinds.Remove,
            target: CanonicalId.FromGuid(entry.Guid),
            after: JsonSerializer.SerializeToElement(new { lexicon = CanonicalId.FromGuid(_cache.LangProject.LexDbOA.Guid).Value }),
            extensions: JsonSerializer.SerializeToElement(new { answer = new { change = "x", by = "person" } }));
        var proposal = Draft(marked);
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        var refused = Assert.Throws<PreconditionRefusal>(() => Apply(proposal, dryRun, dryRun.ExpectedEffects));

        Assert.Contains("Answers, which a Dry Run does not run", refused.Message);
        Assert.True(entry.IsValidObject);
    }

    [Fact]
    public void AnObjectRecreatedUnderItsOwnIdStillCountsAsRemoved()
    {
        var sense = Sense(Entry("pa"));
        var example = Example(sense, Guid.NewGuid());
        var id = example.Guid;

        NonUndo(() =>
        {
            example.Delete();
            sense.ExamplesOS.Add(_cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create(id));
            var removed = RemovedObjects.Read(_cache);
            Assert.Contains(removed, item => item.Id == id);
        });
    }

    [Fact]
    public void AListedObjectThatSurvivesDoesNotCoverWhatIsRemovedBeneathIt()
    {
        var sense = Sense(Entry("pa"));
        var example = Example(sense, Guid.NewGuid());
        var id = example.Guid;

        NonUndo(() =>
        {
            example.Delete();
            var removed = RemovedObjects.Read(_cache);
            var listed = new HashSet<Guid> { sense.Guid };
            var unlisted = RemovedObjects.Unlisted(_cache, removed, new HashSet<Guid>(), listed);
            Assert.Equal(id, Assert.Single(unlisted).Id);
            Assert.Empty(RemovedObjects.Unlisted(_cache, removed, listed, new HashSet<Guid>()));
        });
    }

    [Fact]
    public void ALibraryWithoutTheChangeRecordsIsRefused()
    {
        var refused = Assert.Throws<PreconditionRefusal>(() => RemovedObjects.RequireChangeClasses([typeof(string)]));

        Assert.Equal(PreconditionKind.RemovalsUnreadable, refused.Kind);
    }

    private void Apply(Proposal proposal, DryRunModel dryRun, IReadOnlyList<ExpectedEffect>? effects) =>
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person, dryRunEffects: effects);

    private static Proposal Draft(params OperationEnvelope[] operations) => new(
        new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, operations);

    private static OperationEnvelope Op(string kind, ICmObject target, object after) => new(CanonicalId.Mint(), kind,
        target: CanonicalId.FromGuid(target.Guid), after: JsonSerializer.SerializeToElement(after));

    private ILexEntry Entry(string form)
    {
        ILexEntry entry = null!;
        NonUndo(() =>
        {
            entry = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var stem = _cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = stem;
            stem.Form.set_String(_cache.DefaultVernWs, form);
            stem.MorphTypeRA = _cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
        });
        return entry;
    }

    private ILexSense Sense(ILexEntry entry)
    {
        ILexSense sense = null!;
        NonUndo(() =>
        {
            sense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
        });
        return sense;
    }

    private ILexExampleSentence Example(ILexSense sense, Guid id)
    {
        ILexExampleSentence example = null!;
        NonUndo(() =>
        {
            example = _cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create(id);
            sense.ExamplesOS.Add(example);
        });
        return example;
    }

    private static ILexSense Sense(LcmCache cache, ILexEntry entry) =>
        cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entry.Guid).SensesOS[0];

    private void NonUndo(Action action) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, action);
}
