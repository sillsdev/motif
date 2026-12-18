using SIL.Motif.Analysis;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Analysis;

public sealed class AnalysisTests
{
    private static ParsedMorph Stem(string text, string gloss) =>
        new(text, gloss, MorphRole.Stem);

    private static ParsedMorph Affix(string text, string gloss, MorphRole role = MorphRole.Inflectional, bool isZero = false) =>
        new(text, gloss, role, IsZero: isZero);

    private static ParsedWord Analysed(string surface, params ParsedMorph[] morphs) =>
        new(surface, ParsedWordKind.Analysed, [new ParsedReading(morphs)]);

    private static ParsedWord Ambiguous(string surface, params ParsedReading[] readings) =>
        new(surface, ParsedWordKind.Ambiguous, readings);

    private static ParsedWord Unparsed(string surface) =>
        new(surface, ParsedWordKind.Unparsed, []);

    [Fact]
    public void MorphRoleMapper_MapsContractKindsAndUnknowns()
    {
        Assert.Equal(MorphRole.Stem, MorphRoleMapper.FromMorphKind(MorphKinds.Stem));
        Assert.Equal(MorphRole.Derivational, MorphRoleMapper.FromMorphKind(MorphKinds.Derivational));
        Assert.Equal(MorphRole.Inflectional, MorphRoleMapper.FromMorphKind(MorphKinds.Inflectional));
        Assert.Equal(MorphRole.Affix, MorphRoleMapper.FromMorphKind(MorphKinds.Affix));
        Assert.Equal(MorphRole.Stem, MorphRoleMapper.FromMorphKind("STEM"));
        Assert.Equal(MorphRole.Inflectional, MorphRoleMapper.FromMorphKind("Inflectional"));
        Assert.Equal(MorphRole.Unknown, MorphRoleMapper.FromMorphKind(null));
        Assert.Equal(MorphRole.Unknown, MorphRoleMapper.FromMorphKind(""));
        Assert.Equal(MorphRole.Unknown, MorphRoleMapper.FromMorphKind("particle"));

        Assert.False(MorphRole.Stem.IsBoundAffix());
        Assert.False(MorphRole.Unknown.IsBoundAffix());
        Assert.True(MorphRole.Derivational.IsBoundAffix());
        Assert.True(MorphRole.Inflectional.IsBoundAffix());
        Assert.True(MorphRole.Affix.IsBoundAffix());
    }

