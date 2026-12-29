using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>Verifies non-Latin and non-BMP vowel/consonant classification, C/V skeletons and same-class control selection.</summary>
public sealed class SegmentClassesTests
{
    [Fact]
    public void SkeletonAndSyllablesUseDeclaredGreekVowelClassInsteadOfLatinFallback()
    {
        var greek = new SegmentClasses(vowels: ["α", "ε", "η", "ι", "ο", "υ", "ω"]);
        var index = FormShape.Index([]);

        Assert.Equal("CVCVC", FormShape.Get("λόγος", index, "shape", greek));
        Assert.Equal("2", FormShape.Get("λόγος", index, "syllables", greek));
        Assert.Equal("CVCVC", FormShape.Get("λόγός", index, "shape", greek));
        Assert.Equal("2", FormShape.Get("λόγός", index, "syllables", greek));
        Assert.Equal("VVC", FormShape.Get("αέρας"[..3], index, "shape", greek));
        Assert.Equal("2", FormShape.Get("αέρας"[..3], index, "syllables", greek));
    }

    [Fact]
    public void SkeletonAndSyllablesUseDeclaredCyrillicVowelClassAndNonSpacingMarks()
    {
        var cyrillic = new SegmentClasses(vowels: ["а", "е", "и", "о", "у"]);
        var index = FormShape.Index([]);

        Assert.Equal("CVCVCV", FormShape.Get("молоко", index, "shape", cyrillic));
        Assert.Equal("3", FormShape.Get("молоко", index, "syllables", cyrillic));
        Assert.Equal("CVC", FormShape.Get("мёд", index, "shape", cyrillic));
        Assert.Equal("1", FormShape.Get("мёд", index, "syllables", cyrillic));
    }

    [Fact]
    public void SkeletonHandlesNonBmpScalarValuesWithAndWithoutInventory()
    {
        // Deseret capital/small letters (U+10400..U+1044F, UTF-16 surrogate pairs)
        const string vowel = "\U00010400";      // 𐐀
        const string consonant = "\U00010412";  // 𐐒
        var word = consonant + vowel + consonant;
        var classes = new SegmentClasses(vowels: [vowel], consonants: [consonant]);
        var index = FormShape.Index([]);

        Assert.Equal("CVC", FormShape.Get(word, index, "shape", classes));
        Assert.Equal("1", FormShape.Get(word, index, "syllables", classes));

        // Without inventory, non-BMP letters still map to C instead of emitting raw surrogate pairs.
        Assert.Equal("CCC", FormShape.Get(word, index, "shape"));
        Assert.Equal("0", FormShape.Get(word, index, "syllables"));
    }

    [Fact]
    public void ExplicitVowelInventoryOverridesDefaultLatinVowels()
    {
        var fourVowel = new SegmentClasses(vowels: ["a", "e", "i", "o"]);
        var index = FormShape.Index([]);

        Assert.Equal("CVCC", FormShape.Get("kalu", index, "shape", fourVowel));
        Assert.Equal("1", FormShape.Get("kalu", index, "syllables", fourVowel));
    }

    [Fact]
    public void ExplicitCombiningVowelSignClassifiesAsVowelWithoutStrippingSpacingMark()
    {
        // Synthetic abugida form with consonant + spacing vowel sign (Mc, U+093E)
        var classes = new SegmentClasses(vowels: ["\u093E"], consonants: ["\u0915"]);
        var index = FormShape.Index([]);

        Assert.Equal("CV", FormShape.Get("\u0915\u093E", index, "shape", classes));
        Assert.Equal("1", FormShape.Get("\u0915\u093E", index, "syllables", classes));
    }

    [Fact]
    public void CorpusSegmentsDirectivesSupplyVowelAndConsonantClasses()
    {
        var segments = CorpusSegments.Parse(
            """
            # Greek orthography classes
            vowels: α ε η ι ο υ ω
            consonants: λ γ σ τ ν
            ντ
            """);
        var corpus = CorpusWordList.ParseTsv("λόγος\t3\nντα\t1\n", new CorpusOptions(Segments: segments));

        var first = corpus.Row(corpus.Words[0]);
        Assert.Equal(["CVCVC"], first.Get("shape"));
        Assert.Equal(["2"], first.Get("syllables"));

        var second = corpus.Row(corpus.Words[1]);
        Assert.Equal(["CV"], second.Get("shape"));
        Assert.Equal(["1"], second.Get("syllables"));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("ɑ", true)]
    [InlineData("ə", true)]
    [InlineData("ɛ", true)]
    [InlineData("iː", true)]
    [InlineData("/u\u0303/", true)]
    [InlineData("[ɔ]", true)]
    [InlineData("ˈa", true)]
    [InlineData("ˌe", true)]
    [InlineData("ˈA", true)]
    [InlineData("ˌɛː", true)]
    [InlineData("ˈp", false)]
    [InlineData("ˌt", false)]
    [InlineData("p", false)]
    [InlineData("ʃ", false)]
    [InlineData("ŋ", false)]
    [InlineData("ʔ", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    public void IsIpaVowelRecognisesCanonicalVowels(string symbol, bool expected)
    {
        Assert.Equal(expected, SegmentClasses.IsIpaVowel(symbol));
    }
}
