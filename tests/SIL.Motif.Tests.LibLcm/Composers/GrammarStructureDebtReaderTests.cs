using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GrammarStructureDebtReaderTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();
    public void Dispose() => _cache.Dispose();

    [Fact]
    public void CountsProhibitionsDisabledOnesDuplicateAnalysesAndAlternatesAddedToAProject()
    {
        var before = GrammarStructureDebtReader.Read(_cache);
        var entry = _cache.LangProject.LexDbOA.Entries.First();
        var duplicateBefore = before.DuplicateMsas;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var factory = _cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>();
            var live = factory.Create();
            var disabled = factory.Create();
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(live);
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(disabled);
            disabled.Disabled = true;
            var msas = _cache.ServiceLocator.GetInstance<IMoUnclassifiedAffixMsaFactory>();
            entry.MorphoSyntaxAnalysesOC.Add(msas.Create());
            entry.MorphoSyntaxAnalysesOC.Add(msas.Create());
        });

        var after = GrammarStructureDebtReader.Read(_cache);

        Assert.Equal(before.AdhocProhibitions + 2, after.AdhocProhibitions);
        Assert.Equal(before.DisabledAdhocProhibitions + 1, after.DisabledAdhocProhibitions);
        Assert.True(after.DuplicateMsas >= duplicateBefore + 1, "two equal unclassified affix analyses on one entry are one duplicate");
        Assert.True(after.EntriesWithDuplicateMsas >= before.EntriesWithDuplicateMsas);
        Assert.Equal(before.Lexemes, after.Lexemes);
    }

    [Fact]
    public void TheProgressCountsGiveAdHocRulesTheirOwnCountAsStructureDebtDoes()
    {
        var before = ProgressEventFacts.Count(_cache)!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var factory = _cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>();
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(factory.Create());
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(factory.Create());
        });

        var after = ProgressEventFacts.Count(_cache)!;

        Assert.Equal(2, after.AdHocRules - before.AdHocRules);
        Assert.Equal(before.MorphRules, after.MorphRules);
        Assert.Equal(GrammarStructureDebtReader.Read(_cache).AdhocProhibitions, after.AdHocRules);
    }
}
