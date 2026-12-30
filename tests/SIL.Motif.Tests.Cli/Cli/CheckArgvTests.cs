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

    [Fact]
    public void TheTextShowsAHundredRowsAndSaysWhereTheRestAre()
    {
        var silent = Enumerable.Range(0, 150).Select(i => "w" + i.ToString("000")).ToArray();
        var check = new CheckResponse("d", "r", "baseline", 150, 0,
            new CheckRows<CheckGained>(0, []), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(150, silent), Enumerable.Range(0, 120).Select(i => "warning " + i.ToString("000")).ToArray(),
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("w099", text, StringComparison.Ordinal);
        Assert.DoesNotContain("  w100" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("and 50 more; --json lists every one", text, StringComparison.Ordinal);
        Assert.Contains("warning 099", text, StringComparison.Ordinal);
        Assert.DoesNotContain("warning 100" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.Contains("and 20 more parser warnings; --json lists every one", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextShowsWhenBeforeCouldNotBeRead()
    {
        var gained = new CheckGained("new-word", ["a:one"], 0, 1) { Note = "before: could not be read" };
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(1, [gained]), new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null);

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("new-word (0 -> 1; before: could not be read): a:one", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("other lost", 0)]
    [InlineData("open", 0)]
    [InlineData("stopped", 6)]
    [InlineData("approved lost", 6)]
    [InlineData("never parses", 6)]
    [InlineData("held", 2)]
    [InlineData("unknown", 2)]
    [InlineData("never unjudged", 2)]
    [InlineData("stopped and unknown", 6)]
    public void TheExitCodeSaysCleanFoundOrNotGreen(string which, int code)
    {
        var readings = new CheckReadings("w", ["r"]);
        CheckRows<CheckReadings> Rows(bool present) => new(present ? 1 : 0, present ? [readings] : []);
        var check = new CheckResponse("d", "r", "baseline", 1, 0, new CheckRows<CheckGained>(0, []), Rows(which == "other lost"), 0,
            new CheckRows<CheckDoubled>(0, []),
            new CheckNever(1, which == "never unjudged" ? 0 : 1, which == "never parses" ? [readings] : [], []),
            new CheckRows<CheckUnknown>(which.Contains("unknown", StringComparison.Ordinal) ? 1 : 0, []),
            new CheckRows<string>(0, []), [], new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            StoppedParsing = Rows(which.StartsWith("stopped", StringComparison.Ordinal)),
            LostApproved = Rows(which == "approved lost"),
            Hold = which == "held" ? "held" : null,
            OpenWords = new(which == "open" ? 1 : 0, which == "open" ? ["w"] : []),
        };

        Assert.Equal(code, global::SIL.Motif.Cli.Program.CheckExitCode(check));
    }

    [Fact]
    public void GainedWordInDeclaredNegativeSetRendersSetIdAndExitsWithCode6()
    {
        var check = new CheckResponse("d", "r", "baseline", 1, 0,
            new CheckRows<CheckGained>(1, [new CheckGained("bad", ["a:one"], 0, 1)]),
            new CheckRows<CheckReadings>(0, []), 0,
            new CheckRows<CheckDoubled>(0, []), new CheckNever(0, 0, [], []), new CheckRows<CheckUnknown>(0, []),
            new CheckRows<string>(0, []), [],
            new CheckParserWork(0, 0, 0, new(0, 0, 0, 0, 0, 0), false), 0, null)
        {
            NegativeSetConflicts = new CheckRows<CheckNegativeConflict>(1,
                [new CheckNegativeConflict("bad", ["bad-forms"], ["a:one"])]),
        };

        var text = global::SIL.Motif.Cli.Rendering.CheckText.Render(check);

        Assert.Contains("Gained words in declared negative review word sets: 1", text, StringComparison.Ordinal);
        Assert.Contains("bad (set: bad-forms): a:one", text, StringComparison.Ordinal);
        Assert.Equal(6, global::SIL.Motif.Cli.Program.CheckExitCode(check));
    }
}
