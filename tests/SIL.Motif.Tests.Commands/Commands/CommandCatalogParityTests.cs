using System;
using System.IO;
using System.Linq;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Enforces ADR 0018's third invariant — every catalogued command has a CLI verb unless routed through
/// another command — on the unified <see cref="CommandCatalog.All"/> definition, alongside unique command
/// names and request types. Also pins the command/CLI source boundary: no command file renders to the
/// console or crosses into a CLI namespace, and the CLI never reaches into the store or LibLCM directly.
/// </summary>
public sealed class CommandCatalogParityTests
{
    // A composer another CLI command stages has no verb of its own: the CLI has one route to each write.
    private static readonly HashSet<string> RoutedComposers = ProposalCommands.ComposerDescriptors
        .Where(composer => !composer.CliVerb).Select(composer => composer.Verb).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void EveryCataloguedCommandCarriesCliMetadataUnlessRouted()
    {
        var expected = CommandCatalog.All.Select(command => command.Name).Except(RoutedComposers).Order().ToArray();
        var actual = CommandCatalog.CliCommands.Select(command => command.Name).Order().ToArray();
        Assert.Equal(expected, actual);
        Assert.All(CommandCatalog.All.Where(command => RoutedComposers.Contains(command.Name)),
            command => Assert.Null(command.Cli));
        Assert.All(CommandCatalog.CliCommands, command =>
        {
            Assert.False(string.IsNullOrWhiteSpace(command.Cli!.Section));
            Assert.False(string.IsNullOrWhiteSpace(command.Cli.Verb));
            if (command.Name != "report --list-kinds")
                Assert.NotEmpty(command.Cli.UsageLines);
        });
    }

    [Fact]
    public void CliCommandsPreserveTheCommandSurfacePartition()
    {
        foreach (var surface in Enum.GetValues<CommandSurface>())
        {
            var expected = CommandCatalog.All
                .Where(command => command.Surface == surface && !RoutedComposers.Contains(command.Name))
                .Select(command => command.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var actual = CommandCatalog.CliCommands
                .Where(command => command.Surface == surface)
                .Select(command => command.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void CommandCatalogNamesAreUnique()
    {
        var names = CommandCatalog.All.Select(command => command.Name).ToList();
        Assert.Equal(names.Distinct(StringComparer.Ordinal).Count(), names.Count);
    }

    [Fact]
    public void CommandCatalogRequestTypesAreUnique()
    {
        var typed = ProposalCommands.ComposerDescriptors.Select(composer => composer.Verb).ToHashSet();
        var shared = CommandCatalog.All.Where(command => typed.Contains(command.Name)).ToList();
        Assert.All(shared, command => Assert.Equal(typeof(ComposeIntentRequest), command.RequestType));
        var requestTypes = CommandCatalog.All.Except(shared).Select(command => command.RequestType).ToList();
        Assert.Equal(requestTypes.Distinct().Count(), requestTypes.Count);
    }

    [Fact]
    public void CommandCatalogFindMatchesAllEntries()
    {
        Assert.All(CommandCatalog.All, command => Assert.Same(command, CommandCatalog.Find(command.Name)));
        Assert.Null(CommandCatalog.Find("nonexistent-command"));
    }

    /// <summary>
    /// No command file renders to the console, serializes JSON itself, or crosses into a CLI namespace
    /// (ADR 0018 decision 1) — the <c>CommandResult</c>/<c>error: </c> guard for the same boundary
    /// lives beside <see cref="SIL.Motif.Tests.Commands.ProposalCommandOutcomeTests.CommandsRendersNothingItself"/>.
    /// </summary>
    [Fact]
    public void CommandsSourceHasNoConsoleSerializationOrCliReference()
    {
        var commandsRoot = Path.Combine(RepoPaths.FindRepoRoot(), "src", "SIL.Motif.Commands");
        var offendingLines = Directory.EnumerateFiles(commandsRoot, "*.cs", SearchOption.AllDirectories)
            .SelectMany(File.ReadLines)
            .Where(line => line.Contains("Console.", StringComparison.Ordinal)
                || line.Contains("ProjectionJson.Serialize", StringComparison.Ordinal)
                || line.Contains("SIL.Motif.Cli", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(offendingLines);
    }

    /// <summary>The CLI assembly does not directly reference SQLite storage or LibLCM.</summary>
    [Fact]
    public void CliAssemblyDoesNotReferenceSqliteOrLibLcm()
    {
        var assembly = System.Reflection.Assembly.Load("motif");
        var referencedNames = assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty);

        Assert.DoesNotContain("Microsoft.Data.Sqlite", referencedNames);
        Assert.DoesNotContain("SIL.LCModel", referencedNames);
    }
}
