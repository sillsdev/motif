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

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData("config show", "Usage: motif config show --project <fwdata> [--json]")]
    [InlineData("store backup", "store backup --project <fwdata> [--to <dir>] [--json]")]
    [InlineData("store restore", "store restore <backup-dir> --project <fwdata> [--force] [--json]")]
    [InlineData("store restore-point", "store restore-point --project <fwdata> [--json]")]
    [InlineData("store relocate", "store relocate --project <fwdata> --confirm \"Point this Motif store at this project's new path?\" [--match-by-name] [--json]")]
    [InlineData("store prune", "store prune --project <fwdata> [--forget-missing [<fwdata>]] [--apply --plan <planId>] [--json]")]
    [InlineData("record export", "record export --project <fwdata> --out <path> (--record <guid> | --all) [--kind <kind>] [--force] [--json]")]
    [InlineData("evidence show", "evidence show <subject> --project <fwdata> [--limit <n>] [--cursor <c>] [--json]")]
    [InlineData("evidence list", "evidence list --project <fwdata> [--tier <tier>] [--cursor <c>] [--limit <n>] [--json]")]
    [InlineData("evidence export", "evidence export --project <fwdata> [--out <path.json>] [--tier <tier>] [--limit <1-500>] [--json]")]
    [InlineData("project create", "project create --into <folder> --name <ProjectName> --vernacular <bcp47> [--vernacular-name <text>] [--word-forming <characters>] [--analysis <bcp47>] [--json]")]
    [InlineData("project word-forming", "project word-forming --project <fwdata> --add <characters> [--json]")]
    [InlineData("project tag", "project tag --project <fwdata> [--json]")]
    [InlineData("project tag --set", "project tag --set <new-tag> --project <fwdata> [--json]")]
    [InlineData("project copy", "project copy --project <fwdata> --to <new-fwdata> [--with-store] [--json]")]
    [InlineData("project export", "project export --project <fwdata> --out <file.fwbackup|folder> [--comment <text>] [--include-configuration] [--include-linked-files] [--include-supporting-files] [--include-spell-check] [--include-send-receive] [--force] [--json]")]
    [InlineData("project initialize", "project initialize --project <fwdata> --confirm \"Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?\" [--json]")]
    [InlineData("jobs wait", "jobs wait <jobId> --project <fwdata> [--wait-terminal] [--wait-timeout-ms <ms>] [--json]")]
    [InlineData("jobs show", "jobs show <jobId> --project <fwdata> [--invocations [--limit <n>] [--cursor <c>]] [--json]")]
    [InlineData("jobs assessments", "jobs assessments <jobId> --project <fwdata> [--json]")]
    [InlineData("jobs list", "jobs list [--all] [--limit <n>] [--cursor <c>] [--json]")]
    [InlineData("worker stop", "worker stop [--project <fwdata>] [--root <dir>] [--json]")]
    [InlineData("jobs cancel", "jobs cancel <jobId> --project <fwdata> [--json]")]
    [InlineData("jobs requeue", "jobs requeue <jobId> --project <fwdata> [--json]")]
    [InlineData("jobs move", "motif jobs move <jobId> --project <fwdata> (--before <jobId> | --to-top | --to-bottom) [--json]")]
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
        Assert.Equal(1, CliPositionalArity.MaxFor("record export"));
        Assert.Equal(2, CliPositionalArity.MaxFor("evidence show"));
        Assert.Equal(1, CliPositionalArity.MaxFor("evidence list"));
        Assert.Equal(1, CliPositionalArity.MaxFor("evidence export"));
        Assert.Equal(1, CliPositionalArity.MaxFor("project create"));
        Assert.Equal(1, CliPositionalArity.MaxFor("project word-forming"));
        Assert.Equal(1, CliPositionalArity.MaxFor("project tag"));
        Assert.Equal(1, CliPositionalArity.MaxFor("project copy"));
        Assert.Equal(1, CliPositionalArity.MaxFor("project export"));
        Assert.Equal(1, CliPositionalArity.MaxFor("project initialize"));
        Assert.Equal(2, CliPositionalArity.MaxFor("jobs wait"));
        Assert.Equal(2, CliPositionalArity.MaxFor("jobs show"));
        Assert.Equal(2, CliPositionalArity.MaxFor("jobs assessments"));
        Assert.Equal(1, CliPositionalArity.MaxFor("jobs list"));
        Assert.Equal(1, CliPositionalArity.MaxFor("worker stop"));
        Assert.Equal(2, CliPositionalArity.MaxFor("jobs cancel"));
        Assert.Equal(2, CliPositionalArity.MaxFor("jobs requeue"));
        Assert.Equal(2, CliPositionalArity.MaxFor("jobs move"));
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

        var jobsShowLimitWithoutInvocations = CliInProcess.Run(_root, null, true, "jobs", "show", "j1", "--project", "p.fwdata", "--limit", "5");
        Assert.Equal(1, jobsShowLimitWithoutInvocations.ExitCode);
        Assert.Contains("--invocations [--limit <n>] [--cursor <c>]", jobsShowLimitWithoutInvocations.Error, StringComparison.Ordinal);

        var jobsMoveMissingChoice = CliInProcess.Run(_root, null, true, "jobs", "move", "j1", "--project", "p.fwdata");
        Assert.Equal(1, jobsMoveMissingChoice.ExitCode);
        Assert.Contains("(--before <jobId> | --to-top | --to-bottom)", jobsMoveMissingChoice.Error, StringComparison.Ordinal);

        var jobsMoveTwoChoices = CliInProcess.Run(_root, null, true, "jobs", "move", "j1", "--project", "p.fwdata", "--to-top", "--to-bottom");
        Assert.Equal(1, jobsMoveTwoChoices.ExitCode);
        Assert.Contains("(--before <jobId> | --to-top | --to-bottom)", jobsMoveTwoChoices.Error, StringComparison.Ordinal);

        var workerUnknown = CliInProcess.Run(_root, null, true, "worker", "stop", "--bogus", "--json");
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, workerUnknown.Error, StringComparison.Ordinal);

        var recordNeither = CliInProcess.Run(_root, null, true, "record", "export", "--project", "p.fwdata", "--out", "o.md", "--json");
        Assert.Equal(1, recordNeither.ExitCode);
        Assert.Contains(RefusalCodes.RecordExportInvalidRequest, recordNeither.Error, StringComparison.Ordinal);

        var recordBoth = CliInProcess.Run(_root, null, true, "record", "export", "--project", "p.fwdata", "--out", "o.md",
            "--all", "--record", Guid.NewGuid().ToString("D"), "--json");
        Assert.Equal(1, recordBoth.ExitCode);
        Assert.Contains(RefusalCodes.RecordExportInvalidRequest, recordBoth.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ParserHandlesOneOfNestedAndRejectsDuplicateDeclarations()
    {
        var moveSyntax = CommandCatalog.Find("jobs move")!.Cli!.Syntax!;
        var moveMissing = CliOptionParser.Parse(moveSyntax, ["move", "j1", "--project", "p.fwdata"], commandWordCount: 1);
        Assert.False(moveMissing.Ok);
        Assert.Contains("exactly one of", moveMissing.Error, StringComparison.Ordinal);
        Assert.False(CliOptionParser.Parse(moveSyntax, ["move", "j1", "--project", "p.fwdata", "--to-top", "--to-bottom"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(moveSyntax, ["move", "j1", "--project", "p.fwdata", "--before", "j2"], commandWordCount: 1).Ok);

        var optionalOneOfSyntax = new CliCommandSyntax(
            "opt-choice",
            [CliCommandSyntax.OneOf(required: false,
                new CliOptionSpec("a", CliOptionKind.Flag),
                new CliOptionSpec("b", CliOptionKind.Flag))]);
        Assert.True(CliOptionParser.Parse(optionalOneOfSyntax, []).Ok);
        var optionalOneOfBoth = CliOptionParser.Parse(optionalOneOfSyntax, ["--a", "--b"]);
        Assert.False(optionalOneOfBoth.Ok);
        Assert.Contains("at most one of", optionalOneOfBoth.Error, StringComparison.Ordinal);

        var showSyntax = CommandCatalog.Find("jobs show")!.Cli!.Syntax!;
        Assert.True(CliOptionParser.Parse(showSyntax, ["show", "j1", "--project", "p.fwdata"], commandWordCount: 1).Ok);
        Assert.False(CliOptionParser.Parse(showSyntax, ["show", "j1", "--project", "p.fwdata", "--limit", "5"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(showSyntax, ["show", "j1", "--project", "p.fwdata", "--invocations", "--limit", "5"], commandWordCount: 1).Ok);

        var duplicateSyntax = new CliCommandSyntax(
            "dup",
            [CliCommandSyntax.Opt("project", "<fwdata>"), CliCommandSyntax.Flag("proj", aliases: ["project"])]);
        Assert.Throws<InvalidOperationException>(() => CliOptionParser.Parse(duplicateSyntax, []));
    }

    [Fact]
    public void ParserHandlesVariadicPositionalsAndSlice3CommandsPreserveUsage()
    {
        var disposeSyntax = CommandCatalog.Find("wordform dispose")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(disposeSyntax, ["dispose", "--project", "p.fwdata", "--as", "name", "--evidence", "e"], commandWordCount: 1).Ok);
        var disposeMany = CliOptionParser.Parse(disposeSyntax,
            ["dispose", "--replace", "Nairobi", "Mombasa", "--project", "p.fwdata", "--as", "name", "--evidence", "e"], commandWordCount: 1);
        Assert.True(disposeMany.Ok, disposeMany.Error);
        Assert.Equal(["Nairobi", "Mombasa"], disposeMany.Positionals);
        Assert.True(disposeMany.GetFlag("replace"));
        Assert.Equal(CliPositionalArity.Unbounded, CliPositionalArity.MaxFor("wordform dispose"));

        var hypSyntax = CommandCatalog.Find("list hypotheses")!.Cli!.Syntax!;
        Assert.True(CliOptionParser.Parse(hypSyntax, ["hypotheses", "--project", "p.fwdata"], commandWordCount: 1).Ok);
        Assert.False(CliOptionParser.Parse(hypSyntax, ["hypotheses", "--project", "p.fwdata", "--id", "H-1", "--status", "passed"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(hypSyntax, ["hypotheses", "--project", "p.fwdata", "--id", "H-1", "--status", "passed"],
            commandWordCount: 1, enforceGroups: false).Ok);

        var checkSyntax = CommandCatalog.Find("grammar check")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(checkSyntax, ["check", "--project", "p.fwdata", "--force"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(checkSyntax, ["check", "--project", "p.fwdata", "--force"],
            commandWordCount: 1, enforceGroups: false).Ok);
        Assert.True(CliOptionParser.Parse(checkSyntax, ["check", "--project", "p.fwdata", "--out", "g.json", "--force"], commandWordCount: 1).Ok);

        var clearSyntax = CommandCatalog.Find("current set --clear")!.Cli!.Syntax!;
        Assert.True(CliOptionParser.Parse(clearSyntax, ["set", "src-1", "--clear", "--project", "p.fwdata"], commandWordCount: 1).Ok);
        Assert.False(CliOptionParser.Parse(clearSyntax, ["set", "src-1", "ref-1", "--clear", "--project", "p.fwdata"], commandWordCount: 1).Ok);
        Assert.False(CliOptionParser.Parse(clearSyntax, ["set", "src-1", "--project", "p.fwdata"], commandWordCount: 1).Ok);

        Assert.Equal(1, CliPositionalArity.MaxFor("open"));
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "open").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "baseline", "capture").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "setup", "skip").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "texts", "list").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "writing-systems").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "pending-changes").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "overview").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "activity").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "request", "create", "--project", "p.fwdata").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "current", "set", "src-1", "--clear").ExitCode);
        var clearFalse = CliInProcess.Run(_root, null, true, "current", "set", "--clear", "false", "--project", "p.fwdata");
        Assert.Equal(1, clearFalse.ExitCode);
        Assert.Contains("current set --project <fwdata> <id> --clear", clearFalse.Error, StringComparison.Ordinal);
        var clearTrue = CliInProcess.Run(_root, null, true, "current", "set", "--clear", "true", "--project", "p.fwdata");
        Assert.Equal(1, clearTrue.ExitCode);
        Assert.Contains("current set --project <fwdata> <id> --clear", clearTrue.Error, StringComparison.Ordinal);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "grammar", "duplication").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "wordform", "dispose", "--project", "p.fwdata", "--as", "name", "--evidence", "e").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "wordform", "dispose", "--from-file", "d.tsv", "--project", "p.fwdata", "--dry-run", "false").ExitCode);
    }

    [Fact]
    public void ParserHandlesSlice4CommandsAndPreservesUsageAndEdgeCases()
    {
        var migrated = new[]
        {
            "hand-analysis check", "progress", "new", "find-composer", "label", "finalize", "discard-draft",
            "remove-operations", "defer", "undefer", "supersede", "log", "id convert",
            "source list", "source show", "source passage", "source where", "source set-folder", "source clear-folder", "source clear",
            "difference produce", "group", "workset build", "warnings",
            "delete --proposal", "reject --proposal", "reopen --proposal", "withdraw", "coverage",
        };
        foreach (var name in migrated)
            Assert.NotNull(CommandCatalog.Find(name)!.Cli!.Syntax);

        var removeSyntax = CommandCatalog.Find("remove-operations")!.Cli!.Syntax!;
        var removeMany = CliOptionParser.Parse(removeSyntax,
            ["--project", "p.fwdata", "--draft", "d", "op1", "op2", "--force", "false"]);
        Assert.True(removeMany.Ok, removeMany.Error);
        Assert.Equal(["op1", "op2"], removeMany.Positionals);
        Assert.False(removeMany.GetFlag("force"));
        Assert.False(CliOptionParser.Parse(removeSyntax, ["--project", "p.fwdata", "--draft", "d"]).Ok);
        Assert.Equal(CliPositionalArity.Unbounded, CliPositionalArity.MaxFor("remove-operations"));

        var idSyntax = CommandCatalog.Find("id convert")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(idSyntax, ["convert"], commandWordCount: 1).Ok);
        var idParsed = CliOptionParser.Parse(idSyntax, ["convert", "a", "b"], commandWordCount: 1);
        Assert.True(idParsed.Ok, idParsed.Error);
        Assert.Equal(["a", "b"], idParsed.Positionals);
        Assert.Equal(CliPositionalArity.Unbounded, CliPositionalArity.MaxFor("id convert"));

        var findSyntax = CommandCatalog.Find("find-composer")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(findSyntax, []).Ok);
        Assert.False(CliOptionParser.Parse(findSyntax, ["--goal", "g", "--subject", "s"]).Ok);
        Assert.True(CliOptionParser.Parse(findSyntax, ["--goal", "g"]).Ok);

        var progressSyntax = CommandCatalog.Find("progress")!.Cli!.Syntax!;
        Assert.True(CliOptionParser.Parse(progressSyntax, ["--project", "p.fwdata"]).Ok);
        Assert.False(CliOptionParser.Parse(progressSyntax, ["--project", "p.fwdata", "--texts", "t1", "--source", "s1"]).Ok);

        var groupSyntax = CommandCatalog.Find("group")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(groupSyntax, ["suffix", "--project", "p.fwdata"]).Ok);
        Assert.True(CliOptionParser.Parse(groupSyntax, ["suffix", "--project", "p.fwdata"], enforceGroups: false).Ok);

        var diffSyntax = CommandCatalog.Find("difference produce")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(diffSyntax, ["produce", "--project", "p.fwdata", "--proposal", "p1", "--text", "t1", "--word", "w", "--saved"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(diffSyntax, ["produce", "--project", "p.fwdata", "--proposal", "p1", "--text", "t1", "--word", "w", "--saved"], commandWordCount: 1, enforceGroups: false).Ok);

        foreach (var name in new[] { "log", "warnings" })
            Assert.True(CliOptionParser.Parse(CommandCatalog.Find(name)!.Cli!.Syntax!, ["--project", "p.fwdata", "--force"], enforceGroups: false).Ok);
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("coverage")!.Cli!.Syntax!,
            ["--project", "p.fwdata", "--ledger", "l.tsv", "--sidecar", "s.json", "--frequency", "f.tsv", "--force"], enforceGroups: false).Ok);
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("source clear")!.Cli!.Syntax!,
            ["clear", "src", "anc", "--project", "p.fwdata", "--note"], commandWordCount: 1, enforceGroups: false).Ok);

        Assert.Equal(1, CliInProcess.Run(_root, null, true, "new").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "label").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "finalize").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "discard-draft").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "remove-operations").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "defer").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "undefer").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "supersede").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "delete").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "reject", "--proposal", "p1").ExitCode);
        Assert.Equal(2, CliInProcess.Run(_root, null, true, "reopen").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "reopen", "--autonomous").ExitCode);
        Assert.Null(CliOptionParser.Parse(CommandCatalog.Find("reopen --proposal")!.Cli!.Syntax!,
            ["--proposal", "p1", "--project", "p.fwdata"]).GetValue("draft"));
        Assert.Null(CliOptionParser.Parse(CommandCatalog.Find("warnings")!.Cli!.Syntax!,
            ["--project", "p.fwdata"]).GetValue("kind"));
        Assert.Null(CliOptionParser.Parse(CommandCatalog.Find("difference produce")!.Cli!.Syntax!,
            ["produce", "--project", "p.fwdata", "--proposal", "p1", "--text", "t1"], commandWordCount: 1).GetValue("cursor"));

        // Match ParseArgs: word/morpheme/with/expect/filter values are normalized to NFD (ADR 0037).
        var diffWord = CliOptionParser.Parse(diffSyntax,
            ["produce", "--project", "p.fwdata", "--proposal", "p1", "--text", "t1", "--word", "\u00e9"], commandWordCount: 1);
        Assert.True(diffWord.Ok, diffWord.Error);
        Assert.Equal("e\u0301", diffWord.GetValue("word"));
        var nfdSyntax = new CliCommandSyntax("nfd-test",
        [
            CliCommandSyntax.Opt("morpheme", "<m>"),
            CliCommandSyntax.Opt("with", "<w>"),
            CliCommandSyntax.Opt("expect", "<e>"),
            CliCommandSyntax.Opt("filter", "<f>"),
            CliCommandSyntax.Opt("other", "<o>"),
        ]);
        var nfdParsed = CliOptionParser.Parse(nfdSyntax,
            ["--morpheme", "\u00e9", "--with", "\u00e9", "--expect", "\u00e9", "--filter", "\u00e9", "--other", "\u00e9"]);
        Assert.True(nfdParsed.Ok, nfdParsed.Error);
        Assert.Equal("e\u0301", nfdParsed.GetValue("morpheme"));
        Assert.Equal("e\u0301", nfdParsed.GetValue("with"));
        Assert.Equal("e\u0301", nfdParsed.GetValue("expect"));
        Assert.Equal("e\u0301", nfdParsed.GetValue("filter"));
        Assert.Equal("\u00e9", nfdParsed.GetValue("other"));
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "withdraw").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "find-composer").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "log").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "id", "convert").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "hand-analysis", "check").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "progress").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "warnings").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "coverage").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "difference", "produce").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "group").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "workset", "build").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "source", "passage", "--project", "p.fwdata", "--source", "s", "--ref", "1", "--all").ExitCode);
    }

    [Fact]
    public void Slice5CommandsDeclareTypedSyntaxAndParseCleanly()
    {
        string[] migrated =
        [
            "remove-pending-change",
            "proposal review", "proposal rationale",
            "proposal comment add", "proposal comment edit", "proposal comment delete",
            "proposal picture add", "proposal picture remove",
            "proposal looked-at", "proposal label add", "proposal label remove",
            "guide list", "guide edit", "guide add", "guide move", "guide refresh-tables",
            "guide source add", "guide source link", "guide source list",
            "guide pattern add", "guide pattern retire", "guide pattern approve", "guide reaffirm",
        ];
        foreach (var name in migrated)
        {
            var descriptor = CommandCatalog.Find(name);
            Assert.NotNull(descriptor?.Cli?.Syntax);
            Assert.Equal(descriptor!.Cli!.UsageLines[0], descriptor.Cli.Syntax!.RenderUsage());
        }

        // Required/variadic positionals and stdin dash value handling.
        var patternAdd = CommandCatalog.Find("guide pattern add")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(patternAdd, ["pattern", "add", "--project", "p.fwdata", "GDR-1", "a"], commandWordCount: 2).Ok);
        var patternOk = CliOptionParser.Parse(patternAdd, ["pattern", "add", "--project", "p.fwdata", "GDR-1", "a", "b", "c"], commandWordCount: 2);
        Assert.True(patternOk.Ok, patternOk.Error);
        Assert.Equal(["GDR-1", "a", "b", "c"], patternOk.Positionals);
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("guide refresh-tables")!.Cli!.Syntax!,
            ["refresh-tables", "--project", "p.fwdata"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("guide edit")!.Cli!.Syntax!,
            ["edit", "GDR-1", "--project", "p.fwdata", "--from-file", "-"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("guide add")!.Cli!.Syntax!,
            ["add", "--project", "p.fwdata", "--title", "T", "--from-file", "-"], commandWordCount: 1).Ok);

        // Domain-refusal preservation via enforceRequired/enforceGroups: false.
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("guide reaffirm")!.Cli!.Syntax!,
            ["reaffirm", "--project", "p.fwdata"], commandWordCount: 1, enforceRequired: false).Ok);
        Assert.True(CliOptionParser.Parse(CommandCatalog.Find("guide move")!.Cli!.Syntax!,
            ["move", "GDR-1", "--project", "p.fwdata", "--after", "GDR-2", "--before", "GDR-3"], commandWordCount: 1, enforceGroups: false).Ok);

        // Group checks: allOrNone and OneOf.
        var lookedAt = CommandCatalog.Find("proposal looked-at")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(lookedAt,
            ["looked-at", "--project", "p.fwdata", "--proposal", "p1", "--entry", "e", "--content-digest", "abc"], commandWordCount: 1).Ok);
        var rationale = CommandCatalog.Find("proposal rationale")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(rationale,
            ["rationale", "p1", "--project", "p.fwdata", "--text", "hi", "--file", "a.md"], commandWordCount: 1).Ok);
        var removePending = CommandCatalog.Find("remove-pending-change")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(removePending,
            ["--project", "p.fwdata", "--expected-revision", "r1"]).Ok);
        Assert.False(CliOptionParser.Parse(removePending,
            ["--project", "p.fwdata", "--expected-revision", "r1", "--change-id", "c1", "--all-agent-staged"]).Ok);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "remove-pending-change").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "proposal", "review").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "guide", "source", "list").ExitCode);

        var file = Path.Combine(_root, "rationale-check.md");
        File.WriteAllText(file, "Summary:\n- one\n- two");
        var checkOk = CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check", "--file", file, "--json");
        Assert.Equal(0, checkOk.ExitCode);
        using (var doc = System.Text.Json.JsonDocument.Parse(checkOk.Output))
        {
            Assert.True(doc.RootElement.GetProperty("clean").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("normalized").GetBoolean());
        }

        var checkBad = CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check", "--text", "Intro.\n\n3. a\n4. b", "--json");
        Assert.Equal(2, checkBad.ExitCode);
        Assert.Contains("proposal.rationale-findings", checkBad.Error + checkBad.Output, StringComparison.Ordinal);
        Assert.Contains("3:1 motif.list.renumbered", checkBad.Error + checkBad.Output, StringComparison.Ordinal);

        Assert.Equal(1, CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check", "--text", "ok", "--author", "Bot").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check").ExitCode);

        var checkPerson = CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check", "--person", "John", "--text", "ok");
        Assert.Equal(1, checkPerson.ExitCode);
        Assert.Contains("proposal rationale --check ", checkPerson.Error + checkPerson.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("--author <label>", checkPerson.Error + checkPerson.Output, StringComparison.Ordinal);

        var checkBoth = CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check", "--text", "a", "--file", file);
        Assert.Equal(1, checkBoth.ExitCode);
        Assert.Contains("proposal rationale --check ", checkBoth.Error + checkBoth.Output, StringComparison.Ordinal);

        var checkPositional = CliInProcess.Run(_root, null, true, "proposal", "rationale", "--check", "p1", "--text", "ok");
        Assert.Equal(1, checkPositional.ExitCode);
        Assert.Contains("proposal rationale --check ", checkPositional.Error + checkPositional.Output, StringComparison.Ordinal);

        Assert.DoesNotContain("--check", CommandCatalog.Find("proposal rationale")!.Cli!.UsageLines[0], StringComparison.Ordinal);

        var checkWorker = Path.Combine(_root, "check-readonly-worker");
        var checkProjectDir = Path.Combine(_root, "check-readonly-project");
        Directory.CreateDirectory(checkWorker);
        Directory.CreateDirectory(checkProjectDir);
        var checkFwData = Path.Combine(checkProjectDir, "Sample.fwdata");
        File.WriteAllText(checkFwData, string.Empty);
        var beforeProjectEntries = Directory.GetFileSystemEntries(checkProjectDir).Order(StringComparer.Ordinal).ToArray();
        var checkWithProject = CliInProcess.Run(checkWorker, null, true, "proposal", "rationale", "--check", "--project", checkFwData, "--file", file, "--json");
        Assert.Equal(0, checkWithProject.ExitCode);
        Assert.False(File.Exists(Path.Combine(checkWorker, "motif.db")));
        Assert.Equal(beforeProjectEntries, Directory.GetFileSystemEntries(checkProjectDir).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Slice6CommandsDeclareTypedSyntaxAndParseCleanly()
    {
        string[] migrated =
        [
            "parsimony status", "parsimony retirement-review", "parsimony measures",
            "parsimony expectations", "parsimony record-types", "parsimony dispose",
            "selection show", "selection set-default", "selection set-limits",
            "phonology-examples save", "phonology-examples show", "phonology-examples check",
            "hypothesis add", "hypothesis decide", "hypothesis grade",
            "hypothesis answer", "hypothesis neighbours", "hypothesis report",
            "backlog add", "backlog list", "backlog show", "backlog edit",
            "backlog label add", "backlog label remove", "backlog label define", "backlog label list",
            "backlog export", "backlog import",
        ];
        foreach (var name in migrated)
        {
            var descriptor = CommandCatalog.Find(name);
            Assert.NotNull(descriptor?.Cli?.Syntax);
            Assert.Equal(descriptor!.Cli!.UsageLines[0], descriptor.Cli.Syntax!.RenderUsage());
        }

        // Two-word subverbs skip both leading command words.
        var labelAdd = CommandCatalog.Find("backlog label add")!.Cli!.Syntax!;
        var labelOk = CliOptionParser.Parse(labelAdd, ["label", "add", "BI-1", "a,b", "--project", "p.fwdata"], commandWordCount: 2);
        Assert.True(labelOk.Ok, labelOk.Error);
        Assert.Equal(["BI-1", "a,b"], labelOk.Positionals);
        Assert.False(CliOptionParser.Parse(labelAdd, ["label", "add", "BI-1", "--project", "p.fwdata"], commandWordCount: 2).Ok);

        // Optional-value option handling and group checks.
        var backlogList = CommandCatalog.Find("backlog list")!.Cli!.Syntax!;
        var bareDecision = CliOptionParser.Parse(backlogList,
            ["list", "--project", "p.fwdata", "--needs-decision"], commandWordCount: 1);
        Assert.True(bareDecision.Ok, bareDecision.Error);
        Assert.Equal("true", bareDecision.GetValue("needs-decision"));
        Assert.False(CliOptionParser.Parse(backlogList,
            ["list", "--project", "p.fwdata", "--open", "--closed"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(backlogList,
            ["list", "--project", "p.fwdata", "--open", "--closed"], commandWordCount: 1, enforceGroups: false).Ok);

        var backlogAdd = CommandCatalog.Find("backlog add")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(backlogAdd,
            ["add", "--project", "p.fwdata", "--title", "T", "--at", "1"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(backlogAdd,
            ["add", "--project", "p.fwdata", "--title", "T", "--at", "1"], commandWordCount: 1, enforceGroups: false).Ok);

        var selDefault = CommandCatalog.Find("selection set-default")!.Cli!.Syntax!;
        Assert.False(CliOptionParser.Parse(selDefault,
            ["set-default", "--project", "p.fwdata", "--name", "n", "--add-words", "a", "--words-file", "w.txt"], commandWordCount: 1).Ok);
        Assert.True(CliOptionParser.Parse(selDefault,
            ["set-default", "--project", "p.fwdata", "--name", "n", "--add-words", "a", "--words-file", "w.txt"], commandWordCount: 1, enforceGroups: false).Ok);

        // Explicit boolean on --force matches legacy Switch("force") behavior.
        var backlogExport = CommandCatalog.Find("backlog export")!.Cli!.Syntax!;
        var exportForceFalse = CliOptionParser.Parse(backlogExport,
            ["export", "--project", "p.fwdata", "--out", "items.jsonl", "--force", "false"], commandWordCount: 1);
        Assert.True(exportForceFalse.Ok, exportForceFalse.Error);
        Assert.False(exportForceFalse.GetFlag("force"));
        var exportForceBare = CliOptionParser.Parse(backlogExport,
            ["export", "--project", "p.fwdata", "--out", "items.jsonl", "--force"], commandWordCount: 1);
        Assert.True(exportForceBare.Ok, exportForceBare.Error);
        Assert.True(exportForceBare.GetFlag("force"));

        // Preserved domain refusal on conflicting options.
        var openAndClosed = CliInProcess.Run(_root, null, true,
            "backlog", "list", "--project", "p.fwdata", "--open", "--closed", "--json");
        Assert.NotEqual(0, openAndClosed.ExitCode);
        Assert.Contains("Give open or closed, not both.", openAndClosed.Error, StringComparison.Ordinal);

        Assert.Equal(1, CliInProcess.Run(_root, null, true, "parsimony", "status").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "selection", "show").ExitCode);
        Assert.Equal(1, CliInProcess.Run(_root, null, true, "backlog", "label", "list").ExitCode);
    }

    [Fact]
    public void Slice7CommandsDeclareTypedSyntaxAndPreserveBehavior()
    {
        string[] all =
        [
            "remove-analysis", "apply --all-pending", "apply --proposal",
            "add-set-gloss", "add-delete-lexeme-form", "compose-batch", "compose", "promote-gloss",
            "report", "report --list-kinds",
            "parsimony revise", "parsimony retract", "parsimony negative confirm", "parsimony negative retract",
            "selection set-parsimony", "word read-state",
            "dry-run", "dry-run --wait", "trial", "trial --wait",
            "proposals", "proposal picture show", "proposal link", "proposal unlink", "proposal black",
            "hypothesis test", "hypothesis link",
            "backlog close", "backlog link", "backlog unlink",
        ];
        string[] exactRendered =
        [
            "apply --all-pending", "apply --proposal",
            "parsimony revise", "parsimony retract", "parsimony negative confirm", "parsimony negative retract",
            "dry-run", "dry-run --wait", "trial", "trial --wait",
        ];
        foreach (var name in all)
            Assert.NotNull(CommandCatalog.Find(name)?.Cli?.Syntax);
        foreach (var name in exactRendered)
        {
            var cli = CommandCatalog.Find(name)!.Cli!;
            Assert.Equal(cli.UsageLines[0], cli.Syntax!.RenderUsage());
        }

        // AddCitationOptions mirrors --guide and --cite-source/--cite-locator into typed syntax.
        foreach (var name in new[] { "add-set-gloss", "add-delete-lexeme-form", "compose-batch", "compose", "promote-gloss" })
            Assert.Contains("guide", CommandCatalog.Find(name)!.Cli!.Syntax!.FlagNames);
        foreach (var name in new[] { "add-set-gloss", "add-delete-lexeme-form", "promote-gloss" })
        {
            var flags = CommandCatalog.Find(name)!.Cli!.Syntax!.FlagNames.ToArray();
            Assert.Contains("cite-source", flags);
            Assert.Contains("cite-locator", flags);
        }

        // Repeatable --tried on proposal black and optional-value --needs-decision on unlink.
        var blackParsed = CliOptionParser.Parse(CommandCatalog.Find("proposal black")!.Cli!.Syntax!,
            ["black", "P1", "--project", "p.fwdata", "--rung", "2", "--section", "S", "--tried", "1:a", "--tried", "2:b"],
            commandWordCount: 1, enforceGroups: false);
        Assert.True(blackParsed.Ok, blackParsed.Error);
        Assert.Equal(["1:a", "2:b"], blackParsed.GetValues("tried"));

        var unlinkParsed = CliOptionParser.Parse(CommandCatalog.Find("backlog unlink")!.Cli!.Syntax!,
            ["unlink", "BI-1", "--project", "p.fwdata", "--needs-decision"], commandWordCount: 1, enforceGroups: false);
        Assert.True(unlinkParsed.Ok, unlinkParsed.Error);
        Assert.Equal("true", unlinkParsed.GetValue("needs-decision"));

        // Explicit booleans on backlog close (--done / --cascade), report (--force), and apply --proposal (--force).
        var applyForceFalse = CliOptionParser.Parse(CommandCatalog.Find("apply --proposal")!.Cli!.Syntax!,
            ["--proposal", "p", "--project", "p.fwdata", "--force", "false"], enforceGroups: false);
        Assert.True(applyForceFalse.Ok, applyForceFalse.Error);
        Assert.False(applyForceFalse.GetFlag("force"));
        var closeParsed = CliOptionParser.Parse(CommandCatalog.Find("backlog close")!.Cli!.Syntax!,
            ["close", "BI-1", "--project", "p.fwdata", "--done", "false", "--cascade", "false"],
            commandWordCount: 1, enforceGroups: false);
        Assert.True(closeParsed.Ok, closeParsed.Error);
        Assert.False(closeParsed.GetFlag("done"));
        Assert.False(closeParsed.GetFlag("cascade"));

        var reportParsed = CliOptionParser.Parse(CommandCatalog.Find("report")!.Cli!.Syntax!,
            ["--project", "p.fwdata", "--assessment", "a", "--kind", "k", "--word", "cafe\u0301", "--out", "o.txt", "--force", "false"],
            enforceGroups: false);
        Assert.True(reportParsed.Ok, reportParsed.Error);
        Assert.False(reportParsed.GetFlag("force"));
        Assert.Equal("cafe\u0301", reportParsed.GetValue("word"));
        var composedWord = CliOptionParser.Parse(CommandCatalog.Find("remove-analysis")!.Cli!.Syntax!,
            ["--project", "p.fwdata", "--expected-revision", "r", "--analysis-id", "a", "--change-id", "c", "--wordform-id", "w", "--word", "caf\u00e9"],
            enforceGroups: false);
        Assert.Equal("cafe\u0301", composedWord.GetValue("word"));

        // Preserved end-to-end refusal and usage messages.
        var noTrialAndForce = CliInProcess.Run(_root, null, true,
            "apply", "--proposal", "p", "--project", "p.fwdata", "--no-trial", "--force", "--json");
        Assert.NotEqual(0, noTrialAndForce.ExitCode);
        Assert.Contains("--no-trial applies the bound Dry Run with Readiness checked", noTrialAndForce.Error, StringComparison.Ordinal);

        var receiptOnAll = CliInProcess.Run(_root, null, true,
            "apply", "--all-pending", "--project", "p.fwdata", "--receipt", "r.json", "--message", "m", "--json");
        Assert.NotEqual(0, receiptOnAll.ExitCode);
        using var receiptJson = System.Text.Json.JsonDocument.Parse(receiptOnAll.Error);
        Assert.Contains("applies to 'apply --proposal' only.", receiptJson.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);

        var dryRunNoBg = CliInProcess.Run(_root, null, true,
            "dry-run", "p", "--project", "p.fwdata", "--no-background", "--json");
        Assert.NotEqual(0, dryRunNoBg.ExitCode);
        Assert.Contains("--no-background needs --wait", dryRunNoBg.Error, StringComparison.Ordinal);

        var trialExpectNoWait = CliInProcess.Run(_root, null, true,
            "trial", "p", "--project", "p.fwdata", "--expect-loss", "loss.txt", "--json");
        Assert.NotEqual(0, trialExpectNoWait.ExitCode);
        Assert.Contains("--expect-loss needs --wait", trialExpectNoWait.Error, StringComparison.Ordinal);

        var badRung = CliInProcess.Run(_root, null, true,
            "proposal", "black", "P1", "--project", "p.fwdata", "--rung", "abc", "--json");
        Assert.NotEqual(0, badRung.ExitCode);
        Assert.Contains("The rung is a number from 1 to 6.", badRung.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryGetValueReturnsNullWhenOptionIsAbsentAndProposalsLeavesStatusUnset()
    {
        var parsed = CliOptionParser.Parse(CommandCatalog.Find("proposals")!.Cli!.Syntax!,
            ["--project", "p.fwdata"], enforceGroups: false);
        Assert.True(parsed.Ok, parsed.Error);
        Assert.False(parsed.TryGetValue("status", out var status));
        Assert.Null(status);

        var run = CliInProcess.Run(_root, null, true, "proposals", "--project", "p.fwdata", "--json");
        Assert.DoesNotContain("proposal.unknown-status", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryStaticCatalogCliCommandDeclaresTypedSyntax()
    {
        var composerVerbs = ComposerCatalog.Descriptors
            .Select(descriptor => descriptor.Verb)
            .ToHashSet(StringComparer.Ordinal);
        var staticCommands = CommandCatalog.CliCommands
            .Where(command => !composerVerbs.Contains(command.Name))
            .ToArray();
        Assert.NotEmpty(staticCommands);
        var missing = staticCommands
            .Where(command => command.Cli?.Syntax is null)
            .Select(command => command.Name)
            .ToArray();
        Assert.Empty(missing);
    }

    [Fact]
    public void MigratedCommandsPreserveRepeatableOptionsExplicitBoolsAndUsageMessages()
    {
        var queryForms = CliOptionParser.Parse(CommandCatalog.Find("query forms")!.Cli!.Syntax!,
            ["forms", "--project", "p.fwdata", "--where", "kind=alternate", "--where", "change=d>r", "--force", "false"],
            commandWordCount: 1, enforceRequired: false, enforceGroups: false);
        Assert.True(queryForms.Ok, queryForms.Error);
        Assert.Equal(["kind=alternate", "change=d>r"], queryForms.GetValues("where"));
        Assert.False(queryForms.GetFlag("force"));

        var querySubject = CliOptionParser.Parse(CommandCatalog.Find("query subject")!.Cli!.Syntax!,
            ["words", "--twin", "a", "--twin", "b", "--force", "false"],
            enforceRequired: false, enforceGroups: false);
        Assert.True(querySubject.Ok, querySubject.Error);
        Assert.Equal(["a", "b"], querySubject.GetValues("twin"));
        Assert.False(querySubject.GetFlag("force"));
        Assert.False(querySubject.TryGetValue("where", out var unsetWhere));
        Assert.Null(unsetWhere);

        var explainParsed = CliOptionParser.Parse(CommandCatalog.Find("explain")!.Cli!.Syntax!,
            ["--word", "cafe\u0301", "--expect", "caf\u00e9", "--expect", "c", "--with", "a", "--with", "b", "--force", "false"],
            enforceGroups: false);
        Assert.True(explainParsed.Ok, explainParsed.Error);
        Assert.Equal(["cafe\u0301", "c"], explainParsed.GetValues("expect"));
        Assert.Equal(["a", "b"], explainParsed.GetValues("with"));
        Assert.Equal("cafe\u0301", explainParsed.GetValue("word"));
        Assert.False(explainParsed.GetFlag("force"));

        var parsimonyParsed = CliOptionParser.Parse(CommandCatalog.Find("parsimony --wait")!.Cli!.Syntax!,
            ["--project", "p.fwdata", "--wait", "--assessment", "c1", "--assessment", "c2", "--out", "o.json", "--force", "false"],
            enforceGroups: false);
        Assert.True(parsimonyParsed.Ok, parsimonyParsed.Error);
        Assert.Equal(["c1", "c2"], parsimonyParsed.GetValues("assessment"));
        Assert.False(parsimonyParsed.GetFlag("force"));

        var showParsed = CliOptionParser.Parse(CommandCatalog.Find("show")!.Cli!.Syntax!,
            ["--project", "p.fwdata", "P1", "--out", "o.json", "--force", "false"],
            enforceGroups: false);
        Assert.True(showParsed.Ok, showParsed.Error);
        Assert.False(showParsed.GetFlag("force"));

        var transduceExample = CliOptionParser.Parse(CommandCatalog.Find("forms transduce")!.Cli!.Syntax!,
            ["transduce", "--print-example", "tamil-words"],
            commandWordCount: 1, enforceGroups: false);
        Assert.True(transduceExample.Ok, transduceExample.Error);
        Assert.Equal("tamil-words", transduceExample.GetValue("print-example"));

        var trialForceFalse = TrialCli.Request("p.fwdata", "P1",
            new Dictionary<string, string> { ["project"] = "p.fwdata", ["force"] = "false" }, out var trialProblem);
        Assert.NotNull(trialForceFalse);
        Assert.Equal(string.Empty, trialProblem);
        Assert.False(trialForceFalse!.Force);

        var parsimonyOutMissing = CliInProcess.Run(_root, null, true,
            "parsimony", "--project", "p.fwdata", "--wait", "--out", "--json");
        Assert.NotEqual(0, parsimonyOutMissing.ExitCode);
        Assert.Contains("--out needs a file path.", parsimonyOutMissing.Error, StringComparison.Ordinal);

        var parsimonyOutNoWait = CliInProcess.Run(_root, null, true,
            "parsimony", "--project", "p.fwdata", "--out", "out.json", "--json");
        Assert.NotEqual(0, parsimonyOutNoWait.ExitCode);
        Assert.Contains("--out writes a finished Report", parsimonyOutNoWait.Error, StringComparison.Ordinal);

        var parsimonyGroupScope = CliInProcess.Run(_root, null, true,
            "parsimony", "--project", "p.fwdata", "--group", "all", "--evidence-scope", "default-selection", "--json");
        Assert.NotEqual(0, parsimonyGroupScope.ExitCode);
        Assert.Contains("--evidence-scope is not used with --group", parsimonyGroupScope.Error, StringComparison.Ordinal);

        var showOutMissing = CliInProcess.Run(_root, null, true,
            "show", "--project", "p.fwdata", "P1", "--out", "--json");
        Assert.NotEqual(0, showOutMissing.ExitCode);
        Assert.Contains("--out needs a file path.", showOutMissing.Error, StringComparison.Ordinal);

        var guideCheckFormat = CliInProcess.Run(_root, null, true,
            "guide", "check", "--project", "p.fwdata", "--format", "fw-md");
        Assert.NotEqual(0, guideCheckFormat.ExitCode);
        Assert.Contains("Use --format fw-md with guide show", guideCheckFormat.Error, StringComparison.Ordinal);

        var querySchemaWhole = CliInProcess.Run(_root, null, true, "query", "--schema", "--json");
        Assert.Equal(0, querySchemaWhole.ExitCode);
        using var querySchemaDoc = System.Text.Json.JsonDocument.Parse(querySchemaWhole.Output);
        var querySchemaFirst = querySchemaDoc.RootElement.EnumerateObject().First().Name;
        var querySchemaPick = CliInProcess.Run(_root, null, true,
            "query", "--schema", "--json", "--pick", querySchemaFirst);
        Assert.Equal(0, querySchemaPick.ExitCode);

        var guideWordingPick = CliInProcess.Run(_root, null, true,
            "guide", "check", "--project", "p.fwdata", "--wording", "--json", "--pick", "code");
        Assert.DoesNotContain("Usage:", guideWordingPick.Error, StringComparison.Ordinal);

        var transducePick = CliInProcess.Run(_root, null, true,
            "forms", "transduce", "--print-example", "tamil-words", "--pick", "x");
        Assert.DoesNotContain("Usage:", transducePick.Error, StringComparison.Ordinal);

        var explainPickOnly = CliInProcess.Run(_root, null, true,
            "explain", "--pick", "x", "--json");
        Assert.NotEqual(0, explainPickOnly.ExitCode);
        Assert.Contains("Usage: motif explain", explainPickOnly.Error, StringComparison.Ordinal);

        var lexiconGuideUnknown = CliInProcess.Run(_root, null, true,
            "import", "lexicon-document", "--project", "p.fwdata", "--file", "f.xml", "--guide", "GDR-1", "--json");
        Assert.NotEqual(0, lexiconGuideUnknown.ExitCode);
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, lexiconGuideUnknown.Error, StringComparison.Ordinal);
    }
}
