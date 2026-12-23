using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The command line of <c>check</c>.</summary>
public sealed class CheckArgvTests
{
    [Theory]
    [InlineData("--words", "a", "--never")]
    [InlineData("--words")]
    [InlineData("--words", "a", "--never", "")]
    [InlineData("--words", "some/words")]
    [InlineData("--words", "words.txt")]
    [InlineData("--words", "a", "--words-file", "b")]
    [InlineData("--words-file", "no-such-file")]
    public void ACheckThatNamesNoUsableWordsIsRefused(params string[] flags)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = global::SIL.Motif.Cli.Program.Run(
            ["check", "draft", "--project", "absent.fwdata", "--json", .. flags], output, error,
            new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });

        Assert.Equal(1, code);
        Assert.Contains("words", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 0)]
    [InlineData(1, 0, 0, 1, 6)]
    [InlineData(0, 1, 0, 1, 6)]
    [InlineData(0, 0, 1, 1, 2)]
    [InlineData(0, 0, 0, 0, 2)]
    [InlineData(1, 0, 1, 1, 6)]
    public void TheExitCodeSaysCleanFoundOrNotAllMeasured(int lost, int parsing, int unknown, int judged, int code)
    {
        var readings = new CheckReadings("w", ["r"]);
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckReadings>(0, []), new CheckRows<CheckReadings>(lost, []), 0,
            new CheckRows<CheckDoubled>(0, []),
            new CheckNever(1, judged, parsing == 0 ? [] : [readings], []),
            new CheckRows<CheckUnknown>(unknown, []), new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0), 0, null);

        Assert.Equal(code, global::SIL.Motif.Cli.Program.CheckExitCode(check));
    }
}
