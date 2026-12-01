using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>forms transduce --print-example</c> prints a shipped rules file, so the Help's named examples exist for a caller.</summary>
public sealed class FormsTransducePrintExampleTests
{
    [Theory]
    [InlineData("tamil-words", "$sign =")]
    [InlineData("tamil-codes", "\\u0B95 → k ;")]
    public void PrintsTheNamedExampleToStdout(string name, string expected)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = SIL.Motif.Cli.Program.Run(["forms", "transduce", "--print-example", name], output, error,
            new Dictionary<string, string?>(), static (_, _) => { });
        Assert.Equal(0, exit);
        Assert.Contains(expected, output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public void AnUnknownExampleIsAUsageErrorListingTheNames()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = SIL.Motif.Cli.Program.Run(["forms", "transduce", "--print-example", "nope"], output, error,
            new Dictionary<string, string?>(), static (_, _) => { });
        Assert.NotEqual(0, exit);
        Assert.Contains("tamil-words", error.ToString() + output.ToString(), StringComparison.Ordinal);
    }
}
