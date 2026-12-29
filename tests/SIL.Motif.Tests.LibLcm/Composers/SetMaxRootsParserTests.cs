using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class SetMaxRootsParserTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [RealParserFact]
    public async Task AThreeStemWordIsReadOnceAWordMayHoldThreeStems()
    {
        Seed();
        using var invoker = new PanGlossInvoker();
        var before = await ParseAsync(invoker, "kata", "katapa");
        Assert.Equal(WordOutcome.Analysed, before["kata"]);
        Assert.Equal(WordOutcome.NoAnalysis, before["katapa"]);

        Execute(SetMaxRootsComposer.Build(_cache, new(3)));

        Assert.Equal(WordOutcome.Analysed, (await ParseAsync(invoker, "katapa"))["katapa"]);
    }

    [RealParserFact]
    public async Task OneCompoundRuleUsedTwiceAlsoNeedsMaxApps()
    {
        var noun = Seed();
        Execute(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, noun, noun, true, null)));
        Execute(SetMaxRootsComposer.Build(_cache, new(3)));
        using var invoker = new PanGlossInvoker();
        var before = await ParseAsync(invoker, "kata", "katapa");
        Assert.Equal(WordOutcome.Analysed, before["kata"]);
        Assert.Equal(WordOutcome.NoAnalysis, before["katapa"]);

        var rule = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Single();
        Execute(EditCompoundRuleComposer.Build(_cache,
            new(CanonicalId.FromGuid(rule.Guid), null, null, ExpectedMaxApps: 1, MaxApps: 2)));

        Assert.Equal(WordOutcome.Analysed, (await ParseAsync(invoker, "katapa"))["katapa"]);
    }

    private CanonicalId Seed()
    {
        var noun = (IPartOfSpeech)_cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0];
        var ws = _cache.DefaultVernWs;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var stem = _cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            foreach (var form in new[] { "ka", "ta", "pa" })
                _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(stem,
                    TsStringUtils.MakeString(form, ws), "gloss " + form, SandboxGenericMSA.Create(MsaType.kStem, noun));
        });
        RealParserProject.PrepareForParsing(_cache, "k", "t", "p", "a");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.ParserParameters = "<ParserParameters><HC><Strata /></HC></ParserParameters>");
        new FwDataProjectLoader().SavePrivate(_cache);
        return CanonicalId.FromGuid(noun.Guid);
    }

    private void Execute(IReadOnlyList<SIL.Motif.Contract.Model.OperationEnvelope> operations)
    {
        SoundSystemComposerTests.Execute(_cache, operations);
        new FwDataProjectLoader().SavePrivate(_cache);
    }

    private async Task<Dictionary<string, WordOutcome>> ParseAsync(PanGlossInvoker invoker, params string[] words)
    {
        var outcome = await invoker.RunAsync(new PanGlossRequest.Batch(_cache.ProjectId.Path, words,
            TimeSpan.FromSeconds(10)), "stems per word", CancellationToken.None);
        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        return BatchTsvParser.Parse(completed.Output).ToDictionary(row => row.Word, row => row.Outcome);
    }
}
