using System.Diagnostics;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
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

    private ScratchPlaces Places(Func<string, bool> clonable, bool chosen = false, Action<string>? beforeOwner = null,
        bool sameDevice = false) =>
        new(_temp, chosen, _data, (_, folder) => clonable(Path.GetDirectoryName(folder)!), (_, _) => sameDevice,
            beforeOwner);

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
            Assert.Equal(ScratchCopies.Marker, File.ReadAllText(Path.Combine(_beside, ".gitignore")));
        Assert.False(Directory.Exists(_beside));

        using (Lend(places))
            File.WriteAllText(Path.Combine(_beside, "theirs"), "kept");

        Assert.True(File.Exists(Path.Combine(_beside, "theirs")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AFolderOfThatNameMotifDidNotMakeIsLeftAsItWas(bool withFile, bool clonesThere)
    {
        Directory.CreateDirectory(_beside);
        var file = Path.Combine(_beside, "theirs");
        if (withFile) File.WriteAllText(file, "kept");
        var mode = ModeOf(_beside);

        Lend(Places(root => clonesThere && root == _beside)).Dispose();

        Assert.Equal(mode, ModeOf(_beside));
        Assert.Equal(withFile ? [file] : Array.Empty<string>(), Directory.GetFileSystemEntries(_beside));
        if (withFile) Assert.Equal("kept", File.ReadAllText(file));
    }

    [Fact]
    public void ALinkBesideTheProjectIsNotFollowed()
    {
        var theirs = Directory.CreateDirectory(Path.Combine(_folder, "theirs")).FullName;
        File.WriteAllText(Path.Combine(theirs, ScratchCopies.MarkerName), ScratchCopies.Marker);
        try { Directory.CreateSymbolicLink(_beside, theirs); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }

        using var lent = Lend(Places(root => root == _beside));

        Assert.Equal(TempRoot, Path.GetDirectoryName(lent.Path));
        Assert.Single(Directory.GetFileSystemEntries(theirs));
    }

    [Fact]
    public void ALinkAsTheTempRootIsRefused()
    {
        var theirs = Directory.CreateDirectory(Path.Combine(_folder, "theirs")).FullName;
        Directory.CreateDirectory(_temp);
        try { Directory.CreateSymbolicLink(TempRoot, theirs); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }

        Assert.Throws<IOException>(() => ScratchCopies.Lend("test", null, Places(_ => false)));
        Assert.Empty(Directory.GetFileSystemEntries(theirs));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NothingIsPutBesideAMissingProjectOrOneOnADiskThatRefused(bool missing, bool sameDevice)
    {
        if (missing) File.Delete(_project);
        var roots = new List<string>();

        using var lent = Lend(Places(_ => false, beforeOwner: roots.Add, sameDevice: sameDevice));

        Assert.DoesNotContain(_beside, roots);
        Assert.Equal(TempRoot, Path.GetDirectoryName(lent.Path));
    }

    [Fact]
    public void AFailedLendTakesBackTheRootItMadeBesideTheProject()
    {
        using var lent = Lend(Places(root => root == _beside, beforeOwner: root =>
        {
            if (root == _beside) throw new IOException("full");
        }));

        Assert.False(Directory.Exists(_beside));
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
    public void ALiveProcessIdWithAnotherStartTimeIsADeadOwner()
    {
        using var self = Process.GetCurrentProcess();
        var (folder, record) = Abandoned(Record(Environment.MachineName, Environment.ProcessId,
            self.StartTime.ToUniversalTime().AddHours(-1).Ticks));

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
        var named = Path.Combine(TempRoot, "not-a-guid");
        Directory.CreateDirectory(named);
        File.WriteAllText(named + ScratchCopies.OwnerSuffix, Record(Environment.MachineName, int.MaxValue));
        using var held = new FileStream(locked.Record, FileMode.Open, FileAccess.Read, FileShare.None);

        using var lent = ScratchCopies.Lend("test", null, Places(_ => false));

        foreach (var (folder, record) in new[] { alive, elsewhere, incomplete, locked })
        {
            Assert.True(Directory.Exists(folder), folder);
            Assert.True(File.Exists(record), record);
        }
        Assert.True(Directory.Exists(unrecorded));
        Assert.True(Directory.Exists(named));
        Assert.True(File.Exists(named + ScratchCopies.OwnerSuffix));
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

    [Fact]
    public void ARecordThatIsALinkProvesNothing()
    {
        var (folder, record) = Abandoned(Record(Environment.MachineName, int.MaxValue));
        var elsewhere = Path.Combine(_folder, "elsewhere.owner");
        File.Move(record, elsewhere);
        try { File.CreateSymbolicLink(record, elsewhere); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }

        using var lent = ScratchCopies.Lend("test", null, Places(_ => false));

        Assert.True(Directory.Exists(folder));
        Assert.True(File.Exists(elsewhere));
    }

    [Fact]
    public void ASweepOfLeftoversListsInADryRunAndRemovesOnlyWhatItListed()
    {
        using var scope = MachineScope.UseTempRoot(_temp);
        var staging = Path.Combine(_folder, "baseline.dryrun-staging");
        Directory.CreateDirectory(_beside);
        File.WriteAllText(Path.Combine(_beside, ScratchCopies.MarkerName), ScratchCopies.Marker);
        var dead = Record(Environment.MachineName, int.MaxValue);
        var left = new[] { TempRoot, DataRoot, staging, _beside }
            .Select(root => Abandoned(dead, root: root)).ToArray();
        IReadOnlyList<string> Sweep(bool dryRun, IReadOnlySet<string>? allowed = null) =>
            ScratchCopies.SweepLeftovers(_data, [_project], [staging], DateTime.UtcNow, dryRun, allowed).Paths;

        var listed = Sweep(dryRun: true);

        Assert.Equal(left.SelectMany(entry => new[] { entry.Folder, entry.Record }).Append(staging).Append(_beside)
            .Order(), listed.Order());
        Assert.All(left, entry => Assert.True(Directory.Exists(entry.Folder) && File.Exists(entry.Record)));

        var later = Abandoned(dead);
        var removed = Sweep(dryRun: false, listed.ToHashSet());

        Assert.Equal(listed.Order(), removed.Order());
        Assert.All(removed, path => Assert.False(Path.Exists(path), path));
        Assert.True(Directory.Exists(later.Folder));
    }

    [Fact]
    public void ASweepOfLeftoversRemovesOnlyAnOldEmptyRecordAndNoUnprovenFolder()
    {
        using var scope = MachineScope.UseTempRoot(_temp);
        var old = Abandoned("", withFolder: false);
        var recent = Abandoned("", withFolder: false);
        var withFolder = Abandoned("");
        File.SetLastWriteTimeUtc(old.Record, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(withFolder.Record, DateTime.UtcNow.AddDays(-2));
        Directory.CreateDirectory(_beside);

        var removed = ScratchCopies.SweepLeftovers(_data, [_project], [], DateTime.UtcNow, dryRun: false, null);

        Assert.Equal([old.Record], removed.Paths);
        Assert.True(File.Exists(recent.Record));
        Assert.True(Directory.Exists(withFolder.Folder));
        Assert.True(Directory.Exists(_beside));
    }

    [Fact]
    public void ALinkInsideADeadFolderGoesAndWhatItPointsToStays()
    {
        using var scope = MachineScope.UseTempRoot(_temp);
        var theirs = Directory.CreateDirectory(Path.Combine(_folder, "theirs")).FullName;
        File.WriteAllText(Path.Combine(theirs, "kept"), "kept");
        var (folder, _) = Abandoned(Record(Environment.MachineName, int.MaxValue));
        try { Directory.CreateSymbolicLink(Path.Combine(folder, "link"), theirs); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return; }

        var removed = ScratchCopies.SweepLeftovers(_data, [], [], DateTime.UtcNow, dryRun: false, null);

        Assert.False(Directory.Exists(folder));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(theirs, "kept")));
        Assert.Equal("bytes".Length, removed.Bytes);
    }

    private static UnixFileMode ModeOf(string folder)
    {
        if (HostPlatform.IsWindows) return default;
        return File.GetUnixFileMode(folder);
    }

    private static string Record(string machine, int processId, long startTicks = 1) =>
        $"motif-scratch-owner 1\n{machine}\n{processId}\n{startTicks}\ntest\nend\n";

    private (string Folder, string Record) Abandoned(string content, bool withFolder = true, string? root = null)
    {
        root ??= TempRoot;
        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (withFolder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "copy"), "bytes");
        }
        File.WriteAllText(folder + ScratchCopies.OwnerSuffix, content);
        return (folder, folder + ScratchCopies.OwnerSuffix);
    }
}
