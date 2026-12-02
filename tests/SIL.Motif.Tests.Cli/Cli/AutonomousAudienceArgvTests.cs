using System.Diagnostics;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Pins how the CLI gates the Autonomous audience: by the environment variable, the flag, or neither.</summary>
public sealed class AutonomousAudienceArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-autonomous-" + Guid.NewGuid().ToString("N"));

    public AutonomousAudienceArgvTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void WithNeitherSwitchDiscardDraftIsRefusedNamingTheAutonomousSwitch()
    {
        var result = Run("discard-draft --json", developer: false, autonomousEnvironment: null);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.Contains("command.autonomous-required", result.Error, StringComparison.Ordinal);
        Assert.Contains("Autonomous-mode command", result.Error, StringComparison.Ordinal);
        Assert.Contains("MOTIF_AUTONOMOUS=1", result.Error, StringComparison.Ordinal);
        Assert.Contains("--autonomous", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDeveloperSwitchAloneStillRefusesAndNamesTheAutonomousSwitch()
    {
        var result = Run("discard-empty-drafts --json", developer: true, autonomousEnvironment: null);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.Contains("command.autonomous-required", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("MOTIF_DEVELOPER_COMMANDS", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("guide check --project x.fwdata --at baseline")]
    [InlineData("guide check --project x.fwdata --claims --at")]
    public void GuideCheckAtNeedsClaimsAndAValue(string command)
    {
        var result = Run(command, developer: false, autonomousEnvironment: "1");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--at <baseline|proposal-id>", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    public void TheEnvironmentVariableDispatchesDiscardDraft(string value)
    {
        var result = Run("discard-draft", developer: false, autonomousEnvironment: value);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif discard-draft", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReopenProposalIsRefusedWithoutTheAutonomousSwitchAndDispatchesWithIt()
    {
        var refused = Run("reopen --proposal P-1 --project missing.fwdata --json", developer: false, autonomousEnvironment: null);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), refused.ExitCode);
        Assert.Contains("command.autonomous-required", refused.Error, StringComparison.Ordinal);

        var usage = Run("reopen --autonomous", developer: false, autonomousEnvironment: null);
        Assert.Equal(1, usage.ExitCode);
        Assert.Contains("reopen --proposal <id> --project <fwdata> [--draft <name>]", usage.Error, StringComparison.Ordinal);

        var noProposal = Run("reopen --project missing.fwdata --autonomous", developer: false, autonomousEnvironment: null);
        Assert.Equal(1, noProposal.ExitCode);
        Assert.Contains("reopen --proposal <id> --project <fwdata> [--draft <name>]", noProposal.Error, StringComparison.Ordinal);

        var dispatched = Run("reopen --proposal P-1 --project missing.fwdata --draft mine --autonomous", developer: false,
            autonomousEnvironment: null);
        Assert.DoesNotContain("command.autonomous-required", dispatched.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("reopen --proposal <id> --project", dispatched.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGlobalFlagDispatchesDiscardDraft()
    {
        var result = Run("discard-draft --autonomous", developer: false, autonomousEnvironment: null);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif discard-draft", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("preflight --project missing.fwdata --autonomous P-1")]
    [InlineData("--autonomous preflight --project missing.fwdata P-1")]
    public void TheAutonomousFlagDoesNotSwallowAPositionalArgument(string commandLine)
    {
        var result = Run(commandLine, developer: false, autonomousEnvironment: null);

        Assert.DoesNotContain("Usage: motif preflight", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("command.autonomous-required", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDeveloperSurfaceStillNeedsItsOwnSwitchEvenWhenAutonomousIsSet()
    {
        var result = Run("word read-state --json --autonomous", developer: false, autonomousEnvironment: "1");

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.Contains("command.developer-commands-required", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpListsAutonomousCommandsWhenEnabledAndSaysHowToEnableThemWhenNot()
    {
        var off = Run("help", developer: false, autonomousEnvironment: null).Output;
        var on = Run("help", developer: false, autonomousEnvironment: "1").Output;

        Assert.Contains("Autonomous commands (set MOTIF_AUTONOMOUS=1 or pass --autonomous", off, StringComparison.Ordinal);
        Assert.Contains("Autonomous commands (enabled):", on, StringComparison.Ordinal);
        Assert.Contains("discard-draft", on, StringComparison.Ordinal);
        Assert.DoesNotContain("discard-draft", off.Split("Autonomous commands")[0], StringComparison.Ordinal);
    }

    [Fact]
    public void HelpAutonomousExplainsTheAudienceAndListsItsCommands()
    {
        var result = Run("help autonomous", developer: false, autonomousEnvironment: null);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("MOTIF_AUTONOMOUS=1", result.Output, StringComparison.Ordinal);
        Assert.Contains("never MCP tools", result.Output, StringComparison.Ordinal);
        Assert.Contains("discard-draft", result.Output, StringComparison.Ordinal);
        Assert.Contains("discard-empty-drafts", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpAutonomousGivesAnExampleForEachGuideVerbAndStatesTheGateRule()
    {
        var result = Run("help autonomous", developer: false, autonomousEnvironment: null);

        Assert.Equal(0, result.ExitCode);
        foreach (var verb in new[] { "guide list", "guide check", "guide show", "guide add", "guide edit", "guide decide", "guide move", "guide refresh-tables" })
            Assert.Contains("  " + verb + " ", result.Output, StringComparison.Ordinal);
        Assert.Contains("Only guide show, add, edit, move and refresh-tables are MCP tools", result.Output, StringComparison.Ordinal);
        Assert.Contains("Note of a Text segment", result.Output, StringComparison.Ordinal);
        Assert.Contains("no Trial, no declared [gate] and no receipt, and still needs --message", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("apply --proposal")]
    public void ApplyHelpStatesTheGuideOnlyAndNotesOnlyGateRule(string command)
    {
        var result = Run("help " + command + " --full", developer: false, autonomousEnvironment: null);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Guide-only and Notes-only Proposals", result.Output, StringComparison.Ordinal);
        Assert.Contains("no declared `[gate]` and no receipt", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDiscardCommandsHaveHelpPages()
    {
        var result = Run("help discard-draft --full --autonomous", developer: false, autonomousEnvironment: null);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("pending-changes Draft", result.Output, StringComparison.Ordinal);
        Assert.Contains("never an MCP tool", result.Output, StringComparison.Ordinal);
    }

    private (int ExitCode, string Output, string Error) Run(string commandLine, bool developer, string? autonomousEnvironment)
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developer);
        if (autonomousEnvironment is not null)
            start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = autonomousEnvironment;
        return CliInProcess.RunCommandLine(start, commandLine);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
