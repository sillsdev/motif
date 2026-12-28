using System.Text.Json;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>An empty <c>path</c>, which clears a Source's path, arrives through the command line's own intent argument.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SourcePathCliTests(PristineProjectFixture pristine)
{
    [Fact]
    public void AnEmptyPathInTheIntentArgumentStagesAClear()
    {
        var project = pristine.CopyProjectFile();
        var root = MachineScope.UniqueScratch("motif-source-path-cli-");
        Directory.CreateDirectory(root);
        try
        {
            var created = CliInProcess.Run(root, null, true, "new", "--project", project, "--draft", "paths", "--json");
            Assert.True(created.ExitCode == 0, created.Error + created.Output);
            string proposalId;
            using (var answer = JsonDocument.Parse(created.Output))
                proposalId = answer.RootElement.GetProperty("proposalId").GetString()!;
            var added = CliInProcess.Run(root, null, true, "compose-add-source", "--project", project, "--draft", "paths",
                "--intent", JsonSerializer.Serialize(new { id = "LST", name = "List", kind = "word-list", path = "words.tsv" }), "--json");
            Assert.True(added.ExitCode == 0, added.Error + added.Output);

            var cleared = CliInProcess.Run(root, null, true, "compose-set-source-path", "--project", project, "--draft", "paths",
                "--intent", """{"source":"LST","path":""}""", "--json");

            Assert.True(cleared.ExitCode == 0, cleared.Error + cleared.Output);
            Assert.Contains("scripture/source/setPath", cleared.Output, StringComparison.Ordinal);

            Assert.Equal(0, CliInProcess.Run(root, null, true, "label", "--project", project, "--draft", "paths", "Clear").ExitCode);
            var explained = CliInProcess.Run(root, null, true, "proposal", "rationale", proposalId, "--project", project,
                "--text", "Clear the path.");
            Assert.True(explained.ExitCode == 0, explained.Error + explained.Output);
            DraftRationale.EnsureBlack(project, "1.0", "paths");

            var finalized = CliInProcess.Run(root, null, true, "finalize", "--project", project, "--draft", "paths", "--json");

            Assert.NotEqual(0, finalized.ExitCode);
            var refused = finalized.Error + finalized.Output;
            Assert.Contains("source.path-missing", refused, StringComparison.Ordinal);
            Assert.Contains("compose-set-source-status", refused, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
