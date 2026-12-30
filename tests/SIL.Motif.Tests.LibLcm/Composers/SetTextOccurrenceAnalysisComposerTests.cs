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
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class SetTextOccurrenceAnalysisComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private sealed record Fixture(
        IText Text,
        IStTxtPara Para,
        ISegment Segment,
        IWfiWordform Word1,
        IWfiAnalysis Analysis1,
        IWfiGloss Gloss1,
        IWfiWordform Word2,
        IWfiAnalysis Analysis2,
        IWfiGloss Gloss2);

    private Fixture SeedText()
    {
        Fixture f = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var wfFactory = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
            var anFactory = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>();
            var glFactory = _cache.ServiceLocator.GetInstance<IWfiGlossFactory>();
            var ws = _cache.DefaultVernWs;

            var w1 = wfFactory.Create();
            w1.Form.set_String(ws, TsStringUtils.MakeString("kala", ws));
            var a1 = anFactory.Create();
            w1.AnalysesOC.Add(a1);
            var g1 = glFactory.Create();
            a1.MeaningsOC.Add(g1);
            g1.Form.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString("fish", _cache.DefaultAnalWs));

            var w2 = wfFactory.Create();
            w2.Form.set_String(ws, TsStringUtils.MakeString("tala", ws));
            var a2 = anFactory.Create();
            w2.AnalysesOC.Add(a2);
            var g2 = glFactory.Create();
            a2.MeaningsOC.Add(g2);
            g2.Form.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString("star", _cache.DefaultAnalWs));

            var punct = _cache.ServiceLocator.GetInstance<IPunctuationFormFactory>().Create();
            punct.Form = TsStringUtils.MakeString(".", ws);

            var text = _cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            var stText = _cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            text.ContentsOA = stText;
            var para = _cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            stText.ParagraphsOS.Add(para);
            para.Contents = TsStringUtils.MakeString("kala tala.", ws);
            var seg = _cache.ServiceLocator.GetInstance<ISegmentFactory>().Create(para, 0, _cache, Guid.NewGuid());
            seg.AnalysesRS.Add(w1);
            seg.AnalysesRS.Add(punct);
            seg.AnalysesRS.Add(w2);

            f = new Fixture(text, para, seg, w1, a1, g1, w2, a2, g2);
        });
        return f;
    }

    private static Proposal Wrap(IReadOnlyList<OperationEnvelope> ops) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, ops);

    [Fact]
    public void AssignsAnalysisGlossAndResetsToWordformWithRoundTripPersistence()
    {
        var f = SeedText();
        var segId = CanonicalId.FromGuid(f.Segment.Guid);
        var textId = CanonicalId.FromGuid(f.Text.Guid);
        var paraId = CanonicalId.FromGuid(f.Para.Guid);
        var a1Id = CanonicalId.FromGuid(f.Analysis1.Guid);
        var g1Id = CanonicalId.FromGuid(f.Gloss1.Guid);
        var a2Id = CanonicalId.FromGuid(f.Analysis2.Guid);
        var w1Id = CanonicalId.FromGuid(f.Word1.Guid);

        // Assign WfiAnalysis at index 0 and WfiGloss at index 2 (disjoint slots on the same segment).
        var op0 = Assert.Single(SetTextOccurrenceAnalysisComposer.Build(
            _cache, new(segId, 0, a1Id, textId, paraId)));
        var op2 = Assert.Single(SetTextOccurrenceAnalysisComposer.Build(
            _cache, new(segId, 2, CanonicalId.FromGuid(f.Gloss2.Guid))));

        Assert.Equal(TextOccurrenceAnalysisOperationKinds.Set, op0.Kind);
        var slot0 = OperationSlotRegistry.Resolve(op0);
        var slot2 = OperationSlotRegistry.Resolve(op2);
        Assert.NotEqual(slot0, slot2);

        var batch = Wrap([op0, op2]);
        var dryRun = ScratchDryRun.Of(_cache, batch);
        Assert.Equal(2, dryRun.ExpectedEffects.Count);
        Assert.All(dryRun.ExpectedEffects, e => Assert.Equal(SnapshotFields.TextSegmentAnalyses, e.Field));

        ProposalApplier.Apply(_cache, batch, dryRun.Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal(f.Analysis1.Guid, f.Segment.AnalysesRS[0].Guid);
        Assert.Equal(f.Gloss2.Guid, f.Segment.AnalysesRS[2].Guid);

        // Must never spoof human approval.
        Assert.Equal(Opinions.noopinion, f.Analysis1.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        Assert.Equal(Opinions.noopinion, f.Analysis2.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));

        // Idempotent when already assigned.
        Assert.Empty(SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, a1Id)));

        // Upgrade index 0 to WfiGloss.
        var toGloss = Wrap([Assert.Single(SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, g1Id)))]);
        ProposalApplier.Apply(_cache, toGloss, ScratchDryRun.Of(_cache, toGloss).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal(f.Gloss1.Guid, f.Segment.AnalysesRS[0].Guid);

        // Save and reopen to verify LibLCM round-trip persistence.
        var path = _cache.ProjectId.Path;
        var loader = new FwDataProjectLoader();
        loader.Save(_cache);
        _cache.Dispose();

        using var reopened = loader.LoadCache(path);
        var reSeg = reopened.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(f.Segment.Guid);
        Assert.Equal(f.Gloss1.Guid, reSeg.AnalysesRS[0].Guid);
        Assert.Equal(f.Gloss2.Guid, reSeg.AnalysesRS[2].Guid);

        // Reset index 0 to bare WfiWordform via null, and verify explicit wordform id is idempotent.
        var reset = Wrap([Assert.Single(SetTextOccurrenceAnalysisComposer.Build(reopened, new(segId, 0, null)))]);
        ProposalApplier.Apply(reopened, reset, ScratchDryRun.Of(reopened, reset).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal(w1Id.ToGuid(), reSeg.AnalysesRS[0].Guid);
        Assert.Empty(SetTextOccurrenceAnalysisComposer.Build(reopened, new(segId, 0, w1Id)));
        Assert.Empty(SetTextOccurrenceAnalysisComposer.Build(reopened, new(segId, 0, null)));

        // Explicit analysis2 id on index 2 succeeds and differs from gloss2.
        var setA2 = Wrap([Assert.Single(SetTextOccurrenceAnalysisComposer.Build(reopened, new(segId, 2, a2Id)))]);
        ProposalApplier.Apply(reopened, setA2, ScratchDryRun.Of(reopened, setA2).Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.Equal(f.Analysis2.Guid, reSeg.AnalysesRS[2].Guid);
    }

    [Fact]
    public void RefusesMissingOrMismatchedTargetsPunctuationAndWrongWordform()
    {
        var f = SeedText();
        var segId = CanonicalId.FromGuid(f.Segment.Guid);
        var missing = CanonicalId.Mint();

        // Missing segment.
        var exSeg = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(missing, 0, CanonicalId.FromGuid(f.Analysis1.Guid))));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, exSeg.Code);

        // Out-of-range index.
        var exIdx = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 9, CanonicalId.FromGuid(f.Analysis1.Guid))));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, exIdx.Code);

        // Mismatched text and paragraph cross-checks.
        var exText = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(
                _cache, new(segId, 0, CanonicalId.FromGuid(f.Analysis1.Guid), Text: missing)));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, exText.Code);

        var exPara = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(
                _cache, new(segId, 0, CanonicalId.FromGuid(f.Analysis1.Guid), Paragraph: missing)));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, exPara.Code);

        // Punctuation slot at index 1.
        var exPunct = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 1, CanonicalId.FromGuid(f.Analysis1.Guid))));
        Assert.Equal(RefusalCodes.TextOccurrencePunctuation, exPunct.Code);

        // Missing target analysis.
        var exMissing = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, missing)));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, exMissing.Code);

        // Wrong class target (segment passed as analysis).
        var exClass = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, segId)));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, exClass.Code);

        // Analysis, gloss, and wordform belonging to a different wordform.
        var exWrongA = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, CanonicalId.FromGuid(f.Analysis2.Guid))));
        Assert.Equal(RefusalCodes.TextOccurrenceWrongWordform, exWrongA.Code);

        var exWrongG = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, CanonicalId.FromGuid(f.Gloss2.Guid))));
        Assert.Equal(RefusalCodes.TextOccurrenceWrongWordform, exWrongG.Code);

        var exWrongW = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(segId, 0, CanonicalId.FromGuid(f.Word2.Guid))));
        Assert.Equal(RefusalCodes.TextOccurrenceWrongWordform, exWrongW.Code);
    }

    [Fact]
    public void ApplyRefusesStaleOccurrenceWordform()
    {
        var f = SeedText();
        var segId = CanonicalId.FromGuid(f.Segment.Guid);
        var op = Assert.Single(SetTextOccurrenceAnalysisComposer.Build(
            _cache, new(segId, 0, CanonicalId.FromGuid(f.Analysis1.Guid))));
        var proposal = Wrap([op]);
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        // Mutate the occurrence wordform behind the Draft's back.
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            f.Segment.AnalysesRS[0] = f.Word2;
        });

        Assert.ThrowsAny<Exception>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", ApplyModes.Person));
        var touched = new List<CanonicalId>();
        var ex = Assert.Throws<TextOccurrenceRefusal>(() =>
            TextOccurrenceAnalysisHandler.Instance.ApplyAndCaptureEffect(_cache, op, touched));
        Assert.Equal(RefusalCodes.TextOccurrenceStale, ex.Code);
    }

    [Fact]
    public void IntentParserValidatesClosedShapeAndReplacementKey()
    {
        var seg = CanonicalId.Mint().Value;
        var an = CanonicalId.Mint().Value;
        using var valid = JsonDocument.Parse(
            $"{{\"segment\":\"{seg}\",\"index\":0,\"analysis\":\"{an}\"}}");
        var parsed = SetTextOccurrenceAnalysisIntentParser.Parse(valid.RootElement);
        Assert.Equal(0, parsed.Index);
        Assert.Equal(CanonicalId.Parse(an), parsed.Analysis);
        Assert.Equal($"{seg}|0", SetTextOccurrenceAnalysisComposer.ReplacementKey(valid.RootElement));

        using var reset = JsonDocument.Parse(
            $"{{\"segment\":\"{seg}\",\"index\":2,\"analysis\":null}}");
        var parsedReset = SetTextOccurrenceAnalysisIntentParser.Parse(reset.RootElement);
        Assert.Null(parsedReset.Analysis);
        Assert.Equal($"{seg}|2", SetTextOccurrenceAnalysisComposer.ReplacementKey(reset.RootElement));

        using var negative = JsonDocument.Parse(
            $"{{\"segment\":\"{seg}\",\"index\":-1,\"analysis\":null}}");
        Assert.Throws<ContractParseException>(() => SetTextOccurrenceAnalysisIntentParser.Parse(negative.RootElement));

        using var missingAnalysis = JsonDocument.Parse(
            $"{{\"segment\":\"{seg}\",\"index\":0}}");
        Assert.Throws<ContractParseException>(() => SetTextOccurrenceAnalysisIntentParser.Parse(missingAnalysis.RootElement));

        using var extra = JsonDocument.Parse(
            $"{{\"segment\":\"{seg}\",\"index\":0,\"analysis\":null,\"extra\":true}}");
        Assert.Throws<ContractParseException>(() => SetTextOccurrenceAnalysisIntentParser.Parse(extra.RootElement));

        var guid = CanonicalId.Parse(seg).ToGuid();
        foreach (var spelling in new[] { seg, guid.ToString("D"), $" {guid.ToString("B").ToUpperInvariant()} " })
        {
            using var doc = JsonDocument.Parse($"{{\"segment\":\"{spelling}\",\"index\":0,\"analysis\":null}}");
            Assert.Equal($"{seg}|0", SetTextOccurrenceAnalysisComposer.ReplacementKey(doc.RootElement));
        }
        using var invalidId = JsonDocument.Parse("{\"segment\":\"not-an-id\",\"index\":0,\"analysis\":null}");
        Assert.Null(SetTextOccurrenceAnalysisComposer.ReplacementKey(invalidId.RootElement));
    }

    [Fact]
    public void RefusesScriptureSegmentEvenWhenTextParameterIsOmitted()
    {
        var f = SeedText();
        ISegment scrSeg = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var scripture = _cache.LangProject.TranslatedScriptureOA ??=
                _cache.ServiceLocator.GetInstance<IScriptureFactory>().Create();
            var book = _cache.ServiceLocator.GetInstance<IScrBookFactory>().Create(1);
            var section = _cache.ServiceLocator.GetInstance<IScrSectionFactory>().CreateEmptySection(book, 0);
            var para = _cache.ServiceLocator.GetInstance<IScrTxtParaFactory>().CreateWithStyle(section.ContentOA, "Paragraph");
            para.Contents = TsStringUtils.MakeString("kala", _cache.DefaultVernWs);
            scrSeg = _cache.ServiceLocator.GetInstance<ISegmentFactory>().Create(para, 0, _cache, Guid.NewGuid());
            scrSeg.AnalysesRS.Add(f.Word1);
        });

        var scrSegId = CanonicalId.FromGuid(scrSeg.Guid);
        var a1Id = CanonicalId.FromGuid(f.Analysis1.Guid);
        var w1Id = CanonicalId.FromGuid(f.Word1.Guid);

        var ex = Assert.Throws<TextOccurrenceRefusal>(() =>
            SetTextOccurrenceAnalysisComposer.Build(_cache, new(scrSegId, 0, a1Id)));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, ex.Code);

        var rawOp = new OperationEnvelope(
            CanonicalId.Mint(),
            TextOccurrenceAnalysisOperationKinds.Set,
            target: scrSegId,
            after: JsonSerializer.SerializeToElement(new { index = 0, analysis = a1Id.Value, wordform = w1Id.Value }));
        var handlerEx = Assert.Throws<TextOccurrenceRefusal>(() =>
            TextOccurrenceAnalysisHandler.Instance.ApplyAndCaptureEffect(_cache, rawOp, []));
        Assert.Equal(RefusalCodes.TextOccurrenceInvalidTarget, handlerEx.Code);
    }
}
