using System.Text.Json.Nodes;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A lock folder nobody can write is a named refusal that the call log records.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class UnwritableLockFolderTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-cli-refusal-log-");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [RequiresUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AReadWithAnUnwritableLockFolderIsANamedRefusalThatTheLogRecords()
    {
        var path = CreateProject();
        // A machine scope of the test's own, so no real lock folder is touched.
        var scope = "unwritable-" + Guid.NewGuid().ToString("N");
        string folder;
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = scope }))
            folder = Path.GetDirectoryName(MachineScope.GetLockPath("any", machineWide: false))!;
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // A process of its own, as a lane runs it: the first load in a process takes the user's writing-system lock.
            var result = await CliProcess.RunWithoutRunnerAsync(Path.Combine(_root, "worker"),
                new Dictionary<string, string>
                {
                    [MotifSettings.CallLog] = Path.Combine(_root, "log"),
                    [MotifSettings.MachineScope] = scope,
                },
                "issue", "list", "--project", path, "--json");

            Assert.True(result.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode + " " + result.Error);
            var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
            Assert.Equal("cli.lock-folder-unwritable", envelope.Code);
            Assert.Contains("'" + folder + "'", envelope.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("sandbox", envelope.Message + envelope.Next, StringComparison.OrdinalIgnoreCase);
            var line = LoggedLine();
            Assert.Equal("cli.lock-folder-unwritable", (string)line["code"]!);
            Assert.Equal("Refused", (string)line["reason"]!);
            Assert.Equal("refused", (string)line["outcome"]!);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(folder, true);
        }
    }

    private JsonNode LoggedLine() => JsonNode.Parse(File.ReadAllLines(
        Directory.GetFiles(Path.Combine(_root, "log"), "calls-*.jsonl").Single()).Single())!;

    private string CreateProject()
    {
        using var scratch = pristine.NewScratch();
        new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(scratch);
        return scratch.ProjectId.Path;
    }
}
