using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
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
        Assert.Null(SourcePathCheck.Check(sourcePath, ProjectPath, TestActors.Person, isWindows: false));

    [Theory]
    [InlineData("..")]
    [InlineData("../words.tsv")]
    [InlineData("sub/../../words.tsv")]
    [InlineData("../corpora-other/words.tsv")]
    public void RelativePathsEscapingCorporaAreRefused(string sourcePath)
    {
        var refused = SourcePathCheck.Check(sourcePath, ProjectPath, TestActors.Person, isWindows: false);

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
        var refused = SourcePathCheck.Check(sourcePath, ProjectPath, TestActors.Person, isWindows: false);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
    }

    [Fact]
    public void BackslashTraversalIsAlsoRefusedWhenSimulatingWindows()
    {
        var refused = SourcePathCheck.Check(@"..\outside.tsv", ProjectPath, TestActors.Person, isWindows: true);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
    }

    [Fact]
    public void TraversalIsRefusedEvenWithoutAProjectPath()
    {
        var refused = SourcePathCheck.Check("../outside.tsv", null, TestActors.Person, isWindows: false);

        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.SourcePathInvalid, refused.Code);
    }

    [Fact]
    public void AgentIsConfinedToAllowedRootsWhilePersonMayUseAnAbsolutePath()
    {
        var outside = MachineScope.Scratch("outside-allowed-roots-" + Guid.NewGuid().ToString("N"), "words.tsv");

        Assert.Null(SourcePathCheck.Check(outside, ProjectPath, TestActors.Person, isWindows: false));
        var refused = SourcePathCheck.Check(outside, ProjectPath, TestActors.Agent, isWindows: false);
        Assert.NotNull(refused);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, refused.Code);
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
