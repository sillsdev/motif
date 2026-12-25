using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group2)]
[Trait("MotifTestLevel", "System")]
public sealed class RealParserFeatureRuleTests(
    RealParserFeatureRuleTests.Templates templates,
    ITestOutputHelper output)
    : IClassFixture<RealParserFeatureRuleTests.Templates>
{
    /// <summary>Builds the FeaturedSegments project once and shares copies plus one PanGlossInvoker.</summary>
    public sealed class Templates : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-real-parser-feature-");
        private readonly string _templateDir;
        private readonly string _fwDataName;
        private int _next;

        internal FeaturedSegments Segments { get; }
        internal PanGlossInvoker Invoker { get; } = new();

        public Templates(PristineProjectFixture pristine)
        {
            _templateDir = Path.Combine(_root, "template");
            var stagingDir = _templateDir + ".staging";
            string sourceDir;
            using (var master = pristine.NewScratch())
            {
                Segments = new FeaturedSegments(master, SoundSystemComposerTests.ExecuteHandlers);
                new FwDataProjectLoader().SavePrivate(master);
                _fwDataName = Path.GetFileName(master.ProjectId.Path);
                sourceDir = Path.GetDirectoryName(master.ProjectId.Path)!;
            }

            // Copy only after disposing the cache so Windows does not hit a lock on .fwdata.
            try
            {
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, stagingDir);
                Directory.Move(stagingDir, _templateDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        internal LcmCache OpenCopy()
        {
            var dir = Path.Combine(_root, "copy-" + Interlocked.Increment(ref _next));
            PristineProjectFixture.CopyFieldWorksProjectFiles(_templateDir, dir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(dir, _fwDataName));
        }

        public void Dispose()
        {
            Invoker.Dispose();
            TryDeleteDirectory(_root);
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private static Proposal SeedOps(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        SoundSystemComposerTests.ExecuteHandlers(cache, operations);
        return Proposal(operations);
    }

    private static CanonicalId SeedStem(LcmCache cache, string form, CanonicalId category) =>
        Created(SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphStem), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category)))),
            LexEntryLexemeFormOperationKinds.CreateLexemeForm);

    private static async Task<Dictionary<string, ParseWordEvidence>> BatchParseAsync(
        PanGlossInvoker invoker, string projectPath, IReadOnlyList<string> words)
    {
        var outcome = Assert.IsType<PanGlossOutcome.Completed>(await invoker.RunAsync(
            new PanGlossRequest.Batch(projectPath, words, Wait.Scaled(TimeSpan.FromSeconds(120)))
            {
                CollectAnalyses = true,
            }, "feature-rule-batch", CancellationToken.None));
        var rows = ParseMorphEvidence.Read(outcome.MorphologyOutput!, words);
        Assert.Equal(words.Count, rows.Count);
        var map = new Dictionary<string, ParseWordEvidence>(words.Count, StringComparer.Ordinal);
        for (var i = 0; i < words.Count; i++)
        {
            var row = rows[i];
            Assert.False(row.Capped || row.TimedOut || row.InvalidShape, words[i]);
            Assert.Empty(row.Unavailable);
            map[words[i]] = row;
        }
        return map;
    }

    [RealParserFact]
    public async Task AnUnspecifiedFeatureMatchesAMinusEnvironmentDuringSynthesis()
    {
        using var cache = templates.OpenCopy();
        var f = templates.Segments;
        var operations = AuthorPhonologicalFeatureComposer.Build(cache,
            new("front", [new("plus", "+"), new("minus", "-")]));
        SeedOps(cache, operations);
        var feature = operations[0].EntityId!.Value;
        var minus = operations.Where(op => op.Kind == FsClosedFeatureValuesOperationKinds.Create).Last().EntityId!.Value;
        SeedOps(cache, EditPhonemeFeaturesComposer.Build(cache,
            new(f.Phones["t"], [new(feature, minus)], [])));
        var restricted = Created(SeedOps(cache, AuthorNaturalClassComposer.Build(cache,
            new("minus front", "MF", Features: [new(feature, minus)]))), PhPhonDataNaturalClassesOperationKinds.Create);
        var category = AddCategory(cache, "Word");
        SeedStem(cache, "ta", category);
        SeedStem(cache, "ata", category);
        SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("N",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "nasal", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, category))));
        SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache,
            new("nasal before minus front", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: f.Phones["N"])], [new(Phoneme: f.Phones["m"])], [],
                [new(Boundary: "morpheme"), new(NaturalClass: restricted)])));
        new FwDataProjectLoader().SavePrivate(cache);
        var cases = new[] { ("mta", true), ("Nta", false), ("Nata", false), ("mata", true) };
        var parsed = await BatchParseAsync(templates.Invoker, cache.ProjectId.Path, cases.Select(item => item.Item1).ToArray());
        foreach (var (word, expected) in cases)
            Assert.Equal(expected, parsed[word].Analyses.Count > 0);
    }

    [RealParserFact]
    public async Task AlphaPlaceAssimilationAcrossAMorphemeBoundaryPreservesMannerAndRejectsTheWrongNasal()
    {
        using var cache = templates.OpenCopy();
        var f = templates.Segments;
        var category = AddCategory(cache, "Word");
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        foreach (var stem in new[] { "pa", "ta", "ka" }) names[SeedStem(cache, stem, category)] = stem;
        var prefix = SeedOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("N",
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphPrefix), "nasal prefix", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, category))));
        names[Created(prefix, LexEntryLexemeFormOperationKinds.CreateLexemeForm)] = "N";
        SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, AuthorPhonologicalRuleIntentParser.Parse(f.Assimilation())));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.MorphologicalDataOA.ParserParameters =
                "<ParserParameters><HC><NoDefaultCompounding>true</NoDefaultCompounding><Strata /></HC></ParserParameters>";
            OwnedBoundaryMarkerFixture.EnsureReservedMarkers(cache, cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Single());
        });
        new FwDataProjectLoader().SavePrivate(cache);
        var positives = new[] { ("mpa", "N+pa"), ("nta", "N+ta"), ("ŋka", "N+ka"), ("pa", "pa") };
        var negatives = new[] { "npa", "mta", "ŋpa", "nka", "mka", "ŋta", "Npa", "Nta", "Nka" };
        var allWords = positives.Select(item => item.Item1).Concat(negatives).ToArray();
        var parsed = await BatchParseAsync(templates.Invoker, cache.ProjectId.Path, allWords);
        foreach (var (word, expected) in positives)
            Assert.Contains(expected, Readings(word));
        foreach (var word in negatives)
            Assert.Empty(Readings(word));

        string[] Readings(string word)
        {
            var readings = parsed[word].Analyses.Select(analysis => string.Join("+", analysis.Morphs.Select(morph =>
                names.TryGetValue(CanonicalId.FromGuid(Guid.Parse(morph.Form!)), out var name) ? name : "?")))
                .Distinct().Order().ToArray();
            output.WriteLine($"{word}: {string.Join(", ", readings)}");
            return readings;
        }
    }

    [RealParserFact]
    public async Task AFeatureChangePreservesPlaceOnThreeDifferentNasals()
    {
        using var cache = templates.OpenCopy();
        var f = templates.Segments;
        var category = AddCategory(cache, "Word");
        foreach (var stem in new[] { "ma", "na", "ŋa" }) SeedStem(cache, stem, category);
        var manner = cache.LangProject.PhFeatureSystemOA.FeaturesOC.OfType<IFsClosedFeature>()
            .Single(feature => feature.Name.BestAnalysisAlternative.Text == "manner");
        var stop = manner.ValuesOC.Single(value => value.Name.BestAnalysisAlternative.Text == "stop");
        SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache, new("denasalize", PhonologicalRuleDirection.Simultaneous,
            [new(NaturalClass: f.Nasals)], [new(Change: [new(CanonicalId.FromGuid(manner.Guid), CanonicalId.FromGuid(stop.Guid))])], [], [])));
        new FwDataProjectLoader().SavePrivate(cache);
        var positives = new[] { "pa", "ta", "ka" };
        var negatives = new[] { "ma", "na", "ŋa" };
        var parsed = await BatchParseAsync(templates.Invoker, cache.ProjectId.Path, positives.Concat(negatives).ToArray());
        foreach (var word in positives)
            Assert.NotEmpty(parsed[word].Analyses);
        foreach (var word in negatives)
            Assert.Empty(parsed[word].Analyses);
    }

    [RealParserFact]
    public async Task SingleAndAllNegativeEnvironmentReferencesParseWithABinaryFeature()
    {
        var f = templates.Segments;
        foreach (var (polarity, bothContexts, repeat) in new[]
                 { ("+", false, false), ("-", false, false), ("-", true, false),
                     ("+", false, true), ("-", false, true), ("-", true, true) })
        {
            using var cache = templates.OpenCopy();
            var category = AddCategory(cache, "Word");
            foreach (var stem in bothContexts ? new[] { "mmma", "NmNa", "mmNa", "Nmma" } : new[] { "mma" })
                SeedStem(cache, stem, category);
            var manner = cache.LangProject.PhFeatureSystemOA.FeaturesOC.OfType<IFsClosedFeature>()
                .Single(feature => feature.Name.BestAnalysisAlternative.Text == "manner");
            var stop = manner.ValuesOC.Single(value => value.Name.BestAnalysisAlternative.Text == "stop");
            EnvironmentContext[] context = [new(NaturalClass: f.Nasals, Variables: [new("alpha", f.Surface.Feature, polarity)],
                Minimum: repeat ? 1 : null, Maximum: repeat ? -1 : null)];
            SeedOps(cache, AuthorPhonologicalRuleComposer.Build(cache,
                new("environment agreement", PhonologicalRuleDirection.Simultaneous, [new(NaturalClass: f.Nasals)],
                    [new(Change: [new(CanonicalId.FromGuid(manner.Guid), CanonicalId.FromGuid(stop.Guid))])],
                    bothContexts ? context : [], context)));
            var loader = new FwDataProjectLoader();
            loader.Save(cache);
            using var reopened = loader.LoadScratchCopy(cache.ProjectId.Path);
            var rule = Assert.IsAssignableFrom<IPhRegularRule>(Assert.Single(reopened.LangProject.PhonologicalDataOA.PhonRulesOS));
            Assert.Single(rule.FeatureConstraints);
            Assert.NotNull(PhonologicalRuleReader.Read(rule));
            var positives = bothContexts ? new[] { "mpma", "NpNa" } : new[] { "pma" };
            var negatives = bothContexts ? new[] { "mpNa", "Npma" } : new[] { "mma" };
            var parsed = await BatchParseAsync(templates.Invoker, cache.ProjectId.Path, positives.Concat(negatives).ToArray());
            foreach (var word in positives)
                Assert.True(AnalysisCount(word) > 0, word);
            foreach (var word in negatives)
                Assert.Equal(0, AnalysisCount(word));

            int AnalysisCount(string word)
            {
                var count = parsed[word].Analyses.Count;
                output.WriteLine($"{polarity}, both contexts {bothContexts}, repeated {repeat}, {word}: {count} analyses");
                return count;
            }
        }
    }

}
