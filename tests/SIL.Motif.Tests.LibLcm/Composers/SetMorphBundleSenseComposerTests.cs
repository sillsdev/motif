using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class SetMorphBundleSenseComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private sealed record Fixture(
        ILexEntry Entry1,
        IMoForm Form1,
        IMoStemMsa Msa1,
        ILexSense Sense1,
        ILexSense SubSense1,
        ILexEntry Entry2,
        IMoForm Form2,
        IMoStemMsa Msa2,
        ILexSense Sense2,
        IWfiWordform Wordform,
        IWfiAnalysis StoredAnalysis,
        IWfiMorphBundle StoredBundle,
        IWfiMorphBundle MsaOnlyBundle);

    private Fixture SeedLexicon()
    {
        Fixture f = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var entryFactory = _cache.ServiceLocator.GetInstance<ILexEntryFactory>();
            var formFactory = _cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>();
            var msaFactory = _cache.ServiceLocator.GetInstance<IMoStemMsaFactory>();
            var senseFactory = _cache.ServiceLocator.GetInstance<ILexSenseFactory>();
            var vern = _cache.DefaultVernWs;
            var anal = _cache.DefaultAnalWs;

            var e1 = entryFactory.Create();
            var f1 = formFactory.Create();
            e1.LexemeFormOA = f1;
            f1.Form.set_String(vern, TsStringUtils.MakeString("kala", vern));
            var m1 = msaFactory.Create();
            e1.MorphoSyntaxAnalysesOC.Add(m1);
            var s1 = senseFactory.Create();
            e1.SensesOS.Add(s1);
            s1.MorphoSyntaxAnalysisRA = m1;
            s1.Gloss.set_String(anal, TsStringUtils.MakeString("fish", anal));
            var sub1 = senseFactory.Create();
            s1.SensesOS.Add(sub1);
            sub1.MorphoSyntaxAnalysisRA = m1;
            sub1.Gloss.set_String(anal, TsStringUtils.MakeString("salmon", anal));

            var e2 = entryFactory.Create();
            var f2 = formFactory.Create();
            e2.LexemeFormOA = f2;
            f2.Form.set_String(vern, TsStringUtils.MakeString("tala", vern));
            var m2 = msaFactory.Create();
            e2.MorphoSyntaxAnalysesOC.Add(m2);
            var s2 = senseFactory.Create();
            e2.SensesOS.Add(s2);
            s2.MorphoSyntaxAnalysisRA = m2;
            s2.Gloss.set_String(anal, TsStringUtils.MakeString("star", anal));

            var wf = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wf.Form.set_String(vern, TsStringUtils.MakeString("kala", vern));
            var an = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wf.AnalysesOC.Add(an);

            var b0 = _cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            an.MorphBundlesOS.Add(b0);
            b0.MorphRA = f1;
            b0.MsaRA = m1;

            var b1 = _cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            an.MorphBundlesOS.Add(b1);
            b1.MsaRA = m1;

            f = new Fixture(e1, f1, m1, s1, sub1, e2, f2, m2, s2, wf, an, b0, b1);
        });
        return f;
    }

    private static Proposal Wrap(IReadOnlyList<OperationEnvelope> ops) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, ops);

    [Fact]
    public void SetsUpdatesAndClearsSenseOnStoredBundleWithRoundTripPersistence()
    {
        var f = SeedLexicon();
        var anId = CanonicalId.FromGuid(f.StoredAnalysis.Guid);
        var s1Id = CanonicalId.FromGuid(f.Sense1.Guid);
        var sub1Id = CanonicalId.FromGuid(f.SubSense1.Guid);

        // Idempotent clear when already null.
        Assert.Empty(SetMorphBundleSenseComposer.Build(_cache, new(anId, 0, null)));

        // Set top-level sense on bundle 0 and sub-sense on MSA-only bundle 1.
        var beforeAnalysesJson = AnalysisFieldSnapshots.Read(f.Wordform)
            .AlternativesFields[SnapshotFields.WfiWordformAnalyses][anId.Value];
        var op0 = Assert.Single(SetMorphBundleSenseComposer.Build(_cache, new(anId, 0, s1Id)));
        var op1 = Assert.Single(SetMorphBundleSenseComposer.Build(_cache, new(anId, 1, sub1Id)));
        Assert.Equal(WfiMorphBundleSenseOperationKinds.Set, op0.Kind);

        var batch = Wrap([op0, op1]);
        var dryRun = ScratchDryRun.Of(_cache, batch);
        Assert.Equal(2, dryRun.ExpectedEffects.Count);
        Assert.All(dryRun.ExpectedEffects, e => Assert.Equal(SnapshotFields.WfiMorphBundleSense, e.Field));
        Assert.Contains(dryRun.ExpectedEffects, e =>
            e.CanonicalId == CanonicalId.FromGuid(f.StoredBundle.Guid) &&
            e.Before.Count == 0 &&
            e.After.TryGetValue(ReferenceFieldAlternatives.Key, out var refId) &&
            refId == s1Id.Value);

        ProposalApplier.Apply(_cache, batch, dryRun.Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal(f.Sense1.Guid, f.StoredBundle.SenseRA.Guid);
        Assert.Equal(f.SubSense1.Guid, f.MsaOnlyBundle.SenseRA.Guid);
        Assert.Equal(Opinions.noopinion, f.StoredAnalysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));

        // Idempotent when already set.
        Assert.Empty(SetMorphBundleSenseComposer.Build(_cache, new(anId, 0, s1Id)));

        // WfiWordformAnalyses snapshot stays byte-identical even when SenseRA is set (no ProjectionVersion bump).
        var afterAnalysesJson = AnalysisFieldSnapshots.Read(f.Wordform)
            .AlternativesFields[SnapshotFields.WfiWordformAnalyses][anId.Value];
        Assert.Equal(beforeAnalysesJson, afterAnalysesJson);
        Assert.DoesNotContain(s1Id.Value, afterAnalysesJson);

        // Save and reopen to verify LibLCM round-trip persistence.
        var path = _cache.ProjectId.Path;
        var loader = new FwDataProjectLoader();
        loader.Save(_cache);
        _cache.Dispose();

        using var reopened = loader.LoadCache(path);
        var reAn = reopened.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(f.StoredAnalysis.Guid);
        Assert.Equal(f.Sense1.Guid, reAn.MorphBundlesOS[0].SenseRA.Guid);
        Assert.Equal(f.SubSense1.Guid, reAn.MorphBundlesOS[1].SenseRA.Guid);

        // Clear bundle 0 and verify persistence.
        var clear = Wrap([Assert.Single(SetMorphBundleSenseComposer.Build(reopened, new(anId, 0, null)))]);
        ProposalApplier.Apply(reopened, clear, ScratchDryRun.Of(reopened, clear).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Null(reAn.MorphBundlesOS[0].SenseRA);
    }

    [Fact]
    public void SetMorphBundleSenseRefusesInvalidAndCrossEntrySenses()
    {
        var f = SeedLexicon();
        var anId = CanonicalId.FromGuid(f.StoredAnalysis.Guid);
        var s2Id = CanonicalId.FromGuid(f.Sense2.Guid);
        var missing = CanonicalId.Mint();

        var exAn = Assert.Throws<MorphBundleSenseRefusal>(() =>
            SetMorphBundleSenseComposer.Build(_cache, new(missing, 0, CanonicalId.FromGuid(f.Sense1.Guid))));
        Assert.Equal(RefusalCodes.MorphBundleInvalidTarget, exAn.Code);

        var exIdx = Assert.Throws<MorphBundleSenseRefusal>(() =>
            SetMorphBundleSenseComposer.Build(_cache, new(anId, 5, CanonicalId.FromGuid(f.Sense1.Guid))));
        Assert.Equal(RefusalCodes.MorphBundleInvalidTarget, exIdx.Code);

        var exMissingSense = Assert.Throws<MorphBundleSenseRefusal>(() =>
            SetMorphBundleSenseComposer.Build(_cache, new(anId, 0, missing)));
        Assert.Equal(RefusalCodes.MorphBundleSenseInvalid, exMissingSense.Code);

        var exWrongClass = Assert.Throws<MorphBundleSenseRefusal>(() =>
            SetMorphBundleSenseComposer.Build(_cache, new(anId, 0, CanonicalId.FromGuid(f.Entry1.Guid))));
        Assert.Equal(RefusalCodes.MorphBundleSenseInvalid, exWrongClass.Code);

        // Cross-entry against MorphRA (bundle 0 has both MorphRA and MsaRA from entry 1).
        var exWrongEntryForm = Assert.Throws<MorphBundleSenseRefusal>(() =>
            SetMorphBundleSenseComposer.Build(_cache, new(anId, 0, s2Id)));
        Assert.Equal(RefusalCodes.MorphBundleSenseWrongEntry, exWrongEntryForm.Code);

        // Cross-entry against MsaRA (bundle 1 has null MorphRA and MsaRA from entry 1).
        var exWrongEntryMsa = Assert.Throws<MorphBundleSenseRefusal>(() =>
            SetMorphBundleSenseComposer.Build(_cache, new(anId, 1, s2Id)));
        Assert.Equal(RefusalCodes.MorphBundleSenseWrongEntry, exWrongEntryMsa.Code);
    }

    [Fact]
    public void AddReadingWithOptionalSensePersistsAndRefusesWrongEntry()
    {
        var f = SeedLexicon();
        var wfId = CanonicalId.FromGuid(f.Wordform.Guid).Value;
        var f2Id = CanonicalId.FromGuid(f.Form2.Guid).Value;
        var m2Id = CanonicalId.FromGuid(f.Msa2.Guid).Value;
        var s1Id = CanonicalId.FromGuid(f.Sense1.Guid).Value;
        var s2Id = CanonicalId.FromGuid(f.Sense2.Guid).Value;
        var missing = CanonicalId.Mint().Value;

        // Cross-entry sense against form (form from entry 2, sense from entry 1).
        using var wrongFormDoc = JsonDocument.Parse(
            $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\"," +
            $"\"morphs\":[{{\"form\":\"{f2Id}\",\"sense\":\"{s1Id}\"}}]}}");
        var wrongForm = EditAnalysisDecisionIntentParser.Parse(wrongFormDoc.RootElement);
        var exForm = Assert.Throws<MorphBundleSenseRefusal>(() =>
            EditAnalysisDecisionComposer.Build(_cache, wrongForm));
        Assert.Equal(RefusalCodes.MorphBundleSenseWrongEntry, exForm.Code);

        // Cross-entry sense against msa (guessedString + msa from entry 2, sense from entry 1).
        using var wrongMsaDoc = JsonDocument.Parse(
            $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\"," +
            $"\"morphs\":[{{\"guessedString\":\"tala\",\"msa\":\"{m2Id}\",\"sense\":\"{s1Id}\"}}]}}");
        var wrongMsa = EditAnalysisDecisionIntentParser.Parse(wrongMsaDoc.RootElement);
        var exMsa = Assert.Throws<MorphBundleSenseRefusal>(() =>
            EditAnalysisDecisionComposer.Build(_cache, wrongMsa));
        Assert.Equal(RefusalCodes.MorphBundleSenseWrongEntry, exMsa.Code);

        // Missing sense.
        using var missingDoc = JsonDocument.Parse(
            $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\"," +
            $"\"morphs\":[{{\"form\":\"{f2Id}\",\"msa\":\"{m2Id}\",\"sense\":\"{missing}\"}}]}}");
        var exMissing = Assert.Throws<MorphBundleSenseRefusal>(() =>
            EditAnalysisDecisionComposer.Build(_cache, EditAnalysisDecisionIntentParser.Parse(missingDoc.RootElement)));
        Assert.Equal(RefusalCodes.MorphBundleSenseInvalid, exMissing.Code);

        // Valid add-reading with sense.
        using var validDoc = JsonDocument.Parse(
            $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\"," +
            $"\"morphs\":[{{\"form\":\"{f2Id}\",\"msa\":\"{m2Id}\",\"sense\":\"{s2Id}\"}}]}}");
        var ops = EditAnalysisDecisionComposer.Build(
            _cache, EditAnalysisDecisionIntentParser.Parse(validDoc.RootElement));
        var createOp = Assert.Single(ops);
        var newAnalysisId = createOp.EntityId!.Value;
        var proposal = Wrap(ops);
        ProposalApplier.Apply(_cache, proposal, ScratchDryRun.Of(_cache, proposal).Anchor, "motif-tests", "", ApplyModes.Person);

        // Save and reopen to verify round-trip persistence.
        var path = _cache.ProjectId.Path;
        var loader = new FwDataProjectLoader();
        loader.Save(_cache);
        _cache.Dispose();

        using var reopened = loader.LoadCache(path);
        var reAn = reopened.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(newAnalysisId.ToGuid());
        Assert.Equal(f.Sense2.Guid, Assert.Single(reAn.MorphBundlesOS).SenseRA.Guid);
    }

    [Fact]
    public void IntentParserValidatesClosedShapeAndReplacementKey()
    {
        var an = CanonicalId.Mint().Value;
        var sense = CanonicalId.Mint().Value;
        using var valid = JsonDocument.Parse(
            $"{{\"analysis\":\"{an}\",\"index\":0,\"sense\":\"{sense}\"}}");
        var parsed = SetMorphBundleSenseIntentParser.Parse(valid.RootElement);
        Assert.Equal(0, parsed.Index);
        Assert.Equal(CanonicalId.Parse(sense), parsed.Sense);
        Assert.Equal($"{an}|0", SetMorphBundleSenseComposer.ReplacementKey(valid.RootElement));

        using var clear = JsonDocument.Parse(
            $"{{\"analysis\":\"{an}\",\"index\":1,\"sense\":null}}");
        Assert.Null(SetMorphBundleSenseIntentParser.Parse(clear.RootElement).Sense);

        using var negative = JsonDocument.Parse(
            $"{{\"analysis\":\"{an}\",\"index\":-1,\"sense\":null}}");
        Assert.Throws<ContractParseException>(() => SetMorphBundleSenseIntentParser.Parse(negative.RootElement));

        using var missingSense = JsonDocument.Parse(
            $"{{\"analysis\":\"{an}\",\"index\":0}}");
        Assert.Throws<ContractParseException>(() => SetMorphBundleSenseIntentParser.Parse(missingSense.RootElement));

        using var extra = JsonDocument.Parse(
            $"{{\"analysis\":\"{an}\",\"index\":0,\"sense\":null,\"extra\":1}}");
        Assert.Throws<ContractParseException>(() => SetMorphBundleSenseIntentParser.Parse(extra.RootElement));

        var guid = CanonicalId.Parse(an).ToGuid();
        foreach (var spelling in new[] { an, guid.ToString("D"), $" {guid.ToString("B").ToUpperInvariant()} " })
        {
            using var doc = JsonDocument.Parse($"{{\"analysis\":\"{spelling}\",\"index\":0,\"sense\":null}}");
            Assert.Equal($"{an}|0", SetMorphBundleSenseComposer.ReplacementKey(doc.RootElement));
        }
        using var invalidId = JsonDocument.Parse("{\"analysis\":\"not-an-id\",\"index\":0,\"sense\":null}");
        Assert.Null(SetMorphBundleSenseComposer.ReplacementKey(invalidId.RootElement));
    }

    [Fact]
    public void AddReadingAndSetMorphBundleSenseInSameProposalApplyOnFreshCacheAndPersist()
    {
        var f = SeedLexicon();
        var wfId = CanonicalId.FromGuid(f.Wordform.Guid).Value;
        var f1Id = CanonicalId.FromGuid(f.Form1.Guid).Value;
        var m1Id = CanonicalId.FromGuid(f.Msa1.Guid).Value;
        var f2Id = CanonicalId.FromGuid(f.Form2.Guid).Value;
        var m2Id = CanonicalId.FromGuid(f.Msa2.Guid).Value;
        var s2Id = CanonicalId.FromGuid(f.Sense2.Guid);

        var loader = new FwDataProjectLoader();
        var path = _cache.ProjectId.Path;
        loader.Save(_cache);
        _cache.Dispose();

        // Compose on a disposable scratch copy (simulating Draft scratch lowering).
        Proposal proposal;
        CanonicalId newAnalysisId;
        CanonicalId expectedBundle1Id;
        using (var scratch = loader.LoadCache(path))
        {
            using var addDoc = JsonDocument.Parse(
                $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\"," +
                $"\"morphs\":[{{\"form\":\"{f1Id}\",\"msa\":\"{m1Id}\"}},{{\"form\":\"{f2Id}\",\"msa\":\"{m2Id}\"}}]}}");
            var addOp = Assert.Single(EditAnalysisDecisionComposer.Build(
                scratch, EditAnalysisDecisionIntentParser.Parse(addDoc.RootElement)));
            newAnalysisId = addOp.EntityId!.Value;

            var addProposal = Wrap([addOp]);
            ProposalApplier.Apply(scratch, addProposal, ScratchDryRun.Of(scratch, addProposal).Anchor,
                "motif-tests", "", ApplyModes.Person);

            var senseOp = Assert.Single(SetMorphBundleSenseComposer.Build(scratch, new(newAnalysisId, 1, s2Id)));
            expectedBundle1Id = senseOp.Target!.Value;
            var linkedSenseOp = new OperationEnvelope(
                senseOp.OperationId,
                senseOp.Kind,
                target: senseOp.Target,
                after: senseOp.After,
                rationale: senseOp.Rationale,
                dependsOn: [new OperationDependency(addOp.OperationId)]);
            proposal = Wrap([addOp, linkedSenseOp]);
        }

        // Dry Run and Apply on a fresh cache copy (never saw the scratch copy's GUIDs).
        using (var fresh = loader.LoadCache(path))
        {
            var dryRun = ScratchDryRun.Of(fresh, proposal);
            ProposalApplier.Apply(fresh, proposal, dryRun.Anchor, "motif-tests", "", ApplyModes.Person);
            var applied = fresh.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(newAnalysisId.ToGuid());
            Assert.Equal(expectedBundle1Id.ToGuid(), applied.MorphBundlesOS[1].Guid);
            Assert.Equal(f.Sense2.Guid, applied.MorphBundlesOS[1].SenseRA.Guid);
            loader.Save(fresh);
        }

        using var reopened = loader.LoadCache(path);
        var reAn = reopened.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(newAnalysisId.ToGuid());
        Assert.Equal(2, reAn.MorphBundlesOS.Count);
        Assert.Equal(expectedBundle1Id.ToGuid(), reAn.MorphBundlesOS[1].Guid);
        Assert.Null(reAn.MorphBundlesOS[0].SenseRA);
        Assert.Equal(f.Sense2.Guid, reAn.MorphBundlesOS[1].SenseRA.Guid);
    }

    [Fact]
    public void AddReadingRejectsSenseOnlyMorphAtComposeTime()
    {
        var wfId = CanonicalId.Mint().Value;
        var msaId = CanonicalId.Mint().Value;
        var senseId = CanonicalId.Mint().Value;

        using var senseOnly = JsonDocument.Parse(
            $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\",\"morphs\":[{{\"sense\":\"{senseId}\"}}]}}");
        Assert.Throws<ContractParseException>(() => EditAnalysisDecisionIntentParser.Parse(senseOnly.RootElement));

        using var senseAndMsa = JsonDocument.Parse(
            $"{{\"decision\":\"add-reading\",\"wordform\":\"{wfId}\",\"morphs\":[{{\"msa\":\"{msaId}\",\"sense\":\"{senseId}\"}}]}}");
        Assert.Throws<ContractParseException>(() => EditAnalysisDecisionIntentParser.Parse(senseAndMsa.RootElement));
    }
}
