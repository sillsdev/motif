using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Rendering;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The concise Dry Run reply lists a bounded number of kept-apart pairs and stays within the read budget (sillsdev/motif#1111).</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class KeptApartSummaryTests
{
    private const int BudgetBytes = 8192;

    private static EffectView Merge(int merge, int pairs) => new("lexicon", "entries", [], JsonSerializer.SerializeToElement(new
    {
        mergedEntry = new { id = $"merged{merge:D17}", headword = $"word{merge}" },
        intoEntry = new { id = $"into{merge:D18}", headword = $"word{merge}" },
        keptApart = Enumerable.Range(0, pairs).Select(pair => new
        {
            text = $"form{merge}",
            forms = new[] { $"formA{merge}-{pair:D14}", $"formB{merge}-{pair:D14}" },
            differ = new[] { "MorphType", "InflectionClasses" },
        }).ToArray(),
    }));

    private static DryRunProjection Projection(int merges, int pairsEach)
    {
        var effects = Enumerable.Range(0, merges).Select(merge => Merge(merge, pairsEach)).ToArray();
        var warnings = Enumerable.Range(0, merges).Select(merge => $"dry-run.kept-apart: merging 'word{merge}' " + new string('w', 400)).ToArray();
        return new DryRunProjection("proposal", "intent", "Baseline", effects, "digest", "footprint") { Warnings = warnings };
    }

    [Fact]
    public void MorePairsThanTheListingLimitAreCountedAndOmitted()
    {
        var kept = Assert.IsType<KeptApartSummary>(Projection(10, 2).EffectsSummary.KeptApart);

        Assert.Equal(20, kept.Count);
        Assert.Equal(KeptApartSummary.ListedPairLimit, kept.Pairs.Count);
        Assert.Equal(10, kept.PairsOmitted);
    }

    [Fact]
    public void TenMergesWithTenWarningsStayUnderTheReadBudget()
    {
        var node = ProjectionJson.ToNode(Projection(10, 1))!.AsObject();
        node.Remove("effects");
        node.Remove("operations");

        var text = node.ToJsonString();
        Assert.Contains("keptApart", text, StringComparison.Ordinal);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(text), 1, BudgetBytes - 1);
    }

    [Fact]
    public void TheTextRendererPrintsTheCountAndEachListedPair()
    {
        var output = ProjectionTextRenderer.Render(Projection(10, 2));

        Assert.Contains("kept apart: 20 form pair(s) (10 omitted)", output, StringComparison.Ordinal);
        Assert.Equal(KeptApartSummary.ListedPairLimit, output.Split('\n').Count(line => line.Contains("differs in MorphType, InflectionClasses", StringComparison.Ordinal)));
        Assert.DoesNotContain("kept apart", ProjectionTextRenderer.Render(Projection(0, 0)), StringComparison.Ordinal);
    }
}
