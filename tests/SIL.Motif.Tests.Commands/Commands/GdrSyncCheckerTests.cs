using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrSyncCheckerTests(PristineProjectFixture pristine)
{
    private sealed class Rows(params (string Word, GdrExampleReading Reading)[] rows) : IGdrExampleEvidence
    {
        public int Reads;
        public IReadOnlyCollection<string> Asked = [];

        public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem)
        {
            Reads++;
            Asked = words;
            return rows.Where(row => words.Contains(row.Word)).ToDictionary(row => row.Word, row => row.Reading);
        }
    }

    private static GdrExampleReading Parsed(params Guid[][] analyses) => new("A-1", true, true, analyses);

    private static readonly GdrExampleReading NoParse = new("A-1", false, true, []);


    private static (IPhRegularRule Rule, ILexEntry Entry, IMoAffixProcess Process) SeedGrammar(LcmCache cache)
    {
        IPhRegularRule rule = null!;
        ILexEntry entry = null!;
        IMoAffixProcess process = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "Nasal assimilation");
            entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            process = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
            entry.AlternateFormsOS.Add(process);
            process.Form.set_String(cache.DefaultVernWs, "mang");
        });
        return (rule, entry, process);
    }

    private static string LinkData(Guid guid)
    {
        var link = new MarkdownObject
        {
            Kind = MarkdownObjectKind.InternalLink, Guid = guid,
            Url = FieldWorksLinks.ForTarget("proj", new FieldWorksLinkTarget("PhonologicalRuleEdit", guid)),
        };
        Assert.True(DefaultObjectMapper.Instance.TryCreateObjData(link, out var data, out _));
        return data;
    }

    // One piece of a paragraph: text in the analysis or vernacular writing system, or a link to an object.
    private sealed record Piece(string Text, bool Vernacular = false, Guid? Link = null);

    private static Piece Prose(string text) => new(text);

    private static Piece Word(string text) => new(text, true);

    private static Piece Cite(string text, Guid guid) => new(text, true, guid);

    private static ITsString Build(LcmCache cache, params Piece[] pieces)
    {
        var builder = TsStringUtils.MakeStrBldr();
        foreach (var piece in pieces)
        {
            var props = TsStringUtils.MakePropsBldr();
            props.SetIntPropValues((int)FwTextPropType.ktptWs, 0, piece.Vernacular ? cache.DefaultVernWs : cache.DefaultAnalWs);
            if (piece.Link is { } guid) props.SetStrPropValue((int)FwTextPropType.ktptObjData, LinkData(guid));
            builder.Replace(builder.Length, builder.Length, piece.Text, props.GetTextProps());
        }
        return builder.GetString();
    }

    private static IPartOfSpeech? NoCategory => null;

    /// <summary>Adds a record; a paragraph whose first piece starts with "# " is a Heading 2.</summary>
    private static void AddRecord(LcmCache cache, string number, string title, params Piece[][] paragraphs) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var list = services.GetInstance<ICmPossibilityListRepository>().AllInstances()
                .FirstOrDefault(candidate => candidate.Name.get_String(cache.DefaultAnalWs).Text == GdrReader.ListName)
                ?? services.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GdrReader.ListName, cache.DefaultAnalWs);
            var record = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(record);
            record.Name.set_String(cache.DefaultAnalWs, title);
            record.Abbreviation.set_String(cache.DefaultAnalWs, number);
            record.DiscussionOA = services.GetInstance<IStTextFactory>().Create();
            foreach (var pieces in paragraphs)
            {
                var heading = pieces[0].Text.StartsWith("# ", StringComparison.Ordinal);
                if (heading) pieces[0] = pieces[0] with { Text = pieces[0].Text[2..] };
                var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
                record.DiscussionOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = Build(cache, pieces);
                var rules = TsStringUtils.MakePropsBldr();
                rules.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, heading ? new MarkdownStyleNames().Heading2 : new MarkdownStyleNames().Normal);
                paragraph.StyleRules = rules.GetTextProps();
            }
        });

    private static Piece[] Heading(string text) => [Prose("# " + text)];

    [Fact]
    public void ClaimsUnderTwoHeadingsOfOneRecordAreCountedAsOneRecordAndShareNoExamples()
    {
        using var cache = pristine.NewScratch();
        Piece[] Line(string text) => [Prose(text)];
        Piece[][] Claim(string id) =>
        [
            Line("```motif-query"), Line("id: q-" + id), Line("run: motif query words --in corpus:w.tsv --at file:g.json --where 'form ~ \"s$\"'"), Line("```"),
            Line("```motif-claim"), Line("id: " + id), Line("says: s"), Line("words: q-" + id), Line("expect: morph(PL)"), Line("```"),
        ];
        Piece[][] Section(string heading, string id) => [Heading(heading), .. Claim(id)];
        Piece[][] Examples() => [Heading("Examples"), [Word("cats")]];
        AddRecord(cache, "GDR-30", "Plural", [.. Section("How it works", "a"), .. Examples()]);
        AddRecord(cache, "GDR-31", "Plural two", [.. Section("First", "b"), .. Examples(), .. Section("Second", "c")]);

        var alone = Assert.Single(GdrSyncChecker.ReadClaimBlocks(cache), source => source.Gdr == "GDR-30");
        Assert.Equal(0, alone.SharedAmong);
        Assert.Equal(["cats"], alone.Examples);
        var sources = GdrSyncChecker.ReadClaimBlocks(cache).Where(source => source.Gdr == "GDR-31").ToArray();

        Assert.Equal(2, sources.Length);
        Assert.All(sources, source => Assert.Equal(2, source.SharedAmong));
        Assert.All(sources, source => Assert.Empty(source.Examples));
    }

    [Fact]
    public void TheHeadingStyleNameIsTheOneTheMarkdownReaderWrites()
    {
        var names = new MarkdownStyleNames();
        Assert.Equal(["Heading 1", "Heading 2", "Heading 3"], [names.Heading1, names.Heading2, names.Heading3]);
    }

    [Fact]
    public void AProjectWithRulesAndNoRecordsWarnsThatEveryKindHasNoSection()
    {
        using var cache = pristine.NewScratch();
        SeedGrammar(cache);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.False(result.InSync);
        Assert.Equal(GdrSyncCodes.NoRecords, result.Findings[0].Code);
        var rules = Assert.Single(result.Findings, finding => finding.Kind == "Phonological rule");
        Assert.Equal(GdrSyncCodes.ObjectUncovered, rules.Code);
        Assert.Equal(["Nasal assimilation"], rules.Subjects);
        Assert.Contains(result.Coverage, kind => kind is { Kind: "Affix process", Objects: 1, Covered: 0 });
    }

    [Fact]
    public void OneSectionCoversManyObjectsAndALinkToAnEntryCoversItsAffixProcesses()
    {
        using var cache = pristine.NewScratch();
        var (rule, entry, _) = SeedGrammar(cache);
        AddRecord(cache, "GDR-18", "Allomorph selection", Heading("Analysis"),
            [Prose("One rule, "), Cite("Nasal assimilation", rule.Guid), Prose(" and the prefix "), Cite("mang-", entry.Guid)]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.True(result.InSync, string.Join("; ", result.Findings.Select(finding => finding.Message)));
        Assert.Contains(result.Coverage, kind => kind is { Kind: "Phonological rule", Objects: 1, Covered: 1 });
        Assert.Contains(result.Coverage, kind => kind is { Kind: "Affix process", Objects: 1, Covered: 1 });
        Assert.Equal((1, 1, 2, 0, 0), (result.Counts.Records, result.Counts.Sections, result.Counts.Links, result.Counts.Examples,
            result.Counts.ExamplesChecked));
    }

    [Fact]
    public void ARuleOutsideEverySectionIsNamedEvenWhenOthersAreCovered()
    {
        using var cache = pristine.NewScratch();
        var (rule, _, _) = SeedGrammar(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var second = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(second);
            second.Name.set_String(cache.DefaultAnalWs, "Final devoicing");
        });
        AddRecord(cache, "GDR-8", "Sound processes", Heading("Analysis"), [Cite("Nasal assimilation", rule.Guid)]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        var finding = Assert.Single(result.Findings, item => item.Kind == "Phonological rule");
        Assert.Equal(["Final devoicing"], finding.Subjects);
        Assert.Contains(result.Coverage, kind => kind is { Kind: "Phonological rule", Objects: 2, Covered: 1 });
    }

    [Fact]
    public void ASectionThatCitesADeletedObjectIsNamedWithItsSection()
    {
        using var cache = pristine.NewScratch();
        var (rule, _, _) = SeedGrammar(cache);
        var doomed = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var other = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(other);
            doomed = other.Guid;
        });
        AddRecord(cache, "GDR-8", "Sound processes", Heading("Analysis"), [Cite("Nasal assimilation", rule.Guid)],
            Heading("Exceptions"), [Cite("Gone", doomed)]);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.DomainDataByFlid.DeleteObj(
            cache.ServiceLocator.ObjectRepository.GetObject(doomed).Hvo));

        var result = GdrSyncChecker.Check(cache, new Rows());

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.CitesMissingObject);
        Assert.Equal(("GDR-8", "Exceptions", 1), (finding.Gdr, finding.Section, finding.Count));
        Assert.Equal([doomed.ToString("D")], finding.Subjects);
    }

    [Fact]
    public void ExamplesAreReadFromStoredRowsOnceAndEachClaimIsChecked()
    {
        using var cache = pristine.NewScratch();
        var (_, entry, process) = SeedGrammar(cache);
        var other = Guid.NewGuid();
        AddRecord(cache, "GDR-18", "Allomorph selection",
            Heading("Examples"),
            [Cite("mang-", entry.Guid), Prose(" + "), Word("palit"), Prose("\t"), Word("mamalit"), Prose("\t'buy'")],
            [Word("tan-aw"), Prose("\t"), Word("manan-aw"), Prose("\t'look'")],
            [Word("isda"), Prose("\t"), Word("mangisda")],
            [Word("lupad")],
            Heading("False parses"),
            [Word("mamamalit")]);
        var rows = new Rows(
            ("palit", Parsed([entry.Guid])), ("mamalit", Parsed([entry.Guid, Guid.NewGuid()])),
            ("tan-aw", NoParse), ("manan-aw", NoParse),
            ("isda", Parsed([other])), ("mangisda", Parsed([other])),
            ("mamamalit", Parsed([other])));

        var result = GdrSyncChecker.Check(cache, rows);

        Assert.Equal(1, rows.Reads);
        Assert.DoesNotContain(rows.Asked, word => word.EndsWith('-') || word == "'buy'");
        var notParsing = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.Equal(["tan-aw", "manan-aw"], notParsing.Subjects);
        Assert.Equal("Examples", notParsing.Section);
        // Only the first row cites an entry, and both its words use it.
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleAnalysisChanged);
        var unverified = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal(["lupad"], unverified.Subjects);
        var nowParses = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleNowParses);
        Assert.Equal("False parses", nowParses.Section);
        Assert.Equal(["mamamalit"], nowParses.Subjects);
        Assert.Equal(8, result.Counts.Examples);
        Assert.Equal(7, result.Counts.ExamplesChecked);
        Assert.Equal(["A-1"], result.Counts.EvidenceAssessments);
        _ = process;
    }

    [Fact]
    public void AnInterlinearBlockIsCheckedAgainstTheLexiconAndForAlignment()
    {
        using var cache = pristine.NewScratch();
        var (rule, entry, _) = SeedGrammar(cache);
        AddRecord(cache, "GDR-30", "Prefixes", Heading("Examples"),
            [Prose("Some words:"), Cite("mang-", entry.Guid), Cite("Nasal assimilation", rule.Guid)],
            [Prose("word: "), Word("mangpalit")],
            [Prose("morphemes: "), Word("mang-palit")],
            [Prose("gloss: AV-buy")],
            [Prose("translation: buy")],
            [Prose("word: "), Word("a b")],
            [Prose("morphemes: "), Word("mang")],
            [Prose("gloss: AV")]);

        var rows = new Rows();
        var result = GdrSyncChecker.Check(cache, rows);

        var unknown = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.InterlinearUnknownMorpheme);
        Assert.Equal(["palit"], unknown.Subjects);
        Assert.Equal("Examples", unknown.Section);
        var misaligned = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.InterlinearMisaligned);
        Assert.Contains("token", misaligned.Subjects[0], StringComparison.Ordinal);
        // The morphemes line is not read as example words; the word lines still are.
        Assert.DoesNotContain(rows.Asked, word => word.Contains('-'));
        Assert.Contains("mangpalit", rows.Asked);
    }

    [Fact]
    public void AnInterlinearBlockWhoseMorphemesAreAllInTheLexiconIsClean()
    {
        using var cache = pristine.NewScratch();
        SeedGrammar(cache);
        AddRecord(cache, "GDR-31", "Prefixes", Heading("How it works"),
            [Prose("word: "), Word("mang")], [Prose("morphemes: "), Word("-mang")], [Prose("gloss: AV")]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.DoesNotContain(result.Findings, item => item.Code.StartsWith("guide.interlinear", StringComparison.Ordinal));
    }

    [Fact]
    public void AWordThatParsesWithoutTheMorphemesItsRowCitesIsAChangedClaim()
    {
        using var cache = pristine.NewScratch();
        var (_, entry, _) = SeedGrammar(cache);
        AddRecord(cache, "GDR-18", "Allomorph selection", Heading("Examples"),
            [Cite("mang-", entry.Guid), Prose(" + "), Word("palit"), Prose("\t"), Word("mamalit")]);
        var rows = new Rows(("palit", Parsed([Guid.NewGuid()])), ("mamalit", Parsed([entry.Guid])));

        var result = GdrSyncChecker.Check(cache, rows);

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleAnalysisChanged);
        Assert.Equal(["palit"], finding.Subjects);
    }

    [Fact]
    public void AnEntryLinkMatchesAStoredReadingThatCarriesOnlyItsAllomorphGuid()
    {
        using var cache = pristine.NewScratch();
        var (_, entry, process) = SeedGrammar(cache);
        AddRecord(cache, "GDR-18", "Allomorph selection", Heading("Examples"),
            [Cite("mang-", entry.Guid), Prose(" + "), Word("palit"), Prose("\t"), Word("mamalit")]);
        var rows = new Rows(("palit", Parsed([Guid.NewGuid()])), ("mamalit", Parsed([process.Guid])));

        var result = GdrSyncChecker.Check(cache, rows);

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleAnalysisChanged);
        Assert.Equal(["palit"], finding.Subjects);
    }

    [Fact]
    public void ASenseLinkIsAClaimOnTheSenseOrItsEntry()
    {
        using var cache = pristine.NewScratch();
        var (_, entry, _) = SeedGrammar(cache);
        ILexSense sense = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
        });
        AddRecord(cache, "GDR-18", "Allomorph selection", Heading("Examples"),
            [Cite("buy", sense.Guid), Prose(" + "), Word("palit"), Prose("\t"), Word("mamalit"), Prose("\t"), Word("isda")]);
        var rows = new Rows(("palit", Parsed([Guid.NewGuid()])), ("mamalit", Parsed([sense.Guid])),
            ("isda", Parsed([entry.Guid])));

        var result = GdrSyncChecker.Check(cache, rows);

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleAnalysisChanged);
        Assert.Equal(["palit"], finding.Subjects);
    }

    [Fact]
    public void ASenseLinkMatchesItsOwnMsaWithoutMatchingASiblingMsaOnRawMorphReadings()
    {
        using var cache = pristine.NewScratch();
        var (_, entry, _) = SeedGrammar(cache);
        ILexSense sense = null!;
        IMoStemMsa ownMsa = null!;
        IMoStemMsa siblingMsa = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ownMsa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            siblingMsa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(ownMsa);
            entry.MorphoSyntaxAnalysesOC.Add(siblingMsa);
            sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = ownMsa;
        });
        AddRecord(cache, "GDR-18", "Allomorph selection", Heading("Examples"),
            [Cite("buy", sense.Guid), Prose(" + "), Word("palit"), Prose("\t"), Word("mamalit")]);
        var rows = new Rows(("palit", Parsed([siblingMsa.Guid])), ("mamalit", Parsed([ownMsa.Guid])));

        var result = GdrSyncChecker.Check(cache, rows);

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleAnalysisChanged);
        Assert.Equal(["palit"], finding.Subjects);
    }

    [Fact]
    public void AnInconclusiveRowSettlesNothing()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Scope", Heading("Examples"), [Word("palit")]);
        var rows = new Rows(("palit", new GdrExampleReading("A-1", false, false, [])));

        var result = GdrSyncChecker.Check(cache, rows);

        Assert.Equal(["palit"], Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleUnverified).Subjects);
        Assert.Equal(0, result.Counts.ExamplesChecked);
    }

    [Fact]
    public void ProseOutsideAnExamplesSectionIsNotReadAsExampleWords()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Scope", Heading("Analysis"), [Word("palit"), Prose(" is a stem")]);
        var rows = new Rows();

        var result = GdrSyncChecker.Check(cache, rows);

        Assert.Equal(0, rows.Reads);
        Assert.Equal(0, result.Counts.Examples);
        Assert.True(result.InSync);
    }

    [Fact]
    public void ExampleWordsWithNoSavedReadingAreNotMeasuredRatherThanOutOfStep()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Plural", Heading("Examples"), [Word("cats")]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        var json = JsonNode.Parse(ProjectionJson.Serialize(result))!.AsObject();
        Assert.Equal("not-measured", (string?)json["state"]);
        Assert.True(json.ContainsKey("inSync"));
        Assert.Null(json["inSync"]);
        var missing = Assert.Single(result.NotMeasured);
        Assert.Contains("1 example word", missing.What, StringComparison.Ordinal);
        Assert.Contains("motif assess", missing.Command, StringComparison.Ordinal);
    }

    [Fact]
    public void ARealMismatchIsOutOfStepEvenWhenSomeExampleWordsAreNotMeasured()
    {
        using var cache = pristine.NewScratch();
        SeedGrammar(cache);
        AddRecord(cache, "GDR-1", "Plural", Heading("Examples"), [Word("cats")]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        var json = JsonNode.Parse(ProjectionJson.Serialize(result))!.AsObject();
        Assert.Equal("out-of-step", (string?)json["state"]);
        Assert.False((bool)json["inSync"]!);
        Assert.Single(result.NotMeasured);
    }

    [Fact]
    public void SoundRuleSectionWithoutTypedSourceOrOwnAnalysisWarnsAdvisoriesOnly()
    {
        using var cache = pristine.NewScratch();
        var (rule, entry, _) = SeedGrammar(cache);
        AddRecord(cache, "GDR-1", "Sounds and spelling", Heading("Analysis"),
            [Cite("Nasal assimilation", rule.Guid), Cite("mang-", entry.Guid)]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.True(result.InSync);
        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.SoundRuleNoSource);
        Assert.Equal("GDR-1", finding.Gdr);
        Assert.Equal(1, finding.Count);
        Assert.Equal(["Nasal assimilation"], finding.Subjects);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.SoundsPartNotFirst);
    }

    [Fact]
    public void SoundRuleSectionSayingOurOwnAnalysisOrCitingATypedSourceHasNoSourceWarning()
    {
        using var cache = pristine.NewScratch();
        var (rule, entry, _) = SeedGrammar(cache);
        AddRecord(cache, "GDR-1", "Sounds and spelling", Heading("Analysis"),
            [Cite("Nasal assimilation", rule.Guid), Cite("mang-", entry.Guid)],
            [Prose("Source: our own analysis, checked against corpus pairs.")]);

        var ownAnalysis = GdrSyncChecker.Check(cache, new Rows());
        Assert.DoesNotContain(ownAnalysis.Findings, item => item.Code == GdrSyncCodes.SoundRuleNoSource);

        using var sourcedCache = pristine.NewScratch();
        var (rule2, entry2, _) = SeedGrammar(sourcedCache);
        Guid sourceGuid = default;
        NonUndoableUnitOfWorkHelper.Do(sourcedCache.ActionHandlerAccessor, () =>
        {
            var services = sourcedCache.ServiceLocator;
            var sources = services.GetInstance<ICmPossibilityListFactory>()
                .CreateUnowned(SIL.Motif.Contract.Gdr.GuideSourceBlock.ListName, sourcedCache.DefaultAnalWs);
            var kind = services.GetInstance<ICmPossibilityFactory>().Create();
            sources.PossibilitiesOS.Add(kind);
            kind.Name.set_String(sourcedCache.DefaultAnalWs, "Published grammar");
            var source = services.GetInstance<ICmPossibilityFactory>().Create();
            kind.SubPossibilitiesOS.Add(source);
            source.Name.set_String(sourcedCache.DefaultAnalWs, "Reference grammar");
            sourceGuid = source.Guid;
        });
        AddRecord(sourcedCache, "GDR-1", "Sounds and spelling", Heading("Analysis"),
            [Cite("Nasal assimilation", rule2.Guid), Cite("mang-", entry2.Guid)],
            [Cite("Reference grammar", sourceGuid)]);

        var cited = GdrSyncChecker.Check(sourcedCache, new Rows());
        Assert.DoesNotContain(cited.Findings, item => item.Code == GdrSyncCodes.SoundRuleNoSource);
    }

    [Fact]
    public void GuideWhoseFirstPartIsNotSoundsWarnsAdvisoriesOnly()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Frame", Heading("Notes"), [Prose("intro")]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.True(result.InSync);
        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.SoundsPartNotFirst);
        Assert.Equal("Frame", finding.Section);
        Assert.Equal(["Frame"], finding.Subjects);
    }

    [Fact]
    public void ExampleNotParsingAdviceNamesFalseParsesAndDoesNotParseHeadings()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Examples check", Heading("Examples"), [Word("geldime")]);

        var result = GdrSyncChecker.Check(cache, new Rows(("geldime", NoParse)));

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.Contains("False parses", finding.Message, StringComparison.Ordinal);
        Assert.Contains("Does not parse", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdhocRuleLinkWhoseVisibleTextNamesNoneOfItsMembersWarnsAdvisoriesOnly()
    {
        using var cache = pristine.NewScratch();
        IMoAlloAdhocProhib alloRule = null!;
        IMoMorphAdhocProhib morphRule = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var diEntry = services.GetInstance<ILexEntryFactory>().Create();
            var diForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            diEntry.LexemeFormOA = diForm;
            diForm.Form.set_String(cache.DefaultVernWs, "-di");
            var diMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            diEntry.MorphoSyntaxAnalysesOC.Add(diMsa);
            var diSense = services.GetInstance<ILexSenseFactory>().Create();
            diEntry.SensesOS.Add(diSense);
            diSense.MorphoSyntaxAnalysisRA = diMsa;
            diSense.Gloss.set_String(cache.DefaultAnalWs, "PST");

            var yorEntry = services.GetInstance<ILexEntryFactory>().Create();
            var yorForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            yorEntry.LexemeFormOA = yorForm;
            yorForm.Form.set_String(cache.DefaultVernWs, "-yor");
            var yorMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            yorEntry.MorphoSyntaxAnalysesOC.Add(yorMsa);
            var yorSense = services.GetInstance<ILexSenseFactory>().Create();
            yorEntry.SensesOS.Add(yorSense);
            yorSense.MorphoSyntaxAnalysisRA = yorMsa;
            yorSense.Gloss.set_String(cache.DefaultAnalWs, "PROG");

            alloRule = services.GetInstance<IMoAlloAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(alloRule);
            alloRule.FirstAllomorphRA = diForm;
            alloRule.RestOfAllosRS.Add(yorForm);

            morphRule = services.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(morphRule);
            morphRule.FirstMorphemeRA = diMsa;
            morphRule.RestOfMorphsRS.Add(yorMsa);
        });

        AddRecord(cache, "GDR-7", "Sounds and spelling", Heading("Analysis"),
            [Prose("Wrong link: "), Cite("-lar + -ma", alloRule.Guid)],
            [Prose("Matching form link: "), Cite("-di + -yor", alloRule.Guid)],
            [Prose("Matching gloss link: "), Cite("PST + PROG", morphRule.Guid)]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.True(GdrSyncChecker.IsAdvisoryOnly(GdrSyncCodes.AdhocLinkMemberMismatch));
        Assert.True(result.InSync);
        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.AdhocLinkMemberMismatch);
        Assert.Equal("GDR-7", finding.Gdr);
        Assert.Equal("Analysis", finding.Section);
        Assert.Equal(1, finding.Count);
        Assert.Contains("-lar + -ma", finding.Subjects[0], StringComparison.Ordinal);
    }

    [Fact]
    public void AdhocRuleLinkMatchingSingleMemberOrHyphenatedCompoundDoesNotWarn()
    {
        using var cache = pristine.NewScratch();
        IMoAlloAdhocProhib alloRule = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var diEntry = services.GetInstance<ILexEntryFactory>().Create();
            var diForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            diEntry.LexemeFormOA = diForm;
            diForm.Form.set_String(cache.DefaultVernWs, "-di");

            var yorEntry = services.GetInstance<ILexEntryFactory>().Create();
            var yorForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            yorEntry.LexemeFormOA = yorForm;
            yorForm.Form.set_String(cache.DefaultVernWs, "-yor");

            alloRule = services.GetInstance<IMoAlloAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(alloRule);
            alloRule.FirstAllomorphRA = diForm;
            alloRule.RestOfAllosRS.Add(yorForm);
        });

        AddRecord(cache, "GDR-7", "Sounds and spelling", Heading("Analysis"),
            [Cite("-di-yor", alloRule.Guid)],
            [Cite("-yor", alloRule.Guid)]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.AdhocLinkMemberMismatch);
    }

    [Fact]
    public void AdhocRuleLinkPreservesInternalApostrophePeriodAndSlashAndMatchesCitationFormOrAllomorphOwnerGloss()
    {
        using var cache = pristine.NewScratch();
        IMoAlloAdhocProhib alloRule = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var ngalEntry = services.GetInstance<ILexEntryFactory>().Create();
            var ngalForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            ngalEntry.LexemeFormOA = ngalForm;
            ngalForm.Form.set_String(cache.DefaultVernWs, "ng'al");
            ngalEntry.CitationForm.set_String(cache.DefaultVernWs, "go/come");
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            ngalEntry.SensesOS.Add(sense);
            sense.Gloss.set_String(cache.DefaultAnalWs, "3.SG");

            var otherEntry = services.GetInstance<ILexEntryFactory>().Create();
            var otherForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            otherEntry.LexemeFormOA = otherForm;
            otherForm.Form.set_String(cache.DefaultVernWs, "-a");

            alloRule = services.GetInstance<IMoAlloAdhocProhibFactory>().Create();
            cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(alloRule);
            alloRule.FirstAllomorphRA = ngalForm;
            alloRule.RestOfAllosRS.Add(otherForm);
        });

        AddRecord(cache, "GDR-8", "Sounds and spelling", Heading("Analysis"),
            [Cite("ng'al", alloRule.Guid)],
            [Cite("3.SG", alloRule.Guid)],
            [Cite("go/come", alloRule.Guid)]);

        var result = GdrSyncChecker.Check(cache, new Rows());

        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.AdhocLinkMemberMismatch);
    }

    [Fact]
    public void InlineRefusedAndStoredMarksStandSideBySideInExamples()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Sounds and spelling",
            Heading("Examples"),
            [Word("geldim"), Prose(", not "), Word("*geldime"), Prose(" and not "), Word("*geliyork"),
                Prose("; from "), Word("(/ağac/),"), Prose(" surface "), Word("ağaç"),
                Prose(" and "), Word("/reng/")]);

        var agacNfd = "ağac".Normalize(System.Text.NormalizationForm.FormD);
        var agachNfd = "ağaç".Normalize(System.Text.NormalizationForm.FormD);
        var rows = new Rows(
            ("geldim", Parsed()),
            ("geldime", NoParse),
            ("geliyork", Parsed()),
            (agachNfd, Parsed()),
            (agacNfd, NoParse),
            ("reng", NoParse));

        var result = GdrSyncChecker.Check(cache, rows);

        Assert.Contains(agachNfd, rows.Asked);
        Assert.DoesNotContain("ağac", rows.Asked);
        Assert.DoesNotContain(agacNfd, rows.Asked);
        Assert.DoesNotContain("reng", rows.Asked);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleUnverified);
        var nowParses = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleNowParses);
        Assert.Equal("Examples", nowParses.Section);
        Assert.Equal(["geliyork"], nowParses.Subjects);
        Assert.Equal(4, result.Counts.Examples);
        Assert.Equal(4, result.Counts.ExamplesChecked);
    }

    [Fact]
    public void InlineMarksAlsoWorkAcrossRunBoundariesAndDoNotLeakIntoClaimExamples()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Sounds and spelling",
            Heading("Examples"),
            [Word("okform"), Prose(", not *"), Word("badform"), Prose(", from /"), Word("stemform"), Prose("/"),
                Prose(" "), Word("*-di"), Prose(" "), Word("*gel-"), Prose(" "), Word("**bold"),
                Prose(" "), Word("*"), Prose(" "), Word("//")]);

        var claims = GdrSyncChecker.ReadClaimBlocks(cache);
        Assert.Empty(claims);

        var rows = new Rows(
            ("okform", Parsed()),
            ("badform", NoParse),
            ("stemform", NoParse),
            ("bold", NoParse));

        var result = GdrSyncChecker.Check(cache, rows);

        Assert.Contains("okform", rows.Asked);
        Assert.Contains("badform", rows.Asked);
        Assert.DoesNotContain("stemform", rows.Asked);
        Assert.DoesNotContain("bold", rows.Asked);
        Assert.DoesNotContain("-di", rows.Asked);
        Assert.DoesNotContain("gel-", rows.Asked);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleNowParses);
        Assert.Equal(2, result.Counts.Examples);
        Assert.Equal(2, result.Counts.ExamplesChecked);
    }

    [Fact]
    public void InlineRefusedFormIsExcludedFromClaimExamplesWhilePositiveAndExceptionsStay()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Sounds and spelling",
            Heading("Examples"),
            [Word("cats"), Prose(", not "), Word("*catss"), Prose(", from "), Word("/cat/")],
            Heading("Exceptions"),
            [Word("oxen"), Prose(", from "), Word("/ox/")],
            Heading("Grouping commands"),
            [Prose("```motif-query\nid: pl-words\ntitle: Plural\nrun: motif query words --where form ~ \"s$\"\n```\n" +
                   "```motif-claim\nid: pl-s\nsays: Plural takes -s.\nwords: pl-words\nexpect: morph(PL)\n```")]);

        var claim = Assert.Single(GdrSyncChecker.ReadClaimBlocks(cache));
        Assert.Equal(["cats"], claim.Examples);
        Assert.Equal(["oxen"], claim.Exceptions);
    }

    [Fact]
    public void InlineRefusedAndPositiveSameWordInOneSectionAreCheckedIndependently()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Sounds and spelling",
            Heading("Examples"),
            [Word("sameword"), Prose(" vs "), Word("*sameword")]);

        var parsingRows = new Rows(("sameword", Parsed()));
        var whenParses = GdrSyncChecker.Check(cache, parsingRows);
        Assert.DoesNotContain(whenParses.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.Equal(["sameword"], Assert.Single(whenParses.Findings, item => item.Code == GdrSyncCodes.ExampleNowParses).Subjects);

        var failingRows = new Rows(("sameword", NoParse));
        var whenRefused = GdrSyncChecker.Check(cache, failingRows);
        Assert.Equal(["sameword"], Assert.Single(whenRefused.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing).Subjects);
        Assert.DoesNotContain(whenRefused.Findings, item => item.Code == GdrSyncCodes.ExampleNowParses);
    }

    [Fact]
    public void ExampleNotParsingAdviceNamesInlineMarksAlongsideHeadings()
    {
        using var cache = pristine.NewScratch();
        AddRecord(cache, "GDR-1", "Sounds and spelling", Heading("Examples"), [Word("badword")]);

        var result = GdrSyncChecker.Check(cache, new Rows(("badword", NoParse)));

        var finding = Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.Contains("*form", finding.Message, StringComparison.Ordinal);
        Assert.Contains("/form/", finding.Message, StringComparison.Ordinal);
        Assert.Contains("False parses", finding.Message, StringComparison.Ordinal);
        Assert.Contains("Does not parse", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FieldWorksMarkdownInlineMarksRoundTripThroughSourceFormIntoGuideCheck()
    {
        using var cache = pristine.NewScratch();
        var systems = new SIL.TextEditing.Project.ProjectWritingSystems(cache);
        var options = new MarkdownOptions
        {
            WritingSystems = systems,
            Objects = DefaultObjectMapper.Instance,
        };
        var md = "## Examples\n\n[geldim]{.v}, not [*geldime]{.v}, and from [/ağac/]{.v} (or *[geliyork]{.v} and /[reng]{.v}/).\n";
        var doc = MarkdownConverter.Parse(md, options);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == MarkdownSeverity.Error);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var list = services.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GdrReader.ListName, cache.DefaultAnalWs);
            var record = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(record);
            record.Name.set_String(cache.DefaultAnalWs, "Sounds and spelling");
            record.Abbreviation.set_String(cache.DefaultAnalWs, "GDR-1");
            record.DiscussionOA = services.GetInstance<IStTextFactory>().Create();
            foreach (var p in doc.Document.Paragraphs)
            {
                var para = services.GetInstance<IStTxtParaFactory>().Create();
                record.DiscussionOA.ParagraphsOS.Add(para);
                para.Contents = TsStringConversion.ToTsString(p.Runs, systems, systems.DefaultAnalysis);
                if (!string.IsNullOrEmpty(p.Style))
                {
                    var rules = TsStringUtils.MakePropsBldr();
                    rules.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, p.Style);
                    para.StyleRules = rules.GetTextProps();
                }
            }
        });

        var agacNfd = "ağac".Normalize(System.Text.NormalizationForm.FormD);
        var rows = new Rows(
            ("geldim", Parsed()),
            ("geldime", NoParse),
            ("geliyork", Parsed()),
            (agacNfd, NoParse),
            ("reng", NoParse));

        var result = GdrSyncChecker.Check(cache, rows);

        Assert.DoesNotContain("ağac", rows.Asked);
        Assert.DoesNotContain(agacNfd, rows.Asked);
        Assert.DoesNotContain("reng", rows.Asked);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.DoesNotContain(result.Findings, item => item.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal(["geliyork"], Assert.Single(result.Findings, item => item.Code == GdrSyncCodes.ExampleNowParses).Subjects);
        Assert.Equal(3, result.Counts.Examples);
        Assert.Equal(3, result.Counts.ExamplesChecked);
    }
}
