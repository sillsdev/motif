using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Timing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Proves the rule editor with the real parser on a synthetic language: the segment-only nasal chain (class to
/// nasal, archiphoneme deleted before a nasal, archiphoneme to the velar nasal elsewhere), rule order, disabling,
/// multi-item rules, insertion and optional context items. The sounds are synthetic; N is the archiphoneme and x
/// the velar nasal.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
[Trait("MotifTestLevel", "System")]
public sealed class RealParserRuleEditorTests(
    RealParserRuleEditorTests.Templates templates,
    ITestOutputHelper output)
    : IClassFixture<RealParserRuleEditorTests.Templates>
{
    private static readonly string[] Letters = ["p", "t", "k", "m", "n", "x", "a", "u", "i", "N"];
    private static readonly string[] Stems = ["puk", "tak", "kan", "apa"];

    public sealed class Templates : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-real-parser-rule-editor-");
        private readonly string _preparedDir;
        private readonly string _featuredDir;
        private readonly string _fwDataName;
        private int _next;

        internal PanGlossInvoker Invoker { get; } = new();
        internal Dictionary<CanonicalId, string> FeaturedNames { get; }
        internal CanonicalId[] FeaturedRules { get; }
        internal Dictionary<string, CanonicalId> FeaturedPhonemes { get; }

        public Templates(PristineProjectFixture pristine)
        {
            try
            {
                _preparedDir = Path.Combine(_root, "prepared");
                _featuredDir = Path.Combine(_root, "featured");

                string preparedSource;
                using (var prepared = pristine.NewScratch())
                {
                    RealParserProject.PrepareForParsing(prepared, Letters);
                    _fwDataName = Path.GetFileName(prepared.ProjectId.Path);
                    preparedSource = Path.GetDirectoryName(prepared.ProjectId.Path)!;
                }
                StageTemplate(preparedSource, _preparedDir);

                string featuredSource;
                using (var featured = pristine.NewScratch())
                {
                    RealParserProject.PrepareForParsing(featured);
                    var built = BuildChain(featured, featured: true);
                    FeaturedNames = built.Names;
                    FeaturedRules = built.Rules;
                    FeaturedPhonemes = built.Phonemes;
                    new FwDataProjectLoader().SavePrivate(featured);
                    featuredSource = Path.GetDirectoryName(featured.ProjectId.Path)!;
                }
                StageTemplate(featuredSource, _featuredDir);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal LcmCache OpenPreparedCopy() => OpenTemplateCopy(_preparedDir, "prepared");

        internal Chain OpenFeaturedCopy()
        {
            var cache = OpenTemplateCopy(_featuredDir, "featured");
            return new Chain(cache.ProjectId.Path, new Dictionary<CanonicalId, string>(FeaturedNames, CanonicalId.ByGuid),
                cache, FeaturedRules, FeaturedPhonemes);
        }

        private LcmCache OpenTemplateCopy(string templateDir, string label)
        {
            var dir = Path.Combine(_root, $"{label}-{Interlocked.Increment(ref _next)}");
            PristineProjectFixture.CopyFieldWorksProjectFiles(templateDir, dir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(dir, _fwDataName));
        }

        private static void StageTemplate(string sourceDir, string templateDir)
        {
            var stagingDir = templateDir + ".staging";
            // Copy only after disposing the cache so Windows does not hit a lock on .fwdata.
            try
            {
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, stagingDir);
                Directory.Move(stagingDir, templateDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        public void Dispose()
        {
            Invoker.Dispose();
            TryDeleteDirectory(_root);
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal sealed record Chain(string Path, Dictionary<CanonicalId, string> Names, LcmCache Cache,
        CanonicalId[] Rules, Dictionary<string, CanonicalId> Phonemes);

    private static Proposal SeedOps(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return Proposal(operations);
    }

    private static (CanonicalId Entry, CanonicalId Msa, CanonicalId Form) SeedStem(
        LcmCache cache, string form, CanonicalId category, CanonicalId? inflectionClass = null)
    {
        var proposal = SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category, InflectionClass: inflectionClass))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create),
            Created(proposal, LexEntryLexemeFormOperationKinds.CreateLexemeForm));
    }

    private static void AddPhoneme(LcmCache cache, string letter) =>
        SeedOps(cache, AuthorPhonemeComposer.Build(cache, new(letter, [letter], null)));

    /// <summary>The nasal chain authored in the order that fails: the elsewhere rule first.</summary>
    private static Chain BuildChain(LcmCache cache, bool featured, bool reuseExistingPhonemes = false)
    {
        Dictionary<string, CanonicalId> phonemes;
        if (reuseExistingPhonemes)
        {
            phonemes = Letters.ToDictionary(letter => letter, letter => PhonemeId(cache, letter));
        }
        else
        {
            phonemes = new Dictionary<string, CanonicalId>();
            var place = featured ? MakeFeature(cache, "place", "labial", "coronal", "velar", "unspecified") : default;
            var nasal = featured ? MakeFeature(cache, "nasal", "plus", "minus") : default;
            foreach (var letter in Letters)
            {
                var bundle = new List<PhonologicalFeatureValue>();
                if (featured && SpecOf(letter) is { } spec)
                {
                    bundle.Add(new(place.Feature, place.Values[spec.Place]));
                    bundle.Add(new(nasal.Feature, nasal.Values[spec.Nasal ? "plus" : "minus"]));
                }
                phonemes[letter] = Created(SeedOps(cache, AuthorPhonemeComposer.Build(cache,
                    new(letter, [letter], bundle.Count == 0 ? null : bundle))), PhPhonemeSetPhonemesOperationKinds.Create);
            }
        }
        var classes = new Dictionary<string, CanonicalId>();
        foreach (var (name, members) in new[] { ("NSLAB", "p"), ("NSCOR", "t"), ("NSVEL", "k"), ("NASAL", "mnx") })
            classes[name] = Created(SeedOps(cache, AuthorNaturalClassComposer.Build(cache, new(name, name,
                members.Select(c => phonemes[c.ToString()]).ToArray()))), PhPhonDataNaturalClassesOperationKinds.Create);

        var category = AddCategory(cache, "Word");
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        foreach (var stem in Stems) names[SeedStem(cache, stem, category).Form] = stem;
        var prefix = SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("paN",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "nominalise", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, category))));
        names[Created(prefix, LexEntryLexemeFormOperationKinds.CreateLexemeForm)] = "paN";

        EnvironmentContext N() => new(Phoneme: phonemes["N"]);
        EnvironmentContext Plus() => new(Boundary: "morpheme");
        PhonologicalRuleItem Seg(string s) => new(Phoneme: phonemes[s]);
        PhonologicalRuleItem Class(string s) => new(NaturalClass: classes[s]);
        var rules = new List<CanonicalId>();
        void Add(string name, PhonologicalRuleItem[] input, PhonologicalRuleItem[] output,
            EnvironmentContext[] left, EnvironmentContext[] right)
        {
            var existing = cache.LangProject.PhonologicalDataOA.PhonRulesOS;
            rules.Add(Created(SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new(name,
                PhonologicalRuleDirection.Simultaneous, input, output, left, right,
                existing.Count == 0 ? null : new Placement(Id(existing[^1]), null)))), PhPhonDataPhonRulesOperationKinds.Create));
        }
        Add("R3 N to x elsewhere", [Seg("N")], [Seg("x")], [], []);
        Add("R1a labial to m", [Class("NSLAB")], [Seg("m")], [N(), Plus()], []);
        Add("R1b coronal to n", [Class("NSCOR")], [Seg("n")], [N(), Plus()], []);
        Add("R1c velar to x", [Class("NSVEL")], [Seg("x")], [N(), Plus()], []);
        Add("R2 N deleted before a nasal", [Seg("N")], [], [], [Plus(), new(NaturalClass: classes["NASAL"])]);
        return new(cache.ProjectId.Path, names, cache, rules.ToArray(), phonemes);
    }

    private Chain BuildFeatureless() => BuildChain(templates.OpenPreparedCopy(), featured: false, reuseExistingPhonemes: true);

    private static (string Place, bool Nasal)? SpecOf(string letter) => letter switch
    {
        "p" => ("labial", false), "t" => ("coronal", false), "k" => ("velar", false),
        "m" => ("labial", true), "n" => ("coronal", true), "x" => ("velar", true), "N" => ("unspecified", true),
        "a" or "u" or "i" => ("unspecified", false),
        _ => null,
    };

    private static (CanonicalId Feature, Dictionary<string, CanonicalId> Values) MakeFeature(
        LcmCache cache, string name, params string[] valueNames)
    {
        var values = new Dictionary<string, CanonicalId>();
        IFsClosedFeature feature = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            cache.LangProject.PhFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, name);
            feature.Abbreviation.set_String(cache.DefaultAnalWs, name);
            foreach (var valueName in valueNames)
            {
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, valueName);
                value.Abbreviation.set_String(cache.DefaultAnalWs, valueName);
                values[valueName] = Id(value);
            }
        });
        return (Id(feature), values);
    }

    private static void Reorder(Chain chain) => SeedOps(chain.Cache, OrderPhonologicalRulesComposer.Build(chain.Cache,
        new(Order: [chain.Rules[1], chain.Rules[2], chain.Rules[3], chain.Rules[4], chain.Rules[0]])));

    private async Task<Dictionary<string, string[]>> ReadingsBatch(Chain chain, params string[] words)
    {
        var outcome = Assert.IsType<PanGlossOutcome.Completed>(await templates.Invoker.RunAsync(
            new PanGlossRequest.Batch(chain.Path, words, Wait.Scaled(TimeSpan.FromSeconds(120)))
            {
                CollectAnalyses = true,
            }, "rule-editor-batch", CancellationToken.None));
        var rows = ParseMorphEvidence.Read(outcome.MorphologyOutput!, words);
        Assert.Equal(words.Length, rows.Count);
        var map = new Dictionary<string, string[]>(words.Length, StringComparer.Ordinal);
        for (var i = 0; i < words.Length; i++)
        {
            var row = rows[i];
            Assert.False(row.Capped || row.TimedOut || row.InvalidShape, words[i]);
            Assert.False(row.Screened, words[i]);
            Assert.Empty(row.Unavailable);
            Assert.Null(row.Refusal);
            var readings = row.Analyses.Select(analysis => string.Join("+", analysis.Morphs.Select(morph =>
                chain.Names.TryGetValue(CanonicalId.FromGuid(Guid.Parse(morph.Form!)), out var name) ? name : "?" + morph.Form)))
                .Distinct().Order(StringComparer.Ordinal).ToArray();
            output.WriteLine($"{words[i]}: {(readings.Length == 0 ? "no analysis" : string.Join(" | ", readings))}");
            map[words[i]] = readings;
        }
        return map;
    }

    private static void Save(Chain chain) => new FwDataProjectLoader().SavePrivate(chain.Cache);

    [RealParserFact]
    public async Task TheNasalChainParsesOnlyOnceTheRulesAreInTheRightOrderAndStopsWhenARuleIsDisabled()
    {
        var chain = templates.OpenFeaturedCopy();
        using var cache = chain.Cache;

        // The elsewhere rule comes first, so the archiphoneme is gone before the class rules can see it.
        var before = await ReadingsBatch(chain, "paxpuk", "pamuk");
        Assert.Equal(["paN+puk"], before["paxpuk"]);
        Assert.Empty(before["pamuk"]); // this rule order leaves no reading for pamuk

        Reorder(chain);
        Save(chain);
        var reordered = await ReadingsBatch(chain, "pamuk", "panak", "paxan", "paxapa", "paxpuk");
        Assert.Equal(["paN+puk"], reordered["pamuk"]);
        Assert.Equal(["paN+tak"], reordered["panak"]);
        Assert.Equal(["paN+kan"], reordered["paxan"]);
        Assert.Equal(["paN+apa"], reordered["paxapa"]);
        Assert.Empty(reordered["paxpuk"]);

        var deletion = chain.Rules[4];
        SeedOps(cache, SetPhonologicalRuleDisabledComposer.Build(cache, new(deletion, false, true)));
        Save(chain);
        var disabled = await ReadingsBatch(chain, "pamuk", "paxmuk");
        Assert.Empty(disabled["pamuk"]); // this rule order leaves no reading for pamuk
        Assert.Equal(["paN+puk"], disabled["paxmuk"]);

        SeedOps(cache, SetPhonologicalRuleDisabledComposer.Build(cache, new(deletion, true, false)));
        Save(chain);
        var reenabled = await ReadingsBatch(chain, "pamuk");
        Assert.Equal(["paN+puk"], reenabled["pamuk"]);

        // Moving one rule reaches the same order as naming the whole order.
        SeedOps(cache, OrderPhonologicalRulesComposer.Build(cache, new(Rule: chain.Rules[0], Before: chain.Rules[1])));
        Save(chain);
        var moved = await ReadingsBatch(chain, "pamuk");
        Assert.Empty(moved["pamuk"]); // this rule order leaves no reading for pamuk
    }

    [RealParserFact]
    public async Task ARuleEditedInPlaceRunsAsEditedAndADeletedRuleStopsRunning()
    {
        var chain = templates.OpenFeaturedCopy();
        using var cache = chain.Cache;
        Reorder(chain);
        Save(chain);
        Assert.Equal(["paN+tak"], (await ReadingsBatch(chain, "panak"))["panak"]);

        // R1b now changes the coronal into the velar nasal instead.
        SeedOps(cache, EditPhonologicalRuleComposer.Build(cache, new(chain.Rules[2],
            new(Name: "R1b coronal to x", Output: [new(Phoneme: chain.Phonemes["x"])]),
            new(Output: [new(Phoneme: chain.Phonemes["n"])]))));
        Save(chain);
        var edited = await ReadingsBatch(chain, "panak", "paxak");
        Assert.Empty(edited["panak"]);
        Assert.Equal(["paN+tak"], edited["paxak"]);

        SeedOps(cache, DeletePhonologicalRuleComposer.Build(cache, new(chain.Rules[2], "R1b coronal to x")));
        Save(chain);
        var deleted = await ReadingsBatch(chain, "paxak", "paxtak");
        Assert.Empty(deleted["paxak"]);
        Assert.Equal(["paN+tak"], deleted["paxtak"]);
    }

    [RealParserFact]
    public async Task AFeaturelessGrammarAppliesTheSegmentClassesInTheChain()
    {
        // Since PanGloss 0.15.0 (#120), featureless grammars apply natural classes in rewrite rules.
        var chain = BuildFeatureless();
        using var cache = chain.Cache;
        Reorder(chain);
        Save(chain);
        Assert.Equal(["paN+puk"], (await ReadingsBatch(chain, "pamuk"))["pamuk"]);
    }

    [RealParserFact]
    public async Task AnInsertionRuleAndADeletionRuleParse()
    {
        using var cache = templates.OpenPreparedCopy();
        var category = AddCategory(cache, "Word");
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        foreach (var stem in new[] { "pta", "kini" }) names[SeedStem(cache, stem, category).Form] = stem;
        PhonologicalRuleItem Seg(string s) => new(Phoneme: PhonemeId(cache, s));
        var first = Created(SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("insert i between p and t",
            PhonologicalRuleDirection.Simultaneous, [], [Seg("i")], [new(Phoneme: PhonemeId(cache, "p"))],
            [new(Phoneme: PhonemeId(cache, "t"))]))), PhPhonDataPhonRulesOperationKinds.Create);
        SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("delete n before i",
            PhonologicalRuleDirection.Simultaneous, [Seg("n")], [], [], [new(Phoneme: PhonemeId(cache, "i"))],
            new Placement(first, null))));
        var chain = new Chain(cache.ProjectId.Path, names, cache, [], []);
        Save(chain);

        var parsed = await ReadingsBatch(chain, "pita", "pta", "kii", "kini");
        Assert.Equal(["pta"], parsed["pita"]);
        Assert.Empty(parsed["pta"]);
        Assert.Equal(["kini"], parsed["kii"]);
        Assert.Empty(parsed["kini"]);
    }

    [RealParserFact]
    public async Task AClassRestrictedRuleAtAMorphemeBoundaryChangesOnlyStemsOfThatClass()
    {
        using var cache = templates.OpenPreparedCopy();
        AddPhoneme(cache, "w");
        var category = AddCategory(cache, "Verb");
        var classA = Created(SeedOps(cache, AuthorInflectionClassComposer.Build(cache, new(category, "A", Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);
        var classB = Created(SeedOps(cache, AuthorInflectionClassComposer.Build(cache, new(category, "B", Anal(cache)))),
            PartOfSpeechInflectionClassesOperationKinds.Create);
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        names[SeedStem(cache, "kau", category, classA).Form] = "kau";
        names[SeedStem(cache, "tau", category, classB).Form] = "tau";
        var suffix = SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("wa",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), "passive", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, category, category))));
        names[Created(suffix, LexEntryLexemeFormOperationKinds.CreateLexemeForm)] = "wa";
        var rule = Created(SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("u to i before the suffix w",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: PhonemeId(cache, "u"))],
            [new(Phoneme: PhonemeId(cache, "i"))], [], [new(Boundary: "morpheme"), new(Phoneme: PhonemeId(cache, "w"))]))),
            PhPhonDataPhonRulesOperationKinds.Create);
        var chain = new Chain(cache.ProjectId.Path, names, cache, [], []);
        Save(chain);

        var before = await ReadingsBatch(chain, "kaiwa", "taiwa");
        Assert.Equal(["kau+wa"], before["kaiwa"]);
        Assert.Equal(["tau+wa"], before["taiwa"]);

        SeedOps(cache, EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, RequiredFeatures: [classA])));
        Save(chain);
        var after = await ReadingsBatch(chain, "kaiwa", "kauwa", "tauwa", "taiwa");
        Assert.Equal(["kau+wa"], after["kaiwa"]);
        Assert.Empty(after["kauwa"]);
        Assert.Equal(["tau+wa"], after["tauwa"]);
        Assert.Empty(after["taiwa"]);
    }

    [RealParserFact]
    public async Task AGlottalStopIsDeletedAtTheEndOfAWordOnly()
    {
        using var cache = templates.OpenPreparedCopy();
        AddPhoneme(cache, "q");
        var category = AddCategory(cache, "Word");
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        foreach (var stem in new[] { "kaq", "qaka" }) names[SeedStem(cache, stem, category).Form] = stem;
        SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("glottal deleted word finally",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: PhonemeId(cache, "q"))], [], [],
            [new(Boundary: "word")])));
        var chain = new Chain(cache.ProjectId.Path, names, cache, [], []);
        Save(chain);

        var parsed = await ReadingsBatch(chain, "ka", "kaq", "qaka");
        Assert.Equal(["kaq"], parsed["ka"]);
        Assert.Empty(parsed["kaq"]);
        Assert.Equal(["qaka"], parsed["qaka"]);
    }

    [RealParserFact]
    public async Task ARuleExcludedByAFeatureStaysOffTheWholeReduplicatedWord()
    {
        using var cache = templates.OpenPreparedCopy();
        var ws = Anal(cache);
        var category = AddCategory(cache, "Word");
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        names[SeedStem(cache, "kuna", category).Form] = "kuna";
        var kept = SeedStem(cache, "kuni", category);
        names[kept.Form] = "kuni";
        var process = SeedOps(cache, AuthorAffixProcessComposer.Build(cache, new AuthorAffixProcessIntent(
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "plural", ws,
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, category, category),
            [new("rest", Remaining: true)], [new(Copy: "rest"), new(Copy: "rest")])));
        names[Created(process, LexEntryLexemeFormOperationKinds.CreateLexemeForm)] = "RED";
        var rule = Created(SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("u deleted between k and n",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: PhonemeId(cache, "u"))], [],
            [new(Phoneme: PhonemeId(cache, "k"))], [new(Phoneme: PhonemeId(cache, "n"))]))),
            PhPhonDataPhonRulesOperationKinds.Create);
        var feature = Created(SeedOps(cache, AuthorExceptionFeatureComposer.Build(cache,
            new("Keeps u", ws, "ku"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        SeedOps(cache, EditExceptionFeaturesComposer.Build(cache, new(kept.Msa, [feature])));
        SeedOps(cache, EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [feature])));
        var chain = new Chain(cache.ProjectId.Path, names, cache, [], []);
        Save(chain);

        var parsed = await ReadingsBatch(chain, "knakna", "kunakuna", "kunikuni", "knikni");
        Assert.Equal(["RED+kuna"], parsed["knakna"]);
        Assert.Empty(parsed["kunakuna"]);
        Assert.Equal(["RED+kuni"], parsed["kunikuni"]);
        Assert.Empty(parsed["knikni"]);
    }

    [RealParserFact]
    public async Task TheNasalChainSkipsAStemTaggedWithTheExcludedFeatureAndADeletedDuplicateEntryLeavesTheRestAlone()
    {
        var chain = templates.OpenFeaturedCopy();
        using var cache = chain.Cache;
        Reorder(chain);
        var category = Id(cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Single(item =>
            item.Name.get_String(cache.DefaultAnalWs).Text == "Word"));
        var ws = Anal(cache);

        // A stem that must keep its initial consonant: tagged with a feature the three class rules exclude.
        var kept = SeedStem(cache, "pik", category);
        chain.Names[kept.Form] = "pik";
        var feature = Created(SeedOps(cache, AuthorExceptionFeatureComposer.Build(cache,
            new("No substitution", ws, "ns"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        SeedOps(cache, EditExceptionFeaturesComposer.Build(cache, new(kept.Msa, [feature])));
        foreach (var rule in chain.Rules.Skip(1).Take(3))
            SeedOps(cache, EditPhonologicalRuleFeaturesComposer.Build(cache, new(rule, ExcludedFeatures: [feature])));

        // An older duplicate of the prefix entry, as the lexicon had before the replacement.
        var duplicate = SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("paN",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "old nominalise", ws,
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, category))));
        chain.Names[Created(duplicate, LexEntryLexemeFormOperationKinds.CreateLexemeForm)] = "old-paN";
        Save(chain);

        string[] Both(string stem) => ["old-paN+" + stem, "paN+" + stem];
        var before = await ReadingsBatch(chain, "pamuk", "panak", "paxan", "paxapa", "paxpik", "pamik");
        Assert.Equal(Both("puk"), before["pamuk"]);
        Assert.Equal(Both("tak"), before["panak"]);
        Assert.Equal(Both("kan"), before["paxan"]);
        Assert.Equal(Both("apa"), before["paxapa"]);
        // The tagged stem is not substituted: only the elsewhere rule runs on it.
        Assert.Equal(Both("pik"), before["paxpik"]);
        // The tagged stem is not read as substituted.
        Assert.DoesNotContain(before["pamik"], reading => reading.EndsWith("+pik"));

        SeedOps(cache, DeleteLexicalEntryComposer.Build(cache,
            new DeleteLexicalEntryIntent(Created(duplicate, LexDbEntriesOperationKinds.Create))));
        Save(chain);
        var after = await ReadingsBatch(chain, "pamuk", "panak", "paxan", "paxapa", "paxpik", "pamik");
        Assert.Equal(["paN+puk"], after["pamuk"]);
        Assert.Equal(["paN+tak"], after["panak"]);
        Assert.Equal(["paN+kan"], after["paxan"]);
        Assert.Equal(["paN+apa"], after["paxapa"]);
        Assert.Equal(["paN+pik"], after["paxpik"]);
        Assert.DoesNotContain(after["pamik"], reading => reading.EndsWith("+pik"));
    }

    [RealParserFact]
    public async Task AnOptionalContextItemMatchesWithAndWithoutTheItem()
    {
        using var cache = templates.OpenPreparedCopy();
        var category = AddCategory(cache, "Word");
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        foreach (var stem in new[] { "kanp", "kanup", "kant" }) names[SeedStem(cache, stem, category).Form] = stem;
        SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("n to m before optional u then p",
            PhonologicalRuleDirection.Simultaneous, [new(Phoneme: PhonemeId(cache, "n"))],
            [new(Phoneme: PhonemeId(cache, "m"))], [],
            [new(Phoneme: PhonemeId(cache, "u"), Minimum: 0, Maximum: 1), new(Phoneme: PhonemeId(cache, "p"))])));
        var chain = new Chain(cache.ProjectId.Path, names, cache, [], []);
        Save(chain);

        var parsed = await ReadingsBatch(chain, "kamp", "kamup", "kant", "kanp", "kamt");
        Assert.Equal(["kanp"], parsed["kamp"]);
        Assert.Equal(["kanup"], parsed["kamup"]);
        Assert.Equal(["kant"], parsed["kant"]);
        Assert.Empty(parsed["kanp"]);
        Assert.Empty(parsed["kamt"]);
    }

    private static CanonicalId PhonemeId(LcmCache cache, string text) =>
        CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
            .SelectMany(phoneme => phoneme.CodesOS.Select(code => (Code: code, Phoneme: phoneme)))
            .Single(pair => pair.Code.Representation.get_String(cache.DefaultVernWs)?.Text == text).Phoneme.Guid);
}
