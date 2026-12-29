using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A reader that arrives while a store is being created finds it complete, not half made.</summary>
public sealed class StoreCreationRaceTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-store-creation", Guid.NewGuid().ToString("N"));

    public StoreCreationRaceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task ListingKnownProjectsDuringFirstCreationListsNone() =>
        await ReadDuringCreation(
            () => MachineDatabase.Open(_root).Dispose(),
            () => Assert.Empty(KnownProjectRegistry.ListExisting(_root)));

    [Fact]
    public async Task AReadOnlyOpenDuringFirstCreationFindsTheTables() =>
        await ReadDuringCreation(
            () => MachineDatabase.Open(_root).Dispose(),
            () =>
            {
                using var machine = MachineDatabase.OpenExistingReadOnly(_root);
                Assert.Empty(new KnownProjectRegistry(machine).List());
            });

    [Fact]
    public async Task AProjectStoreReadDuringFirstCreationFindsTheStore()
    {
        var path = Path.Combine(_root, "created.fwdata");
        File.WriteAllText(path, string.Empty);
        var project = new ProjectLocator(path, "created");

        await ReadDuringCreation(
            () => new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
                .OpenOwned(project).Dispose(),
            () => Assert.Equal(1, MotifDatabase.ReadExisting(
                ProjectDatabaseCatalog.DatabasePathFor(project), project, (_, _) => 1)));
    }

    // A process that died while creating the store leaves an empty file and its lock files behind.
    [Fact]
    public void ListingKnownProjectsOfAStoreNobodyFinishedCreatingListsNone()
    {
        var store = Path.Combine(_root, "motif.db");
        File.WriteAllBytes(store, []);
        File.WriteAllBytes(store + ".use.lock", []);

        Assert.Empty(KnownProjectRegistry.ListExisting(_root));
    }

    // Holds the creator inside its transaction until the reader waits for it, or has finished without waiting.
    private static async Task ReadDuringCreation(Action create, Action read)
    {
        using var paused = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task creator;
        using (MotifSqliteStore.StepHook.Set(step =>
        {
            if (step != "creating") return;
            paused.Set();
            Wait.Bound(release, "the reader to reach the store", TimeSpan.FromSeconds(30));
        }))
            creator = Task.Factory.StartNew(create, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

        try
        {
            Wait.Bound(paused, "the creator to start its transaction", TimeSpan.FromSeconds(30));
            using var hook = MotifSqliteStore.StepHook.Set(step => { if (step == "awaiting-creation") release.Set(); });
            read();
        }
        finally
        {
            release.Set();
            await creator;
        }
    }
}
