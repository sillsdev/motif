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

    [Theory]
    [InlineData("Frame", true)]
    [InlineData("  frame ", true)]
    [InlineData("Frame work", false)]
    [InlineData(null, false)]
    public void OnlyAPartTitledFrameIsTheFrame(string? title, bool expected) =>
        Assert.Equal(expected, GuideFrame.IsFrameTitle(title));
}
