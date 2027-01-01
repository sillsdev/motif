using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class GrammarProgressArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-grammar-progress-argv-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<CliProcessResult> Run(params string[] arguments)
    {
        Directory.CreateDirectory(_root);
        return await CliInProcess.RunAsync(_root, null, false, arguments);
    }

    [Theory]
    [InlineData("grammar", "progress")]
    [InlineData("grammar", "progress", "--project", "p.fwdata", "--top", "3")]
    public async Task ABadGrammarProgressLineIsUsageNotACrash(params string[] arguments)
    {
        var result = await Run(arguments);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("grammar progress --project", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeltaWithoutSinceNamesWhatItNeeds()
    {
        var result = await Run("grammar", "progress", "--project", "p.fwdata", "--delta");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--delta needs --since", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DeltaTextShowsStoppedCountsAndLabelsOlderRecords()
    {
        var single = new GrammarProgressResponse("motif.grammar.progress.v1", "p.fwdata", [])
        {
            Delta = new GrammarProgressDelta(1, 0,
            [
                new GrammarProgressChange("typeCoverage", 1)
                {
                    First = 0.833333,
                    Last = 0.833333,
                    LastStoppedAtLimit = 1,
                    LegacyShareExcludesStopped = true,
                },
            ]),
        };
        var singleText = GrammarProgressText.Render(single);
        Assert.Contains("0.833333 (1 stopped) [older record, stopped words may be left out]", singleText, StringComparison.Ordinal);

        var pair = new GrammarProgressResponse("motif.grammar.progress.v1", "p.fwdata", [])
        {
            Delta = new GrammarProgressDelta(2, 0,
            [
                new GrammarProgressChange("typeCoverage", 2)
                {
                    First = 0.5,
                    Last = 0.75,
                    FirstStoppedAtLimit = 2,
                    LastStoppedAtLimit = 1,
                    Comparability = ProgressComparability.NotComparable,
                    Reason = "words stopped at a limit",
                },
            ]),
        };
        var pairText = GrammarProgressText.Render(pair);
        Assert.Contains("0.5 (2 stopped) -> 0.75 (1 stopped)", pairText, StringComparison.Ordinal);
        Assert.Contains("not-comparable: words stopped at a limit", pairText, StringComparison.Ordinal);
    }
}
