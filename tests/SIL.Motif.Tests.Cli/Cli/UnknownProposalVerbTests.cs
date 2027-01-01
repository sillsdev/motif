using System.Text.RegularExpressions;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class UnknownProposalVerbTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-unknown-proposal-verb-");

    public UnknownProposalVerbTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("show", "P7", "motif show P7 --project <fwdata>?")]
    [InlineData("show", null, "motif show <proposalId> --project <fwdata>?")]
    [InlineData("list", null, "motif proposals --project <fwdata>?")]
    public void AWrongProposalVerbNamesTheRightCommand(string word, string? argument, string expected)
    {
        string[] argv = argument is null ? ["proposal", word] : ["proposal", word, argument, "--project", "x"];
        var result = CliInProcess.Run(_root, null, true, argv);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"No command 'proposal {word}'. Did you mean: {expected}", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData(null)]
    public void AnyOtherUnknownProposalWordListsTheVerbs(string? word)
    {
        string[] argv = word is null ? ["proposal"] : ["proposal", word];
        var result = CliInProcess.Run(_root, null, true, argv);

        Assert.NotEqual(0, result.ExitCode);
        foreach (var verb in new[] { "trial", "review", "rationale", "comment add" })
            Assert.Contains(verb, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("--latest", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("help", "proposal", "show")]
    [InlineData("proposal", "show", "--help")]
    public void HelpForAWrongProposalVerbIsRefused(string first, string second, string third)
    {
        var result = CliInProcess.Run(_root, null, true, first, second, third);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Did you mean: motif show <proposalId> --project <fwdata>?", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("proposal")]
    [InlineData("proposal", "trial")]
    [InlineData("proposal", "comment")]
    [InlineData("proposal", "trial", "P7")]
    public void HelpForARealProposalTopicStillAnswers(params string[] words)
    {
        var result = CliInProcess.Run(_root, null, true, ["help", .. words]);

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void NoTextMotifShipsNamesACommandThatDoesNotExist()
    {
        var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "src"));
        var wrong = new Regex(@"\bproposal (show|list)\b");
        var found = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".md", StringComparison.Ordinal)
                || path.EndsWith(".json", StringComparison.Ordinal))
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
            .Where(path => wrong.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(source, path));

        Assert.Empty(found);
    }
}
