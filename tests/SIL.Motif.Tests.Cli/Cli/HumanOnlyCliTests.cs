using SIL.Motif.Commands.Catalog;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>HumanOnly keeps a verb off MCP only; the CLI runs every one, so the person (or lead) at a shell is never refused.</summary>
public sealed class HumanOnlyCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-humanonly-" + Guid.NewGuid().ToString("N"));

    public HumanOnlyCliTests() => Directory.CreateDirectory(_root);

    public static IEnumerable<object[]> HumanOnlyVerbs() =>
        CommandCatalog.All.Where(command => command.Agent == AgentClass.HumanOnly).Select(command => new object[] { command.Name });

    [Theory]
    [MemberData(nameof(HumanOnlyVerbs))]
    public void TheCliRunsEveryHumanOnlyVerbWithoutAHumanOnlyRefusal(string verb)
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developerCommands: true);
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";

        var result = CliInProcess.RunCommandLine(start, verb + " --project " + Path.Combine(_root, "missing.fwdata"));

        Assert.DoesNotContain("human-only", result.Error + result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-required", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAutonomousDispositionCallRefusesByBecauseItIsRecordedAsTheAssistant()
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developerCommands: true);
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";

        var result = CliInProcess.Run(start, "wordform", "dispose", "kitu", "--project", Path.Combine(_root, "missing.fwdata"),
            "--as", "name", "--evidence", "e", "--by", "someone");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--by cannot be used with --autonomous", result.Error + result.Output, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
