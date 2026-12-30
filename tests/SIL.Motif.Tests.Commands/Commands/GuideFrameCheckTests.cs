using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class GuideFrameCheckTests(PristineProjectFixture pristine)
{
    private static GuideFrameObject E(string kind, string name) => new(kind, name);

    [Fact]
    public void TheFrameIsCheckedAgainstTheObjectsByKindAndName()
    {
        GuideFrameObject[] objects = [E("word class", "Noun"), E("word class", "Verb"), E("slot", "Number"), E("class", "A")];
        var frame = GuideFrame.Parse(["- Noun (word class)", "- Number (slot)", "- A (class)", "- Ghost (class)", "- Noun (slot)"]);

        var (findings, coverage) = GuideFrameCheck.Compare(frame, objects);

        var unnamed = Assert.Single(findings, item => item.Code == GdrSyncCodes.FrameObjectUnnamed);
        Assert.Equal(("word class", 1, "Verb"), (unnamed.Kind, unnamed.Count, string.Join(",", unnamed.Subjects)));
        var orphans = findings.Where(item => item.Code == GdrSyncCodes.FrameEntryNoObject).OrderBy(item => item.Kind).ToArray();
        Assert.Equal([("class", "Ghost"), ("slot", "Noun")], orphans.Select(item => (item.Kind!, item.Subjects.Single())));
        Assert.Equal(3, findings.Count);
        Assert.Contains(coverage, item => item is { Kind: "Frame word class", Objects: 2, Covered: 1 });
        Assert.Contains(coverage, item => item is { Kind: "Frame slot", Objects: 1, Covered: 1 });
        Assert.Contains(coverage, item => item is { Kind: "Frame phoneme", Objects: 0, Covered: 0 });
    }

    [Fact]
    public void AFrameThatNamesEveryObjectAndNothingElseIsClean()
    {
        var (findings, _) = GuideFrameCheck.Compare(GuideFrame.Parse(["- Noun (word class)", "Some prose."]), [E("word class", "Noun")]);

        Assert.Empty(findings);
    }

    [Fact]
    public void AGuideWithNoFrameOverAGrammarWithObjectsGivesOneFinding()
    {
        var (findings, coverage) = GuideFrameCheck.Compare(null, [E("word class", "Noun"), E("slot", "Number")]);

        var finding = Assert.Single(findings);
        Assert.Equal((GdrSyncCodes.FrameMissing, 2), (finding.Code, finding.Count));
        Assert.Empty(coverage);
        Assert.Empty(GuideFrameCheck.Compare(null, []).Findings);
    }

    [Fact]
    public void TheReportStaysSmallForAGrammarWithManyObjects()
    {
        var objects = Enumerable.Range(0, 500).Select(index => E("phoneme", "p" + index)).ToArray();

        var (findings, coverage) = GuideFrameCheck.Compare(GuideFrame.Parse(Array.Empty<string>()), objects);

        var json = JsonSerializer.Serialize(new { findings, coverage });
        Assert.True(json.Length < 2048, json.Length.ToString());
        Assert.Equal(500, Assert.Single(findings).Count);
    }

    private static GuideFrameTemplate T(string name, params string[] slots) => new(name, "Noun", slots);

    private static IReadOnlyList<GdrSyncFinding> Order(string[] bullets, params GuideFrameTemplate[] templates) =>
        GuideFrameCheck.SlotOrder(GuideFrame.Parse(bullets), templates);

    [Fact]
    public void AFrameThatListsATemplatesSlotsInItsOrderPasses()
    {
        Assert.Empty(Order(["- Possessor (slot)", "- Number (slot)", "- Case (slot)"], T("Noun", "Possessor", "Number", "Case")));
    }

    [Fact]
    public void ASwappedPairIsFoundAndNamesTheTemplateTheOrdersAndTheFirstBulletOutOfPlace()
    {
        var finding = Assert.Single(Order(["- Number (slot)", "- Possessor (slot)", "- Case (slot)"], T("Noun", "Possessor", "Number", "Case")));

        Assert.Equal(GdrSyncCodes.FrameSlotOrder, finding.Code);
        Assert.Contains("template 'Noun'", finding.Message);
        Assert.Contains("Number > Possessor > Case", finding.Message);
        Assert.Contains("Possessor > Number > Case", finding.Message);
        Assert.Contains("'- Number (slot)'", finding.Message);
        Assert.Equal(["Noun", "Possessor", "Number", "Case"], finding.Subjects);
    }

    [Fact]
    public void SlotsTheFrameDoesNotNameAreLeftOutOfTheOrder()
    {
        Assert.Empty(Order(["- Possessor (slot)", "- Case (slot)", "- Other (slot)"], T("Noun", "Possessor", "Number", "Case")));
        Assert.Single(Order(["- Case (slot)", "- Possessor (slot)"], T("Noun", "Possessor", "Number", "Case")));
    }

    [Fact]
    public void ATemplateTheFrameNamesFewerThanTwoSlotsOfIsNotCompared()
    {
        Assert.Empty(Order(["- Number (slot)"], T("Noun", "Possessor", "Number")));
        Assert.Empty(Order(["- Noun (word class)"], T("Noun", "Possessor", "Number")));
        Assert.Empty(GuideFrameCheck.SlotOrder(null, [T("Noun", "Possessor", "Number")]));
        Assert.Empty(Order(["- Number (slot)", "- Possessor (slot)"]));
    }

    [Fact]
    public void TwoTemplatesThatOrderASharedPairDifferentlyGiveAnAdvisoryAndNoBlameOnTheFrame()
    {
        var findings = Order(["- A (slot)", "- B (slot)", "- C (slot)"], T("X", "A", "B", "C"), T("Y", "B", "A"));

        var conflict = Assert.Single(findings);
        Assert.Equal(GdrSyncCodes.FrameSlotConflict, conflict.Code);
        Assert.Equal(["X", "Y", "A", "B"], conflict.Subjects);
        Assert.Contains("no flat order", conflict.Message);
        Assert.Contains("A > B > A", conflict.Message);
    }

    [Fact]
    public void ThreeTemplatesWhoseOrdersFormACycleGiveOneNoteAndAskForNoReordering()
    {
        var findings = Order(["- K (slot)", "- Copular (slot)", "- Plural (slot)"],
            T("T1", "K", "Copular"), T("T2", "Plural", "K"), T("T3", "Copular", "Plural"));

        var cycle = Assert.Single(findings);
        Assert.Equal(GdrSyncCodes.FrameSlotConflict, cycle.Code);
        Assert.Equal(["T1", "T3", "T2", "K", "Copular", "Plural"], cycle.Subjects);
        Assert.Contains("K > Copular > Plural > K", cycle.Message);
        Assert.Contains("not the order of your bullets", cycle.Message);
    }

    [Fact]
    public void TheShortestCycleOfATangleIsTheOneNamed()
    {
        var finding = Assert.Single(Order(["- A (slot)", "- B (slot)", "- C (slot)"],
            T("Long1", "A", "B"), T("Long2", "B", "C"), T("Long3", "C", "A"), T("Short", "B", "A")));

        Assert.Equal(["Long1", "Short", "A", "B"], finding.Subjects);
    }

    [Fact]
    public void TheProposedOrderOfAReorderableFrameSatisfiesEveryTemplate()
    {
        // Following template X alone would leave C after A, which template Y does not allow.
        var findings = Order(["- B (slot)", "- A (slot)", "- C (slot)"], T("X", "A", "B"), T("Y", "C", "A"));

        Assert.Equal(2, findings.Count);
        Assert.All(findings, item =>
        {
            Assert.Equal(GdrSyncCodes.FrameSlotOrder, item.Code);
            Assert.Contains("C > A > B", item.Message);
        });
    }

    [Fact]
    public void ASlotListedTwiceInTheFrameIsComparedOnceAtItsFirstPlace()
    {
        Assert.Empty(Order(["- A (slot)", "- B (slot)", "- A (slot)"], T("X", "A", "B")));
        Assert.Single(Order(["- B (slot)", "- A (slot)", "- B (slot)"], T("X", "A", "B")));
    }

    [Fact]
    public void ManyBadTemplatesGiveAtMostTenFindings()
    {
        var templates = Enumerable.Range(0, 30).Select(index => T("T" + index, "a" + index, "b" + index)).ToArray();
        var bullets = templates.SelectMany(item => new[] { $"- {item.Slots[1]} (slot)", $"- {item.Slots[0]} (slot)" }).ToArray();

        var findings = Order(bullets, templates);

        Assert.Equal(10, findings.Count);
        Assert.Equal(21, findings[^1].Count);
    }

    [Fact]
    public void TheCheckReadsTemplateSlotsFromTheProjectInWordOrder()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            Seed(cache);
            var services = cache.ServiceLocator;
            var noun = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().Single();
            IMoInflAffixSlot Slot(string name, bool optional)
            {
                var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                noun.AffixSlotsOC.Add(slot);
                slot.Name.set_String(cache.DefaultAnalWs, name);
                slot.Optional = optional;
                return slot;
            }
            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            noun.AffixTemplatesOS.Add(template);
            template.Name.set_String(cache.DefaultAnalWs, "Noun template");
            template.PrefixSlotsRS.Add(Slot("Inner", false));
            template.PrefixSlotsRS.Add(Slot("Outer", true));
            template.SuffixSlotsRS.Add(Slot("Suffix", false));
            AddFrame(cache, "Frame", "- Inner (slot)", "- Outer (slot)", "- Suffix (slot)");
        });

        var finding = Assert.Single(GuideFrameCheck.Check(cache).Findings, item => item.Code == GdrSyncCodes.FrameSlotOrder);
        Assert.Equal(["Noun template", "Outer", "Inner", "Suffix"], finding.Subjects);
    }

    private static void Seed(LcmCache cache)
    {
        var services = cache.ServiceLocator;
        var ws = cache.DefaultAnalWs;
        var noun = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.OfType<IPartOfSpeech>().Single();
        noun.Name.set_String(ws, "Noun");
        var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
        noun.SubPossibilitiesOS.Add(verb);
        verb.Name.set_String(ws, "Verb");
        var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
        noun.AffixSlotsOC.Add(slot);
        slot.Name.set_String(ws, "Number");
        foreach (var name in new[] { "A", "B", "C" })
        {
            var item = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(item);
            item.Name.set_String(ws, name);
        }
        var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
        cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
        var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
        set.PhonemesOC.Add(phoneme);
        phoneme.Name.set_String(ws, "voiceless velar stop");
        var code = services.GetInstance<IPhCodeFactory>().Create();
        phoneme.CodesOS.Add(code);
        code.Representation.set_String(ws, "k");
        var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
        cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
        var value = services.GetInstance<IFsSymFeatValFactory>().Create();
        feature.ValuesOC.Add(value);
        value.Abbreviation.set_String(ws, "PL");
    }

    private static void AddFrame(LcmCache cache, string title, params string[] bullets)
    {
        var services = cache.ServiceLocator;
        var list = services.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GdrReader.ListName, cache.DefaultAnalWs);
        var record = services.GetInstance<ICmPossibilityFactory>().Create();
        list.PossibilitiesOS.Add(record);
        record.Name.set_String(cache.DefaultAnalWs, title);
        record.Abbreviation.set_String(cache.DefaultAnalWs, "GDR-1");
        record.DiscussionOA = services.GetInstance<IStTextFactory>().Create();
        foreach (var bullet in bullets)
        {
            var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            record.DiscussionOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(bullet, cache.DefaultAnalWs);
        }
    }

    [Fact]
    public void TheCheckReadsTheFrameAndTheObjectsFromTheProject()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            Seed(cache);
            AddFrame(cache, "Frame", "- Noun (word class)", "- Verb (word class)", "- Number (slot)", "- A (class)", "- B (class)",
                "- k (phoneme)", "- Tense (gloss)");
        });

        var (findings, _) = GuideFrameCheck.Check(cache);

        var unnamed = findings.Where(item => item.Code == GdrSyncCodes.FrameObjectUnnamed)
            .ToDictionary(item => item.Kind!, item => item.Subjects.ToArray());
        Assert.Equal(["C"], unnamed["class"]);
        Assert.Equal(["PL"], unnamed["gloss"]);
        Assert.Equal(2, unnamed.Count);
        var orphan = Assert.Single(findings, item => item.Code == GdrSyncCodes.FrameEntryNoObject);
        Assert.Equal(("gloss", "Tense"), (orphan.Kind, string.Join(",", orphan.Subjects)));
    }

    [Fact]
    public void APhonemeIsNamedByItsNameOrByAnyOfItsCodes()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            Seed(cache);
            AddFrame(cache, "Frame", "- k (phoneme)");
        });
        Assert.DoesNotContain(GuideFrameCheck.Check(cache).Findings, item => item.Kind == "phoneme");

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Single(item => item.Name.get_String(cache.DefaultAnalWs).Text == GdrReader.ListName)
                .PossibilitiesOS[0].DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single().Contents =
                TsStringUtils.MakeString("- voiceless velar stop (phoneme)", cache.DefaultAnalWs));
        Assert.DoesNotContain(GuideFrameCheck.Check(cache).Findings, item => item.Kind == "phoneme");
    }

    [Fact]
    public void APhonemeNamedWithADashIsMatchedWhenBulletedAndUnnamedWhenBulletIsBare()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var ws = cache.DefaultAnalWs;
            var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            phoneme.Name.set_String(ws, "-");
            var code = services.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(ws, "-");
            AddFrame(cache, "Frame", "- - (phoneme)");
        });

        var (matchedFindings, matchedCoverage) = GuideFrameCheck.Check(cache);
        Assert.DoesNotContain(matchedFindings, item => item.Kind == "phoneme");
        Assert.Contains(matchedCoverage, item => item is { Kind: "Frame phoneme", Objects: 1, Covered: 1 });

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Single(item => item.Name.get_String(cache.DefaultAnalWs).Text == GdrReader.ListName)
                .PossibilitiesOS[0].DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single().Contents =
                TsStringUtils.MakeString("- (phoneme)", cache.DefaultAnalWs));

        var (unnamedFindings, unnamedCoverage) = GuideFrameCheck.Check(cache);
        var unnamed = Assert.Single(unnamedFindings, item => item.Kind == "phoneme");
        Assert.Equal((GdrSyncCodes.FrameObjectUnnamed, "-"), (unnamed.Code, Assert.Single(unnamed.Subjects)));
        Assert.Contains(unnamedCoverage, item => item is { Kind: "Frame phoneme", Objects: 1, Covered: 0 });

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var paragraph = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances()
                .Single(item => item.Name.get_String(cache.DefaultAnalWs).Text == GdrReader.ListName)
                .PossibilitiesOS[0].DiscussionOA.ParagraphsOS.OfType<IStTxtPara>().Single();
            var rules = TsStringUtils.MakePropsBldr();
            rules.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, "Bulleted List");
            paragraph.StyleRules = rules.GetTextProps();
        });

        var (styledFindings, styledCoverage) = GuideFrameCheck.Check(cache);
        Assert.DoesNotContain(styledFindings, item => item.Kind == "phoneme");
        Assert.Contains(styledCoverage, item => item is { Kind: "Frame phoneme", Objects: 1, Covered: 1 });
    }

    [Fact]
    public void ASectionUnderTheFrameCountsAsTheFrame()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            Seed(cache);
            AddFrame(cache, "Frame");
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Single(item => item.Name.get_String(cache.DefaultAnalWs).Text == GdrReader.ListName);
            var section = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS[0].SubPossibilitiesOS.Add(section);
            section.Name.set_String(cache.DefaultAnalWs, "Word classes");
            section.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("- Noun (word class)", cache.DefaultAnalWs);
        });

        var frame = GdrSyncChecker.ReadFrame(cache);

        Assert.Equal([new GuideFrameEntry("word class", "Noun")], frame!.Entries);
    }

    [Fact]
    public void ARecordNotTitledFrameIsNotTheFrame()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => AddFrame(cache, "Plural", "- Noun (word class)"));

        Assert.Null(GdrSyncChecker.ReadFrame(cache));
    }
}
