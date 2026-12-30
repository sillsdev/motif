using System.Diagnostics;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Platform;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's <c>--out</c> writes stay inside the folders Motif allows, and <c>--force</c> replaces only a file Motif wrote.</summary>
public sealed class OutFileGuardTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-out", "motif-out-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "motif-out-guard-" + Guid.NewGuid().ToString("N"));

    public OutFileGuardTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (Directory.Exists(_outside)) Directory.Delete(_outside, true);
    }

    public static TheoryData<string> Agents => new() { "mcp", "cli-autonomous" };

    private static Actor AgentActor(string kind) => kind == "mcp" ? TestActors.Mcp : TestActors.Agent;

    private static CommandOutcome<SIL.Motif.Contract.Parsimony.ParsimonyMeasureCatalogResponse> Measures(string path, Actor actor, bool force = false) =>
        ParsimonyMeasuresCommand.Measures(new ListParsimonyMeasuresRequest("project.fwdata", "1.0.0", Out: path, Force: force), actor);

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAbsolutePathOutsideTheAllowedRootsIsRefusedAndNothingIsWritten(string kind)
    {
        var file = Path.Combine(_outside, "stolen.json");
        var refused = Measures(file, AgentActor(kind));
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, refused.Refusal!.Code);
        Assert.Contains(Path.GetFullPath(MachineScope.TempRoot).TrimEnd(Path.DirectorySeparatorChar), refused.Refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_outside));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ADotDotEscapeFromAnAllowedRootIsRefused(string kind)
    {
        var file = Path.Combine(_root, "..", "..", "..", "motif-escape-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, Measures(file, AgentActor(kind)).Refusal!.Code);
        Assert.False(File.Exists(Path.GetFullPath(file)));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ASymlinkInsideAnAllowedRootThatLeadsOutIsRefused(string kind)
    {
        Directory.CreateDirectory(_outside);
        var link = Path.Combine(_root, "link");
        try { Directory.CreateSymbolicLink(link, _outside); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, Measures(Path.Combine(link, "x.json"), AgentActor(kind)).Refusal!.Code);
        Assert.Empty(Directory.GetFiles(_outside));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ForceDoesNotReplaceAFileMotifDidNotWrite(string kind)
    {
        var foreign = Path.Combine(_root, "notes.txt");
        File.WriteAllText(foreign, "mine");
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, Measures(foreign, AgentActor(kind), force: true).Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(foreign));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AFileInTheTempFolderIsWrittenAndMayBeReplacedWithForceWhileUnchanged(string kind)
    {
        var file = Path.Combine(_root, "deep", "measures.json");
        var actor = AgentActor(kind);
        Assert.True(Measures(file, actor).Succeeded);
        Assert.True(File.Exists(file));
        Assert.False(Measures(file, actor).Succeeded);
        Assert.True(Measures(file, actor, force: true).Succeeded);
        File.AppendAllText(file, "edited");
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, Measures(file, actor, force: true).Refusal!.Code);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAgentCannotReplaceTheReceiptLedger(string kind)
    {
        var actor = AgentActor(kind);
        Assert.True(Measures(Path.Combine(_root, "a.json"), actor).Succeeded);
        Assert.Equal(RefusalCodes.ReadOutReservedName, Measures(Path.Combine(_root, ".motif-out-receipts.json"), actor, force: true).Refusal!.Code);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ATempFileOutsideTheMotifOutFolderIsRefused(string kind)
    {
        var refused = Measures(MachineScope.UniqueScratch("motif-not-in-subfolder-", ".json"), AgentActor(kind));
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, refused.Refusal!.Code);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AChainOfLinksThatLeadsOutIsRefused(string kind)
    {
        Directory.CreateDirectory(_outside);
        var inner = Path.Combine(_root, "inner");
        var outer = Path.Combine(_root, "outer");
        try
        {
            Directory.CreateSymbolicLink(inner, _outside);
            Directory.CreateSymbolicLink(outer, inner);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, Measures(Path.Combine(outer, "x.json"), AgentActor(kind)).Refusal!.Code);
        Assert.Empty(Directory.GetFiles(_outside));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ATrialRowsFileOutsideTheRootsOrOverAForeignFileIsRefused(string kind)
    {
        var foreign = Path.Combine(_root, "rows.jsonl");
        File.WriteAllText(foreign, "mine");
        var actor = AgentActor(kind);
        ProposalTrialRequest Ask(string rows) => new("project.fwdata", "pid", Out: rows, Force: true);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots,
            SIL.Motif.Commands.Review.ProposalTrialReads.Run(Ask(Path.Combine(_outside, "r.jsonl")), actor).Refusal!.Code);
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, SIL.Motif.Commands.Review.ProposalTrialReads.Run(Ask(foreign), actor).Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(foreign));
        Assert.False(Directory.Exists(_outside));
    }

    [Theory]
    [InlineData(@"C:\Users\Ann\AppData\Local\Temp\motif-out\a.json", @"c:\users\ann\appdata\local\temp\motif-out", true, true)]
    [InlineData(@"C:\Users\Ann\AppData\Local\Temp\motif-out2\a.json", @"C:\Users\Ann\AppData\Local\Temp\motif-out", true, false)]
    [InlineData(@"C:/Users/Ann/Temp/motif-out/a.json", @"C:\Users\Ann\Temp\motif-out\", true, true)]
    [InlineData(@"C:\Users\Ann\Temp\MOTIF-OUT\a.json", @"C:\Users\Ann\Temp\motif-out", false, false)]
    [InlineData(@"C:\Users\Ann\Temp\motif-out", @"C:\Users\Ann\Temp\motif-out", false, true)]
    public void RootsCompareWithoutCaseOnWindowsAndOnlyOnAFolderBoundary(string path, string root, bool ignoreCase, bool inside) =>
        Assert.Equal(inside, OutFileGuard.Inside(path, root, ignoreCase, '\\'));

    [Theory]
    [InlineData(@"C:\out\.motif-out-receipts.json::$DATA", true, true)]
    [InlineData(@"C:\out\.motif-out-receipts.json:x", true, true)]
    [InlineData(@"C:\out\a.json:stream", true, true)]
    [InlineData(@"C:\out\a.json", true, false)]
    [InlineData(@"C:\out\a.json:stream", false, false)]
    [InlineData("/tmp/out/a:b.json", false, false)]
    public void AWindowsAlternateStreamNameIsRefusedAfterTheDriveOnly(string path, bool windows, bool refused) =>
        Assert.Equal(refused, OutFileGuard.HasStreamSyntax(path, windows));

    [Theory]
    [InlineData(".motif-out-receipts.json", true)]
    [InlineData(".MOTIF-OUT-RECEIPTS.JSON", true)]
    [InlineData(".motif-out-receipts.json::$DATA", true)]
    [InlineData(".motif-out-receipts.json:x", true)]
    [InlineData(".motif-out-receipts.json. ", true)]
    [InlineData(".motif-out-receipts.json.bak", false)]
    [InlineData("a.json", false)]
    public void TheLedgerNameIsComparedAfterNormalising(string name, bool ledger) => Assert.Equal(ledger, OutFileGuard.IsLedgerName(name));

    [Fact]
    public void APersonIsNotConfinedAndMayForceAForeignFileButNeverADirectory()
    {
        var foreign = Path.Combine(_root, "notes.txt");
        File.WriteAllText(foreign, "mine");
        Assert.True(Measures(foreign, TestActors.Person, force: true).Succeeded);
        Assert.NotEqual("mine", File.ReadAllText(foreign));
        Assert.Equal(RefusalCodes.ReadOutIsDirectory, Measures(_root, TestActors.Person, force: true).Refusal!.Code);
        Directory.CreateDirectory(_outside);
        Assert.True(Measures(Path.Combine(_outside, "ok.json"), TestActors.Person).Succeeded);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnExistingFileIsNeverReplacedWithoutForceAndTheGuardItselfRefusesIt(string kind)
    {
        var existing = Path.Combine(_root, "rows.jsonl");
        File.WriteAllText(existing, "keep");
        var actor = AgentActor(kind);
        Assert.NotNull(OutFileGuard.Check(existing, false, null, actor));
        Assert.NotNull(OutFileGuard.WriteFile(existing, [1], false, null, actor));
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.NotNull(OutFileGuard.Begin(existing, false, null, actor).Refusal);
    }

    [Fact]
    public void APersonIsRefusedAnExistingFileWithoutForceToo()
    {
        var existing = Path.Combine(_outside, "rows.jsonl");
        Directory.CreateDirectory(_outside);
        File.WriteAllText(existing, "keep");
        Assert.NotNull(OutFileGuard.WriteFile(existing, [1], false, null, TestActors.Person));
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Null(OutFileGuard.WriteFile(existing, [1], true, null, TestActors.Person));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAppendToAFileMotifDidNotWriteIsRefusedAndOneToItsOwnFileIsAllowed(string kind)
    {
        var trend = Path.Combine(_root, "trend.tsv");
        File.WriteAllText(trend, "foreign\n");
        var actor = AgentActor(kind);
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, OutFileGuard.Check(trend, true, null, actor)!.Code);
        var own = Path.Combine(_root, "own-trend.tsv");
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("a\n"), true, null, actor));
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("a\nb\n"), true, null, actor));
        Assert.Equal("a\nb\n", File.ReadAllText(own));
        Assert.Equal("foreign\n", File.ReadAllText(trend));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ProjectCopyDestinationsAreConfinedAndANonEmptyFolderThatIsNotMotifsIsRefused(string kind)
    {
        var actor = AgentActor(kind);
        var confined = OutFileGuard.CheckDirectory(_outside, actor, motifOnly: true, argument: "--to")!;
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, confined.Code);
        Assert.Contains("--to", confined.Message, StringComparison.Ordinal);
        Assert.Contains("worker root", confined.Message, StringComparison.Ordinal);
        Assert.Contains("motif-out", confined.Message, StringComparison.Ordinal);
        Assert.Contains("folder", confined.Message, StringComparison.Ordinal);
        var foreign = Path.Combine(_root, "foreign");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "x.txt"), "x");
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, OutFileGuard.CheckDirectory(foreign, actor, motifOnly: true)!.Code);
        Assert.Null(OutFileGuard.CheckDirectory(Path.Combine(_root, "fresh"), actor, motifOnly: true));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void TheLedgerFileCannotBeNamedAndAHardlinkIsReplacedNotWrittenThrough(string kind)
    {
        var actor = AgentActor(kind);
        Assert.Equal(RefusalCodes.ReadOutReservedName, OutFileGuard.WriteFile(Path.Combine(_root, ".motif-out-receipts.json"), [1], true, null, actor)!.Code);
        Assert.False(File.Exists(Path.Combine(_root, ".motif-out-receipts.json")));
        var own = Path.Combine(_root, "own.json");
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("one"), false, null, actor));
        var linked = Path.Combine(_root, "linked.json");
        if (HostPlatform.IsWindows) return;
        if (ToolProcess.Run(new ProcessStartInfo("ln", [own, linked])).ExitCode != 0) return;
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("two"), true, null, actor));
        Assert.Equal("two", File.ReadAllText(own));
        Assert.Equal("one", File.ReadAllText(linked));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ALedgerThatCannotBeWrittenRefusesTheWriteLoudly(string kind)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".motif-out-receipts.json"));
        var refused = OutFileGuard.WriteFile(Path.Combine(_root, "x.json"), [1], false, null, AgentActor(kind));
        Assert.Equal(RefusalCodes.ReadOutLedgerUnwritable, refused!.Code);
        Assert.False(File.Exists(Path.Combine(_root, "x.json")));
    }

    [Fact]
    public void ExplicitActorEnforcesAgentRootConfinementAndAllowsPersonAccess()
    {
        var outsideFile = Path.Combine(_outside, "explicit-override.json");
        var outsideDir = Path.Combine(_outside, "dir");

        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, OutFileGuard.Check(outsideFile, false, null, TestActors.Agent)!.Code);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, OutFileGuard.WriteFile(outsideFile, [1], false, null, TestActors.Mcp)!.Code);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, OutFileGuard.CheckDirectory(outsideDir, TestActors.Agent)!.Code);
        Assert.False(File.Exists(outsideFile));

        Directory.CreateDirectory(_outside);
        Assert.Null(OutFileGuard.Check(outsideFile, false, null, TestActors.Person));
        Assert.Null(OutFileGuard.CheckDirectory(outsideDir, TestActors.Person));
        Assert.Null(OutFileGuard.WriteFile(outsideFile, [1], false, null, TestActors.Person));
        Assert.True(File.Exists(outsideFile));
    }

    [Fact]
    public void SplitRootedHandlesBareUncRepeatedSeparatorsAndForwardSlashes()
    {
        var (bareUncRoot, bareUncSegs) = OutFileGuard.SplitRooted(@"\\server\share", '\\');
        Assert.Equal(@"\\server\share\", bareUncRoot);
        Assert.Empty(bareUncSegs);

        var (bareExtUncRoot, bareExtUncSegs) = OutFileGuard.SplitRooted(@"\\?\UNC\server\share", '\\');
        Assert.Equal(@"\\?\UNC\server\share\", bareExtUncRoot);
        Assert.Empty(bareExtUncSegs);

        var (repUncRoot, repUncSegs) = OutFileGuard.SplitRooted(@"\\server\\\share\dir\link", '\\');
        Assert.Equal(@"\\server\share\", repUncRoot);
        Assert.Equal(["dir", "link"], repUncSegs);

        var (extDriveRoot, extDriveSegs) = OutFileGuard.SplitRooted(@"\\?\C:\dir\file.txt", '\\');
        Assert.Equal(@"\\?\C:\", extDriveRoot);
        Assert.Equal(["dir", "file.txt"], extDriveSegs);

        var (fwdDriveRoot, fwdDriveSegs) = OutFileGuard.SplitRooted(@"C:/dir/link", '\\');
        Assert.Equal(@"C:\", fwdDriveRoot);
        Assert.Equal(["dir", "link"], fwdDriveSegs);

        var (driveOnlyRoot, driveOnlySegs) = OutFileGuard.SplitRooted(@"C:\", '\\');
        Assert.Equal(@"C:\", driveOnlyRoot);
        Assert.Empty(driveOnlySegs);

        var (unixRoot, unixSegs) = OutFileGuard.SplitRooted("/a/b/c", '/');
        Assert.Equal("/", unixRoot);
        Assert.Equal(["a", "b", "c"], unixSegs);
    }

    [Fact]
    public void ResolveSymlinkTargetAnchorsWindowsRootRelativeTargetsToTheLinksVolume()
    {
        Assert.Equal(@"D:\allowed\secret.txt",
            OutFileGuard.ResolveSymlinkTarget(@"D:\proj", @"\allowed\secret.txt", '\\'));
        Assert.Equal(@"D:\allowed\secret.txt",
            OutFileGuard.ResolveSymlinkTarget(@"D:\proj", "/allowed/secret.txt", '\\'));
        Assert.Equal(@"\\srv\shr\other\file.txt",
            OutFileGuard.ResolveSymlinkTarget(@"\\srv\shr\proj", @"\other\file.txt", '\\'));
        Assert.Equal(@"C:\other\x.txt",
            OutFileGuard.ResolveSymlinkTarget(@"D:\proj", @"C:\other\x.txt", '\\'));
        Assert.Equal(@"D:\proj\..\secret.txt",
            OutFileGuard.ResolveSymlinkTarget(@"D:\proj", @"..\secret.txt", '\\'));
        Assert.Equal("/other/x.txt",
            OutFileGuard.ResolveSymlinkTarget("/a/b", "/other/x.txt", '/'));
        Assert.Equal("/a/b/../c",
            OutFileGuard.ResolveSymlinkTarget("/a/b", "../c", '/'));
        Assert.Equal("/c",
            OutFileGuard.ResolveSymlinkTarget("/", "c", '/'));
        Assert.Equal("/a/b/c",
            OutFileGuard.ResolveSymlinkTarget("/a/b/", "c", '/'));
    }
}
