using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract.Parsing;

public sealed class UnsegmentableAuditTests
{
    private static readonly string[] Graphemes = ["a", "e", "d", "ʒ", "r", "j", "l", "n", "Χ", "aˁ", "uˁ", "ʷ", "ˁ", "ʼ", "\u0361"];

    [Fact]
    public void CleanInputReturnsNull()
    {
        Assert.Null(UnsegmentableAudit.Summarize(Graphemes, [], null));
    }

    [Fact]
    public void ClassifiesMissingGraphemeModifierStepBackWhitespaceAndUnknownPosition()
    {
        var observations = new[]
        {
            new UnsegmentableWord("foo-bar", new UnsegmentablePosition(3, 3), IsBefore: false, IsAfter: true),
            new UnsegmentableWord("it’s", new UnsegmentablePosition(2, 2), IsBefore: false, IsAfter: true),
            new UnsegmentableWord("аba", new UnsegmentablePosition(0, 0), IsBefore: false, IsAfter: true),
            // PanGloss points at the modifier rune (index 1); step-back reports "eˁ" instead of bare "ˁ".
            new UnsegmentableWord("eˁa", new UnsegmentablePosition(1, 1), IsBefore: true, IsAfter: true),
            new UnsegmentableWord("d\u0361ʒa", new UnsegmentablePosition(0, 0), IsBefore: false, IsAfter: true),
            new UnsegmentableWord("a b", new UnsegmentablePosition(1, 1), IsBefore: false, IsAfter: true),
            new UnsegmentableWord("mystery", null, IsBefore: false, IsAfter: true),
        };
        var uses = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["foo-bar"] = 10,
            ["it’s"] = 25,
            ["аba"] = 3,
            ["eˁa"] = 5,
            ["d\u0361ʒa"] = 2,
            ["a b"] = 1,
            ["mystery"] = 4,
        };

        var summary = UnsegmentableAudit.Summarize(Graphemes, observations, uses);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.BeforeWordTypes);
        Assert.Equal(7, summary.AfterWordTypes);
        Assert.Equal(5, summary.BeforeUses);
        Assert.Equal(50, summary.AfterUses);
        Assert.Equal(6, summary.IntroducedWordTypes);
        Assert.Equal(0, summary.FixedWordTypes);

        Assert.Equal("’ (U+2019)", summary.Causes[0].Label);
        Assert.Equal(UnsegmentableKind.MissingGrapheme, summary.Causes[0].Kind);
        Assert.Contains(summary.Causes, c => c.Label == "- (U+002D)" && c.Kind == UnsegmentableKind.MissingGrapheme);
        Assert.Contains(summary.Causes, c => c.Label == "а (U+0430)" && c.Kind == UnsegmentableKind.MissingGrapheme);
        Assert.Contains(summary.Causes, c => c.Label == "eˁ" && c.Kind == UnsegmentableKind.UnmappedSequence);
        Assert.Contains(summary.Causes, c => c.Label == "d\u0361ʒ" && c.Kind == UnsegmentableKind.UnmappedSequence);
        Assert.Contains(summary.Causes, c => c.Label == "space (U+0020)" && c.Kind == UnsegmentableKind.Whitespace);
        Assert.Contains(summary.Causes, c => c.Label == "unknown position" && c.Kind == UnsegmentableKind.UnknownPosition);
    }

    [Fact]
    public void MissingUsesStayNullRatherThanZero()
    {
        var summary = UnsegmentableAudit.Summarize(
            Graphemes,
            [new UnsegmentableWord("a-b", new UnsegmentablePosition(1, 1), IsBefore: false, IsAfter: true)],
            usesByWordFormD: null);

        Assert.NotNull(summary);
        Assert.Null(summary.BeforeUses);
        Assert.Null(summary.AfterUses);
        Assert.Null(summary.Causes[0].Uses);
    }

    [Fact]
    public void IndexesWordAsSentWithoutNfdShiftAndExcludesFixedBeforeFromCauses()
    {
        // Precomposed NFC "éx" has scalar index 1 at 'x'; FormD would shift index 1 onto U+0301.
        var nfcWord = "éx";
        var summary = UnsegmentableAudit.Summarize(
            ["e", "\u0301"],
            [
                new UnsegmentableWord("old-fixed", new UnsegmentablePosition(3, 3), IsBefore: true, IsAfter: false),
                new UnsegmentableWord(nfcWord, new UnsegmentablePosition(1, 2), IsBefore: false, IsAfter: true),
            ],
            usesByWordFormD: null);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.BeforeWordTypes);
        Assert.Equal(1, summary.AfterWordTypes);
        Assert.Equal(1, summary.FixedWordTypes);
        Assert.Equal(1, summary.IntroducedWordTypes);
        var only = Assert.Single(summary.Causes);
        Assert.Equal("x", only.Label);
        Assert.Equal(UnsegmentableKind.MissingGrapheme, only.Kind);

        var allFixed = UnsegmentableAudit.Summarize(
            Graphemes,
            [new UnsegmentableWord("a-b", new UnsegmentablePosition(1, 1), IsBefore: true, IsAfter: false)],
            usesByWordFormD: null);
        Assert.NotNull(allFixed);
        Assert.Equal(0, allFixed.AfterWordTypes);
        Assert.Equal(1, allFixed.FixedWordTypes);
        Assert.Empty(allFixed.Causes);
    }
}