    [Fact]
    public void AnalysisUnits_UnicodeAndStatisticsHelpersBehaveAsSpecified()
    {
        Assert.Equal("\u00E9", AnalysisUnits.Nfc("e\u0301"));
        Assert.Equal("\u0915\u0941", AnalysisUnits.HeadUnits("\u0915\u0941ba", 1, UnitKind.Grapheme));
        Assert.Equal("\u0915", AnalysisUnits.HeadUnits("\u0915\u0941ba", 1, UnitKind.Rune));
        Assert.Equal("ba", AnalysisUnits.TailUnits("kaba", 2, UnitKind.Rune));
        Assert.Equal("a", AnalysisUnits.LastRune("kaba"));

        Assert.Equal("em", AnalysisUnits.StripAffixMarkers("-em"));
        Assert.Equal("ka", AnalysisUnits.StripAffixMarkers("ka-"));
        Assert.Equal("no", AnalysisUnits.StripAffixMarkers("=no="));
        Assert.Equal("", AnalysisUnits.StripAffixMarkers("-"));

        Assert.True(AnalysisUnits.IsZeroMorpheme("^0"));
        Assert.True(AnalysisUnits.IsZeroMorpheme("-∅"));
        Assert.True(AnalysisUnits.IsZeroMorpheme("∅-"));
        Assert.True(AnalysisUnits.IsZeroMorpheme("=0"));
        Assert.False(AnalysisUnits.IsZeroMorpheme("ka-"));
        Assert.False(AnalysisUnits.IsZeroMorpheme(""));

        // Synthetic Devanagari-script syllables with Mn (\u0941) and Mc (\u093E)
        const string withMn = "\u0915\u092C\u0941"; // ka-ba-u(Mn)
        const string withMc = "\u0915\u092C\u093E"; // ka-ba-aa(Mc)
        const string baseForm = "\u0915\u092C";     // ka-ba
        Assert.Equal(baseForm, AnalysisUnits.StripTrailingNonSpacingMarks(withMn));
        Assert.Equal(withMc, AnalysisUnits.StripTrailingNonSpacingMarks(withMc));
        Assert.Equal(baseForm, AnalysisUnits.StripTrailingCombiningMarks(withMn));
        Assert.Equal(baseForm, AnalysisUnits.StripTrailingCombiningMarks(withMc));

        // ScriptFilter: >= 80% threshold
        var fourDevaOneLatin = new[]
        {
            "\u0915\u092C\u093E",
            "\u0917\u0921\u0941",
            "\u091A\u092A\u093E",
            "\u091C\u092D\u093E",
            "kaba",
        };
        var dominant = ScriptFilter.ResolveDominantNonAsciiBlock(fourDevaOneLatin);
        Assert.Equal(0x0915 >> 7, dominant);
        Assert.True(ScriptFilter.IsVernacularWord("\u0926\u092C\u093E", dominant));
        Assert.False(ScriptFilter.IsVernacularWord("kaba", dominant));
        Assert.False(ScriptFilter.IsVernacularWord("1234", dominant));

        var threeDevaTwoLatin = new[]
        {
            "\u0915\u092C\u093E",
            "\u0917\u0921\u0941",
            "\u091A\u092A\u093E",
            "kaba",
            "milo",
        };
        Assert.Null(ScriptFilter.ResolveDominantNonAsciiBlock(threeDevaTwoLatin));

        // 2x2 LLR and 1-df ordered G-test
        var llr2x2 = AnalysisUnits.LogLikelihood2x2(10, 10, 10, 100);
        var expected2x2 = 2.0 * (10.0 * Math.Log(10.0) + 90.0 * Math.Log(100.0 / 90.0));
        Assert.Equal(expected2x2, llr2x2, 6);
        Assert.Equal(0.0, AnalysisUnits.LogLikelihood2x2(0, 0, 10, 100));

        var llr1df = AnalysisUnits.LogLikelihoodOrdered1Df(20, 100, 10.0);
        var expected1df = 2.0 * (20.0 * Math.Log(2.0) + 80.0 * Math.Log(80.0 / 90.0));
        Assert.Equal(expected1df, llr1df, 6);

        // Binomial PZero
        Assert.Equal(1.0, AnalysisUnits.BinomialPZero(0.0, 10));
        Assert.Equal(0.0, AnalysisUnits.BinomialPZero(1.0, 10));
        Assert.Equal(0.125, AnalysisUnits.BinomialPZero(0.5, 3), 10);
    }

    [Fact]
    public void TargetCorpusIndex_ComputesLlrAndNameLike()
    {
        var target = new TargetCorpusIndex(
        [
            new("s1", ["Kora", "walked", "home", "."]),
            new("s2", ["Kora", "saw", "a", "bird"]),
            new("s3", ["Kora", "slept"]),
            new("s4", ["River", "flowed", "fast"]),
            new("s5", ["the", "river", "rose"]),
            new("s6", ["a", "river", "bends"]),
            new("s7", ["the", "bird", "flew"]),
            new("s8", ["I", "walked"]),
            new("s9", ["Melo", "Melo", "Melo", "melo", "melo"]),
            new("s10", ["Vana", "vana"]),
        ]);

        var equivs = target.TopEquivalents(["s1", "s2", "s3"], top: 3);
        Assert.NotEmpty(equivs);
        Assert.Equal("kora", equivs[0].Token);
        Assert.Equal(3, equivs[0].SharedSegments);
        Assert.Equal(3, equivs[0].ItemSegments);
        Assert.Equal(3, equivs[0].TargetSegments);
        Assert.True(equivs[0].Llr > 5.0);

        Assert.True(target.IsNameLike("kora"));
        Assert.True(target.IsNameLike("Kora", ["s1", "s2", "s3"]));
        Assert.True(target.IsNameLike("melo"));
        Assert.False(target.IsNameLike("vana"));
        Assert.False(target.IsNameLike("river"));
        Assert.False(target.IsNameLike("i"));
    }

