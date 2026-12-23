using System;
using System.Collections.Generic;
using System.IO;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Pins when an idle runner reads the machine store again.</summary>
public sealed class KnownProjectListReuseTests : IDisposable
{
    private readonly string _root =
        MachineScope.Scratch("SIL.Motif.KnownProjectListReuseTests", Guid.NewGuid().ToString("N"));

    public KnownProjectListReuseTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AnUnchangedStoreIsReadAgainAfterHalfAMinute()
    {
        var store = Path.Combine(_root, "motif.db");
        File.WriteAllText(store, "a");
        using var clock = new SteppedClock(DateTimeOffset.UnixEpoch);
        var activity = new WorkerRuntime.SweepActivity(clock: clock);
        var reads = 0;
        IReadOnlyList<KnownProjectRecord> List()
        {
            reads++;
            return [];
        }

        activity.KnownProjects(store, List);
        clock.Advance(TimeSpan.FromSeconds(29));
        activity.KnownProjects(store, List);
        Assert.Equal(1, reads);
        clock.Advance(TimeSpan.FromSeconds(1));
        activity.KnownProjects(store, List);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void TheListIsReadAgainOnlyAfterTheStoreFileChanges()
    {
        var store = Path.Combine(_root, "motif.db");
        File.WriteAllText(store, "a");
        var activity = new WorkerRuntime.SweepActivity();
        var reads = 0;
        IReadOnlyList<KnownProjectRecord> List()
        {
            reads++;
            return [];
        }

        activity.KnownProjects(store, List);
        activity.KnownProjects(store, List);
        Assert.Equal(1, reads);

        File.WriteAllText(store + "-wal", "registration");
        activity.KnownProjects(store, List);
        Assert.Equal(2, reads);
    }
}
