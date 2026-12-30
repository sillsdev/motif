using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ProjectCreateArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-project-create-cli-");
    private string WorkerRoot => Path.Combine(_root, "worker");
    private string Projects => Path.Combine(_root, "projects");

    public ProjectCreateArgvTests()
    {
        Directory.CreateDirectory(WorkerRoot);
        Directory.CreateDirectory(Projects);
    }

    private Task<(int ExitCode, string Output, string Error)> RunAutonomousAsync(params string[] arguments)
    {
        var start = CliProcess.CreateStartInfo(WorkerRoot, null, developerCommands: true, arguments);
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
        return CliInProcess.RunAsync(start);
    }

    [Fact]
    public async Task CreationIsAnAutonomousCommand()
    {
        var result = await CliInProcess.RunAsync(WorkerRoot, null, developerCommands: false,
            "project", "create", "--into", Projects, "--name", "Kiswahili", "--vernacular", "swh", "--json");

        Assert.NotEqual(0, result.ExitCode);
        using var refusal = JsonDocument.Parse(result.Error);
        Assert.Equal("command.autonomous-required", refusal.RootElement.GetProperty("code").GetString());
        var message = refusal.RootElement.GetProperty("message").GetString()!;
        Assert.Contains("Autonomous", message);
        Assert.Contains("MOTIF_AUTONOMOUS=1", message);
        var facts = refusal.RootElement.GetProperty("detail");
        Assert.Equal("project create", facts.GetProperty("command").GetString());
        Assert.Equal("Autonomous", facts.GetProperty("surface").GetString());
        Assert.Equal("Draft", facts.GetProperty("agentClass").GetString());
        Assert.Equal("MOTIF_AUTONOMOUS", facts.GetProperty("setting").GetString());
        Assert.Contains("MOTIF_AUTONOMOUS=1", facts.GetProperty("remedy").GetString());
        Assert.Empty(Directory.GetFileSystemEntries(Projects));
    }

    /// <summary>
    /// The JSON names the new file and its writing systems, and the project is recorded as a Known project so a
    /// later <c>--project</c> verb and the job runner find it.
    /// </summary>
    [Fact]
    public async Task CreationPrintsTheProjectAndRecordsItAsKnown()
    {
        var result = await RunAutonomousAsync(
            "project", "create", "--into", Projects, "--name", "Kiswahili", "--vernacular", "swh",
            "--vernacular-name", "Kiswahili", "--word-forming", "'", "--json");

        Assert.True(result.ExitCode == 0, result.Error);
        using var response = JsonDocument.Parse(result.Output);
        var root = response.RootElement;
        var fwDataPath = root.GetProperty("fwDataPath").GetString()!;
        Assert.Equal(Path.Combine(Projects, "Kiswahili", "Kiswahili.fwdata"), fwDataPath);
        Assert.True(File.Exists(fwDataPath));
        Assert.Equal("swh", root.GetProperty("vernacular").GetString());
        Assert.Equal("en", root.GetProperty("analysis").GetString());
        Assert.Equal("'", root.GetProperty("wordFormingCharacters")[0].GetString());

        using var machine = MachineDatabase.Open(WorkerRoot);
        var known = Assert.Single(new KnownProjectRegistry(machine).List());
        Assert.Equal(fwDataPath, known.FullFwDataPath);
    }

    [Fact]
    public async Task TwoProcessesCreatingOneNameAtOnceLeaveExactlyOneProject()
    {
        var environment = new Dictionary<string, string> { [CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1" };
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => CliProcess.RunWithEnvironmentAsync(
            WorkerRoot, environment,
            "project", "create", "--into", Projects, "--name", "Twice", "--vernacular", "swh", "--json")));

        Assert.Single(results, result => result.ExitCode == 0);
        var refused = Assert.Single(results, result => result.ExitCode != 0);
        using var refusal = JsonDocument.Parse(refused.Error);
        Assert.Contains(refusal.RootElement.GetProperty("code").GetString(),
            new[] { "project-create.exists", "apply.in-progress" });
        Assert.True(File.Exists(Path.Combine(Projects, "Twice", "Twice.fwdata")));
    }

    [Fact]
    public async Task AMissingRequiredFlagPrintsTheUsage()
    {
        var result = await RunAutonomousAsync(
            "project", "create", "--into", Projects, "--name", "Kiswahili");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("project create --into <folder> --name <ProjectName> --vernacular <bcp47>", result.Error,
            StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(Projects));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