    [Fact]
    public void AllomorphAnalyzer_SkipsZeroAndBareMarkersAndClassifiesDistribution()
    {
        var segments = new List<IParsedSegment>();
        var targetSegs = new List<TargetSegment>();

        // Vowel stems take -em (PL) and consonant stems take -om (PL).
        string[] vStems = ["kaba", "milo", "zoru", "tavi", "pelu"];
        string[] cStems = ["balan", "dorin", "kepor", "sulan", "vamir"];

        var idx = 0;
        foreach (var s in vStems)
        {
            var id = $"v{idx++}";
            // Zero morph and bare '-' adjacent to -em must skip to stem unit.
            segments.Add(new ParsedSegment(id,
            [
                Analysed(s + "em",
                    Stem(s, "noun"),
                    Affix("-∅", "SG.ZERO", MorphRole.Inflectional, isZero: true),
                    Affix("-", "LINK", MorphRole.Affix),
                    Affix("-em", "PL", MorphRole.Inflectional))
            ]));
            targetSegs.Add(new TargetSegment(id, ["many", "items"]));
        }

        foreach (var s in cStems)
        {
            var id = $"c{idx++}";
            segments.Add(new ParsedSegment(id,
            [
                Analysed(s + "om",
                    Stem(s, "noun"),
                    Affix("∅-", "PREP.ZERO", MorphRole.Affix, isZero: true),
                    Affix("-om", "PL", MorphRole.Inflectional),
                    Affix("^0", "END.ZERO", MorphRole.Inflectional, isZero: true))
            ]));
            targetSegs.Add(new TargetSegment(id, ["several", "things"]));
        }

        // Prefixing gloss with spaces & parens (non-Leipzig) using MorphRole.Inflectional
        for (var i = 0; i < 5; i++)
        {
            segments.Add(new ParsedSegment($"p{i}",
            [
                Analysed("kapa" + i,
                    Affix("ka-", "FUT (before relative)", MorphRole.Inflectional),
                    Stem("pa" + i, "verb"))
            ]));
            segments.Add(new ParsedSegment($"q{i}",
            [
                Analysed("tupa" + i,
                    Affix("tu-", "FUT (before relative)", MorphRole.Inflectional),
                    Stem("pa" + i, "verb"))
            ]));
        }

        // Ambiguous and unparsed words are counted but excluded from tallies.
        segments.Add(new ParsedSegment("extra",
        [
            Ambiguous("ambigw", new ParsedReading([Stem("ambig", "n")])),
            Unparsed("unparsedw"),
        ]));

        var target = new TargetCorpusIndex(targetSegs);
        var report = AllomorphAnalyzer.Analyze(segments, new AllomorphOptions(MinCount: 5), target);

        Assert.Equal(20, report.AnalysedWords);
        Assert.Equal(1, report.AmbiguousWords);
        Assert.Equal(1, report.UnparsedWords);

        var pl = Assert.Single(report.Glosses, g => g.Gloss == "PL");
        Assert.Equal("left", pl.ConditioningSide);
        Assert.Equal(2, pl.Allomorphs.Count);

        var em = Assert.Single(pl.Allomorphs, a => a.Text == "-em");
        // Left unit skips -∅ and bare '-', landing on stem-final rune.
        Assert.DoesNotContain("-", em.LeftUnits.Keys);
        Assert.DoesNotContain("=", em.LeftUnits.Keys);
        Assert.Contains("a", em.LeftUnits.Keys);
        // Immediate left gloss is still "LINK"
        Assert.Equal(5, em.LeftGlosses["LINK"]);
        Assert.Equal(5, em.RightGlosses["#"]);
        Assert.NotNull(em.Equivalents);
        Assert.Contains(em.Equivalents!, e => e.Token == "many");

        var om = Assert.Single(pl.Allomorphs, a => a.Text == "-om");
        Assert.Equal(5, om.RightUnits["#"]); // ^0 skipped -> "#"
        Assert.Equal(5, om.RightGlosses["END.ZERO"]);

        var plPair = Assert.Single(pl.Pairs);
        Assert.Equal(AllomorphAnalyzer.VerdictComplementary, plPair.Verdict);

        // Space/paren gloss matched by role; both prefixes precede 'p' (overlapping).
        var fut = Assert.Single(report.Glosses, g => g.Gloss == "FUT (before relative)");
        Assert.Equal("right", fut.ConditioningSide);
        var futPair = Assert.Single(fut.Pairs);
        Assert.Equal(AllomorphAnalyzer.VerdictOverlapping, futPair.Verdict);

        // Higher MinCount yields too-few
        var tooFewReport = AllomorphAnalyzer.Analyze(segments, new AllomorphOptions(MinCount: 6));
        Assert.All(tooFewReport.Glosses.SelectMany(g => g.Pairs), p => Assert.Equal(AllomorphAnalyzer.VerdictTooFew, p.Verdict));
    }

