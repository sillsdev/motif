using System.Text.Json.Nodes;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The line <c>motif_query</c> adds to a page of an answer that holds no total.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class PartialQueryAnswerToolTests
{
    [Fact]
    public void APageOfAPartialAnswerNamesNoTotal()
    {
        var line = SubjectQueryTool.MoreRows(new JsonObject { ["partial"] = "4 of 12 words parsed", ["nextCursor"] = "5" });

        Assert.StartsWith("This page is not the last. Call motif_query again", line, StringComparison.Ordinal);
    }
}
