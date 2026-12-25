using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>One anchor places a rule anywhere in a long order, and a refusal prints the order it checked.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class PhonologicalRulePlacementTests(PhonologicalRulePlacementTests.Templates templates)
    : IClassFixture<PhonologicalRulePlacementTests.Templates>
{
    private const int RuleCount = 10;

    /// <summary>Builds the 10-rule project once and shares a read-only cache plus private copies.</summary>
    public sealed class Templates : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-phon-rule-placement-");
        private readonly string _templateDir;
        private readonly string _fwDataName;
        private int _next;

        internal CanonicalId[] Ids { get; }
        internal LcmCache ReadOnlyCache { get; }

        public Templates(PristineProjectFixture pristine)
        {
            _templateDir = Path.Combine(_root, "template");
            var stagingDir = _templateDir + ".staging";
            string sourceDir;
            using (var cache = pristine.NewScratch())
            {
                RealParserProject.PrepareForParsing(cache, "d", "h", "m", "a");
                var rules = new List<CanonicalId>(RuleCount);
                for (var i = 1; i <= RuleCount; i++)
                    rules.Add(SeedAuthor(cache, $"R{i}", rules.Count == 0 ? null : new Placement(rules[^1], null)));
                Ids = rules.ToArray();
                new FwDataProjectLoader().SavePrivate(cache);
                _fwDataName = Path.GetFileName(cache.ProjectId.Path);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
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

            ReadOnlyCache = OpenCopy();
        }

        internal LcmCache OpenCopy()
        {
            var dir = Path.Combine(_root, "copy-" + Interlocked.Increment(ref _next));
            PristineProjectFixture.CopyFieldWorksProjectFiles(_templateDir, dir);
            return new FwDataProjectLoader().LoadPrivateCache(Path.Combine(dir, _fwDataName));
        }

        public void Dispose()
        {
            ReadOnlyCache.Dispose();
            TryDeleteDirectory(_root);
        }

        private static CanonicalId SeedAuthor(LcmCache cache, string name, Placement? placement)
        {
            var ops = BuildAuthorOps(cache, name, placement);
            SoundSystemComposerTests.ExecuteHandlers(cache, ops);
            return Created(Proposal(ops), PhPhonDataPhonRulesOperationKinds.Create);
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private static IReadOnlyList<OperationEnvelope> BuildAuthorOps(LcmCache cache, string name, Placement? placement)
    {
        var phonemes = RealParserReadings.Phonemes(cache);
        var intent = new AuthorPhonologicalRuleIntent(name, PhonologicalRuleDirection.Simultaneous,
            [new(Phoneme: phonemes["h"])], [new(Phoneme: phonemes["m"])], [], [], placement);
        return AuthorPhonologicalRuleComposer.Build(cache, intent);
    }

    private static CanonicalId Author(LcmCache cache, string name, Placement? placement) =>
        Created(ApplyOps(cache, BuildAuthorOps(cache, name, placement)), PhPhonDataPhonRulesOperationKinds.Create);

    private static string[] Names(LcmCache cache) => cache.LangProject.PhonologicalDataOA.PhonRulesOS
        .Select(rule => ((IPhSegmentRule)rule).Name.BestAnalysisAlternative.Text).ToArray();

    private static string[] Expected(int slot)
    {
        var names = Enumerable.Range(1, RuleCount).Select(i => $"R{i}").ToList();
        names.Insert(slot, "new");
        return names.ToArray();
    }

    [Theory]
    [InlineData("before", 9, 9)]
    [InlineData("after", 8, 9)]
    [InlineData("before", 0, 0)]
    [InlineData("after", 9, 10)]
    [InlineData("before", 4, 4)]
    public void OneAnchorPlacesTheRuleInTheRightSlotOfTenRules(string side, int anchorIndex, int slot)
    {
        using var cache = templates.OpenCopy();
        var anchor = templates.Ids[anchorIndex];

        Author(cache, "new", side == "before" ? new Placement(null, anchor) : new Placement(anchor, null));

        Assert.Equal(Expected(slot), Names(cache));
    }

    [Fact]
    public void TheStoredPlacementCarriesBothDerivedNeighbours()
    {
        var cache = templates.ReadOnlyCache;
        var ids = templates.Ids;

        var create = BuildAuthorOps(cache, "new", new Placement(null, ids[9]))
            .Single(operation => operation.Kind == PhPhonDataPhonRulesOperationKinds.Create);

        Assert.Equal(ids[8], create.Placement!.After);
        Assert.Equal(ids[9], create.Placement.Before);
    }

    [Fact]
    public void AStaleAnchorIsRefusedWithTheLiveOrderAndTheAnchorsGiven()
    {
        var cache = templates.ReadOnlyCache;
        var ids = templates.Ids;
        var stale = CanonicalId.Mint();

        var refusal = Assert.Throws<InvalidOperationException>(() => Author(cache, "new", new Placement(null, stale)));

        Assert.Contains("anchors are stale or are not adjacent", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("not in the live order", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(stale.Value, refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"1. {ids[0].Value} 'R1'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"10. {ids[9].Value} 'R10'", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoNonAdjacentAnchorsAreRefusedWithTheLiveOrder()
    {
        var cache = templates.ReadOnlyCache;
        var ids = templates.Ids;

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            Author(cache, "new", new Placement(ids[1], ids[5])));

        Assert.Contains("the two anchors are not adjacent", refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"6. {ids[5].Value} 'R6'", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(RuleCount, cache.LangProject.PhonologicalDataOA.PhonRulesOS.Count);
    }

    [Fact]
    public void AMetathesisRuleTakesOneAnchorInTheMiddleToo()
    {
        var cache = templates.ReadOnlyCache;
        var ids = templates.Ids;
        var phonemes = RealParserReadings.Phonemes(cache);

        var ops = AuthorMetathesisRuleComposer.Build(cache, new("swap", PhonologicalRuleDirection.Simultaneous, [],
            new(Phoneme: phonemes["h"]), null, new(Phoneme: phonemes["m"]), [], Placement: new Placement(ids[3], null)));

        var create = ops.Single(operation => operation.Kind == PhPhonDataPhonRulesOperationKinds.Create);
        Assert.Equal(ids[3], create.Placement!.After);
        Assert.Equal(ids[4], create.Placement.Before);
    }
}
