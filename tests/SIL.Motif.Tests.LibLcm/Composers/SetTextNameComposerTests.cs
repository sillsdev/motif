using System;
using System.Collections.Generic;
using System.Linq;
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
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class SetTextNameComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private sealed record Seeded(
        IText Text,
        Guid ParaGuid,
        Guid SegmentGuid,
        Guid AnalysisGuid,
        Guid NoteGuid,
        int OtherWs,
        string OtherWsTag);

    private Seeded SeedText(string title = "held-out-sample-300", string abbrev = "HOS")
    {
        Seeded seeded = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var analWs = _cache.DefaultAnalWs;
            var vernWs = _cache.DefaultVernWs;
            var otherWs = _cache.ServiceLocator.WritingSystems.AnalysisWritingSystems
                .Select(ws => ws.Handle)
                .FirstOrDefault(h => h != analWs);
            if (otherWs == 0) otherWs = vernWs;
            var otherTag = _cache.WritingSystemFactory.GetStrFromWs(otherWs);

            var wf = _cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wf.Form.set_String(vernWs, TsStringUtils.MakeString("kala", vernWs));
            var analysis = _cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wf.AnalysesOC.Add(analysis);

            var text = _cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            text.Name.set_String(analWs, TsStringUtils.MakeString(title, analWs));
            text.Abbreviation.set_String(analWs, TsStringUtils.MakeString(abbrev, analWs));
            if (otherWs != analWs)
                text.Name.set_String(otherWs, TsStringUtils.MakeString("Other Title", otherWs));

            var stText = _cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            text.ContentsOA = stText;
            var para = _cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            stText.ParagraphsOS.Add(para);
            para.Contents = TsStringUtils.MakeString("kala.", vernWs);
            while (para.SegmentsOS.Count > 0) para.SegmentsOS.RemoveAt(para.SegmentsOS.Count - 1);
            var seg = _cache.ServiceLocator.GetInstance<ISegmentFactory>().Create(para, 0, _cache, Guid.NewGuid());
            seg.AnalysesRS.Add(analysis);
            var note = _cache.ServiceLocator.GetInstance<INoteFactory>().Create();
            seg.NotesOS.Add(note);
            note.Content.set_String(analWs, TsStringUtils.MakeString("Keep this note.", analWs));

            seeded = new Seeded(text, para.Guid, seg.Guid, analysis.Guid, note.Guid, otherWs, otherTag);
        });
        return seeded;
    }

    private static Proposal Wrap(IReadOnlyList<OperationEnvelope> ops) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, ops);

    [Fact]
    public void RenamesTitleAndAbbreviationWhilePreservingTextContents()
    {
        var seeded = SeedText();
        var textId = CanonicalId.FromGuid(seeded.Text.Guid);
        var analWs = _cache.DefaultAnalWs;
        var analTag = _cache.WritingSystemFactory.GetStrFromWs(analWs);

        var intent = SetTextNameComposer.Parse(JsonSerializer.SerializeToElement(new
        {
            text = textId.Value,
            ws = analTag,
            title = "corpus-sample-300",
            abbreviation = "CS300",
        }));
        var ops = SetTextNameComposer.Build(_cache, intent);
        Assert.Single(ops);
        Assert.Equal(LangProjectTextsNameOperationKinds.Set, ops[0].Kind);

        var batch = Wrap(ops);
        var dryRun = ScratchDryRun.Of(_cache, batch);
        Assert.Single(dryRun.ExpectedEffects);
        var effect = dryRun.ExpectedEffects[0];
        Assert.Equal(LangProjectTextsNameOperationKinds.Field, effect.Field);
        Assert.Equal("held-out-sample-300", effect.Before["name:" + analTag]);
        Assert.Equal("HOS", effect.Before["abbreviation:" + analTag]);
        Assert.Equal("corpus-sample-300", effect.After["name:" + analTag]);
        Assert.Equal("CS300", effect.After["abbreviation:" + analTag]);

        // Dry run must leave live cache untouched.
        Assert.Equal("held-out-sample-300", seeded.Text.Name.get_String(analWs).Text);

        ProposalApplier.Apply(_cache, batch, dryRun.Anchor, "motif-tests", "rename-text", ApplyModes.Person);

        Assert.Equal("corpus-sample-300", seeded.Text.Name.get_String(analWs).Text);
        Assert.Equal("CS300", seeded.Text.Abbreviation.get_String(analWs).Text);
        if (seeded.OtherWs != analWs)
            Assert.Equal("Other Title", seeded.Text.Name.get_String(seeded.OtherWs).Text);

        // Contents, segment, analysis and note must stay identical.
        var para = Assert.Single(seeded.Text.ContentsOA.ParagraphsOS.OfType<IStTxtPara>());
        Assert.Equal(seeded.ParaGuid, para.Guid);
        var seg = Assert.Single(para.SegmentsOS);
        Assert.Equal(seeded.SegmentGuid, seg.Guid);
        Assert.Equal(seeded.AnalysisGuid, Assert.Single(seg.AnalysesRS).Guid);
        var note = Assert.Single(seg.NotesOS);
        Assert.Equal(seeded.NoteGuid, note.Guid);
        Assert.Equal("Keep this note.", note.Content.get_String(analWs).Text);

        var path = _cache.ProjectId.Path;
        var loader = new FwDataProjectLoader();
        loader.Save(_cache);
        _cache.Dispose();

        using var reopened = loader.LoadCache(path);
        var reText = reopened.ServiceLocator.GetInstance<ITextRepository>().GetObject(seeded.Text.Guid);
        Assert.Equal("corpus-sample-300", reText.Name.get_String(reopened.DefaultAnalWs).Text);
        Assert.Equal("CS300", reText.Abbreviation.get_String(reopened.DefaultAnalWs).Text);
        var reSeg = Assert.Single(Assert.Single(reText.ContentsOA.ParagraphsOS.OfType<IStTxtPara>()).SegmentsOS);
        Assert.Equal(seeded.SegmentGuid, reSeg.Guid);
        Assert.Equal(seeded.AnalysisGuid, Assert.Single(reSeg.AnalysesRS).Guid);
        Assert.Equal(seeded.NoteGuid, Assert.Single(reSeg.NotesOS).Guid);
    }

    [Fact]
    public void TitleOnlyLeavesAbbreviationAndEmptyAbbreviationClearsOnlyAbbreviation()
    {
        var seeded = SeedText(title: "Old", abbrev: "OLD");
        var textId = CanonicalId.FromGuid(seeded.Text.Guid);
        var analWs = _cache.DefaultAnalWs;
        var analTag = _cache.WritingSystemFactory.GetStrFromWs(analWs);

        var titleOnly = Wrap(SetTextNameComposer.Build(_cache, new SetTextNameIntent(textId, analTag, Title: "New")));
        ProposalApplier.Apply(_cache, titleOnly, ScratchDryRun.Of(_cache, titleOnly).Anchor, "motif-tests", "title-only", ApplyModes.Person);
        Assert.Equal("New", seeded.Text.Name.get_String(analWs).Text);
        Assert.Equal("OLD", seeded.Text.Abbreviation.get_String(analWs).Text);

        var clearAbbrev = Wrap(SetTextNameComposer.Build(_cache, new SetTextNameIntent(textId, analTag, Abbreviation: "")));
        ProposalApplier.Apply(_cache, clearAbbrev, ScratchDryRun.Of(_cache, clearAbbrev).Anchor, "motif-tests", "clear-abbrev", ApplyModes.Person);
        Assert.Equal("New", seeded.Text.Name.get_String(analWs).Text);
        Assert.True(string.IsNullOrEmpty(seeded.Text.Abbreviation.get_String(analWs).Text));
    }

    [Fact]
    public void ParseAndBuildRejectInvalidInputs()
    {
        var seeded = SeedText();
        var textId = CanonicalId.FromGuid(seeded.Text.Guid);
        var analTag = _cache.WritingSystemFactory.GetStrFromWs(_cache.DefaultAnalWs);

        Assert.Throws<ArgumentException>(() => SetTextNameComposer.Parse(JsonSerializer.SerializeToElement(new
        {
            text = textId.Value,
            ws = analTag,
        })));
        Assert.Throws<ArgumentException>(() => SetTextNameComposer.Parse(JsonSerializer.SerializeToElement(new
        {
            text = textId.Value,
            ws = analTag,
            title = "   ",
        })));
        Assert.Throws<InvalidOperationException>(() => SetTextNameComposer.Build(
            _cache, new SetTextNameIntent(textId, "zz-nope", Title: "Renamed")));
        Assert.Throws<KeyNotFoundException>(() => SetTextNameComposer.Build(
            _cache, new SetTextNameIntent(CanonicalId.Mint(), analTag, Title: "Renamed")));
    }

    [Fact]
    public void OperationIsClassifiedAsParseNeutralAndTrialExempt()
    {
        var impact = ParseImpactRegistry.Classify(
            new OperationEnvelope(CanonicalId.Mint(), LangProjectTextsNameOperationKinds.Set,
                target: CanonicalId.Mint(),
                after: JsonSerializer.SerializeToElement(new { ws = "en", title = "Renamed" })),
            _cache);
        Assert.Equal(ParseImpactKind.AlwaysInert, impact.Kind);
        Assert.Equal(GrammarMarkAction.Inert, impact.MarkAction);
        Assert.Equal(TrialExemption.BothTrialAndReadiness, impact.Exemption);
        Assert.Equal(ParseNeutralFamily.Metadata, impact.Family);
    }
}
