using Microsoft.Win32.SafeHandles;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class FileIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-file-identity-" + Guid.NewGuid().ToString("N"));

    public FileIdentityTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, name);
        return path;
    }

    [Fact]
    public void TwoFilesDifferAndOneFileReadsTwiceTheSame()
    {
        var first = Write("a");
        var second = Write("b");

        Assert.Equal(FileIdentity.Read(first), FileIdentity.Read(first));
        Assert.NotEqual(FileIdentity.Read(first), FileIdentity.Read(second));
    }

    [Fact]
    public void AMissingFileReadsAsNull() => Assert.Null(FileIdentity.Read(Path.Combine(_root, "missing")));

    [Fact]
    public void AnOpenHandleNamesTheFileItsPathNames()
    {
        var path = Write("held");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        Assert.Equal(FileIdentity.Read(path, followLinks: false), FileIdentity.Read(stream.SafeFileHandle));
    }

    [Fact]
    public void APlainFileHasOneLink() => Assert.Equal(1u, FileIdentity.Read(Write("solo"))!.Value.LinkCount);

    [RequiresUnixFact]
    public void ALinkNamesItsTargetWhenFollowedAndItselfWhenNot()
    {
        var target = Write("target");
        var link = Path.Combine(_root, "link");
        File.CreateSymbolicLink(link, target);

        Assert.Equal(FileIdentity.Read(target), FileIdentity.Read(link));
        Assert.NotEqual(FileIdentity.Read(target), FileIdentity.Read(link, followLinks: false));
    }

    [Fact]
    public void AWindowsFileWithNoReadableIdIsNamedByItsFoldedCanonicalPath()
    {
        FileIdentity Resolve(string? canonical) => FileIdentity.ResolveWindows(@"C:\Projects\Entry.fwdata", pathFallback: true,
            () => (87, default), () => (87, default), () => canonical);

        Assert.Equal(Resolve(@"\\?\C:\Projects\Lexicon.fwdata"), Resolve(@"C:\PROJECTS\LEXICON.FWDATA"));
        Assert.Equal(@"C:\PROJECTS\LEXICON.FWDATA", Resolve(@"\\?\C:\Projects\Lexicon.fwdata").CanonicalPath);
    }

    [Fact]
    public void AWindowsFileWithNoReadableIdIsRefusedWhenNoPathFallbackIsAsked() =>
        Assert.Throws<IOException>(() => FileIdentity.ResolveWindows("C:\\a", pathFallback: false,
            () => (87, default), () => (87, default), () => null));

    [Fact]
    public void AWindowsFileKeepsItsLinkCountAndBirthTimeAlongsideTheExtendedId()
    {
        var extended = new FileIdentity(9, 1, 2);
        var legacy = new FileIdentity(3, 4, 0, 2, 777);

        var read = FileIdentity.ResolveWindows("C:\\a", pathFallback: false, () => (0, extended), () => (0, legacy), () => null);

        Assert.Equal(new FileIdentity(9, 1, 2, 2, 777), read);
    }
}
