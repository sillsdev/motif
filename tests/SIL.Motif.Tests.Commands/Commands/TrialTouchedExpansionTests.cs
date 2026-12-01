using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

/// <summary>
/// Pins how <c>--touched</c> follows an edited inflection class, slot, feature or phonological rule to the words
/// whose stored reading uses it, the way Hermit Crab applies each (HCLoader.cs; ADR 0037).
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class TrialTouchedExpansionTests(PristineProjectFixture pristine)
{
    private static AssessmentWordResult Word(string word, string form, Guid? allomorph = null, Guid? info = null) =>
        new(word, "analysed", false, "Search completed", 1, null)
        {
            StoredAnalyses =
            [
                new ParserReading([new ParserReadingMorph(form, "y", "v", null, false, null)
                    { AllomorphId = allomorph?.ToString(), GrammaticalInfoId = info?.ToString() }])
                {
                    StoredAnalysisId = "analysis-" + word, StoredAnalysisOpinion = ReadingGrade.Approved,
                },
            ],
        };

    private static Proposal ProposalOf(params Guid[] targets) => new(new Dictionary<string, string> { ["lexicon"] = "1.0" },
        CanonicalId.Mint("proposal/"), null,
        targets.Select(target => new OperationEnvelope(CanonicalId.Mint("op/"), "lexicon/entry.set", target: CanonicalId.FromGuid(target))).ToArray());

    private static TrialTouchedWords.Reach Reach(LcmCache cache, Guid id)
    {
        var reach = new TrialTouchedWords.Reach();
        Assert.Null(TrialTouchedWords.Expand(cache, id, reach));
        return reach;
    }

    private static void Edit(LcmCache cache, Action change) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, change);

    private (LcmCache Cache, IPartOfSpeech Pos, IMoStemMsa FirstMsa, IMoStemMsa SecondMsa, ILexEntry First) Open()
    {
        var cache = pristine.NewScratch();
        var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var first = entries.GetObject(pristine.Seed.FirstEntryId);
        var second = entries.GetObject(pristine.Seed.SecondEntryId);
        return (cache, cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId),
            first.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First(), second.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First(), first);
    }

    [Fact]
    public void AnInflectionClassReachesItsStemsAllomorphsSubclassesAncestorsAndThePartOfSpeechDefault()
    {
        var (cache, pos, firstMsa, secondMsa, first) = Open();
        using var _ = cache;
        IMoInflClass parent = null!, child = null!;
        IMoAffixAllomorph alternate = null!;
        Edit(cache, () =>
        {
            var factory = cache.ServiceLocator.GetInstance<IMoInflClassFactory>();
            parent = factory.Create();
            pos.InflectionClassesOC.Add(parent);
            child = factory.Create();
            parent.SubclassesOC.Add(child);
            firstMsa.InflectionClassRA = child;
            alternate = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            first.AlternateFormsOS.Add(alternate);
            alternate.InflectionClassesRC.Add(parent);
            pos.DefaultInflectionClassRA = child;
        });

        var edited = Reach(cache, child.Guid);
        Assert.Contains(firstMsa.Guid, edited.Infos);
        Assert.Contains(secondMsa.Guid, edited.Infos);
        Assert.Contains(alternate.Guid, edited.Morphs);

        var ancestor = Reach(cache, parent.Guid);
        Assert.Contains(firstMsa.Guid, ancestor.Infos);
        Assert.Contains(alternate.Guid, ancestor.Morphs);

        var words = new[] { Word("stem", "motifa", info: firstMsa.Guid), Word("other", "zzz", info: Guid.NewGuid()) };
        var touched = TrialTouchedWords.Find(ProposalOf(child.Guid), words, null, cache).Value!;
        Assert.Equal(["stem"], touched.Words);
        var report = Assert.Single(touched.Objects);
        Assert.True(report.Traced);
        Assert.Equal("MoInflClass", report.Kind);
        Assert.Equal(1, report.Words);
    }

    [Fact]
    public void ASlotReachesTheInflectionalAffixesThatFillIt()
    {
        var (cache, pos, _, _, first) = Open();
        using var _ = cache;
        IMoInflAffixSlot slot = null!, empty = null!;
        IMoInflAffMsa affix = null!;
        Edit(cache, () =>
        {
            slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(slot);
            empty = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            pos.AffixSlotsOC.Add(empty);
            affix = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            first.MorphoSyntaxAnalysesOC.Add(affix);
            affix.SlotsRC.Add(slot);
        });

        Assert.Equal([affix.Guid], Reach(cache, slot.Guid).Infos);
        Assert.True(Reach(cache, empty.Guid).IsEmpty);
        var touched = TrialTouchedWords.Find(ProposalOf(slot.Guid), [Word("filled", "pa", info: affix.Guid), Word("no", "x", info: Guid.NewGuid())], null, cache).Value!;
        Assert.Equal(["filled"], touched.Words);
    }

    [Fact]
    public void AFeatureAndItsValueReachTheMsasWhoseFeatureStructuresUseThemAndAnUnusedOneIsNotTraced()
    {
        var (cache, _, firstMsa, _, _) = Open();
        using var _ = cache;
        IFsClosedFeature feature = null!, unused = null!;
        IFsSymFeatVal value = null!;
        Edit(cache, () =>
        {
            var system = cache.LangProject.MsFeatureSystemOA;
            feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(feature);
            value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(value);
            unused = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(unused);
            var structure = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            firstMsa.MsFeaturesOA = structure;
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            spec.ValueRA = value;
        });

        Assert.Equal([firstMsa.Guid], Reach(cache, feature.Guid).Infos);
        Assert.Equal([firstMsa.Guid], Reach(cache, value.Guid).Infos);
        Assert.Equal("FsClosedFeature", TrialTouchedWords.Expand(cache, unused.Guid, new TrialTouchedWords.Reach()));
        var touched = TrialTouchedWords.Find(ProposalOf(feature.Guid, unused.Guid), [Word("marked", "motifa", info: firstMsa.Guid)], null, cache).Value!;
        Assert.Equal(["marked"], touched.Words);
        Assert.Equal([true, false], touched.Objects.Select(edited => edited.Traced));
        Assert.Equal("FsClosedFeature", Assert.Single(touched.Unexpanded).Kind);
    }

    [Fact]
    public void APhonologicalRuleReachesTheWordsWhoseMorphsSpellItsInputSegments()
    {
        var (cache, _, _, _, _) = Open();
        using var _ = cache;
        IPhRegularRule rule = null!, epenthesis = null!;
        Edit(cache, () =>
        {
            var set = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
            if (set is null)
            {
                set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            }
            var segments = new List<IPhPhoneme>();
            foreach (var letter in new[] { "k", "q" })
            {
                var phoneme = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(cache.DefaultVernWs, letter);
                segments.Add(phoneme);
            }
            rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            var input = cache.ServiceLocator.GetInstance<IPhSimpleContextSegFactory>().Create();
            rule.StrucDescOS.Add(input);
            input.FeatureStructureRA = segments[0];
            epenthesis = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(epenthesis);
            var side = cache.ServiceLocator.GetInstance<IPhSegRuleRHSFactory>().Create();
            epenthesis.RightHandSidesOS.Add(side);
            var right = cache.ServiceLocator.GetInstance<IPhSimpleContextSegFactory>().Create();
            side.RightContextOA = right;
            right.FeatureStructureRA = segments[1];
        });

        Assert.Equal(["k"], Reach(cache, rule.Guid).Segments);
        Assert.Equal(["q"], Reach(cache, epenthesis.Guid).Segments);
        var words = new[] { Word("a", "taka"), Word("b", "tata"), Word("c", "-kwa"), Word("d", "taqa") };
        var touched = TrialTouchedWords.Find(ProposalOf(rule.Guid, epenthesis.Guid), words, null, cache).Value!;
        Assert.Equal(["a", "c", "d"], touched.Words);
        Assert.Equal([2, 1], touched.Objects.Select(edited => edited.Words));
        Assert.Equal(["a", "c"], touched.Objects[0].Examples);
        Assert.Equal(3, touched.Report().Added);
        Assert.Equal(2, touched.Report().Objects.Count);
    }

    [Fact]
    public void AnObjectsExamplesAreCappedButItsWordCountIsNot()
    {
        var (cache, _, firstMsa, _, _) = Open();
        using var _ = cache;
        var words = Enumerable.Range(0, 25).Select(i => Word("w" + i, "motifa", info: firstMsa.Guid)).ToArray();
        var edited = Assert.Single(TrialTouchedWords.Find(ProposalOf(firstMsa.Guid), words, null, cache).Value!.Objects);
        Assert.Equal(25, edited.Words);
        Assert.Equal(TrialTouchedWords.ExampleCap, edited.Examples.Count);
        Assert.Equal("w0", edited.Examples[0]);
    }

    [Fact]
    public void AnUnaskedCapIsSplitRoundRobinAcrossTheEditedObjectsAndReportsWhatItCut()
    {
        var (cache, _, firstMsa, secondMsa, _) = Open();
        using var _ = cache;
        var words = Enumerable.Range(0, 10).Select(i => Word("f" + i, "x", info: firstMsa.Guid))
            .Concat(Enumerable.Range(0, 10).Select(i => Word("s" + i, "x", info: secondMsa.Guid))).ToArray();
        var touched = TrialTouchedWords.Find(ProposalOf(firstMsa.Guid, secondMsa.Guid), words, null, cache, cap: 6).Value!;
        Assert.Equal(6, touched.Words.Count);
        Assert.Equal(["f0", "f1", "f2", "s0", "s1", "s2"], touched.Words);
        Assert.Equal(20, touched.Matched);
        Assert.Equal([7, 7], touched.Objects.Select(edited => edited.NotAdded));
        Assert.Equal(6, touched.Report().Cap);
        Assert.Contains("--touched adds up to " + TrialTouchedWords.Cap, touched.Describe());
        Assert.Contains("affix templates", touched.Describe());
        Assert.Equal(TrialTouchedWords.NotTraced, touched.Report().NotTraced);
    }

    [Fact]
    public void TouchedAndNoTouchedTogetherAreRefused()
    {
        var refused = TrialWorkflow.Enqueue(
            new EnqueueTrialRequest("missing.fwdata", "0", "proposal/x", Words: ["a"]) { Touched = true, NoTouched = true },
            Path.GetTempPath(), null, BaselineMode.BestEffort, CancellationToken.None);
        Assert.Equal(RefusalCodes.TrialTouchedContradiction, refused.Refusal!.Code);
        Assert.Contains("--no-touched", refused.Refusal.Message);
    }
}
