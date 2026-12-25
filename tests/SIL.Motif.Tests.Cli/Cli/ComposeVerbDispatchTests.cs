using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class ComposeVerbDispatchTests
{
    [Fact]
    public void TheLegacySoundSystemComposeBlockIsGoneAndItsVerbsAreTypedDescriptors()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "SIL.Motif.Cli", "Program.cs"));
        Assert.DoesNotContain("var soundOutcome", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ComposeWithCitation", source, StringComparison.Ordinal);

        var typed = ProposalCommands.ComposerDescriptors.Select(descriptor => descriptor.Verb)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var verb in new[]
                 {
                     "compose-author-phonological-rule",
                     "compose-author-metathesis-rule",
                     "compose-author-stem-name",
                     "compose-author-lexical-entry",
                     "compose-author-alternate-form",
                     "compose-author-text",
                     "compose-edit-analysis-decision",
                 })
        {
            Assert.Contains(verb, typed);
            Assert.DoesNotMatch($"case \"{Regex.Escape(verb)}\":", source);
        }
    }

    [Fact]
    public void EditAnalysisDecisionChangesTsvRejectsIntentAndCiteSource()
    {
        var root = MachineScope.UniqueScratch("motif-tsv-dispatch-");
        Directory.CreateDirectory(root);
        try
        {
            var project = Path.Combine(root, "fake.fwdata");
            var tsv = Path.Combine(root, "answers.tsv");
            File.WriteAllText(tsv, "change\tc1\tapprove\n");

            var both = CliInProcess.Run(root, null, false,
                "compose-edit-analysis-decision", "--draft", "d", "--project", project,
                "--changes-tsv", tsv, "--intent", "{}");
            Assert.NotEqual(0, both.ExitCode);
            Assert.Contains("--changes-tsv", both.Output + both.Error);

            var cited = CliInProcess.Run(root, null, false,
                "compose-edit-analysis-decision", "--draft", "d", "--project", project,
                "--changes-tsv", tsv, "--cite-source", "src");
            Assert.NotEqual(0, cited.ExitCode);
            Assert.Contains("--changes-tsv cannot be combined with --cite-source", cited.Output + cited.Error);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
