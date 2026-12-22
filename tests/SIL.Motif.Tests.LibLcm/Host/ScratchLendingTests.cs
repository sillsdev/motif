using System.Diagnostics;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Host;

public sealed class ScratchLendingTests : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("lending-");
    private readonly string _temp;
    private readonly string _data;
    private readonly string _project;
    private readonly string _beside;

    public ScratchLendingTests()
    {
        _temp = Path.Combine(_folder, "temp");
        _data = Path.Combine(_folder, "data");
        _project = Path.Combine(_folder, "projects", "Sample", "Sample.fwdata");
        _beside = Path.Combine(_folder, "projects", ScratchCopies.BesideRootName);
        Directory.CreateDirectory(Path.GetDirectoryName(_project)!);
        File.WriteAllText(_project, "project");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string TempRoot => ScratchCopies.TempScratchRoot(_temp);
    private string DataRoot => Path.Combine(_data, ScratchCopies.RootName);

    private ScratchPlaces Places(Func<string, bool> clonable, bool chosen = false, Action<string>? beforeOwner = null) =>
        new(_temp, chosen, _data, (_, folder) => clonable(Path.GetDirectoryName(folder)!), beforeOwner);

    private ScratchFolder Lend(ScratchPlaces places) => ScratchCopies.Lend("test", _project, places);

    [Fact]
    public void AFolderAndItsRecordAreGoneOnceDisposed()
    {
        var lent = ScratchCopies.Lend("test", null, Places(_ => false));
        File.WriteAllText(Path.Combine(lent.Path, "copy"), "bytes");
        Assert.Equal(TempRoot, Path.GetDirectoryName(lent.Path));

        lent.Dispose();

        Assert.Empty(Directory.EnumerateFileSystemEntries(TempRoot));
    }

    [Fact]
    public void TheFirstPlaceThatCanCloneWinsInTheOrderTempDataBeside()
    {
        (Func<string, bool> Clonable, string Expected)[] cases =
        [
            (_ => true, TempRoot),
            (root => root != TempRoot, DataRoot),
            (root => root == _beside, _beside),
            (_ => false, TempRoot),
        ];
        foreach (var (clonable, expected) in cases)
        {
            using var lent = Lend(Places(clonable));
            Assert.Equal(expected, Path.GetDirectoryName(lent.Path));
        }
        Assert.False(Directory.Exists(_beside));
        Assert.Empty(Directory.EnumerateFileSystemEntries(DataRoot));
    }

    [Fact]
    public void AConfiguredTempFolderIsUsedWithoutLookingElsewhere()
    {
        using var lent = Lend(Places(_ => throw new InvalidOperationException("probed"), chosen: true));

        Assert.Equal(TempRoot, Path.GetDirectoryName(lent.Path));
    }

    [Fact]
    public void TheRootBesideTheProjectIgnoresItselfAndIsKeptOnlyForAForeignFile()
    {
        var places = Places(root => root == _beside);
        using (Lend(places))
            Assert.Equal("*\n", File.ReadAllText(Path.Combine(_beside, ".gitignore")));
        Assert.False(Directory.Exists(_beside));

        using (Lend(places))
            File.WriteAllText(Path.Combine(_beside, "theirs"), "kept");

        Assert.True(File.Exists(Path.Combine(_beside, "theirs")));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(int.MaxValue, false)]
    public void ARootRemovedBeforeTheRecordIsWrittenIsMadeAgainABoundedNumberOfTimes(int removals, bool beside)
    {
        var left = removals;
        using var lent = Lend(Places(root => root == _beside, beforeOwner: root =>
        {
            if (root == _beside && left-- > 0) Directory.Delete(root, recursive: true);
        }));

        Assert.Equal(beside ? _beside : TempRoot, Path.GetDirectoryName(lent.Path));
        Assert.True(Directory.Exists(lent.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADeadOwnersRecordIsSweptWithOrWithoutItsFolder(bool withFolder)
    {
        var (folder, record) = Abandoned(Record(Environment.MachineName, int.MaxValue), withFolder);

        using var lent = ScratchCopies.Lend("test", null, Places(_ => false));

        Assert.False(Directory.Exists(folder));
        Assert.False(File.Exists(record));
    }

    [Fact]
    public void WhatCannotBeProvenDeadAndOursIsKept()
    {
        using var self = Process.GetCurrentProcess();
        var alive = Abandoned(Record(Environment.MachineName, Environment.ProcessId,
            self.StartTime.ToUniversalTime().Ticks));
        var elsewhere = Abandoned(Record(Environment.MachineName + "-other", int.MaxValue));
        var incomplete = Abandoned("motif-scratch-owner 1\n");
        var locked = Abandoned(Record(Environment.MachineName, int.MaxValue));
        var unrecorded = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(unrecorded);
        using var held = new FileStream(locked.Record, FileMode.Open, FileAccess.Read, FileShare.None);

        using var lent = ScratchCopies.Lend("test", null, Places(_ => false));

        foreach (var (folder, record) in new[] { alive, elsewhere, incomplete, locked })
        {
            Assert.True(Directory.Exists(folder), folder);
            Assert.True(File.Exists(record), record);
        }
        Assert.True(Directory.Exists(unrecorded));
    }

    [Fact]
    public void ALinkWithADeadOwnersNameIsNotFollowed()
    {
        var theirs = Directory.CreateDirectory(Path.Combine(_folder, "theirs")).FullName;
        File.WriteAllText(Path.Combine(theirs, "kept"), "kept");
        var (folder, record) = Abandoned(Record(Environment.MachineName, int.MaxValue), withFolder: false);
        try { Directory.CreateSymbolicLink(folder, theirs); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }

        using var lent = ScratchCopies.Lend("test", null, Places(_ => false));

        Assert.True(File.Exists(Path.Combine(theirs, "kept")));
        Assert.True(File.Exists(record));
    }

    private static string Record(string machine, int processId, long startTicks = 1) =>
        $"motif-scratch-owner 1\n{machine}\n{processId}\n{startTicks}\ntest\nend\n";

    private (string Folder, string Record) Abandoned(string content, bool withFolder = true)
    {
        var folder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempRoot);
        if (withFolder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "copy"), "bytes");
        }
        File.WriteAllText(folder + ScratchCopies.OwnerSuffix, content);
        return (folder, folder + ScratchCopies.OwnerSuffix);
    }
}
