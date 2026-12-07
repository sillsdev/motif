using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class WordWorkTextRendererTests
{
    private static WordWorkResponse Read(string word, WordWorkResponse? lowercase = null) =>
        new(word, "baseline", "20,000,000 work units", 100, 90, 10, 2, false, true,
        [
            new WordWorkObject("morphRule", "wgQAAAAAAAAAAAAAAAAAAA", "0f8fad5b", "N+V compound", "Main", "analysis", 60, 0.6, 9, 0),
            new WordWorkObject("morphRule", null, "mrAcc", "accusative", null, "analysis", 30, 0.3, 40, 2),
        ]) { Lowercase = lowercase };

    [Fact]
    public void ARowNamesItsCanonicalIdAndMarksAParserKeyThatHasNone()
    {
        var text = WordWorkTextRenderer.Render(Read("w"));

        Assert.Contains("[morphRule:wgQAAAAAAAAAAAAAAAAAAA]", text, StringComparison.Ordinal);
        Assert.Contains("[morphRule:mrAcc unmapped]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLowercaseFormGetsItsOwnBlock()
    {
        var text = WordWorkTextRenderer.Render(Read("Word", Read("word")));

        Assert.Contains("FieldWorks also parses the lowercase form", text, StringComparison.Ordinal);
        Assert.Contains("Parser work for word against baseline", text, StringComparison.Ordinal);
    }
}
