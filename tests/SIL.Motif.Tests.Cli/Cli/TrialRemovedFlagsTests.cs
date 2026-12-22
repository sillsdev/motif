using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A Trial takes the Affected Set and a canary; the flags that chose its words are refused, never ignored.</summary>
public sealed class TrialRemovedFlagsTests
{
    private static (int Code, string Error) Trial(params string[] extra)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = global::SIL.Motif.Cli.Program.Run(["trial", "--project", "absent.fwdata", "proposal/x", .. extra], output, error,
            new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });
        return (code, error.ToString() + output.ToString());
    }

    [Theory]
    [InlineData("--all-words", "--scope all")]
    [InlineData("--words", "assess --words")]
    [InlineData("--review-set", "--scope all")]
    [InlineData("--no-base-sample", "--scope all")]
    [InlineData("--touched", "--scope all")]
    [InlineData("--siblings", "--scope all")]
    public void ARemovedTrialFlagIsRefusedAndNamesWhatReplacesIt(string flag, string replacement)
    {
        var (code, text) = Trial(flag, "x");

        Assert.NotEqual(0, code);
        Assert.Contains($"trial has no flag {flag}", text, StringComparison.Ordinal);
        Assert.Contains(replacement, text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTrialUsageLineDeclaresNoRemovedFlag()
    {
        var (_, text) = Trial("--scope", "bogus");

        Assert.Contains("--scope auto|affected|all", text, StringComparison.Ordinal);
        Assert.DoesNotContain("--all-words", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[--words", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[--review-set", text, StringComparison.Ordinal);
    }
}
