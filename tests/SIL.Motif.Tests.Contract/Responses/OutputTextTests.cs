using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract.Responses;

/// <summary>ADR 0037, issue #313: NFD inside, NFC at every boundary a person or agent sees.</summary>
public sealed class OutputTextTests
{
    // Tamil ko, koo, kau (U+0BCA-0BCC) decompose to two signs; kai (U+0BC8) does not.
    public static TheoryData<string> TamilWords => new() { "கொ", "கோ", "கௌ", "கொண்டு" };

    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    private sealed record Row(string Word, string[] Forms);

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void TamilSignsReallyDecompose(string word) => Assert.NotEqual(word.Normalize(NormalizationForm.FormC), Nfd(word));

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void ProjectionJsonWritesNfcWhateverFormItWasGiven(string word)
    {
        var json = ProjectionJson.Serialize(new Row(Nfd(word), [Nfd(word)]));
        using var document = JsonDocument.Parse(json);
        Assert.Equal(word, document.RootElement.GetProperty("word").GetString());
        Assert.Equal(word, document.RootElement.GetProperty("forms")[0].GetString());
        Assert.Equal(word, ProjectionJson.ToNode(new Row(Nfd(word), []))!["word"]!.GetValue<string>());
        Assert.Equal(word, JsonNode.Parse(Encoding.UTF8.GetString(ProjectionJson.ToUtf8Bytes(new Row(Nfd(word), []))))!["word"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void ATreeBuiltByHandIsComposedInPlace(string word)
    {
        var tree = new JsonObject { ["word"] = Nfd(word), ["rows"] = new JsonArray(Nfd(word), new JsonObject { ["w"] = Nfd(word) }) };
        OutputText.NfcTree(tree);
        Assert.Equal(word, tree["word"]!.GetValue<string>());
        Assert.Equal(word, tree["rows"]![0]!.GetValue<string>());
        Assert.Equal(word, tree["rows"]![1]!["w"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void DisplayComposesLiteralTextAndJsonEscapedText(string word)
    {
        Assert.Equal(word, OutputText.Display(Nfd(word)));
        // A default JSON writer spells non-ASCII as \uXXXX, so the escapes are what a caller sees.
        var escaped = new JsonObject { ["word"] = Nfd(word) }.ToJsonString();
        Assert.Contains("\\u", escaped, StringComparison.Ordinal);
        var shown = OutputText.Display(escaped);
        Assert.Equal(word, JsonNode.Parse(shown)!["word"]!.GetValue<string>());
    }

    [Fact]
    public void DisplayLeavesAnEscapedBackslashAndAsciiEscapesAlone()
    {
        const string text = "{\"a\":\"\\\\u0B95\",\"b\":\"\\u0022\"}";
        Assert.Equal(text, OutputText.Display(text));
    }

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void TheDisplayingWriterComposesWhatIsWritten(string word)
    {
        var inner = new StringWriter();
        var writer = OutputText.Displaying(inner);
        writer.Write(Nfd(word));
        writer.WriteLine(Nfd(word));
        Assert.Equal(word + word + inner.NewLine, inner.ToString());
    }

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void DisplayComposesAroundAnAsciiEscapeInTheSameRun(string word)
    {
        var escaped = new JsonObject { ["w"] = Nfd(word) + "\"" + Nfd(word) }.ToJsonString();
        Assert.Equal(word + "\"" + word, JsonNode.Parse(OutputText.Display(escaped))!["w"]!.GetValue<string>());
    }

    // ReviewJson.Options also writes stored rows and digests, so only Output composes.
    [Theory]
    [MemberData(nameof(TamilWords))]
    public void ReviewJsonKeepsStoredBytesAsTheyWereAndOnlyItsOutputIsComposed(string word)
    {
        var row = new Row(Nfd(word), [Nfd(word)]);
        var asStored = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row, SIL.Motif.Contract.Review.ReviewJson.Options);
        var main = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false,
              NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict });
        Assert.Equal(main, asStored);
        Assert.Equal(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Row(word, [word]), SIL.Motif.Contract.Review.ReviewJson.Options),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row, SIL.Motif.Contract.Review.ReviewJson.Output));
    }
}
