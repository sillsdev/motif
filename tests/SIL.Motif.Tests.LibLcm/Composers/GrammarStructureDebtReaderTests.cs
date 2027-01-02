using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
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

    [Fact]
    public void ReadItemsReportsSharedGlossesWithDistinctEntriesAndNfcNfdFolding()
    {
        var category = _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        ILexEntry alpha = null!, beta = null!, gamma = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            alpha = AddStem(category, "zeta", "caf\u00e9");
            beta = AddStem(category, "alpha", "cafe\u0301");
            gamma = AddStem(category, "mid", "   ");
            var senseFactory = _cache.ServiceLocator.GetInstance<ILexSenseFactory>();
            var duplicateSense = senseFactory.Create();
            alpha.SensesOS.Add(duplicateSense);
            duplicateSense.Gloss.set_String(_cache.DefaultAnalWs, "caf\u00e9");
            var secondShared = AddStem(category, "bword", "tree");
            var firstShared = AddStem(category, "aword", "tree");
            var thirdShared = AddStem(category, "cword", "tree");
            _ = (gamma, secondShared, firstShared, thirdShared);
        });

        var report = GrammarStructureDebtReader.ReadItems(_cache, "Synthetic");

        Assert.Equal(GrammarStructureDebtSchema.Id, report.Schema);
        var tree = Assert.Single(report.SharedGlosses, item => item.Gloss == "tree");
        Assert.Equal(3, tree.EntryCount);
        Assert.Equal(["aword", "bword", "cword"], tree.Entries.Select(entry => entry.Headword).ToArray());
        var cafe = Assert.Single(report.SharedGlosses, item => item.Gloss == "caf\u00e9");
        Assert.Equal(2, cafe.EntryCount);
        Assert.Equal([CanonicalId.FromGuid(beta.Guid).Value, CanonicalId.FromGuid(alpha.Guid).Value],
            cafe.Entries.Select(entry => entry.EntryId).ToArray());
        Assert.Equal(report.SharedGlosses.Count, report.Counts.SharedGlosses);
        Assert.Equal("tree", report.SharedGlosses[0].Gloss);
        Assert.Equal(Math.Round((double)report.Counts.Entries / report.Counts.DistinctGlosses, 3), report.Counts.EntriesPerGloss);
    }

    [Fact]
    public void ReadItemsReportsOneMemberInflectionClassesCountingDistinctEntriesAndSubclasses()
    {
        var category = _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        IMoInflClass solo = null!, empty = null!, crowded = null!, parentSolo = null!, childSolo = null!;
        ILexEntry soloEntry = null!, subclassEntry = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            solo = AddClass(category, "Solo");
            empty = AddClass(category, "Empty");
            crowded = AddClass(category, "Crowded");
            parentSolo = AddClass(category, "Parent");
            childSolo = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            parentSolo.SubclassesOC.Add(childSolo);
            childSolo.Name.set_String(_cache.DefaultAnalWs, "Child");

            soloEntry = AddStem(category, "solo", "one");
            soloEntry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().InflectionClassRA = solo;
            var dupMsa = _cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            soloEntry.MorphoSyntaxAnalysesOC.Add(dupMsa);
            dupMsa.PartOfSpeechRA = category;
            dupMsa.InflectionClassRA = solo;

            var c1 = AddStem(category, "c1", "two");
            var c2 = AddStem(category, "c2", "three");
            c1.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().InflectionClassRA = crowded;
            c2.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().InflectionClassRA = crowded;

            subclassEntry = AddStem(category, "sub", "four");
            subclassEntry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().InflectionClassRA = childSolo;
        });

        var report = GrammarStructureDebtReader.ReadItems(_cache, "Synthetic");

        Assert.Equal(3, report.Counts.OneMemberInflectionClasses);
        Assert.Equal(["Child", "Parent", "Solo"], report.OneMemberClasses.Select(item => item.ClassName).ToArray());
        var soloItem = report.OneMemberClasses.Single(item => item.ClassId == CanonicalId.FromGuid(solo.Guid).Value);
        Assert.Equal(CanonicalId.FromGuid(soloEntry.Guid).Value, soloItem.EntryId);
        Assert.Equal("solo", soloItem.Headword);
        Assert.False(string.IsNullOrEmpty(soloItem.Category));
        var parentItem = report.OneMemberClasses.Single(item => item.ClassId == CanonicalId.FromGuid(parentSolo.Guid).Value);
        Assert.Equal(CanonicalId.FromGuid(subclassEntry.Guid).Value, parentItem.EntryId);
        Assert.DoesNotContain(report.OneMemberClasses, item => item.ClassId == CanonicalId.FromGuid(empty.Guid).Value);
        Assert.DoesNotContain(report.OneMemberClasses, item => item.ClassId == CanonicalId.FromGuid(crowded.Guid).Value);
    }

    [Fact]
    public void ReadItemsReportsAllClasslessEntriesWithoutTopCapAndIsDeterministic()
    {
        var category = _cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var inflectionClass = AddClass(category, "Class A");
            var suffixType = _cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
            var affix = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(suffixType,
                TsStringUtils.MakeString("ba", _cache.DefaultVernWs), "pl",
                SandboxGenericMSA.Create(MsaType.kInfl, category));
            ((IMoAffixAllomorph)affix.LexemeFormOA!).InflectionClassesRC.Add(inflectionClass);

            for (var index = 12; index >= 0; index--)
                AddStem(category, $"u{index:D2}", $"g{index:D2}");

            var tagged = AddStem(category, "tagged", "tg");
            tagged.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().InflectionClassRA = inflectionClass;
        });

        var first = GrammarStructureDebtReader.ReadItems(_cache, "Synthetic");
        var second = GrammarStructureDebtReader.ReadItems(_cache, "Synthetic");

        Assert.True(first.Counts.ClasslessEntries > OverviewMeasureLimits.TopWords);
        Assert.Equal(first.Counts.ClasslessEntries, first.ClasslessEntries.Count);
        Assert.DoesNotContain(first.ClasslessEntries, item => item.Headword == "tagged");
        Assert.All(first.ClasslessEntries, item => Assert.Equal(1, item.RestrictedAffixes));
        Assert.Equal(first.ClasslessEntries.Select(item => item.Headword).OrderBy(name => name, StringComparer.Ordinal),
            first.ClasslessEntries.Select(item => item.Headword));
        Assert.Equal(ProjectionJson.Serialize(first), ProjectionJson.Serialize(second));
    }

    [Fact]
    public void ReadItemsReturnsEmptyListsWhenProjectHasNoDebt()
    {
        var report = GrammarStructureDebtReader.ReadItems(_cache, "Clean");

        Assert.Equal(0, report.Counts.SharedGlosses);
        Assert.Equal(0, report.Counts.OneMemberInflectionClasses);
        Assert.Equal(0, report.Counts.ClasslessEntries);
        Assert.Empty(report.SharedGlosses);
        Assert.Empty(report.OneMemberClasses);
        Assert.Empty(report.ClasslessEntries);
    }

    private ILexEntry AddStem(IPartOfSpeech category, string form, string gloss)
    {
        var stemType = _cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
        return _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(stemType,
            TsStringUtils.MakeString(form, _cache.DefaultVernWs), gloss,
            SandboxGenericMSA.Create(MsaType.kStem, category));
    }

    private IMoInflClass AddClass(IPartOfSpeech category, string name)
    {
        var inflectionClass = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
        category.InflectionClassesOC.Add(inflectionClass);
        inflectionClass.Name.set_String(_cache.DefaultAnalWs, name);
        return inflectionClass;
    }
}
