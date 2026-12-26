using SIL.Motif.Contract.Gdr;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public class GuideFrameTests
{
    [Fact]
    public void ABulletNamesAnObjectOfTheKindInBrackets()
    {
        var frame = GuideFrame.Parse(["- Noun (word class)", "* Plural (slot)", "• Class 1 (class)", "Past (gloss)", "k (phoneme)"]);

        Assert.Equal(
            [new("word class", "Noun"), new("slot", "Plural"), new("class", "Class 1"), new("gloss", "Past"), new("phoneme", "k")],
            frame.Entries);
    }

    [Fact]
    public void ProseAndUnknownKindsNameNothingAndRepeatsCountOnce()
    {
        var frame = GuideFrame.Parse(["The grammar has two classes.", "- Noun (part of speech)", "- Noun (Word Class)", "- Noun (word class)", "- (slot)", ""]);

        Assert.Equal([new GuideFrameEntry("word class", "Noun")], frame.Entries);
    }

    [Fact]
    public void ANameWithBracketsKeepsThemAndNamesAreComposed()
    {
        var frame = GuideFrame.Parse(["- a (high) (class)", "- é (phoneme)"]);

        Assert.Equal([new("class", "a (high)"), new("phoneme", "é")], frame.Entries);
    }

    [Fact]
    public void OnlyOneLeadingBulletFollowedByWhitespaceIsStripped()
    {
        var frame = GuideFrame.Parse([
            "- - (phoneme)",
            "* * (phoneme)",
            "• • (phoneme)",
            "- -a (phoneme)",
            "- --foo (gloss)",
            "-foo (phoneme)",
            "-  - (slot)",
            "-\t* (class)",
        ]);

        Assert.Equal(
            [
                new("phoneme", "-"),
                new("phoneme", "*"),
                new("phoneme", "•"),
                new("phoneme", "-a"),
                new("gloss", "--foo"),
                new("phoneme", "-foo"),
                new("slot", "-"),
                new("class", "*"),
            ],
            frame.Entries);
    }

    [Fact]
    public void ABulletedParagraphKeepsLeadingBulletCharactersAsPartOfTheName()
    {
        var frame = GuideFrame.Parse([
            new GuideFrameParagraph("- (phoneme)", IsBulleted: true),
            new GuideFrameParagraph("* (phoneme)", IsBulleted: true),
            new GuideFrameParagraph("• (phoneme)", IsBulleted: true),
            new GuideFrameParagraph("Noun (word class)", IsBulleted: true),
            new GuideFrameParagraph("- - (phoneme)", IsBulleted: false),
            new GuideFrameParagraph("- (slot)", IsBulleted: false),
        ]);

        Assert.Equal(
            [
                new("phoneme", "-"),
                new("phoneme", "*"),
                new("phoneme", "•"),
                new("word class", "Noun"),
            ],
            frame.Entries);
    }

    [Theory]
    [InlineData("- (phoneme)")]
    [InlineData("* (phoneme)")]
    [InlineData("• (phoneme)")]
    [InlineData("-   (phoneme)")]
    [InlineData("-\t(phoneme)")]
    [InlineData("-(phoneme)")]
    [InlineData("-")]
    public void ABareBulletWithNoNameProducesNoEntry(string paragraph) =>
        Assert.Empty(GuideFrame.Parse([paragraph]).Entries);

    [Theory]
    [InlineData("Frame", true)]
    [InlineData("  frame ", true)]
    [InlineData("Frame work", false)]
    [InlineData(null, false)]
    public void OnlyAPartTitledFrameIsTheFrame(string? title, bool expected) =>
        Assert.Equal(expected, GuideFrame.IsFrameTitle(title));
}
