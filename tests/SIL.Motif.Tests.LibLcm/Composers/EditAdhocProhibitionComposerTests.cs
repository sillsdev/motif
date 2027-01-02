using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class EditAdhocProhibitionComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly SeededProject _seed;

    public EditAdhocProhibitionComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _seed = pristine.Seed;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void TrialCandidatePersistsBothDisabledFlipsExactlyAsApply()
    {
        var allomorph = CreateAllomorphRule(disabled: true);
        var morpheme = CreateMorphemeRule(disabled: true);
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, [
                .. EditAdhocProhibitionComposer.Build(_cache, new(Id(allomorph), true, false)),
                .. EditAdhocProhibitionComposer.Build(_cache, new(Id(morpheme), true, false))]);
        var loader = new FwDataProjectLoader();
        loader.Save(_cache);
        var root = MachineScope.Scratch("motif-trial-flags", Guid.NewGuid().ToString("N"));
        try
        {
            string candidatePath;
            BoundDryRunAnchor anchor;
            using (var scratch = DryRunScratch.Adopt(
                new ScratchCacheFactory().CreateFromFileCopy(_cache.ProjectId.Path, root), "Trial flag regression"))
            {
                anchor = ProposalDryRunner.Run(scratch, proposal).Anchor;
                Assert.False(scratch.PeekCache().ServiceLocator.GetInstance<IMoAlloAdhocProhibRepository>()
                    .GetObject(allomorph.Guid).Disabled);
                Assert.False(scratch.PeekCache().ServiceLocator.GetInstance<IMoMorphAdhocProhibRepository>()
                    .GetObject(morpheme.Guid).Disabled);
                loader.Save(scratch.PeekCache());
                candidatePath = scratch.PeekCache().ProjectId.Path;
            }
            ProposalApplier.Apply(_cache, proposal, anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            loader.Save(_cache);
            using var candidate = loader.LoadScratchCopy(candidatePath);
            Assert.Equal(allomorph.Disabled, candidate.ServiceLocator.GetInstance<IMoAlloAdhocProhibRepository>()
                .GetObject(allomorph.Guid).Disabled);
            Assert.Equal(morpheme.Disabled, candidate.ServiceLocator.GetInstance<IMoMorphAdhocProhibRepository>()
                .GetObject(morpheme.Guid).Disabled);
        }
        finally
        {
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParityRejectsALostDisabledWriteForEitherProhibitionKind(bool loseMorphemeWrite)
    {
        var allomorph = CreateAllomorphRule(disabled: true);
        var morpheme = CreateMorphemeRule(disabled: true);
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" },
            CanonicalId.Mint(), null, [
                .. EditAdhocProhibitionComposer.Build(_cache, new(Id(allomorph), true, false)),
                .. EditAdhocProhibitionComposer.Build(_cache, new(Id(morpheme), true, false))]);
        new FwDataProjectLoader().SavePrivate(_cache);
        var root = MachineScope.Scratch("motif-parity-rejection", Guid.NewGuid().ToString("N"));
        try
        {
            using var scratch = DryRunScratch.Adopt(
                new ScratchCacheFactory().CreateFromFileCopy(_cache.ProjectId.Path, root), "lost candidate write");
            var dryRun = ProposalDryRunner.Run(scratch, proposal);
            var target = loseMorphemeWrite ? morpheme.Guid : allomorph.Guid;
            var cache = scratch.PeekCache();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IMoAdhocProhibRepository>().GetObject(target).Disabled = true);

            var failure = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                TrialCandidateParity.Verify(_cache, cache, proposal, dryRun, root));

            Assert.Contains(target.ToString(), failure.Message, StringComparison.Ordinal);
        }
        finally { System.IO.Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void BuildAuthorsOneExplicitDisabledFieldWriteForEachFlatProhibitionKind()
    {
        var allomorphRule = CreateAllomorphRule(disabled: false);
        var morphemeRule = CreateMorphemeRule(disabled: true);

        var allomorphWrite = Assert.Single(EditAdhocProhibitionComposer.Build(_cache,
            new EditAdhocProhibitionIntent(Id(allomorphRule), false, true)));
        var morphemeWrite = Assert.Single(EditAdhocProhibitionComposer.Build(_cache,
            new EditAdhocProhibitionIntent(Id(morphemeRule), true, false)));

        AssertDisabledWrite(allomorphWrite, allomorphRule.Guid, true);
        AssertDisabledWrite(morphemeWrite, morphemeRule.Guid, false);
        Assert.False(allomorphRule.Disabled);
        Assert.True(morphemeRule.Disabled);
    }

    [Fact]
    public void BuildRejectsAGroupAndAnUnrelatedObjectAsTargets()
    {
        var group = _cache.ServiceLocator.GetInstance<IMoAdhocProhibGrFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(group));
        var groupError = Assert.Throws<InvalidOperationException>(() => EditAdhocProhibitionComposer.Build(_cache,
            new EditAdhocProhibitionIntent(Id(group), false, true)));
        Assert.Contains("Only flat allomorph and morpheme prohibitions can be edited.",
            groupError.Message, StringComparison.Ordinal);

        var entryError = Assert.Throws<InvalidOperationException>(() => EditAdhocProhibitionComposer.Build(_cache,
            new EditAdhocProhibitionIntent(CanonicalId.FromGuid(_seed.FirstEntryId), false, true)));
        Assert.Contains("not an ad hoc prohibition", entryError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRefusesAStalePreconditionWithoutChangingTheProject()
    {
        var rule = CreateAllomorphRule(disabled: false);

        var error = Assert.Throws<InvalidOperationException>(() => EditAdhocProhibitionComposer.Build(_cache,
            new EditAdhocProhibitionIntent(Id(rule), ExpectedDisabled: true, Disabled: true)));

        Assert.Contains("the intent expected Disabled=True", error.Message, StringComparison.Ordinal);
        Assert.False(rule.Disabled);
    }

    [Fact]
    public void DryRunKeepsTheSavedProjectUnchangedAndApplyReadsBackTheAuthoredValue()
    {
        var rule = CreateAllomorphRule(disabled: false);
        var proposal = Proposal(new EditAdhocProhibitionIntent(Id(rule), false, true));

        var dryRun = ScratchDryRun.Of(_cache, proposal);

        Assert.False(rule.Disabled);
        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoAdhocProhibDisabled, effect.Field);
        Assert.Equal("false", effect.Before[BooleanFieldAlternatives.Key]);

        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.False(receipt.AlreadyApplied);
        Assert.True(rule.Disabled);
        Assert.Equal("true", Assert.Single(receipt.ActualEffects).After[BooleanFieldAlternatives.Key]);
    }

    [Fact]
    public void ApplyFailureAfterTheDisabledWriteRollsBackTheWholeProposal()
    {
        var rule = CreateAllomorphRule(disabled: false);
        var proposal = Proposal(new EditAdhocProhibitionIntent(Id(rule), false, true));
        var anchor = new BoundDryRunAnchor(IntentDigest.Compute(proposal),
            FootprintProbe.ComputeCurrentFootprintDigest(_cache, proposal),
            "sha256:" + new string('0', 64), "test", "test", SnapshotFields.ProjectionVersion, "20260101T000000Z");

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(_cache, proposal, anchor,
            "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person, (_, _) => throw new InvalidOperationException("stop after the field write")));

        Assert.False(rule.Disabled);
        Assert.Empty(ProjectAppliedLog.ReadAll(_cache));
    }

    [Fact]
    public void EditingAdjacencyUpdatesStoredValueAndChecksExpectedAdjacency()
    {
        var rule = CreateAllomorphRule(disabled: false);
        var mismatch = Assert.Throws<InvalidOperationException>(() => EditAdhocProhibitionComposer.Build(_cache,
            new EditAdhocProhibitionIntent(Id(rule), ExpectedAdjacency: "adjacent-to-left", Adjacency: "adjacent-to-right")));
        Assert.Contains("expected Adjacency=4", mismatch.Message, StringComparison.Ordinal);

        var proposal = Proposal(new EditAdhocProhibitionIntent(Id(rule), ExpectedAdjacency: "anywhere", Adjacency: "adjacent-to-left"));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal(4, rule.Adjacency);
        Assert.Equal("4", Assert.Single(receipt.ActualEffects).After["value"]);
    }

    private IMoAlloAdhocProhib CreateAllomorphRule(bool disabled)
    {
        var rule = _cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(rule);
            rule.Disabled = disabled;
        });
        return rule;
    }

    private IMoMorphAdhocProhib CreateMorphemeRule(bool disabled)
    {
        var rule = _cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(rule);
            rule.Disabled = disabled;
        });
        return rule;
    }

    private Proposal Proposal(EditAdhocProhibitionIntent intent)
    {
        var operations = EditAdhocProhibitionComposer.Build(_cache, intent);
        return new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            operations);
    }

    private static void AssertDisabledWrite(OperationEnvelope operation, Guid target, bool disabled)
    {
        Assert.Equal(MoAdhocProhibDisabledOperationKinds.SetDisabled, operation.Kind);
        Assert.Equal(CanonicalId.FromGuid(target), operation.Target);
        Assert.Empty(operation.DependsOn);
        Assert.Equal(disabled, MoAdhocProhibDisabledSetPayload.Parse(operation.After!.Value));
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);

    [Fact]
    public void EditingAdjacencyPreviewsBannedOrderAndWarnsWhenOnlyOppositeOccursInSavedReadings()
    {
        var rule = CreateAllomorphRule(disabled: false);
        ILexEntry first = null!, second = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var stem = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            first = services.GetInstance<ILexEntryFactory>().Create(stem,
                SIL.LCModel.Core.Text.TsStringUtils.MakeString("pa", _cache.DefaultVernWs), "gloss pa",
                new SIL.LCModel.DomainServices.SandboxGenericMSA { MsaType = SIL.LCModel.MsaType.kStem });
            second = services.GetInstance<ILexEntryFactory>().Create(stem,
                SIL.LCModel.Core.Text.TsStringUtils.MakeString("bago", _cache.DefaultVernWs), "gloss bago",
                new SIL.LCModel.DomainServices.SandboxGenericMSA { MsaType = SIL.LCModel.MsaType.kStem });
            rule.FirstAllomorphRA = first.LexemeFormOA;
            rule.RestOfAllosRS.Add(second.LexemeFormOA);
            rule.Adjacency = 0;
        });

        var parse = SIL.Motif.Runner.DryRun.BaselineParseUse.Of([
            new("pabago", [new([Id(first.LexemeFormOA), Id(second.LexemeFormOA)])]),
        ]);
        var editRight = Proposal(new EditAdhocProhibitionIntent(Id(rule), ExpectedAdjacency: "anywhere", Adjacency: "adjacent-to-right"));
        var dry = ScratchDryRun.Of(_cache, editRight, parse);
        var setEffect = dry.ExpectedEffects.Single(effect => effect.Field == MoAdhocProhibAdjacencyOperationKinds.Field);
        Assert.Equal("bago pa", setEffect.Preview!.Value.GetProperty("bannedOrder").GetString());
        var warning = Assert.Single(dry.ExpectedEffects
            .Where(effect => effect.Field == SIL.Motif.Model.Effects.ExpectedEffect.WarningField)
            .Select(effect => effect.Preview!.Value.GetProperty("warning").GetString()!));
        Assert.Contains("blocks nothing in the saved readings; the opposite order occurs in 1", warning, StringComparison.Ordinal);
        Assert.Contains("bago pa", warning, StringComparison.Ordinal);
        Assert.Contains("pa bago", warning, StringComparison.Ordinal);

        var editLeft = Proposal(new EditAdhocProhibitionIntent(Id(rule), ExpectedAdjacency: "anywhere", Adjacency: "adjacent-to-left"));
        var dryLeft = ScratchDryRun.Of(_cache, editLeft, parse);
        Assert.Equal("pa bago", dryLeft.ExpectedEffects.Single(effect => effect.Field == MoAdhocProhibAdjacencyOperationKinds.Field)
            .Preview!.Value.GetProperty("bannedOrder").GetString());
        Assert.DoesNotContain(dryLeft.ExpectedEffects,
            effect => effect.Field == SIL.Motif.Model.Effects.ExpectedEffect.WarningField);
    }
}