    [Fact]
    public void ResidueAnalyzer_HandlesCombiningMarksScriptFilterAndFourWaySplit()
    {
        const string devaStem1 = "\u0915\u092C\u093E"; // Mc trailing vowel sign AA
        const string devaStem1Bare = "\u0915\u092C";
        const string devaStem2 = "\u0917\u0921\u093E";
        const string devaStem3 = "\u091A\u092A\u093E";
        const string devaSuffix = "\u0928\u0941"; // synthetic suffix

        var segments = new List<IParsedSegment>();
        // 4 analysed Devanagari-script tokens + 0 Latin -> 100% dominant block
        for (var i = 0; i < 3; i++)
        {
            segments.Add(new ParsedSegment($"a{i}",
            [
                Analysed(devaStem1, Stem(devaStem1, "n1")),
                Analysed(devaStem2, Stem(devaStem2, "n2")),
                Analysed(devaStem3, Stem(devaStem3, "n3")),
            ]));
        }

        // Unparsed test tokens across Devanagari and non-vernacular categories.
        const string devaExtStem = "\u091C\u092D\u093E";
        const string devaPrefix = "\u092A\u093F";
        // Unknown stem with known affixes via StemsMap.
        const string unkRootWord = "\u0924\u0932\u0941\u0928\u0941";
        const string proposedRoot = "\u0924\u0932\u0941";
        // 4) Unknown stem bare via StemsMap -> "\u0926\u092C\u093E"
        const string unkBareWord = "\u0926\u092C\u093E";
        // 5) Unexplained -> "\u092B\u0930\u0941"
        const string unexplainedWord = "\u092B\u0930\u0941";
        // 6) Non-vernacular tokens filtered out by ScriptFilterMode.Auto
        const string nonVernAscii = "noiseword";
        const string nonVernDigits = "999";

        var targetSegs = new List<TargetSegment>();
        for (var i = 0; i < 3; i++)
        {
            var segId = $"u{i}";
            segments.Add(new ParsedSegment(segId,
            [
                Unparsed(devaStem1Bare + devaSuffix),
                Unparsed(devaStem2 + devaSuffix),
                Unparsed(devaStem3 + devaSuffix),
                Unparsed(devaPrefix + devaExtStem),
                Unparsed(unkRootWord),
                Unparsed(unkBareWord),
                Unparsed(unexplainedWord),
                Unparsed(nonVernAscii),
                Unparsed(nonVernDigits),
            ]));
            targetSegs.Add(new TargetSegment(segId, ["Zorba", $"verb{i}"]));
        }
        targetSegs.Add(new TargetSegment("bg1", ["other", "words"]));
        targetSegs.Add(new TargetSegment("bg2", ["more", "text"]));

        var stemsMap = new Dictionary<string, WordStemResult>(StringComparer.Ordinal)
        {
            [unkRootWord] = new(unkRootWord, [new StemCandidate(proposedRoot, "V", 1, 0.9)]),
            [unkBareWord] = new(unkBareWord, [new StemCandidate(unkBareWord, "N", 0, 0.5)]),
        };

        var externalStems = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [devaExtStem] = "ext-noun",
        };

        var target = new TargetCorpusIndex(targetSegs);

        // Without StripCombining, devaStem1Bare + devaSuffix does NOT match devaStem1
        var noStrip = ResidueAnalyzer.Analyze(segments, new ResidueOptions(
            MinTokens: 3,
            MinStemLen: 2,
            ScriptFilter: ScriptFilterMode.Auto,
            StripCombining: false,
            ExternalStems: externalStems,
            StemsMap: stemsMap), target);
        Assert.Equal(9, noStrip.MatchedKnownStemTokens); // 3*devaStem2 + 3*devaStem3 + 3*devaExtStem

        // With StripCombining: true, devaStem1Bare + devaSuffix matches too
        var report = ResidueAnalyzer.Analyze(segments, new ResidueOptions(
            MinTokens: 3,
            MinStemLen: 2,
            ScriptFilter: ScriptFilterMode.Auto,
            StripCombining: true,
            ExternalStems: externalStems,
            StemsMap: stemsMap), target);

        Assert.Equal(6, report.FilteredNonVernacularTokens); // 3*noiseword + 3*999
        Assert.Equal(2, report.FilteredNonVernacularTypes);
        Assert.Equal(12, report.MatchedKnownStemTokens);
        Assert.Equal(4, report.MatchedKnownStemTypes);
        Assert.Equal(3, report.UnknownStemKnownAffixesTokens);
        Assert.Equal(1, report.UnknownStemKnownAffixesTypes);
        Assert.Equal(3, report.UnknownStemBareTokens);
        Assert.Equal(1, report.UnknownStemBareTypes);
        Assert.Equal(3, report.UnexplainedTokens);
        Assert.Equal(1, report.UnexplainedTypes);

