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

[Collection(LcmCacheParallelCollections.Group3)]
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

        var (findings, coverage) = GuideFrameCheck.Compare(GuideFrame.Parse([]), objects);

        var json = JsonSerializer.Serialize(new { findings, coverage });
        Assert.True(json.Length < 2048, json.Length.ToString());
        Assert.Equal(500, Assert.Single(findings).Count);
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
