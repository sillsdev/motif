using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>ADR 0037: a word argument in either form names the same word.</summary>
public sealed class WordArgumentNormalizationTests
{
    [Theory]
    [InlineData("கோ")]
    [InlineData("கொ")]
    public void WordArgumentsAreDecomposedWhicheverFormTheyArriveIn(string word)
    {
        foreach (var given in new[] { word, word.Normalize(NormalizationForm.FormD) })
        {
            var args = new ToolArgs(new JsonObject { ["word"] = given, ["expect"] = new JsonArray(given), ["morpheme"] = given }, ["word", "expect", "morpheme"]);
            Assert.Equal(word.Normalize(NormalizationForm.FormD), args.Required("word"));
            Assert.Equal(word.Normalize(NormalizationForm.FormD), args.RequiredList("expect")[0]);
            Assert.Equal(word.Normalize(NormalizationForm.FormD), args.Required("morpheme"));
        }
    }
}