        var sufGroup = Assert.Single(report.AffixGroups, g => g.Side == "suffix" && g.Leftover == devaSuffix);
        Assert.Equal(9, sufGroup.Tokens);
        Assert.Equal(3, sufGroup.DistinctStems);
        Assert.Equal("missing-rule-or-sandhi", sufGroup.GapKind);
        Assert.True(sufGroup.NameLike);
        Assert.NotNull(sufGroup.Equivalents);
        Assert.Contains(sufGroup.Equivalents!, e => e.Token == "zorba");

        Assert.Contains(report.AffixGroups, g => g.Side == "prefix" && g.Leftover == devaPrefix);

        var root = Assert.Single(report.ProposedRoots);
        Assert.Equal(proposedRoot, root.Stem);
        Assert.Equal("V", root.Pos);
        Assert.Equal(3, root.TotalTokens);
        Assert.Equal(1, root.MaxAffixCount);

        var unexp = Assert.Single(report.UnexplainedTop);
        Assert.Equal(unexplainedWord, unexp.Word);
        Assert.True(unexp.NameLike);
        Assert.Single(report.UnmatchedFinal3);
    }

    [Fact]
    public void DoublesAnalyzer_ClassifiesAllFourClassesAndStripParens()
    {
        var segments = new List<IParsedSegment>
        {
            new ParsedSegment("s1",
            [
                // 1. IdenticalMorphsAndGloss
                Ambiguous("wident",
                    new ParsedReading([Stem("kaba", "stone"), Affix("-em", "PL")]),
                    new ParsedReading([Stem("kaba", "stone"), Affix("-em", "PL")])),

                // 2. IdenticalGlossDiffSurface -> DuplicateRoutePair ("-em" vs "-om" for PL)
                Ambiguous("wroute",
                    new ParsedReading([Stem("milo", "river"), Affix("-em", "PL")]),
                    new ParsedReading([Stem("milo", "river"), Affix("-om", "PL")])),

                // 3. SameStemDiffTags
                Ambiguous("wtags",
                    new ParsedReading([Stem("zoru", "walk"), Affix("-ta", "PST")]),
                    new ParsedReading([Stem("zoru", "walk"), Affix("-ta", "HAB")])),

                // 4. DiffStemOrSense (also tests StripParens when qualifiers differ)
                Ambiguous("wsense",
                    new ParsedReading([Stem("tavi", "tree (tall)")]),
                    new ParsedReading([Stem("tavi", "tree (short)")])),
            ]),
        };

        var report = DoublesAnalyzer.Analyze(segments, new DoublesOptions(StripParens: false));
        Assert.Equal(4, report.AmbiguousWords);
        Assert.Equal(4, report.AmbiguousTypes);

        Assert.Equal(1, report.ClassCounts.Single(c => c.Class == DoublesAnalyzer.IdenticalMorphsAndGloss).Types);
        Assert.Equal(1, report.ClassCounts.Single(c => c.Class == DoublesAnalyzer.IdenticalGlossDiffSurface).Types);
        Assert.Equal(1, report.ClassCounts.Single(c => c.Class == DoublesAnalyzer.SameStemDiffTags).Types);
        Assert.Equal(1, report.ClassCounts.Single(c => c.Class == DoublesAnalyzer.DiffStemOrSense).Types);

        var dup = Assert.Single(report.DuplicateRoutePairs);
        Assert.Equal("PL", dup.Gloss);
        Assert.Equal("-em", dup.TextA);
        Assert.Equal("-om", dup.TextB);

        // With StripParens = true, "wsense" collapses to IdenticalMorphsAndGloss
        var stripped = DoublesAnalyzer.Analyze(segments, new DoublesOptions(StripParens: true));
        Assert.Equal(2, stripped.ClassCounts.Single(c => c.Class == DoublesAnalyzer.IdenticalMorphsAndGloss).Types);
        Assert.Equal(0, stripped.ClassCounts.Single(c => c.Class == DoublesAnalyzer.DiffStemOrSense).Types);
    }

    [Fact]
    public void GapsAnalyzer_FindsCohortScopedMissingCellAndRespectsMorphRole()
    {
        var segments = new List<IParsedSegment>();
        var words = new List<IParsedWord>();

        // 5 cohort stems across BARE, PL, and "FUT (before relative)".
        string[] cohortStems = ["kaba", "milo", "zoru", "tavi", "pelu"];
        foreach (var st in cohortStems)
        {
            for (var i = 0; i < 8; i++)
                words.Add(Analysed(st, Stem(st, st)));
            for (var i = 0; i < 8; i++)
                words.Add(Analysed(st + "em", Stem(st, st), Affix("-em", "PL")));
            for (var i = 0; i < 8; i++)
                words.Add(Analysed("ka" + st, Affix("ka-", "FUT (before relative)", MorphRole.Inflectional), Stem(st, st)));
        }

        // Stem "nora" has 20 tokens in BARE/PL and 0 in FUT (PZero < 0.05).
        for (var i = 0; i < 10; i++)
            words.Add(Analysed("nora", Stem("nora", "nora")));
        for (var i = 0; i < 10; i++)
            words.Add(Analysed("noraem", Stem("nora", "nora"), Affix("-em", "PL")));

        // Unparsed word sharing >=3-rune prefix with "nora" -> unparsed hint
        words.Add(Unparsed("noraka"));
        words.Add(Unparsed("noraka"));

        segments.Add(new ParsedSegment("g1", words));

        var report = GapsAnalyzer.Analyze(segments, new GapsOptions(
            MinStemTokens: 20,
            MinStemCells: 2,
            MinCellTokens: 10,
            MinExpected: 5.0,
            MaxP: 0.05,
            MinCohortStems: 5,
            MinSharedCells: 2));

        var gap = Assert.Single(report.Gaps);
        // Stem is "nora" (NOT mistaken for the prefix "FUT (before relative)"!)
        Assert.Equal("nora", gap.Stem);
        Assert.Equal("FUT (before relative)", gap.MissingCell);
        Assert.Equal(5, gap.CohortStems);
        Assert.True(gap.Expected >= 5.0);
        Assert.True(gap.PZero < 0.01);
        Assert.Contains(gap.UnparsedHints, h => h.Word == "noraka" && h.Tokens == 2);

        // Exclude "FUT (before relative)" collapses it into BARE -> no missing cell
        var excluded = GapsAnalyzer.Analyze(segments, new GapsOptions(
            MinStemTokens: 20,
            MinStemCells: 2,
            MinCellTokens: 10,
            MinExpected: 5.0,
            MaxP: 0.05,
            MinCohortStems: 5,
            MinSharedCells: 2,
            Exclude: ["FUT (before relative)"]));
        Assert.Empty(excluded.Gaps);

        // Explicit Cells restricts candidate cells
        var explicitCells = GapsAnalyzer.Analyze(segments, new GapsOptions(
            MinStemTokens: 20,
            MinStemCells: 2,
            MinCellTokens: 10,
            MinExpected: 5.0,
            MaxP: 0.05,
            MinCohortStems: 5,
            MinSharedCells: 2,
            Cells: ["BARE", "PL"]));
        Assert.Empty(explicitCells.Gaps);
    }

    [Fact]
    public void CoocAnalyzer_ComputesUnorderedAndOrderedAsymmetry()
    {
        var words = new List<IParsedWord>();
        // 30 words with A before B (ka-stem-em)
        for (var i = 0; i < 30; i++)
            words.Add(Analysed("kapem", Affix("ka-", "PRE"), Stem("p", "v"), Affix("-em", "SUF")));
        // 30 words with A only (ka-stem-ta)
        for (var i = 0; i < 30; i++)
            words.Add(Analysed("kapta", Affix("ka-", "PRE"), Stem("p", "v"), Affix("-ta", "OTH")));
        // 30 words with B only (zu-stem-em)
        for (var i = 0; i < 30; i++)
            words.Add(Analysed("zupem", Affix("zu-", "ALT"), Stem("p", "v"), Affix("-em", "SUF")));
        // 60 words with neither A nor B (re-stem-ta)
        for (var i = 0; i < 60; i++)
            words.Add(Analysed("repta", Affix("re-", "MOD"), Stem("p", "v"), Affix("-ta", "OTH")));
        // 10 single-morph words (excluded from AffixAffix denominator, included in All)
        for (var i = 0; i < 10; i++)
            words.Add(Analysed("bare", Stem("bare", "n")));

        var segments = new List<IParsedSegment> { new ParsedSegment("c1", words) };

        // Unordered AffixAffix: N = 150
        var unordered = CoocAnalyzer.Analyze(segments, new CoocOptions(
            Scope: CoocScope.AffixAffix,
            Ordered: false,
            MinCount: 20,
            MinExpected: 5.0,
            MinLlr: 1.0));
        Assert.Equal(160, unordered.AnalysedWords);
        Assert.Equal(150, unordered.MultiPartWords);
        Assert.Equal(150, unordered.DenominatorN);

        // Ordered counts: PRE before SUF = 30 (over), SUF before PRE = 0 (under).
        var ordered = CoocAnalyzer.Analyze(segments, new CoocOptions(
            Scope: CoocScope.AffixAffix,
            Ordered: true,
            MinCount: 20,
            MinExpected: 5.0,
            MinLlr: 10.0));

        var preSufOver = Assert.Single(ordered.Over, p => p.A == "PRE" && p.B == "SUF");
        Assert.Equal(30, preSufOver.Observed);
        Assert.Equal(12.0, preSufOver.Expected, 6);
        Assert.Equal(CoocDirection.Over, preSufOver.Direction);

        var sufPreUnder = Assert.Single(ordered.Under, p => p.A == "SUF" && p.B == "PRE");
        Assert.Equal(0, sufPreUnder.Observed);
        Assert.Equal(12.0, sufPreUnder.Expected, 6);
        Assert.Equal(CoocDirection.Under, sufPreUnder.Direction);

        // Scope All includes single-morph words in denominator (N = 160) and allows stems
        var allScope = CoocAnalyzer.Analyze(segments, new CoocOptions(
            Scope: CoocScope.All,
            Ordered: false,
            MinCount: 10,
            MinExpected: 1.0,
            MinLlr: 1.0,
            Exclude: ["MOD"]));
        Assert.Equal(160, allScope.DenominatorN);
        Assert.DoesNotContain(allScope.Over.Concat(allScope.Under), p => p.A == "MOD" || p.B == "MOD");
    }

    [Fact]
    public void AllomorphAnalyzer_SkipsBareEqualsMarkerAndFiltersByGloss()
    {
        var segments = new List<IParsedSegment>
        {
            new ParsedSegment("a1",
            [
                Analysed("kabaem", Stem("kaba", "n"), Affix("=", "CLIT", MorphRole.Affix), Affix("-em", "PL")),
                Analysed("miloem", Stem("milo", "n"), Affix("=", "CLIT", MorphRole.Affix), Affix("-em", "PL")),
                Analysed("kabaar", Stem("kaba", "n"), Affix("-ar", "SG")),
                Analysed("miloar", Stem("milo", "n"), Affix("-ar", "SG")),
            ]),
        };

        var filtered = AllomorphAnalyzer.Analyze(segments, new AllomorphOptions(Gloss: "SG", MinCount: 2));
        var sg = Assert.Single(filtered.Glosses);
        Assert.Equal("SG", sg.Gloss);
        Assert.Single(sg.Allomorphs);
        Assert.Empty(sg.Pairs);

        var plOnly = AllomorphAnalyzer.Analyze(segments, new AllomorphOptions(Gloss: "PL", MinCount: 2));
        var pl = Assert.Single(plOnly.Glosses);
        var em = Assert.Single(pl.Allomorphs);
        Assert.DoesNotContain("=", em.LeftUnits.Keys);
        Assert.Equal(1, em.LeftUnits["a"]);
        Assert.Equal(1, em.LeftUnits["o"]);
        Assert.Equal(2, em.LeftGlosses["CLIT"]);
    }

    [Fact]
    public void ResidueAnalyzer_IsolatesSuffixPrefixAndDetectsPossibleCompound()
    {
        var segments = new List<IParsedSegment>
        {
            new ParsedSegment("r1",
            [
                Analysed("kaba", Stem("kaba", "n1")),
                Analysed("tavi", Stem("tavi", "n2")),
                Analysed("milo", Stem("milo", "n3")),
                Unparsed("kabatavi"),
                Unparsed("kabatavi"),
                Unparsed("kabatavi"),
                Unparsed("miloza"),
                Unparsed("miloza"),
                Unparsed("pikaba"),
                Unparsed("pikaba"),
            ]),
        };

        var suffixOnly = ResidueAnalyzer.Analyze(segments, new ResidueOptions(
            Side: ResidueSide.Suffix,
            MinTokens: 2,
            MinStemLen: 3));
        Assert.Equal(5, suffixOnly.MatchedKnownStemTokens);
        Assert.Equal(2, suffixOnly.UnmatchedTokens);
        var compound = Assert.Single(suffixOnly.AffixGroups, g => g.Leftover == "tavi");
        Assert.Equal("suffix", compound.Side);
        Assert.Equal("possible-compound", compound.GapKind);
        Assert.Contains(suffixOnly.AffixGroups, g => g.Side == "suffix" && g.Leftover == "za");
        Assert.DoesNotContain(suffixOnly.AffixGroups, g => g.Side == "prefix");

        var prefixOnly = ResidueAnalyzer.Analyze(segments, new ResidueOptions(
            Side: ResidueSide.Prefix,
            MinTokens: 2,
            MinStemLen: 3));
        Assert.Equal(5, prefixOnly.MatchedKnownStemTokens);
        Assert.Contains(prefixOnly.AffixGroups, g => g.Side == "prefix" && g.Leftover == "pi");
        Assert.DoesNotContain(prefixOnly.AffixGroups, g => g.Side == "suffix");
    }

    [Fact]
    public void GapsAnalyzer_MinSharedCellsZeroUsesGlobalEligibleCohort()
    {
        var words = new List<IParsedWord>();
        string[] cohortStems = ["kaba", "milo", "zoru", "tavi", "pelu"];
        foreach (var st in cohortStems)
        {
            for (var i = 0; i < 6; i++)
                words.Add(Analysed(st + "a", Stem(st, st), Affix("-a", "CELLA")));
            for (var i = 0; i < 6; i++)
                words.Add(Analysed(st + "b", Stem(st, st), Affix("-b", "CELLB")));
        }

        // Target stem "nora" shares 0 cells with the cohort (only CELLC and CELLD).
        for (var i = 0; i < 10; i++)
            words.Add(Analysed("norac", Stem("nora", "nora"), Affix("-c", "CELLC")));
        for (var i = 0; i < 10; i++)
            words.Add(Analysed("norad", Stem("nora", "nora"), Affix("-d", "CELLD")));

        var segments = new List<IParsedSegment> { new ParsedSegment("g0", words) };

        var scoped = GapsAnalyzer.Analyze(segments, new GapsOptions(
            MinStemTokens: 20,
            MinStemCells: 2,
            MinCellTokens: 10,
            MinExpected: 5.0,
            MaxP: 0.05,
            MinCohortStems: 5,
            MinSharedCells: 2));
        Assert.Empty(scoped.Gaps);

        var global = GapsAnalyzer.Analyze(segments, new GapsOptions(
            MinStemTokens: 20,
            MinStemCells: 2,
            MinCellTokens: 10,
            MinExpected: 5.0,
            MaxP: 0.05,
            MinCohortStems: 5,
            MinSharedCells: 0));
        Assert.Equal(2, global.Gaps.Count);
        Assert.Contains(global.Gaps, g => g.Stem == "nora" && g.MissingCell == "CELLA" && g.CohortStems == 5);
        Assert.Contains(global.Gaps, g => g.Stem == "nora" && g.MissingCell == "CELLB" && g.CohortStems == 5);
    }

    [Fact]
    public void DoublesAnalyzer_PopulatesTargetEquivalents()
    {
        var segments = new List<IParsedSegment>
        {
            new ParsedSegment("d1", [Ambiguous("wtarget", new ParsedReading([Stem("kaba", "a")]), new ParsedReading([Stem("milo", "b")]))]),
            new ParsedSegment("d2", [Ambiguous("wtarget", new ParsedReading([Stem("kaba", "a")]), new ParsedReading([Stem("milo", "b")]))]),
            new ParsedSegment("d3", [Ambiguous("wtarget", new ParsedReading([Stem("kaba", "a")]), new ParsedReading([Stem("milo", "b")]))]),
        };

        var target = new TargetCorpusIndex(
        [
            new("d1", ["Kora", "walked"]),
            new("d2", ["Kora", "rested"]),
            new("d3", ["Kora", "spoke"]),
            new("d4", ["other", "words"]),
            new("d5", ["more", "text"]),
            new("d6", ["plain", "line"]),
        ]);

        var report = DoublesAnalyzer.Analyze(segments, target: target);
        var entry = Assert.Single(report.TopAmbiguous);
        Assert.Equal("wtarget", entry.Word);
        Assert.NotNull(entry.Equivalents);
        var topEq = Assert.Single(entry.Equivalents!, e => e.Token == "kora");
        Assert.Equal(3, topEq.SharedSegments);
        Assert.True(topEq.Llr > 5.0);
    }
}
