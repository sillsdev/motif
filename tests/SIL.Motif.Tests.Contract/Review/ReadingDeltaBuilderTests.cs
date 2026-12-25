using System.Collections.Immutable;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Review;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class ReadingDeltaBuilderTests
{
    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingCopy Copy(int number)
    {
        var signature = new ReadingSignature([new ReadingMorpheme(Id(number), Id(900001), [], ReadingSenseStatus.Resolved,
            Id(number + 100), Id(number + 200), null, true, null, [])]);
        return new ReadingCopy(signature.Id, signature);
    }

    private static ReadingDeltaInput Word(string word, int[] before, int[] after, bool negative = false) =>
        new(word, "case/" + word, negative, [.. before.Select(Copy)], [.. after.Select(Copy)]);

    [Fact]
    public void ChangedNeedsNoSharedReadingAndDoubledNeedsEveryOldReadingKept()
    {
        var forms = ReadingDeltaBuilder.Compute([Word("a", [1, 2], [2, 3]), Word("b", [1, 2], [3, 4]), Word("c", [1], [1, 1])]);

        Assert.Empty(forms[0].Classes);
        Assert.Equal(["changed"], forms[1].Classes);
        Assert.Equal(["doubled"], forms[2].Classes);
    }

    [Fact]
    public void ReplacedReadingThatGrowsInCountIsAlsoDoubled()
    {
        var forms = ReadingDeltaBuilder.Compute([
            Word("replaced-more", [1], [2, 3, 4]),
            Word("partial-more", [1, 2], [1, 3, 4]),
        ]).ToDictionary(form => form.Word, StringComparer.Ordinal);

        Assert.Equal(["changed", "doubled"], forms["replaced-more"].Classes.Order(StringComparer.Ordinal));
        Assert.Equal(["doubled"], forms["partial-more"].Classes);
    }

    [Theory]
    [InlineData(new[] { 1, 2 }, new[] { 1, 2, 3 }, true)]
    [InlineData(new[] { 1 }, new[] { 2 }, false)]
    [InlineData(new[] { 1, 2 }, new[] { 1, 3, 4 }, false)]
    [InlineData(new int[0], new[] { 1, 2 }, false)]
    [InlineData(new int[0], new[] { 1 }, false)]
    public void ACompetingParseKeepsEveryReadingAndGainsOneAfterParsingBefore(int[] before, int[] after, bool expected)
    {
        var form = Assert.Single(ReadingDeltaBuilder.Compute([Word("w", before, after)]));

        Assert.Equal(expected, CompetingParse.Gains(form));
        var marked = Assert.Single(ReadingDeltaBuilder.MarkCompetingParses([form], ["w"], StringComparer.Ordinal));
        Assert.Equal(expected, marked.Classes.Contains(ReadingDeltaClasses.NewCompetingParse));
        var sibling = Assert.Single(ReadingDeltaBuilder.MarkCompetingParses([form], ["other"], StringComparer.Ordinal));
        Assert.DoesNotContain(ReadingDeltaClasses.NewCompetingParse, sibling.Classes);
    }

    [Fact]
    public void ANonWordThatStopsParsingIsRejectedAndNeverLost()
    {
        var form = Assert.Single(ReadingDeltaBuilder.Compute([Word("x", [1], [], negative: true)]));

        Assert.Equal(["stopped-negative"], form.Classes);
    }

    [Fact]
    public void RowTextUsesTheLaneSeparatorsAndSortedKeys()
    {
        var row = ReadingManifestFormat.Row("k\"á", Copy(1).Signature, 2);

        var parsed = JsonAssert.Parse(row).AsObject();
        Assert.Equal(["word", "signature", "count"], parsed.Select(member => member.Key));
        Assert.Equal("k\"á", (string?)parsed["word"]);
        var morpheme = parsed["signature"]![0]!.AsObject().Select(member => member.Key).ToArray();
        Assert.Equal(morpheme.Order(StringComparer.Ordinal), morpheme);
        Assert.Subset(morpheme.ToHashSet(), new HashSet<string> { "allomorphId", "features", "isStem", "msaId" });
        var first = parsed["signature"]![0]!.AsObject();
        Assert.Empty(first["features"]!.AsObject());
        Assert.True((bool)first["isStem"]!);
        Assert.Equal(2, (int)parsed["count"]!);
        // No compact separator survives once the lane ones are removed.
        Assert.DoesNotContain("\":", row.Replace("\": ", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain(",\"", row.Replace(", \"", string.Empty, StringComparison.Ordinal));
        Assert.True(ReadingManifestFormat.TryParseRow(row, out var word, out var key, out var count));
        Assert.Equal(("k\"á", 2), (word, count));
        Assert.Equal(ReadingManifestFormat.Key(Copy(1).Signature), key);
    }

    [Fact]
    public void OnlyOperationsWhoseKindCreatesNameAnAliasAndEveryIdSpellingIsCovered()
    {
        var created = CanonicalId.FromGuid(new Guid(5, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]));
        var edited = CanonicalId.FromGuid(new Guid(6, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]));
        var empty = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();
        var aliases = ReadingManifestFormat.CreatedAliases(
        [
            new OperationEnvelope(CanonicalId.Mint("operation/"), "lexical/lexEntry/setGloss", entityId: edited, after: empty),
            new OperationEnvelope(CanonicalId.Mint("operation/"), "lexical/lexDb/createEntries", entityId: created, after: empty),
            new OperationEnvelope(CanonicalId.Mint("operation/"), "lexical/lexDb/createEntries", entityId: created, after: empty),
        ]);

        Assert.Equal("created:0", aliases[created.Value]);
        Assert.Equal("created:0", aliases[created.ToGuid().ToString("D")]);
        Assert.Equal("created:0", aliases[created.ToGuid().ToString("D").ToUpperInvariant()]);
        Assert.False(aliases.ContainsKey(edited.Value));
    }

    private static ReadingSignature Sig(int number, bool stem = true) => new([new ReadingMorpheme(Id(number), Id(900001), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, stem, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    private static ReadingSignature SenseSig(int number, int sense) => new([new ReadingMorpheme(Id(number), Id(sense), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    private static ReadingSignature AmbiguousSig(int number, params int[] senses) => new([new ReadingMorpheme(Id(number), null,
        [.. (senses.Length > 0 ? senses : [900001, 900002]).Select(Id)], ReadingSenseStatus.Ambiguous, Id(number + 100), Id(number + 200), null, true, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    private static ReadingCopy CopyOf(ReadingSignature signature) => new(signature.Id, signature);

    private static ReadingDeltaInput InputOf(string word, ReadingSignature[] before, ReadingSignature[] after, bool negative = false) =>
        new(word, "case/" + word, negative, [.. before.Select(CopyOf)], [.. after.Select(CopyOf)]);

    [Fact]
    public void LostGainedChangedDoubledPartialAndSameAreClassifiedWithoutAStore()
    {
        var forms = ReadingDeltaBuilder.Compute([
            InputOf("lost", [Sig(1)], []),
            InputOf("gained", [], [Sig(2)]),
            InputOf("changed", [Sig(3)], [Sig(4)]),
            InputOf("doubled", [Sig(5)], [Sig(5), Sig(6)]),
            InputOf("partial", [Sig(7), Sig(7)], [Sig(7)]),
            InputOf("same", [Sig(8)], [Sig(8)]),
        ]).ToDictionary(form => form.Word, StringComparer.Ordinal);

        Assert.Equal([ReadingDeltaClasses.Lost], forms["lost"].Classes);
        Assert.Equal([ReadingDeltaClasses.Gained], forms["gained"].Classes);
        Assert.Equal([ReadingDeltaClasses.Changed], forms["changed"].Classes);
        Assert.Equal([ReadingDeltaClasses.Doubled], forms["doubled"].Classes);
        Assert.Empty(forms["partial"].Classes);
        Assert.Equal(1, forms["partial"].Retired.Single().Count);
        Assert.Empty(forms["same"].Classes);
    }

    [Fact]
    public void SenseChangePairsOnlyWhenEveryBeforeSenseIsKeptAndOneToOne()
    {
        var becameAmbiguous = Assert.Single(ReadingDeltaBuilder.Compute([
            InputOf("become", [Sig(1)], [AmbiguousSig(1)]),
        ]));
        Assert.Equal([ReadingDeltaClasses.SenseChanged], becameAmbiguous.Classes);
        Assert.Equal(1, becameAmbiguous.SenseChanged);
        Assert.Empty(becameAmbiguous.Retired);
        Assert.Empty(becameAmbiguous.Added);

        var narrowed = Assert.Single(ReadingDeltaBuilder.Compute([
            InputOf("narrow", [AmbiguousSig(1, 900001, 900002)], [SenseSig(1, 900002)]),
        ]));
        Assert.Equal(0, narrowed.SenseChanged);
        Assert.Equal([ReadingDeltaClasses.Changed], narrowed.Classes);
        Assert.Equal(1, narrowed.Retired.Single().Count);
        Assert.Equal(1, narrowed.Added.Single().Count);

        var swapped = Assert.Single(ReadingDeltaBuilder.Compute([
            InputOf("swap", [SenseSig(1, 900001)], [SenseSig(1, 900002)]),
        ]));
        Assert.Equal(0, swapped.SenseChanged);
        Assert.Equal([ReadingDeltaClasses.Changed], swapped.Classes);

        var paired = Assert.Single(ReadingDeltaBuilder.Compute([
            InputOf("many", [SenseSig(1, 900001), SenseSig(1, 900002), SenseSig(1, 900003)], [AmbiguousSig(1), AmbiguousSig(1)]),
        ]));
        Assert.Equal(2, paired.SenseChanged);
        Assert.Equal(1, paired.Retired.Single().Count);
        Assert.Empty(paired.Added);

        var morphDiff = Assert.Single(ReadingDeltaBuilder.Compute([
            InputOf("apart", [Sig(1)], [AmbiguousSig(2)]),
        ]));
        Assert.Equal(0, morphDiff.SenseChanged);
        Assert.Equal([ReadingDeltaClasses.Changed], morphDiff.Classes);
    }

    [Fact]
    public void EntryAndSenseMergesRemapRenamedReadingsAndResolveChainedSurvivors()
    {
        ReadingSignature Chain(int entry, int msa, int allomorph, int sense = 900002, int[]? candidates = null) => new([
            new ReadingMorpheme(Id(21), Id(900001), [], ReadingSenseStatus.Resolved, Id(121), Id(221), null, true, null, []),
            new ReadingMorpheme(Id(entry), candidates is null ? Id(sense) : null, candidates is null ? [] : [.. candidates.Select(Id)],
                candidates is null ? ReadingSenseStatus.Resolved : ReadingSenseStatus.Ambiguous, Id(msa), Id(allomorph), null, false, null, []),
        ]);
        var merges = EntryMergeMap.From([
            new EntryMergeStep(Id(11), Id(12), new Dictionary<string, string> { [Id(111)] = Id(112) },
                new Dictionary<string, string> { [Id(211)] = Id(212) }, new Dictionary<string, string>()),
            new EntryMergeStep(Id(12), Id(13), new Dictionary<string, string> { [Id(112)] = Id(113) },
                new Dictionary<string, string> { [Id(212)] = Id(213) }, new Dictionary<string, string> { [Id(900002)] = Id(900012) }),
        ]);

        var forms = ReadingDeltaBuilder.Compute([
            InputOf("chained", [Chain(11, 111, 211)], [Chain(13, 113, 213, 900012)]),
            InputOf("resolved", [Chain(12, 112, 212, candidates: [900002, 900012])], [Chain(13, 113, 213, 900012)]),
            InputOf("allomorph", [Chain(11, 111, 211)], [Chain(13, 113, 250, 900012)]),
        ], merges).ToDictionary(form => form.Word, StringComparer.Ordinal);

        Assert.Equal(1, forms["chained"].EntryMerged);
        Assert.Empty(forms["chained"].Classes);
        Assert.Equal(1, forms["resolved"].EntryMerged);
        Assert.Empty(forms["resolved"].Retired);
        Assert.Equal(0, forms["allomorph"].EntryMerged);
        Assert.Equal([ReadingDeltaClasses.Changed], forms["allomorph"].Classes);
    }

    [Fact]
    public void RowTextIncludesMechanismAndCreatedAliasWithoutTouchingAStore()
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal) { [Id(1)] = "created:0" };
        var row = ReadingManifestFormat.Row("partial", Sig(1), 2, aliases, ReadingMechanisms.GhostCollapse);

        var parsed = JsonAssert.Parse(row).AsObject();
        Assert.Equal("partial", (string?)parsed["word"]);
        Assert.Equal(2, (int)parsed["count"]!);
        Assert.Equal(ReadingMechanisms.GhostCollapse, (string?)parsed["mechanism"]);
        Assert.Equal("created:0", (string?)parsed["signature"]![0]!["entryId"]);
        Assert.True(ReadingManifestFormat.TryParseRow(row, out var word, out _, out var count));
        Assert.Equal(("partial", 2), (word, count));
    }
}
