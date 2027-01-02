using SIL.Motif.Contract.Diagnostics;
using Xunit;

namespace SIL.Motif.Tests.Contract.Diagnostics;

public sealed class SurfaceEchoDetectorTests
{
    [Theory]
    [InlineData("geavah", "geavah", false, SurfaceEchoKind.ExactForm, false)]
    [InlineData("XYZ", "xyz", false, SurfaceEchoKind.ExactForm, false)]
    [InlineData("XYZ", "XYZ", false, SurfaceEchoKind.ExactForm, false)]
    [InlineData("XYZ.V", "xyz", false, SurfaceEchoKind.FormWithSuffix, false)]
    [InlineData("Kenya", "kenya", false, null, true)]
    [InlineData("İstanbul", "İstanbul", false, null, true)]
    [InlineData("Xyz.V", "xyz", false, null, true)]
    [InlineData("TAM.me", "-me", true, SurfaceEchoKind.LabelWithForm, false)]
    [InlineData("TAM.PST.me", "me-", true, SurfaceEchoKind.LabelWithForm, false)]
    [InlineData("NEG.sa", "=sa", true, SurfaceEchoKind.LabelWithForm, false)]
    [InlineData("see.below", "-below", true, null, false)]
    [InlineData("meaning", "form", false, null, false)]
    public void MatchGlossToFormFollowsCaseProperNameAndAffixLabelRules(
        string gloss, string form, bool isAffix, SurfaceEchoKind? expectedKind, bool expectedExcluded)
    {
        var actual = SurfaceEchoDetector.MatchGlossToForm(gloss, form, isAffix, out var excluded);
        Assert.Equal(expectedKind, actual);
        Assert.Equal(expectedExcluded, excluded);
    }

    [Fact]
    public void BuildIndexSeparatesOwnEntryParsedWordsAndUnrelatedMatches()
    {
        var entries = new[]
        {
            new LexiconFormFact("e1", false, ["geavah-"], ["geavahit"]),
            new LexiconFormFact("e2", false, ["kenya"]),
            new LexiconFormFact("e3", true, ["-me"]),
            new LexiconFormFact("e4", false, ["kalo"]),
            new LexiconFormFact("e5", false, ["tala"]),
        };
        var senses = new[]
        {
            new SenseGlossFact("e1", "s1", false, "geavah"),
            new SenseGlossFact("e1", "s2", false, "geavahit"),
            new SenseGlossFact("e2", "s3", false, "Kenya"),
            new SenseGlossFact("e3", "s4", true, "TAM.me"),
            new SenseGlossFact("e4", "s5", false, "tala"),
            new SenseGlossFact("e5", "s6", false, "meaning"),
        };

        var index = SurfaceEchoDetector.BuildIndex(entries, senses);

        Assert.Equal(6, index.GlossedSenses);
        Assert.Equal(2, index.StemEchoSenses);
        Assert.Equal(1, index.AffixEchoSenses);
        Assert.Equal(1, index.UnrelatedEntrySenses);
        Assert.Equal(1, index.ExcludedCapitalizedStems);
        Assert.Equal(SurfaceEchoKind.ExactForm, index.OwnEntryMatches["s1"].Kind);
        Assert.Equal(SurfaceEchoKind.OtherEntryForm, index.OwnEntryMatches["s2"].Kind);
        Assert.Equal(SurfaceEchoKind.LabelWithForm, index.OwnEntryMatches["s4"].Kind);
        Assert.Equal("s5", Assert.Single(index.UnrelatedMatches).SenseId);
    }

    [Fact]
    public void SummarizeLeavesRunningWordsNullWhenUnavailableAndCountsNewlyReadWords()
    {
        var index = SurfaceEchoDetector.BuildIndex(
            [new LexiconFormFact("e1", false, ["geavah"])],
            [new SenseGlossFact("e1", "s1", false, "geavah")]);

        var noReadings = SurfaceEchoDetector.Summarize(index, null, totalRunningWords: 100, readingsAvailable: false);
        Assert.False(noReadings.ReadingsAvailable);
        Assert.Null(noReadings.EchoWordTypes);
        Assert.Null(noReadings.EchoRunningWords);
        Assert.Null(noReadings.TotalRunningWords);

        var missingUses = SurfaceEchoDetector.Summarize(
            index,
            [new SurfaceEchoReadingUse("geavah", ["e1"], Uses: null, IsNewlyRead: true)],
            totalRunningWords: null,
            readingsAvailable: true);
        Assert.Equal(1, missingUses.EchoWordTypes);
        Assert.Null(missingUses.EchoRunningWords);
        Assert.Equal(1, missingUses.NewlyReadEchoWords);
        Assert.Null(missingUses.NewlyReadEchoUses);

        var withUses = SurfaceEchoDetector.Summarize(
            index,
            [
                new SurfaceEchoReadingUse("geavah", ["e1"], Uses: 12, IsNewlyRead: true),
                new SurfaceEchoReadingUse("other", ["e2"], Uses: 88, IsNewlyRead: false),
            ],
            totalRunningWords: 100,
            readingsAvailable: true);
        Assert.Equal(1, withUses.EchoWordTypes);
        Assert.Equal(12, withUses.EchoRunningWords);
        Assert.Equal(100, withUses.TotalRunningWords);
        Assert.Equal(1, withUses.NewlyReadEchoWords);
        Assert.Equal(12, withUses.NewlyReadEchoUses);
    }

    [Fact]
    public void AffixParsedWordsAreIgnoredAndNewlyReadOnlyLeavesTotalsNull()
    {
        var index = SurfaceEchoDetector.BuildIndex(
            [new LexiconFormFact("aff1", IsAffix: true, ["-a"], ParsedWordForms: ["kalo"])],
            [new SenseGlossFact("aff1", "s1", IsAffix: true, "TAM.kalo")]);
        Assert.Equal(0, index.AffixEchoSenses);

        var stemIndex = SurfaceEchoDetector.BuildIndex(
            [new LexiconFormFact("e1", IsAffix: false, ["geavah"])],
            [new SenseGlossFact("e1", "s1", IsAffix: false, "geavah")]);
        var newlyOnly = SurfaceEchoDetector.Summarize(
            stemIndex,
            [new SurfaceEchoReadingUse("geavah", ["e1"], Uses: 7, IsNewlyRead: true)],
            totalRunningWords: null,
            readingsAvailable: true,
            newlyReadOnly: true);
        Assert.Null(newlyOnly.EchoWordTypes);
        Assert.Null(newlyOnly.EchoRunningWords);
        Assert.Equal(1, newlyOnly.NewlyReadEchoWords);
        Assert.Equal(7, newlyOnly.NewlyReadEchoUses);
    }
}
