using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Unit tests for the shared <see cref="SourcePathCheck.Check"/> rules.</summary>
public sealed class SourcePathCheckTests
{
    private static readonly string ProjectPath = MachineScope.Scratch("source-path-check", "lang.fwdata");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("words.tsv")]
    [InlineData("sub/words.tsv")]
    [InlineData("./words.tsv")]
    [InlineData("sub/../words.tsv")]
    public void ValidRelativeOrEmptyPathsAreAccepted(string? sourcePath) =>
        Assert.Null(SourcePathCheck.Check(sourcePath, ProjectPath, isAgent: false, isWindows: false));

    [Theory]
    [InlineData("..")]
    [InlineData("../words.tsv")]
    [InlineData("sub/../../words.tsv")]
    [InlineData("../corpora-other/words.tsv")]
    public void RelativePathsEscapingCorporaAreRefused(string sourcePath)
    {
        var refused = SourcePathCheck.Check(sourcePath, ProjectPath, isAgent: false, isWindows: false);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
        Assert.Contains("corpora", refused.Message);
    }

    [Theory]
    [InlineData(@"C:\data\words.tsv")]
    [InlineData("C:/data/words.tsv")]
    [InlineData("d:words.tsv")]
    [InlineData(@"\\server\share\words.tsv")]
    [InlineData(@"sub\words.tsv")]
    [InlineData(@"..\outside.tsv")]
    public void WindowsAndBackslashPathsAreRefusedOffWindows(string sourcePath)
    {
        var refused = SourcePathCheck.Check(sourcePath, ProjectPath, isAgent: false, isWindows: false);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
    }

    [Fact]
    public void BackslashTraversalIsAlsoRefusedWhenSimulatingWindows()
    {
        var refused = SourcePathCheck.Check(@"..\outside.tsv", ProjectPath, isAgent: false, isWindows: true);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
    }

    [Fact]
    public void TraversalIsRefusedEvenWithoutAProjectPath()
    {
        var refused = SourcePathCheck.Check("../outside.tsv", null, isAgent: false, isWindows: false);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
    }

    [Fact]
    public void AgentIsConfinedToAllowedRootsWhilePersonMayUseAnAbsolutePath()
    {
        var outside = MachineScope.Scratch("outside-allowed-roots-" + Guid.NewGuid().ToString("N"), "words.tsv");

        Assert.Null(SourcePathCheck.Check(outside, ProjectPath, isAgent: false, isWindows: false));
        var refused = SourcePathCheck.Check(outside, ProjectPath, isAgent: true, isWindows: false);
        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, refused.Code);
    }

    [Fact]
    public void AgentTraversalOutsideAllowedRootsReportsConfinementBeforeCorporaEscape()
    {
        var root = MachineScope.UniqueScratch("source-path-agent-");
        var projectDir = Path.Combine(root, "project");
        var cwd = Path.Combine(root, "cwd");
        var projectPath = Path.Combine(projectDir, "lang.fwdata");

        var escapedRoots = SourcePathCheck.Check("../../../outside.tsv", projectPath, isAgent: true, workingDirectory: cwd, isWindows: false);
        Assert.NotNull(escapedRoots);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, escapedRoots.Code);

        var escapedCorporaOnly = SourcePathCheck.Check("../words.tsv", projectPath, isAgent: true, workingDirectory: cwd, isWindows: false);
        Assert.NotNull(escapedCorporaOnly);
        Assert.Equal(RefusalCodes.SourcePathInvalid, escapedCorporaOnly.Code);
    }

    [Fact]
    public void MachineLocalHelperMatchesTrimmedAbsolutePathsOnly()
    {
        var absolute = MachineScope.Scratch("local", "words.tsv");

        Assert.True(SourcePathCheck.IsMachineLocal(absolute));
        Assert.True(SourcePathCheck.IsMachineLocal("  " + absolute + "  "));
        Assert.False(SourcePathCheck.IsMachineLocal("words.tsv"));
        Assert.False(SourcePathCheck.IsMachineLocal(""));
        Assert.False(SourcePathCheck.IsMachineLocal(null));
        Assert.Contains("machine-local", SourcePathCheck.MachineLocalMessage(absolute));
        Assert.Contains("corpora", SourcePathCheck.MachineLocalMessage(absolute));
    }
}
