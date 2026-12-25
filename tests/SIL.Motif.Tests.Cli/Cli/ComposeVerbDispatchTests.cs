using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class ComposeVerbDispatchTests
{
    [Fact]
    public void TheLegacySoundSystemComposeBlockIsGoneAndItsVerbsAreTypedDescriptors()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "SIL.Motif.Cli", "Program.cs"));
        Assert.DoesNotContain("var soundOutcome", source, StringComparison.Ordinal);

        var typed = ProposalCommands.ComposerDescriptors.Select(descriptor => descriptor.Verb)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var verb in new[]
                 {
                     "compose-author-phonological-rule",
                     "compose-author-metathesis-rule",
                     "compose-author-stem-name",
                     "compose-author-lexical-entry",
                     "compose-author-alternate-form",
                 })
        {
            Assert.Contains(verb, typed);
            Assert.DoesNotMatch($"case \"{Regex.Escape(verb)}\":", source);
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Could not find Motif.sln.");
    }
}
