using System;
using System.Diagnostics;
using System.Linq;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Help;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>What the help test classes share: running the CLI in process and listing the cataloged commands; it holds no test.</summary>
public abstract class HelpTestBase
{
    protected static string[] CatalogedCommandNames() => HelpCatalog.Load().Entries
        .Where(entry => entry.Kind == HelpEntryKind.Command)
        .Select(entry => entry.Code)
        .Concat(CommandCatalog.All.Select(command => command.Name))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    protected static bool IsPlainMultiWord(string code) =>
        code.Contains(' ', StringComparison.Ordinal) && !code.Split(' ').Any(word => word.StartsWith('-'));

    protected static bool HelpOpensWith(string code, string[] trailing)
    {
        var result = Run(["help", .. code.Split(' '), .. trailing]);
        var title = HelpCatalog.Load().Find(HelpEntryKind.Command, code)?.Title ?? code;
        return result.ExitCode == 0 && result.Output.Split('\n')[0].TrimEnd('\r') == title;
    }

    protected static CliRun Run(params string[] arguments) => Run(false, arguments);

    protected static CliRun Run(bool developerCommands, params string[] arguments)
    {
        var start = new ProcessStartInfo(BuildOutput.Cli);
        if (developerCommands)
            start.Environment[CommandSurfacePolicy.DeveloperCommandsEnvironmentVariable] = "1";
        else
            start.Environment.Remove(CommandSurfacePolicy.DeveloperCommandsEnvironmentVariable);

        var result = CliInProcess.Run(start, arguments);
        return new CliRun(result.ExitCode, result.Output, result.Error);
    }

    protected sealed record CliRun(int ExitCode, string Output, string Error);
}
