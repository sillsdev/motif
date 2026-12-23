using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using Xunit;

namespace SIL.Motif.Tests.Commands.PanGloss;

public sealed class RamScratchRoomTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private const long Gb = 1024 * Mb;
    private readonly string _folder = Directory.CreateTempSubdirectory("ram-room-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(Gb, Gb + 768 * Mb, 3 * Gb, true)]
    [InlineData(Gb, Gb + 768 * Mb - 1, 3 * Gb, false)]
    [InlineData(Gb, Gb + 768 * Mb, 3 * Gb - 1, false)]
    public void RoomNeedsSpareSpaceInTheFileSystemAndSpareMemory(long bytes, long free, long available, bool fits) =>
        Assert.Equal(fits, RamScratch.HasRoom(bytes, free, available));

    [Fact]
    public void TheLeastRoomOfAnyCgroupLevelCounts()
    {
        void Level(string path, string max, long current)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_folder, path)).FullName;
            File.WriteAllText(Path.Combine(folder, "memory.max"), max + "\n");
            File.WriteAllText(Path.Combine(folder, "memory.current"), current + "\n");
        }
        Level("outer", "1000", 700);
        Level("outer/middle", "max", 600);
        Level("outer/middle/own", "5000", 500);

        Assert.Equal(300, RamScratch.CgroupRoom(_folder, "outer/middle/own"));
        Assert.Equal(long.MaxValue, RamScratch.CgroupRoom(_folder, ""));
    }

    [Theory]
    [InlineData("p.fwdata", 6)]
    [InlineData("p.fwbackup", 60)]
    public void AnExportIsSizedFromItsProjectAndABackupTenTimesLarger(string name, int bytesPerProjectByte)
    {
        var project = Path.Combine(_folder, name);
        File.WriteAllBytes(project, new byte[100]);
        var memory = Path.Combine(_folder, "memory");

        using (RamScratch.Use(memory, 100 * bytesPerProjectByte))
        using (var fits = RamScratch.TryLendForExport(project))
            Assert.NotNull(fits);
        using (RamScratch.Use(memory, 100 * bytesPerProjectByte - 1))
            Assert.Null(RamScratch.TryLendForExport(project));
    }

    [Fact]
    public void WhatADeadProcessLeftIsSweptEvenWhenNothingMoreIsLent()
    {
        var memory = Directory.CreateDirectory(Path.Combine(_folder, "memory")).FullName;
        var left = Directory.CreateDirectory(Path.Combine(memory, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(left + ScratchCopies.OwnerSuffix,
            $"motif-scratch-owner 1\n{Environment.MachineName}\n{int.MaxValue}\n1\ntest\nend\n");
        if (!HostPlatform.IsWindows) File.SetUnixFileMode(memory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using (RamScratch.Use(memory, 1))
            Assert.Null(RamScratch.TryLend("test", 2));

        Assert.False(Directory.Exists(left));
    }
}
