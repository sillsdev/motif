using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class IssueBatchCliTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-cli-issue-batch-");

    public IssueBatchCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TheCommandReadsOneChangeALine()
    {
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache);
        }
        var file = Path.Combine(_root, "changes.jsonl");
        File.WriteAllText(file, "{\"verb\":\"add\",\"title\":\"One\",\"ref\":\"a\"}\r\n{\"verb\":\"comment\",\"issue\":\"@a\",\"text\":\"Noted\"}\r\n");
        string[] command = ["issue", "batch", "--project", NewLangProjFixture.FwDataPath(_root), "--file", file];

        var dry = CliInProcess.Run(Path.Combine(_root, "worker"), null, false, [.. command, "--dry-run", "--json"]);
        var done = CliInProcess.Run(Path.Combine(_root, "worker"), null, false, [.. command, "--json"]);

        Assert.True(dry.ExitCode == 0, dry.Error + dry.Output);
        using var answer = System.Text.Json.JsonDocument.Parse(dry.Output);
        Assert.True(answer.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.True(done.ExitCode == 0, done.Error + done.Output);
        Assert.Contains("BI-1", done.Output, StringComparison.Ordinal);
    }
}
