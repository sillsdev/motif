using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ComposerToolsTests
{
    [Fact]
    public void GeneratedToolPreservesAndSnakeCasesExclusiveChoiceOneOf()
    {
        var descriptor = ProposalCommands.ComposerDescriptors
            .Single(composer => composer.Verb == "compose-author-phonological-rule");

        var tool = ComposerTools.Create(descriptor);
        var oneOf = Assert.IsType<JsonArray>(tool.InputSchema["oneOf"]);
        Assert.Equal(2, oneOf.Count);

        var first = Assert.IsType<JsonObject>(oneOf[0]);
        Assert.Equal(["output"], first["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["right_hand_sides"], first["not"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));

        var second = Assert.IsType<JsonObject>(oneOf[1]);
        Assert.Equal(["right_hand_sides"], second["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        var forbidden = second["not"]!["anyOf"]!.AsArray()
            .Select(branch => branch!["required"]![0]!.GetValue<string>())
            .ToArray();
        Assert.Equal(["output", "left", "right", "input_categories"], forbidden);
    }
}
