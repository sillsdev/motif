using SIL.Motif.Host.Converters;
using Xunit;

namespace SIL.Motif.Tests.LibLcm.Converters;

public sealed class ScriptConverterTests
{
    private static string Tamil(string text)
    {
        using var converter = ScriptConverter.Open("Tamil-Latin");
        return converter.Convert(text);
    }

    [Theory]
    [InlineData("க", "ka")]
    [InlineData("கா", "kā")]
    [InlineData("கி", "ki")]
    [InlineData("தமிழ்", "tamiḻ")]
    [InlineData("கை", "kai")]
    [InlineData("ஐ", "ai")]
    [InlineData("கௌ", "kau")]
    [InlineData("கொண்டு", "koṇṭu")]
    public void TheInherentAVowelSignsPulliAndTheDiphthongsConvert(string script, string expected) =>
        Assert.Equal(expected, Tamil(script));

    [Fact]
    public void ADistinctVowelLetterStaysDistinctFromTheDiphthongLetter()
    {
        // அ + இ (two vowels) must not collapse onto ஐ (one diphthong): the rules need to tell ai from a+i.
        var twoVowels = Tamil("அஇ");
        var diphthong = Tamil("ஐ");
        Assert.NotEqual(diphthong, twoVowels);
        Assert.Equal("ai", diphthong);
    }

    [Theory]
    [InlineData("ஜ", "ja")]
    [InlineData("ஷ", "ṣa")]
    [InlineData("ஸ", "sa")]
    [InlineData("ஹ", "ha")]
    public void GranthaLettersConvert(string script, string expected) => Assert.Equal(expected, Tamil(script));

    [Fact]
    public void OutputIsNfcAndTheSameInputAlwaysGivesTheSameOutput()
    {
        var decomposedInput = "தமிழ்".Normalize(System.Text.NormalizationForm.FormD);
        var first = Tamil(decomposedInput);
        Assert.True(first.IsNormalized(System.Text.NormalizationForm.FormC));
        Assert.Equal(first, Tamil(decomposedInput));
        Assert.Equal(first, Tamil(decomposedInput.Normalize(System.Text.NormalizationForm.FormC)));
    }

    [Fact]
    public void EmptyTextConvertsToEmptyText()
    {
        Assert.Equal(string.Empty, Tamil(string.Empty));
        Assert.Equal(string.Empty, Tamil(null!));
    }

    [Theory]
    [InlineData("Not-A-Script")]
    [InlineData("")]
    [InlineData("  ")]
    public void AnUnknownIdIsRefusedByName(string id)
    {
        var failure = Assert.Throws<UnknownConverterException>(() => ScriptConverter.Open(id));
        Assert.Equal(id, failure.Id);
        Assert.Contains("ICU transliterator id", failure.Message);
    }
}
