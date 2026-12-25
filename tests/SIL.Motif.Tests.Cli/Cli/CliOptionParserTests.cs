using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Covers typed CLI option declarations, usage rendering parity, parsing, and flag/arity checks.</summary>
public sealed class CliOptionParserTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-cli-opt-parser-");

    public CliOptionParserTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("config show", "Usage: motif config show --project <fwdata> [--json]")]
    [InlineData("store backup", "store backup --project <fwdata> [--to <dir>] [--json]")]
    [InlineData("store restore", "store restore <backup-dir> --project <fwdata> [--force] [--json]")]
    [InlineData("store restore-point", "store restore-point --project <fwdata> [--json]")]
    [InlineData("store relocate", "store relocate --project <fwdata> --confirm \"Point this Motif store at this project's new path?\" [--match-by-name] [--json]")]
    [InlineData("store prune", "store prune --project <fwdata> [--forget-missing [<fwdata>]] [--apply --plan <planId>] [--json]")]
    public void MigratedCommandsDeclareTypedSyntaxAndRenderIdenticalUsage(string commandName, string expectedUsage)
    {
        var descriptor = CommandCatalog.Find(commandName);
        Assert.NotNull(descriptor?.Cli?.Syntax);
        Assert.Equal(expectedUsage, descriptor!.Cli!.Syntax!.RenderUsage());
        Assert.Equal(new[] { expectedUsage }, descriptor.Cli.UsageLines);
    }

    [Fact]
    public void CliFlagCheckReadsSyntaxWithoutScanningUsageLines()
    {
        var syntax = new CliCommandSyntax(
            "demo run",
            [
                CliCommandSyntax.Opt("project", "<fwdata>", required: true, aliases: ["proj"]),
                CliCommandSyntax.Flag("dry-run"),
            ]);
        var descriptor = new CommandDescriptor(
            "demo run", typeof(ShowConfigRequest), typeof(ProjectConfigurationProjection),
            CommandSurface.Released, AgentClass.Read)
        {
            // Deliberately contains a decoy flag that must NOT be picked up by regex.
            Cli = new CliCommandMetadata("Commands", "demo", ["demo run --decoy-from-usage [--other]"]) { Syntax = syntax },
        };

        var flags = CliFlagCheck.FlagsIn(descriptor).ToArray();

        Assert.Contains("project", flags);
        Assert.Contains("proj", flags);
        Assert.Contains("dry-run", flags);
        Assert.Contains("json", flags);
        Assert.DoesNotContain("decoy-from-usage", flags);
        Assert.DoesNotContain("other", flags);
    }

    [Fact]
    public void CliPositionalArityReadsSyntaxWithoutTokenizingUsageLines()
    {
        var fixedSyntax = new CliCommandSyntax(
            "demo copy",
            [
                CliCommandSyntax.Pos("<src>", required: true),
                CliCommandSyntax.Pos("<dst>", required: false),
                CliCommandSyntax.Opt("project", "<fwdata>", required: true),
            ]);
        var fixedDescriptor = new CommandDescriptor(
            "demo copy", typeof(ShowConfigRequest), typeof(ProjectConfigurationProjection),
            CommandSurface.Released, AgentClass.Read)
        {
            Cli = new CliCommandMetadata("Commands", "demo", ["demo copy <a1> <a2> <a3> <a4>"]) { Syntax = fixedSyntax },
        };

        var variadicSyntax = new CliCommandSyntax(
            "demo list",
            [CliCommandSyntax.Pos("<item>...", required: true, variadic: true)]);
        var variadicDescriptor = fixedDescriptor with
        {
            Cli = new CliCommandMetadata("Commands", "demo", ["demo list"]) { Syntax = variadicSyntax },
        };

        var twoWordVerbSyntax = new CliCommandSyntax(
            "evidence show",
            [
                CliCommandSyntax.Pos("<subject>", required: true),
                CliCommandSyntax.Opt("project", "<fwdata>", required: true),
            ]);
        var twoWordVerbDescriptor = fixedDescriptor with
        {
            Cli = new CliCommandMetadata("Commands", "evidence show", [twoWordVerbSyntax.RenderUsage()]) { Syntax = twoWordVerbSyntax },
        };
        var twoWordLegacyDescriptor = fixedDescriptor with
        {
            Cli = new CliCommandMetadata("Commands", "evidence show", [twoWordVerbSyntax.RenderUsage()]),
        };

        Assert.Equal(3, CliPositionalArity.MaxForDescriptor(fixedDescriptor));
        Assert.Equal(CliPositionalArity.Unbounded, CliPositionalArity.MaxForDescriptor(variadicDescriptor));
        Assert.Equal(2, CliPositionalArity.MaxForDescriptor(twoWordVerbDescriptor));
        Assert.Equal(CliPositionalArity.MaxForDescriptor(twoWordLegacyDescriptor), CliPositionalArity.MaxForDescriptor(twoWordVerbDescriptor));
        Assert.Equal(1, CliPositionalArity.MaxFor("config show"));
        Assert.Equal(1, CliPositionalArity.MaxFor("store backup"));
        Assert.Equal(2, CliPositionalArity.MaxFor("store restore"));
        Assert.Equal(1, CliPositionalArity.MaxFor("store restore-point"));
        Assert.Equal(1, CliPositionalArity.MaxFor("store relocate"));
        Assert.Equal(1, CliPositionalArity.MaxFor("store prune"));
    }

    [Fact]
    public void ParserHandlesFlagsExplicitBoolValuesAliasesRepeatableAndStopToken()
    {
        var syntax = new CliCommandSyntax(
            "demo run",
            [
                CliCommandSyntax.Opt("project", "<fwdata>", required: true, aliases: ["proj"]),
                CliCommandSyntax.Flag("force", acceptsExplicitBool: true),
                CliCommandSyntax.Flag("verbose"),
                CliCommandSyntax.Repeatable("tag", "<name>"),
                CliCommandSyntax.Pos("<target>", required: true),
            ]);

        var parsed = CliOptionParser.Parse(syntax,
            ["run", "item1", "--proj", "a.fwdata", "--force", "false", "--verbose", "--tag", "x", "--tag", "y", "--", "--raw", "arg"],
            commandWordCount: 1);

        Assert.True(parsed.Ok, parsed.Error);
        Assert.Equal("a.fwdata", parsed.GetValue("project"));
        Assert.True(parsed.HasOption("force"));
        Assert.False(parsed.GetFlag("force"));
        Assert.True(parsed.GetFlag("verbose"));
        Assert.Equal(["x", "y"], parsed.GetValues("tag"));
        Assert.Equal(["item1"], parsed.Positionals);
        Assert.Equal(["--raw", "arg"], parsed.Forwarded);
    }

    [Fact]
    public void ParserHandlesOptionalValuesBareAndValued()
    {
        var syntax = CommandCatalog.Find("store prune")!.Cli!.Syntax!;

        var bare = CliOptionParser.Parse(syntax, ["prune", "--project", "p.fwdata", "--forget-missing"], commandWordCount: 1);
        Assert.True(bare.Ok, bare.Error);
        Assert.Equal("true", bare.GetValue("forget-missing"));

        var valued = CliOptionParser.Parse(syntax, ["prune", "--project", "p.fwdata", "--forget-missing", "old.fwdata"], commandWordCount: 1);
        Assert.True(valued.Ok, valued.Error);
        Assert.Equal("old.fwdata", valued.GetValue("forget-missing"));

        var beforeFlag = CliOptionParser.Parse(syntax, ["prune", "--project", "p.fwdata", "--forget-missing", "--json"], commandWordCount: 1);
        Assert.True(beforeFlag.Ok, beforeFlag.Error);
        Assert.Equal("true", beforeFlag.GetValue("forget-missing"));
        Assert.True(beforeFlag.GetFlag("json"));
    }

    [Fact]
    public void ParserRejectsUnknownEqualsDuplicateMissingAndPartialGroups()
    {
        var pruneSyntax = CommandCatalog.Find("store prune")!.Cli!.Syntax!;
        var restoreSyntax = CommandCatalog.Find("store restore")!.Cli!.Syntax!;

        var unknown = CliOptionParser.Parse(pruneSyntax, ["prune", "--project", "p.fwdata", "--nope"], commandWordCount: 1);
        Assert.False(unknown.Ok);
        Assert.Contains("no flag --nope", unknown.Error, StringComparison.Ordinal);

        var equals = CliOptionParser.Parse(pruneSyntax, ["prune", "--project=p.fwdata"], commandWordCount: 1);
        Assert.False(equals.Ok);
        Assert.Contains("Write --project p.fwdata, not --project=p.fwdata.", equals.Error, StringComparison.Ordinal);

        var duplicate = CliOptionParser.Parse(pruneSyntax, ["prune", "--project", "a.fwdata", "--project", "b.fwdata"], commandWordCount: 1);
        Assert.False(duplicate.Ok);
        Assert.Contains("more than once", duplicate.Error, StringComparison.Ordinal);

        var missingValue = CliOptionParser.Parse(pruneSyntax, ["prune", "--project"], commandWordCount: 1);
        Assert.False(missingValue.Ok);
        Assert.Contains("requires a value", missingValue.Error, StringComparison.Ordinal);

        var missingValueBeforeFlag = CliOptionParser.Parse(pruneSyntax, ["prune", "--project", "--json"], commandWordCount: 1);
        Assert.False(missingValueBeforeFlag.Ok);
        Assert.Contains("requires a value", missingValueBeforeFlag.Error, StringComparison.Ordinal);

        var partialGroup = CliOptionParser.Parse(pruneSyntax, ["prune", "--project", "p.fwdata", "--apply"], commandWordCount: 1);
        Assert.False(partialGroup.Ok);
        Assert.Contains("--plan", partialGroup.Error, StringComparison.Ordinal);

        var missingRequired = CliOptionParser.Parse(pruneSyntax, ["prune"], commandWordCount: 1);
        Assert.False(missingRequired.Ok);
        Assert.Contains("--project", missingRequired.Error, StringComparison.Ordinal);

        var missingPositional = CliOptionParser.Parse(restoreSyntax, ["restore", "--project", "p.fwdata"], commandWordCount: 1);
        Assert.False(missingPositional.Ok);
        Assert.Contains("<backup-dir>", missingPositional.Error, StringComparison.Ordinal);

        var extraPositional = CliOptionParser.Parse(restoreSyntax, ["restore", "b1", "b2", "--project", "p.fwdata"], commandWordCount: 1);
        Assert.False(extraPositional.Ok);
        Assert.Contains("b2", extraPositional.Error, StringComparison.Ordinal);

        var relaxed = CliOptionParser.Parse(CommandCatalog.Find("store relocate")!.Cli!.Syntax!,
            ["relocate", "--project", "p.fwdata"], commandWordCount: 1, enforceRequired: false);
        Assert.True(relaxed.Ok, relaxed.Error);
        Assert.Equal("p.fwdata", relaxed.GetValue("project"));
        Assert.Null(relaxed.GetValue("confirm"));
    }

    [Fact]
    public void MigratedCliCommandsPreserveUsageAndUnknownFlagRefusals()
    {
        var configMissing = CliInProcess.Run(_root, null, true, "config", "show");
        Assert.Equal(1, configMissing.ExitCode);
        Assert.Contains("Usage: motif config show --project <fwdata> [--json]", configMissing.Error, StringComparison.Ordinal);

        var configUnknown = CliInProcess.Run(_root, null, true, "config", "show", "--project", "p.fwdata", "--bogus", "--json");
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, configUnknown.Error, StringComparison.Ordinal);

        var prunePartial = CliInProcess.Run(_root, null, true, "store", "prune", "--project", "p.fwdata", "--apply");
        Assert.Equal(1, prunePartial.ExitCode);
        Assert.Contains("store prune --project <fwdata> [--forget-missing [<fwdata>]] [--apply --plan <planId>] [--json]",
            prunePartial.Error, StringComparison.Ordinal);

        var prunePlanOnly = CliInProcess.Run(_root, null, true, "store", "prune", "--project", "p.fwdata", "--plan", "plan-1");
        Assert.Equal(1, prunePlanOnly.ExitCode);
        Assert.Contains("store prune --project <fwdata>", prunePlanOnly.Error, StringComparison.Ordinal);

        var pruneApplyWithArg = CliInProcess.Run(_root, null, true, "store", "prune", "--project", "p.fwdata", "--apply", "false", "--plan", "plan-1");
        Assert.Equal(1, pruneApplyWithArg.ExitCode);
        Assert.Contains("'false'", pruneApplyWithArg.Error, StringComparison.Ordinal);

        var restorePointMissing = CliInProcess.Run(_root, null, true, "store", "restore-point");
        Assert.Equal(1, restorePointMissing.ExitCode);
        Assert.Contains("store restore-point --project <fwdata> [--json]", restorePointMissing.Error, StringComparison.Ordinal);

        var storeUnknown = CliInProcess.Run(_root, null, true, "store", "backup", "--project", "p.fwdata", "--bogus", "--json");
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, storeUnknown.Error, StringComparison.Ordinal);
    }
}
