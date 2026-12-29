using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using System;
using System.IO;
using System.Linq;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Pins catalog dispatch and release policy through the in-process CLI.</summary>
public sealed class ReleaseSurfaceTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-release-surface-");

    public ReleaseSurfaceTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("collect-change")]
    [InlineData("remove-collected-change")]
    [InlineData("remove-nonfitting-changes")]
    [InlineData("preflight --draft")]
    public void RetiredDraftChangeCommandsHaveNoEntryPoint(string name)
    {
        Assert.Null(CommandCatalog.Find(name));
    }

    [Fact]
    public void AllPendingAfterTheOptionTerminatorDoesNotSelectReleasedApply()
    {
        var result = Run("apply P --project p --force --json -- --all-pending", developerCommands: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Empty(result.Output);
        Assert.DoesNotContain("command.developer-commands-required", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyEntryPointsAreHumanOnlyAndOnlyReleasedRoutesArePublic()
    {
        Assert.DoesNotContain(CommandCatalog.All, command => command.Name == "apply");
        foreach (var name in new[] { "apply --proposal", "apply --all-pending" })
        {
            var releasedApply = Assert.Single(CommandCatalog.All, command => command.Name == name);
            Assert.Equal(CommandSurface.Released, releasedApply.Surface);
            Assert.Equal(AgentClass.HumanOnly, releasedApply.Agent);
            Assert.False(releasedApply.IsAgentTool);
        }
    }

    [Fact]
    public void PlainApplyDispatchesWithoutDeveloperOptIn()
    {
        var result = Run("apply", developerCommands: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Contains("[--proposal <id>]", result.Error, StringComparison.Ordinal);
        Assert.Contains("<proposalId>", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("MOTIF_DEVELOPER_COMMANDS=1", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyForceOnProposalDispatchesWithoutDeveloperOptIn()
    {
        var result = Run("apply --proposal P --project p --force --json", developerCommands: false);

        Assert.DoesNotContain("command.developer-commands-required", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("MOTIF_DEVELOPER_COMMANDS=1", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apply P --project p")]
    [InlineData("apply P --project p --force")]
    public void ABareApplyIdIsAcceptedWithoutDeveloperOptIn(string line)
    {
        var result = Run(line, developerCommands: false);

        Assert.DoesNotContain("takes no positional argument", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("command.developer-commands-required", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("MOTIF_DEVELOPER_COMMANDS=1", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ConflictingPositionalAndProposalFlagAreRefusedBeforeOpeningTheProject()
    {
        var result = Run("apply P1 --proposal P2 --project missing.fwdata --json", developerCommands: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Contains("not two different values", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AutonomousApplyValidatesMessageBeforeOpeningTheProject()
    {
        var missing = Run("apply P1 --project missing.fwdata --autonomous --json", developerCommands: false);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), missing.ExitCode);
        Assert.Contains("apply.message-required", missing.Error, StringComparison.Ordinal);

        var tooLong = Run("apply P1 --project missing.fwdata --autonomous --message " + new string('x', 129) + " --json",
            developerCommands: false);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), tooLong.ExitCode);
        Assert.Contains("apply.message-invalid", tooLong.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentedUsageTokensResolveThroughTheInProcessCli()
    {
        foreach (var command in CommandCatalog.CliCommands)
        {
            var usage = command.Cli!.UsageLines.FirstOrDefault();
            var line = usage is null ? command.Name : usage;
            var marker = line.IndexOf(" OR motif ", StringComparison.Ordinal);
            if (marker >= 0) line = line[..marker];
            if (line.StartsWith("Usage: motif ", StringComparison.Ordinal))
                line = line["Usage: motif ".Length..];
            else if (line.StartsWith("motif ", StringComparison.Ordinal))
                line = line["motif ".Length..];
            var invocation = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(2).ToArray();

            var result = Run(string.Join(' ', invocation), developerCommands: command.Surface == CommandSurface.Developer);
            Assert.DoesNotContain("Unknown command", result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("command.not-in-release", result.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnUnknownCompoundVerbIsResolvedToTheUsageFailurePath()
    {
        var result = Run("jobs future", developerCommands: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Contains("Usage: motif jobs", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("__unresolved_command__", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEnvironmentPolicyEnablesOnlyTheDeveloperOptInValue()
    {
        Assert.False(CommandSurfacePolicy.FromEnvironment(null).DeveloperCommandsEnabled);
        Assert.False(CommandSurfacePolicy.FromEnvironment(string.Empty).DeveloperCommandsEnabled);
        Assert.False(CommandSurfacePolicy.FromEnvironment("0").DeveloperCommandsEnabled);
        Assert.False(CommandSurfacePolicy.FromEnvironment("true").DeveloperCommandsEnabled);
        Assert.True(CommandSurfacePolicy.FromEnvironment("1").DeveloperCommandsEnabled);
    }

    [Fact]
    public void ReleasedHelpContainsOnlyReleasedCommandsAndNoEmptySections()
    {
        var result = Run(string.Empty, developerCommands: false);
        var releasedNames = CommandCatalog.All
            .Where(command => command.Surface == CommandSurface.Released)
            .Select(command => command.Name);
        var developerNames = CommandCatalog.All
            .Where(command => command.Surface == CommandSurface.Developer)
            .Select(command => command.Name);

        Assert.Equal(1, result.ExitCode);
        // A flag form such as `trial --wait` prints as `trial --project <fwdata> ... --wait`, so each word must appear.
        var routes = SIL.Motif.Commands.ProposalCommands.ComposerDescriptors
            .Where(composer => composer.CliRoute is not null)
            .ToDictionary(composer => composer.Verb, composer => composer.CliRoute!);
        foreach (var name in releasedNames.Select(name => routes.GetValueOrDefault(name, name)))
            foreach (var word in name.Split(' '))
                Assert.Contains(word, result.Error, StringComparison.Ordinal);
        foreach (var name in developerNames)
        {
            // `reject` also has a Released `--proposal` form, so its Developer line is matched whole.
            var usagePrefix = name switch
            {
                "reject" => "  " + name + " --project ",
                _ => "  " + name + " ",
            };
            var usageLine = result.Error.Split(Environment.NewLine)
                .FirstOrDefault(line => line.StartsWith(usagePrefix, StringComparison.Ordinal));
            Assert.Null(usageLine);
        }
        Assert.Contains("Configuration (the declared", result.Error, StringComparison.Ordinal);
        Assert.Contains($"The default per-word limit is {ParserWorkLimit.DefaultWork:N0} parser work.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryDeveloperCommandIsRefusedOnTheReleasedSurfaceInTextAndJson()
    {
        foreach (var name in CommandCatalog.All
                     .Where(command => command.Surface == CommandSurface.Developer)
                     .Select(command => command.Name))
        {
            var descriptor = CommandCatalog.All.Single(command => command.Name == name);
            var text = Run(name, developerCommands: false);
            var expectedExitCode = FailureEnvelope.ExitCodeFor(FailureReason.Refused);
            Assert.True(text.ExitCode == expectedExitCode,
                $"Expected exit code {expectedExitCode}; got {text.ExitCode}.{Environment.NewLine}{text.Error}");
            Assert.Contains(name, text.Error, StringComparison.Ordinal);
            Assert.Contains("MOTIF_DEVELOPER_COMMANDS=1", text.Error, StringComparison.Ordinal);
            if (descriptor.Agent == AgentClass.HumanOnly)
                Assert.Contains("human-only", text.Error, StringComparison.Ordinal);

            var json = Run(name + " --json", developerCommands: false);
            Assert.True(json.ExitCode == expectedExitCode,
                $"Expected exit code {expectedExitCode}; got {json.ExitCode}.{Environment.NewLine}{json.Error}");
            Assert.Equal(string.Empty, json.Output);
            var envelope = ProjectionJson.Deserialize<FailureEnvelope>(json.Error)!;
            Assert.Equal(FailureReason.Refused, envelope.Reason);
            Assert.Equal("command.developer-commands-required", envelope.Code);
            Assert.Contains(name, envelope.Message, StringComparison.Ordinal);
            Assert.Contains("MOTIF_DEVELOPER_COMMANDS=1", envelope.Message, StringComparison.Ordinal);
            if (descriptor.Agent == AgentClass.HumanOnly)
                Assert.Contains("human-only", envelope.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void HelpIdentifiesHumanOnlyCommands()
    {
        var result = Run("help \"project initialize\" --full", developerCommands: false);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("available in the CLI", result.Output, StringComparison.Ordinal);
        Assert.Contains("never exposed as an MCP tool", result.Output, StringComparison.Ordinal);
        var json = Run("help \"project initialize\" --json", developerCommands: false);
        var helpPage = System.Text.Json.Nodes.JsonNode.Parse(json.Output)!["helpPage"]!.GetValue<string>();
        Assert.Contains("never exposed as an MCP tool", helpPage, StringComparison.Ordinal);
    }

    [Fact]
    public void DraftAuthoringAndEvaluationAreReleased()
    {
        var authoring = new[]
        {
            "new", "compose-author-phoneme", "compose-batch", "label", "finalize",
        };
        var evaluating = new[] { "dry-run", "trial" };

        Assert.All(authoring, name => Assert.Equal(CommandSurface.Released,
            Assert.Single(CommandCatalog.All, command => command.Name == name).Surface));
        Assert.All(evaluating, name => Assert.Equal(CommandSurface.Released,
            Assert.Single(CommandCatalog.All, command => command.Name == name).Surface));

        var apply = Assert.Single(CommandCatalog.All, command => command.Name == "apply --all-pending");
        Assert.Equal(CommandSurface.Released, apply.Surface);
        Assert.Equal(AgentClass.HumanOnly, apply.Agent);
        Assert.False(apply.IsAgentTool);
    }

    [Fact]
    public void ReleasedAutonomousCommandRefusalIsJsonAndDoesNotRegisterTheProject()
    {
        var projectPath = Path.Combine(_root, "Project.fwdata");
        File.WriteAllText(projectPath, string.Empty);

        var result = Run($"add-delete-lexeme-form --project \"{projectPath}\" --json", developerCommands: false);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.Equal(string.Empty, result.Output);
        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal(FailureReason.Refused, envelope.Reason);
        Assert.Equal("command.autonomous-required", envelope.Code);
        Assert.Contains("add-delete-lexeme-form", envelope.Message, StringComparison.Ordinal);
        Assert.Contains("MOTIF_AUTONOMOUS=1", envelope.Message, StringComparison.Ordinal);

        using var machine = MachineDatabase.Open(Path.Combine(_root, "machine"));
        Assert.Empty(new KnownProjectRegistry(machine).List());
    }

    [Fact]
    public void DeveloperCommandsDispatchWhenTheOptInIsSet()
    {
        var result = Run("new", developerCommands: true);

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("MOTIF_DEVELOPER_COMMANDS=1", result.Error, StringComparison.Ordinal);
        Assert.Contains("Usage: motif new", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void BareReleasedCommandsReturnTheirUsageFailureOrDocumentedResult()
    {
        foreach (var name in CommandCatalog.All
                     .Where(command => command.Surface == CommandSurface.Released)
                     .Select(command => command.Name))
        {
            var result = Run(name + " --json", developerCommands: false);

            if (name == "report --list-kinds")
            {
                Assert.True(result.ExitCode == 0, result.Error);
                Assert.Empty(result.Error);
                Assert.NotEmpty(ProjectionJson.Deserialize<ReportKindListResponse>(result.Output)!.Kinds);
            }
            else if (name == "jobs list")
            {
                Assert.True(result.ExitCode == 0, result.Error);
                Assert.Empty(result.Error);
                Assert.NotNull(ProjectionJson.Deserialize<JobQueueListResponse>(result.Output));
            }
            else if (name == "worker stop")
            {
                Assert.True(result.ExitCode == 0, result.Error);
                Assert.Empty(result.Error);
                Assert.Empty(JsonDocument.Parse(result.Output).RootElement.GetProperty("workers").EnumerateArray());
            }
            else
            {
                Assert.True(result.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument),
                    $"{name}: exit {result.ExitCode}: {result.Error}");
                Assert.Empty(result.Output);
                var failure = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
                Assert.Equal(FailureReason.InvalidArgument, failure.Reason);
                Assert.Null(failure.Code);
                Assert.Contains(name.Split(' ')[0], failure.Message, StringComparison.Ordinal);
            }
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private CliProcessResult Run(string arguments, bool developerCommands)
    {
        var result = CliInProcess.RunCommandLine(
            Path.Combine(_root, "machine"), FakeParser.ExecutablePath, developerCommands, arguments);
        return new CliProcessResult(result.ExitCode, result.Output, result.Error);
    }
}
