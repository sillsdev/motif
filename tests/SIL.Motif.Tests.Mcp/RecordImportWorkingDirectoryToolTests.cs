using System.Text.Json;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>The record file the agent-root check approves is the file the import then opens.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RecordImportWorkingDirectoryToolTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task ARelativeRecordFileIsCheckedAndReadAsTheSameFileUnderAScopedWorkingDirectory()
    {
        using var cwd = TestTempDirectory.Create("motif-import-cwd-");
        File.WriteAllText(Path.Combine(cwd.FullName, "records.jsonl"), "{}");
        var copy = pristine.CopyProjectFile();
        var project = Path.Combine(Path.GetDirectoryName(copy)!, "Import" + Guid.NewGuid().ToString("N") + ".fwdata");
        File.Move(copy, project);
        using var privateRoot = PrivateManagedRoot.Use(Path.GetDirectoryName(project)!);
        KnownProjectTestSetup.AssignUniqueTag(RunnerOptions.ResolveRoot(), project, "import");
        var context = new ServerContext(project, "1.0", new NoRunnerLauncher(
            new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)), new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);

        CallToolResult result;
        using (MachineScope.UseCurrentDirectory(cwd.FullName))
            result = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")), "motif_import_record",
                new Dictionary<string, JsonElement> { ["project"] = JsonSerializer.SerializeToElement(project), ["file"] = JsonSerializer.SerializeToElement("records.jsonl") }, CancellationToken.None);

        var code = result.StructuredContent?.GetProperty("code").GetString();
        Assert.NotEqual("record-import.file-unreadable", code);
    }
}
