using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ComposeToolTests
{
    [Fact]
    public void ComposerHintsNameTheOperationCountWithoutRepeatingAnExistingCount()
    {
        var result = CommandOutcome<ComposedOperationsResponse>.Success(new("draft", "composer", [], 3));

        Assert.Equal("Draft now has 3 operations.", ToolOutcome.From(result).Next);
        Assert.Equal("Draft now has 3 operations. Try it.", ToolOutcome.From(result, _ => "Try it.").Next);
        Assert.Equal("Draft now has 3 changes. Try it.",
            ToolOutcome.From(result, _ => "Draft now has 3 changes. Try it.").Next);
    }

    [Theory]
    [InlineData(0, "operations", "changes")]
    [InlineData(1, "operation", "change")]
    [InlineData(3, "operations", "changes")]
    public void ComposerHintsUseTheCountForBothFallbackAndExistingHints(int count, string operation, string change)
    {
        var result = CommandOutcome<ComposedOperationsResponse>.Success(new("draft", "composer", [], count));
        Assert.Equal($"Draft now has {count} {operation}. Try it.", ToolOutcome.From(result, _ => "Try it.").Next);
        Assert.Equal($"Draft now has {count} {operation}. Try it.",
            ToolOutcome.From(result, _ => $"Draft now has {count} operations. Try it.").Next);
        Assert.Equal($"Draft now has {count} {change}. Try it.",
            ToolOutcome.From(result, _ => $"Draft now has {count} changes. Try it.").Next);
        Assert.Equal($"Draft now has {count} member {change}. Try it.",
            ToolOutcome.From(result, _ => $"Draft now has {count} member changes. Try it.").Next);
        Assert.Equal($"Draft now has {count} {(count == 1 ? "move" : "moves")}. Try it.",
            ToolOutcome.From(result, _ => $"Draft now has {count} moves. Try it.").Next);
    }

    [Fact]
    public void BatchHintsKeepTheirAdviceAndUseTheSingularCount()
    {
        var result = CommandOutcome<ComposedBatchResponse>.Success(new("draft", [], 1));
        Assert.Equal("Draft now has 1 change from 1 step. Try it.",
            ToolOutcome.From(result, _ => "Draft now has 1 changes from 1 step. Try it.").Next);
    }

    private static AgentTool Tool => AgentTools.All.Single(tool => tool.Name == "motif_compose");

    private static string[] Verbs(AgentTool tool, string property) =>
        tool.InputSchema["properties"]![property]!["items"]!["oneOf"]!.AsArray()
            .Select(branch => branch!["properties"]!["verb"]!["enum"]![0]!.GetValue<string>())
            .Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void TheToolTakesProposalStepsAndRemoveAndIsOffUnlessAProfileSelectsIt()
    {
        Assert.Equal(["draft", "guide", "project", "remove", "steps"], Tool.ArgumentNames.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(MotifMcpServer.Expose(ToolProfile.Builtin), exposed => exposed.Name == Tool.Name);
        var selected = new ToolProfile("compose", null, null, "concise", [new ToolSelection(Tool.Name, null, null, null)]);
        Assert.Contains(MotifMcpServer.Expose(selected), exposed => exposed.Name == Tool.Name);
        Assert.Equal("array", Tool.InputSchema["properties"]!["remove"]!["type"]!.GetValue<string>());
        Assert.Equal("string", Tool.InputSchema["properties"]!["remove"]!["items"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void ItsStepVerbsAreEveryComposerAnAgentMayUseAndMotifComposeBatchOffersTheSameList()
    {
        var batch = AgentTools.All.Single(tool => tool.Name == "motif_compose_batch");
        var offeredBySteps = Verbs(Tool, "steps");
        var offeredByBatch = Verbs(batch, "intents");
        var registry = ProposalCommands.ComposerVerbs.Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(registry, offeredBySteps);
        Assert.Equal(registry, offeredByBatch);
        var step = Tool.InputSchema["properties"]!["steps"]!["items"]!["oneOf"]![0]!["properties"]!.AsObject();
        Assert.Equal(["as", "cite", "guides", "intent", "verb"], step.Select(pair => pair.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheDecisionToolOffersNoRouteThatApprovesAStoredAnalysis()
    {
        var tool = AgentTools.All.Single(candidate => candidate.Name == "motif_decide_analysis");
        var properties = tool.InputSchema["properties"]!.AsObject();

        Assert.False(properties.ContainsKey("analysis"));
        var decisions = properties["decision"]!["enum"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.DoesNotContain("unknown", decisions);
    }
}
