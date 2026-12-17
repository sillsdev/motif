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
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-out", "motif-out-guard-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "motif-out-guard-" + Guid.NewGuid().ToString("N"));

    public OutFileGuardTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (Directory.Exists(_outside)) Directory.Delete(_outside, true);
    }

    public static TheoryData<string> Agents => new() { "mcp", "cli-autonomous" };

    private static IDisposable Agent(string kind) => kind == "mcp" ? CallerIdentity.Enter("mcp:test") : CallerIdentity.EnterAutonomousCli();

    private static CommandOutcome<SIL.Motif.Contract.Parsimony.ParsimonyMeasureCatalogResponse> Measures(string path, bool force = false) =>
        ParsimonyViewsCommand.Measures(new ListParsimonyMeasuresRequest("project.fwdata", "1.0.0", Out: path, Force: force));

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAbsolutePathOutsideTheAllowedRootsIsRefusedAndNothingIsWritten(string kind)
    {
        var file = Path.Combine(_outside, "stolen.json");
        using var _ = Agent(kind);
        var refused = Measures(file);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, refused.Refusal!.Code);
        Assert.Contains(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), refused.Refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_outside));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ADotDotEscapeFromAnAllowedRootIsRefused(string kind)
    {
        var file = Path.Combine(_root, "..", "..", "..", "motif-escape-" + Guid.NewGuid().ToString("N") + ".json");
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, Measures(file).Refusal!.Code);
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
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, Measures(Path.Combine(link, "x.json")).Refusal!.Code);
        Assert.Empty(Directory.GetFiles(_outside));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ForceDoesNotReplaceAFileMotifDidNotWrite(string kind)
    {
        var foreign = Path.Combine(_root, "notes.txt");
        File.WriteAllText(foreign, "mine");
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, Measures(foreign, force: true).Refusal!.Code);
        Assert.Equal("mine", File.ReadAllText(foreign));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AFileInTheTempFolderIsWrittenAndMayBeReplacedWithForceWhileUnchanged(string kind)
    {
        var file = Path.Combine(_root, "deep", "measures.json");
        using var _ = Agent(kind);
        Assert.True(Measures(file).Succeeded);
        Assert.True(File.Exists(file));
        Assert.False(Measures(file).Succeeded);
        Assert.True(Measures(file, force: true).Succeeded);
        File.AppendAllText(file, "edited");
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, Measures(file, force: true).Refusal!.Code);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAgentCannotReplaceTheReceiptLedger(string kind)
    {
        using var _ = Agent(kind);
        Assert.True(Measures(Path.Combine(_root, "a.json")).Succeeded);
        Assert.Equal(RefusalCodes.ReadOutReservedName, Measures(Path.Combine(_root, ".motif-out-receipts.json"), force: true).Refusal!.Code);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ATempFileOutsideTheMotifOutFolderIsRefused(string kind)
    {
        using var _ = Agent(kind);
        var refused = Measures(Path.Combine(Path.GetTempPath(), "motif-not-in-subfolder-" + Guid.NewGuid().ToString("N") + ".json"));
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
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, Measures(Path.Combine(outer, "x.json")).Refusal!.Code);
        Assert.Empty(Directory.GetFiles(_outside));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ATrialWriteReceiptOutsideTheRootsOrOverAForeignFileIsRefused(string kind)
    {
        var foreign = Path.Combine(_root, "receipt.json");
        File.WriteAllText(foreign, "mine");
        using var _ = Agent(kind);
        ProposalTrialRequest Ask(string receipt) => new("project.fwdata", "pid", MaxDoubled: 0, WriteReceipt: receipt);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots,
            SIL.Motif.Commands.Review.ProposalTrialReads.Run(Ask(Path.Combine(_outside, "r.json"))).Refusal!.Code);
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, SIL.Motif.Commands.Review.ProposalTrialReads.Run(Ask(foreign)).Refusal!.Code);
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
        Assert.True(Measures(foreign, force: true).Succeeded);
        Assert.NotEqual("mine", File.ReadAllText(foreign));
        Assert.Equal(RefusalCodes.ReadOutIsDirectory, Measures(_root, force: true).Refusal!.Code);
        Directory.CreateDirectory(_outside);
        Assert.True(Measures(Path.Combine(_outside, "ok.json")).Succeeded);
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnExistingFileIsNeverReplacedWithoutForceAndTheGuardItselfRefusesIt(string kind)
    {
        var existing = Path.Combine(_root, "rows.jsonl");
        File.WriteAllText(existing, "keep");
        using var _ = Agent(kind);
        Assert.NotNull(OutFileGuard.Check(existing, false, null));
        Assert.NotNull(OutFileGuard.WriteFile(existing, [1], false, null));
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.NotNull(OutFileGuard.Begin(existing, false, null).Refusal);
    }

    [Fact]
    public void APersonIsRefusedAnExistingFileWithoutForceToo()
    {
        var existing = Path.Combine(_outside, "rows.jsonl");
        Directory.CreateDirectory(_outside);
        File.WriteAllText(existing, "keep");
        Assert.NotNull(OutFileGuard.WriteFile(existing, [1], false, null));
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Null(OutFileGuard.WriteFile(existing, [1], true, null));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void AnAppendToAFileMotifDidNotWriteIsRefusedAndOneToItsOwnFileIsAllowed(string kind)
    {
        var trend = Path.Combine(_root, "trend.tsv");
        File.WriteAllText(trend, "foreign\n");
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, OutFileGuard.Check(trend, true, null)!.Code);
        var own = Path.Combine(_root, "own-trend.tsv");
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("a\n"), true, null));
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("a\nb\n"), true, null));
        Assert.Equal("a\nb\n", File.ReadAllText(own));
        Assert.Equal("foreign\n", File.ReadAllText(trend));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ProjectCopyDestinationsAreConfinedAndANonEmptyFolderThatIsNotMotifsIsRefused(string kind)
    {
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutOutsideAllowedRoots, OutFileGuard.CheckDirectory(_outside, null, motifOnly: true)!.Code);
        var foreign = Path.Combine(_root, "foreign");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "x.txt"), "x");
        Assert.Equal(RefusalCodes.ReadOutNotMotifFile, OutFileGuard.CheckDirectory(foreign, null, motifOnly: true)!.Code);
        Assert.Null(OutFileGuard.CheckDirectory(Path.Combine(_root, "fresh"), null, motifOnly: true));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void TheLedgerFileCannotBeNamedAndAHardlinkIsReplacedNotWrittenThrough(string kind)
    {
        using var _ = Agent(kind);
        Assert.Equal(RefusalCodes.ReadOutReservedName, OutFileGuard.WriteFile(Path.Combine(_root, ".motif-out-receipts.json"), [1], true, null)!.Code);
        Assert.False(File.Exists(Path.Combine(_root, ".motif-out-receipts.json")));
        var own = Path.Combine(_root, "own.json");
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("one"), false, null));
        var linked = Path.Combine(_root, "linked.json");
        if (HostPlatform.IsWindows) return;
        if (ToolProcess.Run(new ProcessStartInfo("ln", [own, linked])).ExitCode != 0) return;
        Assert.Null(OutFileGuard.WriteFile(own, System.Text.Encoding.UTF8.GetBytes("two"), true, null));
        Assert.Equal("two", File.ReadAllText(own));
        Assert.Equal("one", File.ReadAllText(linked));
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void ALedgerThatCannotBeWrittenRefusesTheWriteLoudly(string kind)
    {
        using var _ = Agent(kind);
        Directory.CreateDirectory(Path.Combine(_root, ".motif-out-receipts.json"));
        var refused = OutFileGuard.WriteFile(Path.Combine(_root, "x.json"), [1], false, null);
        Assert.Equal(RefusalCodes.ReadOutLedgerUnwritable, refused!.Code);
        Assert.False(File.Exists(Path.Combine(_root, "x.json")));
    }
}
