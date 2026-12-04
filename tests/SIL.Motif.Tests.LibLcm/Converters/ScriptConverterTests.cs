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

    private static string ExampleRules(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "src", "SIL.Motif.Help", "Content", "en", "examples", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }

    [Theory]
    [InlineData("ை", "ai")]              // a bare vowel sign: no U+0314 prefix
    [InlineData("ின்", "iṉ")]
    [InlineData("அம்மா", "ammā")]        // a geminate nasal: no apostrophe
    [InlineData("க", "ka")]              // a consonant alone: the explicit inherent a
    [InlineData("கா", "kā")]
    [InlineData("க்", "k")]              // the pulli gives nothing
    [InlineData("கொண்டு", "koṇṭu")]
    [InlineData("தமிழ்", "tamiḻ")]
    public void TheTamilExampleRulesFixTheIcuArtifactsOfTheBuiltInTransliterator(string script, string expected)
    {
        using var converter = ScriptConverter.OpenRules(ExampleRules("tamil-words.rules"));
        var result = converter.Convert(script);
        Assert.Equal(expected, result);
        Assert.DoesNotContain('\u0314', result);
        Assert.DoesNotContain('\'', result);
        Assert.Equal(result, converter.Convert(script));
    }

    [Theory]
    [InlineData("க", "k")]
    [InlineData("ச", "c")]
    [InlineData("ங", "ṅ")]
    [InlineData("அ", "a")]
    [InlineData("ஆ", "ā")]
    public void TheTamilCodeRulesGiveABareConsonantAndEachVowelItsOwnLetter(string script, string expected)
    {
        using var converter = ScriptConverter.OpenRules(ExampleRules("tamil-codes.rules"));
        Assert.Equal(expected, converter.Convert(script));
    }

    [Theory]
    [InlineData("\u0BBE", "ā")]
    [InlineData("\u0BC1", "u")]
    [InlineData("\u0BC8", "ai")]
    [InlineData("\u0BCC", "au")]
    public void TheTamilCodeRulesGiveEachVowelSignItsVowelsLetter(string sign, string expected)
    {
        using var converter = ScriptConverter.OpenRules(ExampleRules("tamil-codes.rules"));
        Assert.Equal(expected, converter.Convert(sign));
    }

    [Fact]
    public void TheTamilCodeRulesGiveTheLonePulliNothing()
    {
        using var converter = ScriptConverter.OpenRules(ExampleRules("tamil-codes.rules"));
        Assert.Equal(string.Empty, converter.Convert("\u0BCD"));
    }

    [Fact]
    public void TheBuiltInTransliteratorStillShowsTheArtifactsTheRulesFix()
    {
        Assert.Contains('\u0314', Tamil("ை"));
        Assert.Contains('\'', Tamil("அம்மா"));
    }

    [Fact]
    public void RulesMayBeginWithABuiltInTransformAndOutputIsNfc()
    {
        using var converter = ScriptConverter.OpenRules("::Tamil-Latin;\n\u0101 → a\u0304 ;\n");
        Assert.Equal("kā".Normalize(System.Text.NormalizationForm.FormC), converter.Convert("கா"));
        Assert.True(converter.Convert("கா").IsNormalized(System.Text.NormalizationForm.FormC));
    }

    [Fact]
    public void RulesThatDoNotCompileAreRefusedWithIcusLineAndOffset()
    {
        var failure = Assert.Throws<ConverterRulesException>(() => ScriptConverter.OpenRules("a → b ;\nc → [d ;\n"));
        Assert.Contains("offset " + failure.Offset, failure.Message, StringComparison.Ordinal);
        Assert.True(failure.Offset > 0);
        Assert.Contains("line ", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRulesHashIsTheSha256OfTheirUtf8Text()
    {
        using var converter = ScriptConverter.OpenRules("a → b ;");
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("a → b ;"u8.ToArray()));
        Assert.Equal("rules:sha256:" + expected, converter.Id);
    }

    [Fact]
    public void OutputLongerThanFourTimesTheInputIsRetriedWithABiggerBuffer()
    {
        using var converter = ScriptConverter.OpenRules("a → aaaaaaaaaaaaaaaaaaaa ;");
        Assert.Equal(new string('a', 80), converter.Convert("aaaa"));
    }

    [Fact]
    public void AnUnknownTransformIdIsRefusedWithTheStatusNotAMinusOneLine()
    {
        var failure = Assert.Throws<ConverterRulesException>(() => ScriptConverter.OpenRules("::No-Such-Transform;"));
        Assert.DoesNotContain("line -1", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ICU error", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tamil-words.rules", "ஶ", "śa")]
    [InlineData("tamil-words.rules", "ஶ்", "ś")]
    [InlineData("tamil-codes.rules", "ஶ", "ś")]
    public void TheTamilRulesCoverTheGranthaSha(string file, string script, string expected)
    {
        using var converter = ScriptConverter.OpenRules(ExampleRules(file));
        Assert.Equal(expected, converter.Convert(script));
    }
}
