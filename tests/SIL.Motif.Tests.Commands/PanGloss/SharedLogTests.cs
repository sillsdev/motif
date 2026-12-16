using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>A test reads a fake parser's log while the parser may hold it open, so neither side may deny the other.</summary>
public sealed class SharedLogTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "motif-shared-log-" + Guid.NewGuid().ToString("N") + ".log");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void AReaderOpensWithTheSharingAWriterMidAppendNeeds()
    {
        // Windows enforces sharing and Linux does not, so assert the mode.
        Assert.True(SharedLog.ReaderShare.HasFlag(FileShare.Write));
        Assert.True(SharedLog.ReaderShare.HasFlag(FileShare.Read));
    }

    [Fact]
    public void ALogReadsWhileAWriterHoldsItOpen()
    {
        using var writer = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        writer.Write("hang\n"u8);
        writer.Flush();
        Assert.Equal(["hang"], SharedLog.ReadLines(_path));
    }

    [Fact]
    public void AWriterAppendsWhileAReaderHoldsTheLogOpen()
    {
        File.WriteAllText(_path, "one\n");
        using var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, SharedLog.ReaderShare);
        using var writer = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        writer.Write("two\n"u8);
        writer.Flush();
        Assert.Equal(["one", "two"], SharedLog.ReadLines(_path));
    }
}
