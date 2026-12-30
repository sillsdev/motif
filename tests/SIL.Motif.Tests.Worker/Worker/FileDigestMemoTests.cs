using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class FileDigestMemoTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-file-digest-memo-");

    public FileDigestMemoTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void InvalidateRemovesTheProjectFileAndSiblingWritingSystemLdmlEntries()
    {
        var fwData = Path.Combine(_root, "sample.fwdata");
        var wsDir = Path.Combine(_root, "WritingSystemStore");
        Directory.CreateDirectory(wsDir);
        var ldml = Path.Combine(wsDir, "en.ldml");
        var other = Path.Combine(_root, "other.fwdata");
        File.WriteAllText(fwData, "fw-v1");
        File.WriteAllText(ldml, "ldml-v1");
        File.WriteAllText(other, "other-v1");

        using var memo = FileDigestMemo.Start();
        var fwBefore = FileDigestMemo.HashFileBytes(fwData);
        var ldmlBefore = FileDigestMemo.HashFileBytes(ldml);
        var otherBefore = FileDigestMemo.HashFileBytes(other);

        // Overwrite with identical length so the file stamp could collide without explicit invalidation.
        var stamp = File.GetLastWriteTimeUtc(fwData);
        File.WriteAllText(fwData, "fw-v2");
        File.SetLastWriteTimeUtc(fwData, stamp);
        var ldmlStamp = File.GetLastWriteTimeUtc(ldml);
        File.WriteAllText(ldml, "ldml-v2");
        File.SetLastWriteTimeUtc(ldml, ldmlStamp);
        var otherStamp = File.GetLastWriteTimeUtc(other);
        File.WriteAllText(other, "other-v2");
        File.SetLastWriteTimeUtc(other, otherStamp);

        // Before invalidation, cached hashes are returned.
        Assert.Equal(fwBefore, FileDigestMemo.HashFileBytes(fwData));
        Assert.Equal(ldmlBefore, FileDigestMemo.HashFileBytes(ldml));

        FileDigestMemo.Invalidate(fwData);

        Assert.NotEqual(fwBefore, FileDigestMemo.HashFileBytes(fwData));
        Assert.NotEqual(ldmlBefore, FileDigestMemo.HashFileBytes(ldml));
        // Unrelated files outside this project and its WritingSystemStore remain cached.
        Assert.Equal(otherBefore, FileDigestMemo.HashFileBytes(other));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (IOException) { }
    }
}
