using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class GdrEditBatchCliTests
{
    [Fact]
    public void RendersBatchSummaryWithRowStatuses()
    {
        var response = new GdrEditBatchResponse("draft-1", true,
        [
            new GdrEditBatchRow(1, "GDR-1", "GDR-1", "changed", ["discussion"]),
            new GdrEditBatchRow(2, "GDR-2", "GDR-2", "unchanged", []),
        ], 2, [], []);

        var rendered = CommandTextRenderer.Render(CommandOutcome<GdrEditBatchResponse>.Success(response), asJson: false);
        Assert.Contains("Staged 1 changed section(s) (1 unchanged) in draft-1 (2 operation(s)).", rendered.Output, StringComparison.Ordinal);
        Assert.Contains("line 1 GDR-1: changed (discussion)", rendered.Output, StringComparison.Ordinal);
        Assert.Contains("line 2 GDR-2: unchanged", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GuideEditSyntaxAcceptsBatchFlag()
    {
        var syntax = CommandCatalog.Find("guide edit")!.Cli!.Syntax!;
        var parsed = CliOptionParser.Parse(syntax, ["edit", "--project", "p.fwdata", "--batch", "edits.jsonl"],
            commandWordCount: 1, enforceGroups: false);
        Assert.True(parsed.Ok, parsed.Error);
        Assert.Equal("edits.jsonl", parsed.GetValue("batch"));
        Assert.Empty(parsed.Positionals);
    }
}
