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
    public void EditAnalysisDecisionChangesTsvRoutesThroughGuardAndComposer()
    {
        var root = MachineScope.UniqueScratch("motif-tsv-dispatch-");
        var outside = MachineScope.UniqueScratch("motif-tsv-outside-");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        try
        {
            var projectDir = Path.Combine(root, "proj");
            Directory.CreateDirectory(projectDir);
            var project = Path.Combine(projectDir, "fake.fwdata");
            var tsv = Path.Combine(projectDir, "answers.tsv");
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

            var outsideTsv = Path.Combine(outside, "outside.tsv");
            File.WriteAllText(outsideTsv, "SECRET_TSV_CANARY\n");
            var guarded = CliInProcess.Run(root, null, false,
                "--autonomous", "compose-edit-analysis-decision", "--draft", "d", "--project", project,
                "--changes-tsv", outsideTsv, "--json");
            Assert.NotEqual(0, guarded.ExitCode);
            Assert.Contains("read.input-outside-allowed-roots", guarded.Output + guarded.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_TSV_CANARY", guarded.Output + guarded.Error, StringComparison.Ordinal);

            var invalidTsv = Path.Combine(projectDir, "bad.tsv");
            File.WriteAllText(invalidTsv, "change\tc1\tshrug\n");
            var parsedInvalid = CliInProcess.Run(root, null, false,
                "compose-edit-analysis-decision", "--draft", "d", "--project", project,
                "--changes-tsv", invalidTsv, "--json");
            Assert.NotEqual(0, parsedInvalid.ExitCode);
            Assert.Contains("draft.invalid", parsedInvalid.Output + parsedInvalid.Error, StringComparison.Ordinal);

            var validDispatched = CliInProcess.Run(root, null, false,
                "compose-edit-analysis-decision", "--draft", "d", "--project", project,
                "--changes-tsv", tsv, "--json");
            Assert.NotEqual(0, validDispatched.ExitCode);
            var validText = validDispatched.Output + validDispatched.Error;
            Assert.DoesNotContain("Usage:", validText, StringComparison.Ordinal);
            Assert.DoesNotContain("read.input-outside-allowed-roots", validText, StringComparison.Ordinal);
            Assert.DoesNotContain("draft.invalid", validText, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var dir in new[] { root, outside })
            {
                try { Directory.Delete(dir, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Could not find Motif.sln.");
    }
}
