using System.Diagnostics;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Host;

/// <summary>Skips unless <c>cp</c>, which shares no code with Motif, can clone a file in the build output's folder.</summary>
public sealed class CloneCapableFactAttribute : FactAttribute
{
    public CloneCapableFactAttribute()
    {
        if (!HostPlatform.IsLinux || !CanClone(AppContext.BaseDirectory))
            Skip = "The build output's file system does not share file blocks (cp --reflink=always fails there).";
    }

    private static bool CanClone(string folder)
    {
        var source = Path.Combine(folder, "clone-probe-" + Guid.NewGuid().ToString("N"));
        var copy = source + ".copy";
        try
        {
            File.WriteAllBytes(source, new byte[8192]);
            var start = new ProcessStartInfo("cp");
            foreach (var argument in new[] { "--reflink=always", source, copy }) start.ArgumentList.Add(argument);
            return ToolProcess.Run(start).ExitCode == 0;
        }
        finally
        {
            File.Delete(source);
            File.Delete(copy);
        }
    }
}

/// <summary>
/// Each case runs on the temporary folder's file system and on the build output's, so that where either one shares
/// blocks and the other does not, both ways of copying are exercised.
/// </summary>
public sealed class ScratchCopiesTests : IDisposable
{
    // Two of the copy's buffers and a part of a third; some of these files are on the disk, so no larger.
    private const int Length = 70_003;

    private readonly string _temporary = MachineScope.Scratch("SIL.Motif.ScratchCopiesTests", Guid.NewGuid().ToString("N"));
    private readonly string _beside = Path.Combine(AppContext.BaseDirectory, "scratch-copies-" + Guid.NewGuid().ToString("N"));

    public ScratchCopiesTests()
    {
        Directory.CreateDirectory(_temporary);
        Directory.CreateDirectory(_beside);
    }

    public void Dispose()
    {
        Directory.Delete(_temporary, recursive: true);
        Directory.Delete(_beside, recursive: true);
    }

    public static TheoryData<bool, bool> Places => new() { { false, false }, { true, true }, { false, true }, { true, false } };

    [Theory]
    [MemberData(nameof(Places))]
    public async Task ACopyHoldsTheSourceAndIsUnchangedByLaterWrites(bool sourceBeside, bool destinationBeside)
    {
        var bytes = Bytes(Length, 1);
        var source = Path.Combine(sourceBeside ? _beside : _temporary, "source");
        var folder = destinationBeside ? _beside : _temporary;
        var copy = Path.Combine(folder, "copy");
        var fromHandle = Path.Combine(folder, "from-handle");
        File.WriteAllBytes(source, bytes);
        File.WriteAllBytes(copy, Bytes(Length + 30_000, 2));

        ScratchCopies.CopyFile(source, copy);
        using (var handle = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            await ScratchCopies.CopyFileAsync(handle, fromHandle, CancellationToken.None);
        using (var writer = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            writer.Write(Bytes(1_000, 3));

        Assert.Equal(bytes, File.ReadAllBytes(copy));
        Assert.Equal(bytes, File.ReadAllBytes(fromHandle));
    }

    [CloneCapableFact]
    public void AFolderThatSharesBlocksGivesACloneWithTheSourcesBytes()
    {
        var bytes = Bytes(Length, 5);
        var source = Path.Combine(_beside, "source");
        var copy = Path.Combine(_beside, "copy");
        File.WriteAllBytes(source, bytes);

        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            Assert.True(NativeFiles.TryShareBlocks(input.SafeFileHandle, output.SafeFileHandle));

        Assert.Equal(bytes, File.ReadAllBytes(copy));
    }

    [Fact]
    public void AFileAWriterStillHasOpenCanBeCopied()
    {
        var source = Path.Combine(_temporary, "source");
        var copy = Path.Combine(_temporary, "copy");
        var bytes = Bytes(5_000, 4);
        using var writer = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.Write(bytes);
        writer.Flush();

        ScratchCopies.CopyFile(source, copy);

        Assert.Equal(bytes, File.ReadAllBytes(copy));
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
