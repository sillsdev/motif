using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Cases where an operation changes words through an object it does not name, so a mark that is too small loses a word.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AffectedMarksUnderMarkingTests(PristineProjectFixture pristine)
{
    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static OperationEnvelope Op(string kind, Guid? target = null, Guid? entity = null, object? after = null) => new(
        CanonicalId.Mint("op/"), kind, entityId: entity is { } created ? CanonicalId.FromGuid(created) : null,
        target: target is { } existing ? CanonicalId.FromGuid(existing) : null,
        after: after is null ? null : JsonSerializer.SerializeToElement(after));

    private static void Edit(LcmCache cache, Action change) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, change);

    private static OperationMarks Single(AffectedMarks marks) => Assert.Single(marks.Operations);

    private static IEnumerable<(string Kind, string? Id, bool Absent)> Flat(IReadOnlyList<MarkedObject> objects) =>
        objects.Select(item => (item.Kind, item.Id, item.MayBeAbsent));

    // The documented order of a query's objects: wire kind, then id text, both ordinal.
    private static IEnumerable<(string Kind, string? Id, bool Absent)> Sorted(params (string Kind, string? Id, bool Absent)[] expected) =>
        expected.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal);

    [Fact]
    public void MovingASenseToAnotherEntryMarksTheOldEntryTheNewEntryAndTheSensesAnalysis()
    {
        using var cache = pristine.NewScratch();
        var (first, second) = (pristine.Seed.FirstEntryId, pristine.Seed.SecondEntryId);

        var marks = Single(AffectedMarks.Compute([Op("lexical/lexSense/moveToEntry", pristine.Seed.FirstSenseId,
            after: new { entry = Id(second), fromEntry = Id(first), deleteMsa = (string?)null })], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Equal(Sorted(("root", first.ToString("D"), false), ("root", second.ToString("D"), false)),
            Flat(marks.Query!.Before));
        Assert.Equal(Flat(marks.Query.Before), Flat(marks.Query.After));
    }

    [Fact]
    public void ASenseEditOnlyAGlossOrNoteTouchesIsInertAndAnyOtherFieldMarksItsOwner()
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([
            Op("lexical/lexSense/setGloss", pristine.Seed.FirstSenseId, after: new { ws = "x", text = "y" }),
            Op("lexical/lexSense/setMorphoSyntaxAnalysis", pristine.Seed.FirstSenseId, after: new { value = Id(Guid.NewGuid()) }),
        ], cache, cache);

        Assert.Equal(OperationDisposition.Inert, marks.Operations[0].Disposition);
        Assert.Equal(OperationDisposition.Marked, marks.Operations[1].Disposition);
    }

    [Fact]
    public void CreatingTheFirstCompoundRuleMarksTheDefaultCompoundingRulesItRemovesOnBothSides()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoEndoCompound rule = null!;
        Edit(after, () =>
        {
            rule = after.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
            after.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moMorphData/createCompoundRule",
            after.LangProject.MorphologicalDataOA.Guid, rule.Guid)], before, after));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Equal(Sorted(("compound-default", (string?)null, false), ("compound-rule", rule.Guid.ToString("D"), true)),
            Flat(marks.Query!.Before));
        Assert.Equal(Sorted(("compound-default", (string?)null, false), ("compound-rule", rule.Guid.ToString("D"), false)),
            Flat(marks.Query.After));
    }

    [Fact]
    public void DeletingTheLastCompoundRuleMarksTheDefaultCompoundingRulesItRestores()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoEndoCompound rule = null!;
        Edit(before, () =>
        {
            rule = before.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
            before.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moCompoundRule/delete", rule.Guid)], before, after));

        Assert.Contains(("compound-default", (string?)null, false), Flat(marks.Query!.Before));
        Assert.Contains(("compound-default", (string?)null, false), Flat(marks.Query.After));
    }

    private (IMoStemName Name, IMoDerivAffMsa Affix) StemNameRequiredByASuffix(LcmCache cache, bool withRegion)
    {
        IMoStemName name = null!;
        IMoDerivAffMsa affix = null!;
        Edit(cache, () =>
        {
            name = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId).StemNamesOC.Add(name);
            affix = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId).MorphoSyntaxAnalysesOC.Add(affix);
            affix.FromStemNameRA = name;
            if (withRegion) name.RegionsOC.Add(cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create());
        });
        return (name, affix);
    }

    [Fact]
    public void GivingAStemNameItsFirstRegionMarksTheAffixThatRequiresItEvenWhenNoAllomorphUsesIt()
    {
        using var cache = pristine.NewScratch();
        var (name, affix) = StemNameRequiredByASuffix(cache, withRegion: true);
        var region = name.RegionsOC.First();

        var marks = Single(AffectedMarks.Compute([Op("grammar/moStemName/createRegions", name.Guid, region.Guid)], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(("affix", affix.Guid.ToString("D"), false), Flat(marks.Query!.Before));
        Assert.Contains(("affix", affix.Guid.ToString("D"), false), Flat(marks.Query.After));
    }

    [Fact]
    public void EmptyingTheLastRegionOfAStemNameMarksTheAffixThatRequiresIt()
    {
        using var cache = pristine.NewScratch();
        var (name, affix) = StemNameRequiredByASuffix(cache, withRegion: true);
        var region = name.RegionsOC.First();

        var marks = Single(AffectedMarks.Compute([Op("grammar/fsFeatStruc/deleteFeatureSpecs", region.Guid)], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(("affix", affix.Guid.ToString("D"), false), Flat(marks.Query!.Before));
    }

    [Fact]
    public void AStemNameNothingReferencesIsInertWithAReason()
    {
        using var cache = pristine.NewScratch();
        IMoStemName name = null!;
        Edit(cache, () =>
        {
            name = cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId).StemNamesOC.Add(name);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/moStemName/createRegions", name.Guid, Guid.NewGuid())], cache, cache));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Contains("stem name", marks.Reason);
    }

    [Fact]
    public void ChangingAPartOfSpeechsDefaultInflectionClassMarksTheStemsOfTheOldClassBeforeAndTheNewClassAfter()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        IMoInflClass oldDefault = null!, newDefault = null!;
        IPartOfSpeech pos = null!;
        Edit(before, () =>
        {
            pos = before.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            oldDefault = before.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(oldDefault);
            pos.DefaultInflectionClassRA = oldDefault;
        });
        Edit(after, () =>
        {
            var afterPos = after.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            newDefault = after.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            afterPos.InflectionClassesOC.Add(newDefault);
            afterPos.DefaultInflectionClassRA = newDefault;
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/partOfSpeech/setDefaultInflectionClass", pristine.Seed.PartOfSpeechId,
            after: new { value = Id(newDefault.Guid) })], before, after));

        // The stems with no class of their own fall back to the default, so both sides mark them.
        var (first, second) = (pristine.Seed.FirstEntryId.ToString("D"), pristine.Seed.SecondEntryId.ToString("D"));
        Assert.Contains(("root", first, false), Flat(marks.Query!.Before));
        Assert.Contains(("root", second, false), Flat(marks.Query.Before));
        Assert.Contains(("root", first, false), Flat(marks.Query.After));
        Assert.Contains(("root", second, false), Flat(marks.Query.After));
    }

    [Fact]
    public void MovingAPhonologicalRuleMarksItAndEveryRuleItPasses()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (one, two, three) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        void Seed(LcmCache cache, params Guid[] order) => Edit(cache, () =>
        {
            var factory = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>();
            foreach (var guid in order) cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(factory.Create(guid));
        });
        Seed(before, one, two, three);
        Seed(after, two, three, one);

        var marks = Single(AffectedMarks.Compute([Op("grammar/phPhonData/movePhonRules", before.LangProject.PhonologicalDataOA.Guid,
            after: new { member = Id(one) })], before, after));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Equal(new[] { one, two, three }.Select(guid => ("phon-rule", (string?)guid.ToString("D"), false)).OrderBy(item => item.Item2, StringComparer.Ordinal),
            Flat(marks.Query!.Before));
    }

    [Fact]
    public void ANaturalClassAnAffixProcessUsesMarksTheEntryThatOwnsTheProcess()
    {
        using var cache = pristine.NewScratch();
        IPhNaturalClass naturalClass = null!;
        Edit(cache, () =>
        {
            naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            var allomorph = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
            entry.AlternateFormsOS.Add(allomorph);
            var insert = cache.ServiceLocator.GetInstance<IMoInsertNCFactory>().Create();
            allomorph.OutputOS.Add(insert);
            insert.ContentRA = naturalClass;
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/phNaturalClass/createSegments", naturalClass.Guid, Guid.NewGuid())], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(("root", pristine.Seed.SecondEntryId.ToString("D"), false), Flat(marks.Query!.Before));
    }

    [Fact]
    public void ATextEditNamesItsWordsWithTheWritingSystemsWordBreaker()
    {
        using var cache = pristine.NewScratch();
        IStText text = null!;
        Edit(cache, () =>
        {
            text = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            cache.ServiceLocator.GetInstance<ITextFactory>().Create().ContentsOA = text;
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            text.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("sita, mbwa.", cache.DefaultVernWs);
        });

        var marks = Single(AffectedMarks.Compute([Op("system/stText/setParagraphs", text.Guid)], cache, cache));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["mbwa", "sita"], marks.Words);
    }

    // A Text only the after side holds, and the create operation that names its parts.
    private static (OperationEnvelope Create, IStText Contents) NewText(LcmCache after, string words)
    {
        var paragraph = TextParagraph(after, words);
        var contents = (IStText)paragraph.Owner;
        var text = (IText)contents.Owner;
        var create = new OperationEnvelope(CanonicalId.Mint("op/"), "texts/langProject/createTexts",
            entityId: CanonicalId.FromGuid(text.Guid), target: CanonicalId.FromGuid(after.LangProject.Guid),
            after: JsonSerializer.SerializeToElement(new
            {
                contents = Id(contents.Guid), paragraphs = new[] { new { id = Id(paragraph.Guid) } },
            }));
        return (create, contents);
    }

    [Fact]
    public void ANewTextNamesExactlyTheWordsStandingInIt()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (create, _) = NewText(after, "sita mbwa kuku");

        var marks = AffectedMarks.Compute([create], before, after);

        Assert.Equal(OperationDisposition.DirectWords, Single(marks).Disposition);
        var set = AffectedSet.Compute(AffectedSet.Universe(["nyumba"], []), marks, null);
        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["kuku", "mbwa", "sita"], set.Rows.Select(row => row.Form));
    }

    [Fact]
    public void AParagraphAppendedToANewTextNamesOnlyTheTextsWords()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (create, contents) = NewText(after, "sita");
        IStTxtPara appended = null!;
        Edit(after, () =>
        {
            appended = after.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            contents.ParagraphsOS.Add(appended);
            appended.Contents = TsStringUtils.MakeString("mbwa", after.DefaultVernWs);
        });
        var append = new OperationEnvelope(CanonicalId.Mint("op/"), "system/stText/createParagraphs",
            entityId: CanonicalId.FromGuid(appended.Guid), target: CanonicalId.FromGuid(contents.Guid),
            after: JsonSerializer.SerializeToElement(new { }));

        var marks = AffectedMarks.Compute([create, append], before, after);

        Assert.Empty(marks.Unmarkable);
        Assert.Equal(["mbwa", "sita"], marks.DirectWords);
    }

    // An append of one paragraph the after side already holds, and that operation.
    private static OperationEnvelope Appended(LcmCache after, IStText contents, string words)
    {
        IStTxtPara paragraph = null!;
        Edit(after, () =>
        {
            paragraph = after.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            contents.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(words, after.DefaultVernWs);
        });
        return Op(LangProjectTextsAppendOperationKinds.Append, contents.Owner.Guid, after: new
        {
            paragraphs = new[]
            {
                new
                {
                    id = Id(paragraph.Guid), ws = after.WritingSystemFactory.GetStrFromWs(after.DefaultVernWs), text = words,
                    segments = new[] { new { id = CanonicalId.Mint().Value, beginOffset = 0, words = Array.Empty<string>() } },
                },
            },
        });
    }

    [Fact]
    public void AnAppendToATextNamesOnlyTheAppendedWords()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (_, contents) = NewText(after, "sita kuku");

        var marks = Single(AffectedMarks.Compute([Appended(after, contents, "mbwa")], before, after));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["mbwa"], marks.Words);
    }

    [Fact]
    public void WritingToAMotifTextNamesNoWordsAndNeverTheWholeCorpus()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (create, contents) = NewText(after, "sita kuku");
        Edit(after, () =>
        {
            after.LangProject.GenreListOA ??= after.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            ((IText)contents.Owner).GenresRC.Add(after.ServiceLocator.GetInstance<ICmPossibilityFactory>()
                .Create(MotifGenre.Id, after.LangProject.GenreListOA));
        });

        var marks = AffectedMarks.Compute([create, Appended(after, contents, "mbwa")], before, after);
        var set = AffectedSet.Compute(AffectedSet.Universe(["nyumba", "mbwa"], []), marks, null);

        Assert.All(marks.Operations, op => Assert.Equal(OperationDisposition.Inert, op.Disposition));
        Assert.Empty(set.Rows);
        Assert.Null(set.WholeCorpusReason);
    }

    [Fact]
    public void ANewTextBesideAGrammarChangeKeepsTheGrammarChangesOwnMarks()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (create, _) = NewText(after, "sita");
        var grammar = Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId, after: new { ws = "x", text = "y" });
        var alone = AffectedMarks.Compute([grammar], before, after);

        var both = AffectedMarks.Compute([grammar, create], before, after);

        Assert.Empty(both.Unmarkable);
        Assert.Equal(alone.QueriesJson(after: true), both.QueriesJson(after: true));
        Assert.Equal(["sita"], both.DirectWords);
    }

    [Fact]
    public void AGuideSectionEditNamesNoWordsFromItsProseOrFences()
    {
        using var cache = pristine.NewScratch();
        ICmPossibility section = null!;
        IStTxtPara prose = null!, fence = null!;
        Edit(cache, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            cache.LangProject.CheckListsOC.Add(list);
            list.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(GdrSectionSupport.ListName, cache.DefaultAnalWs));
            section = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(section);
            section.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            prose = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(prose);
            prose.Contents = TsStringUtils.MakeString("The dative DAT follows the verb, after Black.", cache.DefaultVernWs);
            fence = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(fence);
            fence.Contents = TsStringUtils.MakeString("```motif\nDAT\n```", cache.DefaultVernWs);
        });

        var marks = Single(AffectedMarks.Compute([Op("text/setParagraphs", section.Guid,
            after: new { field = "CmPossibility.Discussion", order = new[] { Id(prose.Guid), Id(fence.Guid) } })], cache, cache));

        Assert.Empty(marks.Words);
        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
    }

    [Fact]
    public void ANewGuideSectionWithNewParagraphsIsInertAndNeverTriggersWholeCorpus()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var (section, _) = GuideSection(after);
        var create = Op("guide/section/create", after.LangProject.Guid,
            after: new { id = "GDR-1", title = "Word order", ws = "en" });
        var write = Op("text/setParagraphs", section.Guid,
            after: new
            {
                field = "CmPossibility.Discussion",
                order = new string?[] { null },
                changed = new[] { new { index = 0, key = (string?)null, runs = new[] { new { text = "Example kuku mbwa.", ws = "en" } } } },
                removed = Array.Empty<string>(),
                expected = new { },
            });

        var marks = AffectedMarks.Compute([create, write], before, after);
        var set = AffectedSet.Compute(AffectedSet.Universe(["kuku", "mbwa"], []), marks, null);

        Assert.All(marks.Operations, op => Assert.Equal(OperationDisposition.Inert, op.Disposition));
        Assert.Empty(marks.Unmarkable);
        Assert.Empty(marks.DirectWords);
        Assert.Empty(set.Rows);
        Assert.Null(set.WholeCorpusReason);
    }

    [Fact]
    public void AGuideDecisionEditWithAGrammarChangeNeverPullsProseWordsIntoTheAffectedSet()
    {
        using var cache = pristine.NewScratch();
        var (section, _) = GuideSection(cache);
        var grammarEdit = Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId, after: new { ws = "x", text = "y" });
        var decide = Op("text/setParagraphs", section.Guid,
            after: new
            {
                field = "CmPossibility.Discussion",
                order = new string?[] { null },
                changed = new[] { new { index = 0, key = (string?)null, runs = new[] { new { text = "Chose A over B because kuku parses cleanly.", ws = "en" } } } },
                removed = Array.Empty<string>(),
                expected = new { },
            });

        var marks = AffectedMarks.Compute([grammarEdit, decide], cache, cache);
        var screen = new MarkedScreenRun([new MarkedWord("kuku", "no", [], null), new MarkedWord("sita", "no", [], null)], [], null, "canned", 0);
        var set = AffectedSet.Compute(AffectedSet.Universe(["kuku", "sita"], []), marks, screen);

        Assert.Equal(OperationDisposition.Marked, marks.Operations[0].Disposition);
        Assert.Equal(OperationDisposition.Inert, marks.Operations[1].Disposition);
        Assert.Empty(marks.DirectWords);
        Assert.Empty(set.Rows);
        Assert.Null(set.WholeCorpusReason);
    }

    [Fact]
    public void AGuideSectionRichStringEditIsInertAndNeverTriggersWholeCorpus()
    {
        using var cache = pristine.NewScratch();
        var (section, _) = GuideSection(cache);
        var edit = Op("text/setRichString", section.Guid,
            after: new
            {
                field = "CmPossibility.Description",
                ws = "en",
                runs = new[] { new { text = "Notes citing kuku.", ws = "en" } },
                expected = new { text = "", runs = "" },
            });

        var marks = Single(AffectedMarks.Compute([edit], cache, cache));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Empty(marks.Words);
    }

    private (ICmPossibility Section, IStTxtPara Prose) GuideSection(LcmCache cache, Guid? paragraphGuid = null)
    {
        ICmPossibility section = null!;
        IStTxtPara prose = null!;
        Edit(cache, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            cache.LangProject.CheckListsOC.Add(list);
            list.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(GdrSectionSupport.ListName, cache.DefaultAnalWs));
            section = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(section);
            section.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            prose = paragraphGuid is { } guid ? cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(guid)
                : cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(prose);
            prose.Contents = TsStringUtils.MakeString("sita mbwa", cache.DefaultVernWs);
        });
        return (section, prose);
    }

    private static IStTxtPara TextParagraph(LcmCache cache, string words, Guid? paragraphGuid = null)
    {
        IStTxtPara paragraph = null!;
        Edit(cache, () =>
        {
            var text = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            cache.ServiceLocator.GetInstance<ITextFactory>().Create().ContentsOA = text;
            paragraph = paragraphGuid is { } guid ? cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(guid)
                : cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            text.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(words, cache.DefaultVernWs);
        });
        return paragraph;
    }

    [Theory]
    [InlineData("RnGenericRec.Discussion")]
    [InlineData("RnGenericRec.Hypothesis")]
    [InlineData("CmPossibility.Discussion")]
    [InlineData("LexAppendix.Contents")]
    [InlineData("LexDb.Introduction")]
    [InlineData("PhPhonContext.Description")]
    [InlineData("custom:LexEntry.Field notes")]
    public void ParagraphsNoParserReadsMarkNoWords(string field)
    {
        using var cache = pristine.NewScratch();
        var (owner, paragraph) = ProseOwner(cache, field);

        var marks = Single(AffectedMarks.Compute([Op("text/setParagraphs", owner,
            after: NewAndKeptParagraphs(field, paragraph))], cache, cache));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Empty(marks.Words);
    }

    [Theory]
    [InlineData("LexSense.Definition")]
    [InlineData("LexSense.GrammarNote")]
    [InlineData("LexSense.Bibliography")]
    [InlineData("LexEntry.Comment")]
    [InlineData("LexEntry.Bibliography")]
    [InlineData("LexExampleSentence.Example")]
    public void ARichStringNoParserReadsMarksNoWords(string field)
    {
        using var cache = pristine.NewScratch();
        var owner = field.StartsWith("LexSense", StringComparison.Ordinal) ? pristine.Seed.FirstSenseId : pristine.Seed.FirstEntryId;
        if (field.StartsWith("LexExampleSentence", StringComparison.Ordinal))
            Edit(cache, () =>
            {
                var example = cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create();
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId).ExamplesOS.Add(example);
                owner = example.Guid;
            });

        var marks = Single(AffectedMarks.Compute([Op("text/setRichString", owner, after: new
        {
            field,
            ws = "en",
            runs = new[] { new { text = "Notes citing kuku.", ws = "en" } },
            expected = new { text = "", runs = "" },
        })], cache, cache));

        Assert.Equal(OperationDisposition.Inert, marks.Disposition);
        Assert.Empty(marks.Words);
    }

    [Fact]
    public void NotebookParagraphsBesideAGrammarChangeLeaveTheGrammarChangesMarks()
    {
        using var cache = pristine.NewScratch();
        var (record, paragraph) = ProseOwner(cache, "RnGenericRec.Discussion");
        var grammar = Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId, after: new { ws = "x", text = "y" });
        var notebook = Op("text/setParagraphs", record, after: NewAndKeptParagraphs("RnGenericRec.Discussion", paragraph));

        var alone = AffectedMarks.Compute([grammar], cache, cache);
        var both = AffectedMarks.Compute([grammar, notebook], cache, cache);

        Assert.Empty(both.Unmarkable);
        Assert.Empty(both.DirectWords);
        Assert.Equal(alone.QueriesJson(after: true), both.QueriesJson(after: true));
    }

    private static object NewAndKeptParagraphs(string field, Guid kept) => new
    {
        field,
        order = new[] { Id(kept), null },
        changed = new[] { new { index = 1, key = (string?)null, runs = new[] { new { text = "Example kuku.", ws = "en" } } } },
        removed = Array.Empty<string>(),
        expected = new { },
    };

    // The object that owns the field, and one paragraph holding words.
    private (Guid Owner, Guid Paragraph) ProseOwner(LcmCache cache, string field)
    {
        (Guid, Guid) made = default;
        Edit(cache, () =>
        {
            var services = cache.ServiceLocator;
            ICmObject owner;
            Action<IStText> attach;
            switch (field.Split('.')[0])
            {
                case "RnGenericRec":
                    cache.LangProject.ResearchNotebookOA ??= services.GetInstance<IRnResearchNbkFactory>().Create();
                    var record = services.GetInstance<IRnGenericRecFactory>().Create();
                    cache.LangProject.ResearchNotebookOA.RecordsOC.Add(record);
                    owner = record;
                    attach = field.EndsWith("Hypothesis", StringComparison.Ordinal)
                        ? text => record.HypothesisOA = text
                        : text => record.DiscussionOA = text;
                    break;
                case "CmPossibility":
                    var list = services.GetInstance<ICmPossibilityListFactory>().Create();
                    cache.LangProject.CheckListsOC.Add(list);
                    var item = services.GetInstance<ICmPossibilityFactory>().Create();
                    list.PossibilitiesOS.Add(item);
                    owner = item;
                    attach = text => item.DiscussionOA = text;
                    break;
                case "LexAppendix":
                    var appendix = services.GetInstance<ILexAppendixFactory>().Create();
                    cache.LangProject.LexDbOA.AppendixesOC.Add(appendix);
                    owner = appendix;
                    attach = text => appendix.ContentsOA = text;
                    break;
                case "PhPhonContext":
                    cache.LangProject.PhonologicalDataOA ??= services.GetInstance<IPhPhonDataFactory>().Create();
                    var context = services.GetInstance<IPhSequenceContextFactory>().Create();
                    cache.LangProject.PhonologicalDataOA.ContextsOS.Add(context);
                    owner = context;
                    attach = text => context.DescriptionOA = text;
                    break;
                default:
                    // LexDb.Introduction; a custom field's case needs only an owner that exists and words to leave out.
                    owner = field.StartsWith("custom:", StringComparison.Ordinal)
                        ? services.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId)
                        : cache.LangProject.LexDbOA;
                    attach = text => cache.LangProject.LexDbOA.IntroductionOA = text;
                    break;
            }
            var created = services.GetInstance<IStTextFactory>().Create();
            attach(created);
            var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            created.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("sita mbwa", cache.DefaultVernWs);
            made = (owner.Guid, paragraph.Guid);
        });
        return made;
    }

    [Fact]
    public void ANoWordDirectOperationThatWalksAnUnrelatedInertObjectStaysUnmarkable()
    {
        using var cache = pristine.NewScratch();
        ILexSense bare = null!;
        Edit(cache, () =>
        {
            bare = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).SensesOS.Add(bare);
            bare.MorphoSyntaxAnalysisRA = null;
        });
        var marks = Single(AffectedMarks.Compute([Op("analysis/wfiWordform/setSomething", Guid.NewGuid(),
            after: new { sense = Id(bare.Guid) })], cache, cache));

        Assert.Empty(marks.Words);
        Assert.Equal(OperationDisposition.Unmarkable, marks.Disposition);
    }

    [Fact]
    public void AParagraphEditWhoseOwnerNeitherGrammarHoldsKeepsItsWords()
    {
        using var cache = pristine.NewScratch();
        IStTxtPara paragraph = null!;
        Edit(cache, () =>
        {
            var appendix = cache.ServiceLocator.GetInstance<ILexAppendixFactory>().Create();
            cache.LangProject.LexDbOA.AppendixesOC.Add(appendix);
            appendix.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            appendix.ContentsOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("sita", cache.DefaultVernWs);
        });

        var marks = Single(AffectedMarks.Compute([Op("text/setParagraphs", Guid.NewGuid(),
            after: new { order = new[] { Id(paragraph.Guid) } })], cache, cache));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["sita"], marks.Words);
    }

    [Fact]
    public void AParagraphEditOfARealTextStillNamesItsWords()
    {
        using var cache = pristine.NewScratch();
        var paragraph = TextParagraph(cache, "sita mbwa");

        var marks = Single(AffectedMarks.Compute([Op("text/setParagraphs", Guid.NewGuid(),
            after: new { order = new[] { Id(paragraph.Guid) } })], cache, cache));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["mbwa", "sita"], marks.Words);
    }

    [Fact]
    public void AParagraphMovedFromATextIntoAGuideSectionStillNamesItsWordsFromTheBaselineSide()
    {
        using var before = pristine.NewScratch();
        using var after = pristine.NewScratch();
        var paragraph = TextParagraph(before, "sita mbwa");
        var (section, _) = GuideSection(after, paragraph.Guid);

        var marks = Single(AffectedMarks.Compute([Op("text/setParagraphs", section.Guid,
            after: new { order = new[] { Id(paragraph.Guid) } })], before, after));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["mbwa", "sita"], marks.Words);
    }

    [Fact]
    public void AnOperationTouchingAGuideSectionAndATextNamesOnlyTheTextsWords()
    {
        using var cache = pristine.NewScratch();
        var (section, prose) = GuideSection(cache);
        var paragraph = TextParagraph(cache, "kuku");

        var marks = Single(AffectedMarks.Compute([Op("text/setParagraphs", section.Guid,
            after: new { order = new[] { Id(prose.Guid), Id(paragraph.Guid) } })], cache, cache));

        Assert.Equal(OperationDisposition.DirectWords, marks.Disposition);
        Assert.Equal(["kuku"], marks.Words);
    }

    [Fact]
    public void AFeatureAnUnfollowedObjectReferencesIsUnmarkableAndNeverInert()
    {
        using var cache = pristine.NewScratch();
        IFsClosedFeature feature = null!;
        Edit(cache, () =>
        {
            feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            var type = cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.TypesOC.Add(type);
            type.FeaturesRS.Add(feature);
        });

        var marks = Single(AffectedMarks.Compute([Op("grammar/fsFeatDefn/setAbbreviation", feature.Guid, after: new { ws = "x", text = "y" })], cache, cache));

        Assert.Equal(OperationDisposition.Unmarkable, marks.Disposition);
        Assert.NotEmpty(marks.Reason!);
    }

    [Fact]
    public void AnExceptionFeatureAnAnalysisCarriesMarksTheEntryThatOwnsIt()
    {
        using var cache = pristine.NewScratch();
        var msa = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId)
            .MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();

        var marks = Single(AffectedMarks.Compute([Op("grammar/moStemMsa/addRefProdRestrict", msa.Guid, after: new { member = Id(Guid.NewGuid()) })], cache, cache));

        Assert.Equal(OperationDisposition.Marked, marks.Disposition);
        Assert.Contains(("root", pristine.Seed.FirstEntryId.ToString("D"), false), Flat(marks.Query!.Before));
    }
}
