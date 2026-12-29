using SIL.Motif.Host;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A HumanOnly verb is refused to an agent and runs for a person.</summary>
public sealed class HumanOnlyCliTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-humanonly-");

    public HumanOnlyCliTests() => Directory.CreateDirectory(_root);

    public static IEnumerable<object[]> HumanOnlyVerbs() =>
        CommandCatalog.All.Where(command => command.Agent == AgentClass.HumanOnly).Select(command => new object[] { command.Name });

    // Apply is exempt for now; every other HumanOnly verb is person-only.
    public static IEnumerable<object[]> PersonOnlyVerbs() =>
        HumanOnlyVerbs().Where(row => !((string)row[0]).StartsWith("apply ", StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(PersonOnlyVerbs))]
    public void TheCliRefusesEveryHumanOnlyVerbToAnAgentAndRunsItForAPerson(string verb)
    {
        var project = Path.Combine(_root, "missing.fwdata");
        foreach (var mode in new[] { "env", "leading-flag", "trailing-flag" })
        {
            var start = CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developerCommands: true);
            if (mode == "env") start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
            var line = verb + " --project " + project + " --json";
            if (mode == "leading-flag") line = "--autonomous " + line;
            if (mode == "trailing-flag") line += " --autonomous";

            var refused = CliInProcess.RunCommandLine(start, line);

            Assert.Contains("agent.human-only", refused.Error + refused.Output);
            JsonAssert.HasKey(refused.Error + refused.Output, "next");
        }

        var person = CliInProcess.RunCommandLine(
            CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developerCommands: true),
            verb + " --project " + project);
        Assert.DoesNotContain("agent.human-only", person.Error + person.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAutonomousDispositionCallRefusesByBecauseItIsRecordedAsTheAssistant()
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developerCommands: true);
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";

        var result = CliInProcess.Run(start, "wordform", "dispose", "kitu", "--project", Path.Combine(_root, "missing.fwdata"),
            "--draft", "d", "--as", "other-language", "--evidence", "e", "--by", "someone");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--by cannot be used with --autonomous", result.Error + result.Output, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
