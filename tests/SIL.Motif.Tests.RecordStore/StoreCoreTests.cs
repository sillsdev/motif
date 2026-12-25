using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.RecordStore;
using SIL.Motif.RecordStore.Lcm;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Store = SIL.Motif.RecordStore.RecordStore;

namespace SIL.Motif.Tests.RecordStore;

public sealed class StoreCoreTests(StoreCoreTests.EmptyStoreFixture fixture)
    : IClassFixture<StoreCoreTests.EmptyStoreFixture>, IDisposable
{
    private readonly TestTempDirectory root = TestTempDirectory.Create("motif-record-core-");
    private string Database
    {
        get { Directory.CreateDirectory(root.FullName); return root.Combine("records.sqlite"); }
    }

    private async Task<string> PrepareEmptyStoreAsync(string? path = null)
    {
        var destination = path ?? Database;
        await fixture.RestoreEmptyAsync(destination);
        return destination;
    }

    public sealed class EmptyStoreFixture : IDisposable
    {
        private readonly TestTempDirectory root;
        private readonly string snapshotDir;
        private readonly string snapshotFile;
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool built;

        public EmptyStoreFixture()
        {
            try
            {
                root = TestTempDirectory.Create("motif-record-core-base-");
                snapshotDir = root.Combine("empty");
                snapshotFile = Path.Combine(snapshotDir, "records.sqlite");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal async Task RestoreEmptyAsync(string destination)
        {
            await EnsureBuiltAsync();
            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            QuiesceFileBestEffort(destination);
            if (File.Exists(destination)) File.Delete(destination);
            StoreFiles.DeleteOrphanSidecars(destination);
            File.Copy(snapshotFile, destination, overwrite: true);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(snapshotFile));
        }

        private async Task EnsureBuiltAsync()
        {
            if (built) return;
            await gate.WaitAsync();
            try
            {
                if (built) return;
                var stagingDir = snapshotDir + ".staging";
                DeleteDirectoryFailFast(stagingDir);
                Directory.CreateDirectory(stagingDir);
                try
                {
                    var stagedPath = Path.Combine(stagingDir, "records.sqlite");
                    await using (var store = new Store(stagedPath)) { }
                    CheckpointSqlite(stagedPath);
                    DeleteDirectoryFailFast(snapshotDir);
                    Directory.Move(stagingDir, snapshotDir);
                    built = true;
                }
                catch
                {
                    TryDeleteDirectory(stagingDir);
                    throw;
                }
            }
            finally { gate.Release(); }
        }

        private static void CheckpointSqlite(string path)
        {
            StoreFiles.Quiesce(path);
            try
            {
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 30
                };
                using var connection = new SqliteConnection(builder.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = command.ExecuteReader();
                if (!reader.Read() || reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0)
                    throw new IOException("The empty record store WAL could not be fully checkpointed.");
            }
            finally { StoreFiles.Quiesce(path); }
        }

        private static void DeleteDirectoryFailFast(string path)
        {
            if (!Directory.Exists(path)) return;
            foreach (var db in Directory.EnumerateFiles(path, "*.sqlite", SearchOption.AllDirectories))
                StoreFiles.Quiesce(db);
            Directory.Delete(path, recursive: true);
        }

        public void Dispose()
        {
            gate.Dispose();
            if (root is not null) TryDeleteDirectory(root.FullName);
            root?.Dispose();
        }
    }

    private static void QuiesceFileBestEffort(string path)
    {
        try { StoreFiles.Quiesce(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            foreach (var pattern in new[] { "*.sqlite", "*.motif.db", "motif.db", "rows.db" })
                foreach (var db in Directory.EnumerateFiles(path, pattern, SearchOption.AllDirectories))
                    QuiesceFileBestEffort(db);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task LargeCreateIsSplitAtFiveHundredChangesAndReplayIsEqual()
    {
        var record = new GenericRecord { Id = Guid.NewGuid() };
        var items = Enumerable.Range(0, 1028).Select(_ => Guid.NewGuid()).ToArray();
        record.Values["1000"] = JsonSerializer.SerializeToElement(items);
        var types = new Dictionary<int, int> { [1000] = 27 };
        var path = await PrepareEmptyStoreAsync();
        await using (var store = new Store(path))
        {
            await store.ImportAsync([new(record, types)], Guid.NewGuid());
            var commits = await store.CommitsAsync();
            Assert.Equal(3, commits.Count);
            Assert.Equal(1029, commits.Sum(c => c.ChangeCount));
            Assert.All(commits, c => Assert.InRange(c.ChangeCount, 1, 500));
            Assert.Equal(items, store.Lists.Read(Assert.Single(await store.ReadAsync()), 1000));
            await store.RegenerateAsync();
            Assert.Equal(items, store.Lists.Read(Assert.Single(await store.ReadAsync()), 1000));
        }
        await using var reopened = new Store(path);
        Assert.Equal(items, reopened.Lists.Read(Assert.Single(await reopened.ReadAsync()), 1000));
    }

    [Fact]
    public async Task RegenerateAndBootstrapLendAndCleanUpScratchFolders()
    {
        var tempRoot = root.Combine("scoped-temp");
        Directory.CreateDirectory(tempRoot);
        var sourcePath = await PrepareEmptyStoreAsync(root.Combine("source.sqlite"));
        var peerPath = await PrepareEmptyStoreAsync(root.Combine("peer.sqlite"));
        using var scope = MachineScope.UseTempRoot(tempRoot);

        RecordHistoryJson history;
        await using (var source = new Store(sourcePath))
        {
            var record = new GenericRecord { Id = Guid.NewGuid() };
            record.Values["name"] = JsonSerializer.SerializeToElement("alpha");
            await source.ImportAsync([new(record, new Dictionary<int, int>())], Guid.NewGuid());
            await source.RegenerateAsync();
            history = await source.ExportHistoryJsonAsync(1);
        }
        await using (var peer = new Store(peerPath))
            await peer.BootstrapHistoryJsonAsync(history);

        var scratchRoot = Assert.Single(Directory.GetDirectories(tempRoot, "SIL.Motif.Scratch*"));
        Assert.Empty(Directory.GetFileSystemEntries(scratchRoot));
        Assert.DoesNotContain(Directory.GetDirectories(tempRoot),
            dir => Path.GetFileName(dir).StartsWith("motif-record-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeferredListMaterializationPreservesSemanticsAndScalesLinearly()
    {
        const int sequenceField = 1000;
        const int collectionField = 1001;
        var seed = new GenericRecord { Id = Guid.NewGuid() };
        seed.Values[sequenceField.ToString()] = JsonSerializer.SerializeToElement(Array.Empty<Guid>());
        seed.Values[collectionField.ToString()] = JsonSerializer.SerializeToElement(Array.Empty<Guid>());
        var layout = RecordInitialization.Layout([new(seed, new Dictionary<int, int> { [sequenceField] = 27, [collectionField] = 25 })]);

        // Sequence order, distinct collections, copy isolation, delete/move/re-insert, and persistence.
        var record = RecordInitialization.Prepare(new GenericRecord { Id = Guid.NewGuid() }, layout);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var client = Guid.NewGuid();
        foreach (var item in new[] { a, b, a, c })
            Assert.Equal(ListOutcome.Applied, record.ApplyListOp(sequenceField, record.HistoryFor(sequenceField).NextInitial(item)));
        foreach (var item in new[] { a, b, c })
            Assert.Equal(ListOutcome.Applied, record.ApplyListOp(collectionField, record.HistoryFor(collectionField).NextInitial(item)));
        var dupCollection = ListAuthoring.Insert(record, collectionField, client, a, 1);
        Assert.Equal(ListOutcome.Applied, record.ApplyListOp(collectionField, dupCollection.Operation, dupCollection.Seen));

        // Copying before reading Values must keep both copies independent and up to date.
        var copy = (GenericRecord)record.Copy();
        Assert.Equal(new[] { a, b, a, c }, copy.Values[sequenceField.ToString()].EnumerateArray().Select(x => x.GetGuid()));
        Assert.Equal(new[] { a, b, c }, copy.Values[collectionField.ToString()].EnumerateArray().Select(x => x.GetGuid()));

        // Delete index 1 (b), move/re-insert via ListAuthoring, and verify duplicate ops are ignored.
        var delete = ListAuthoring.Delete(record, sequenceField, client, 1);
        Assert.Equal(ListOutcome.Applied, record.ApplyListOp(sequenceField, delete.Operation, delete.Seen));
        Assert.Equal(ListOutcome.Duplicate, record.ApplyListOp(sequenceField, delete.Operation, delete.Seen));
        var insert = ListAuthoring.Insert(record, sequenceField, client, b, 2);
        Assert.Equal(ListOutcome.Applied, record.ApplyListOp(sequenceField, insert.Operation, insert.Seen));
        var move = ListAuthoring.Move(record, sequenceField, client, 3, 0);
        Assert.NotNull(move);
        Assert.Equal(ListOutcome.Applied, record.ApplyListOp(sequenceField, move.Operation, move.Seen));
        Assert.Equal(new[] { c, a, a, b }, record.Values[sequenceField.ToString()].EnumerateArray().Select(x => x.GetGuid()));
        Assert.Equal(new[] { a, b, c }, record.Values[collectionField.ToString()].EnumerateArray().Select(x => x.GetGuid()));
        // Copy taken before the delete/re-insert/move must remain unchanged.
        Assert.Equal(new[] { a, b, a, c }, copy.Values[sequenceField.ToString()].EnumerateArray().Select(x => x.GetGuid()));

        // Replacing Values clears any pending dirty list state.
        var pending = ListAuthoring.Insert(record, sequenceField, client, c, 0);
        Assert.Equal(ListOutcome.Applied, record.ApplyListOp(sequenceField, pending.Operation, pending.Seen));
        record.Values = new(StringComparer.Ordinal) { [sequenceField.ToString()] = JsonSerializer.SerializeToElement(new[] { c }) };
        Assert.Equal(new[] { c }, record.Values[sequenceField.ToString()].EnumerateArray().Select(x => x.GetGuid()));

        // Persistence round-trip through ImportAsync + CommitListOperationsAsync + RegenerateAsync + reopen.
        var persisted = new GenericRecord { Id = Guid.NewGuid() };
        persisted.Values[sequenceField.ToString()] = JsonSerializer.SerializeToElement(new[] { a, b });
        persisted.Values[collectionField.ToString()] = JsonSerializer.SerializeToElement(new[] { a, b });
        var types = new Dictionary<int, int> { [sequenceField] = 27, [collectionField] = 25 };
        await using (var store = new Store(await PrepareEmptyStoreAsync()))
        {
            await store.ImportAsync([new(persisted, types)], client);
            var stored = Assert.Single(await store.ReadAsync());
            var local = (GenericRecord)stored.Copy();
            var del = ListAuthoring.Delete(local, sequenceField, client, 0);
            Assert.Equal(ListOutcome.Applied, local.ApplyListOp(sequenceField, del.Operation, del.Seen));
            var ins = ListAuthoring.Insert(local, sequenceField, client, c, 0);
            Assert.Equal(ListOutcome.Applied, local.ApplyListOp(sequenceField, ins.Operation, ins.Seen));
            var dup = ListAuthoring.Insert(local, collectionField, client, a, 0);
            await store.CommitListOperationsAsync([del, ins, dup], client);
            await store.RegenerateAsync();
            var reloaded = Assert.Single(await store.ReadAsync());
            Assert.Equal(new[] { c, b }, store.Lists.Read(reloaded, sequenceField));
            Assert.Equal(new[] { a, b }, store.Lists.Read(reloaded, collectionField));
        }

        // Linear scaling: quadrupling the insert count must scale allocated bytes linearly, not quadratically (~16x).
        long InsertAllocations(int count)
        {
            var items = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            var target = RecordInitialization.Prepare(new GenericRecord { Id = Guid.NewGuid() }, layout);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < items.Length; i++)
                Assert.Equal(ListOutcome.Applied, target.ApplyListOp(sequenceField, target.HistoryFor(sequenceField).NextInitial(items[i])));
            Assert.Equal(count, target.Values[sequenceField.ToString()].GetArrayLength());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        _ = InsertAllocations(100);
        var small = InsertAllocations(500);
        var large = InsertAllocations(2000);
        var ratio = (double)large / small;
        Assert.True(ratio < 8.0, $"Expected linear allocation scaling for 4x inserts, got {ratio:0.00}x ({small:N0} -> {large:N0} bytes).");
    }

    [Fact]
    public async Task CommitTimesAreWholeMicrosecondsUtcAndRemainOrderedAcrossReopen()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(1)).AddTicks(19);
        var clock = new FixedClock(now);
        var record = new GenericRecord { Id = Guid.NewGuid() };
        for (var i = 0; i < 1001; i++) record.Values[(i + 10000).ToString()] = JsonSerializer.SerializeToElement(i + 1);
        var path = await PrepareEmptyStoreAsync();
        IReadOnlyList<RecordCommit> written;
        await using (var store = new Store(path, clock))
        {
            await store.ImportAsync([new(record, new Dictionary<int, int>())], Guid.NewGuid());
            written = await store.CommitsAsync();
            Assert.Equal(3, written.Count);
            Assert.All(written, c =>
            {
                Assert.Equal(TimeSpan.Zero, c.UtcTime.Offset);
                Assert.Equal(now.UtcTicks - now.UtcTicks % 10, c.UtcTime.Ticks);
            });
            Assert.Equal(new long[] { 0, 1, 2 }, written.Select(c => c.Counter).Order());
        }
        await using var reopened = new Store(path, clock);
        var loaded = await reopened.CommitsAsync();
        Assert.Equal(written.OrderBy(c => c.Id), loaded.OrderBy(c => c.Id));
    }

    [Fact]
    public async Task NativeBaselineRollsBackWhenPublicationFailsAndCanBeRetried()
    {
        var path = await PrepareEmptyStoreAsync();
        var record = new GenericRecord { Id = Guid.NewGuid() };
        var target = Guid.NewGuid();
        var initial = Enumerable.Repeat(target, 2501).ToArray();
        record.Values["1000"] = JsonSerializer.SerializeToElement(initial);
        var types = ImmutableDictionary<int, int>.Empty.Add(1000, 28);
        var coverage = NativeImportCoverage.Capture([new(record.Id, record.ClassId, null, 0)],
            ImmutableDictionary<int, ImmutableDictionary<int, int>>.Empty.Add(record.ClassId, types), "native import fixture");
        await using (var store = new Store(path))
        {
            using var connection = new SqliteConnection(RecordSqlite.ConnectionString(path));
            connection.Open();
            using var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER refuse_index BEFORE INSERT ON IncomingReferences
                BEGIN SELECT RAISE(ABORT, 'refuse publication'); END
                """;
            trigger.ExecuteNonQuery();
            await Assert.ThrowsAsync<SqliteException>(() => store.ImportNativeAsync([new(record, types)], Guid.NewGuid(), coverage));
            Assert.Empty(await store.CommitsAsync());
            trigger.CommandText = "DROP TRIGGER refuse_index";
            trigger.ExecuteNonQuery();
        }
        await using var reopened = new Store(path);
        await reopened.ImportNativeAsync([new(record, types)], Guid.NewGuid(), coverage);
        Assert.Equal(2, Assert.Single(await reopened.CommitsAsync()).ChangeCount);
        await reopened.RegenerateAsync();
        var restored = Assert.Single(await reopened.ReadAsync(), r => r.Id == record.Id);
        Assert.Equal(initial, reopened.Lists.Read(restored, 1000));
    }

    [Fact]
    public async Task PackedImportRefusesAMissingVectorBeforePublishing()
    {
        var first = new GenericRecord { Id = Guid.NewGuid() };
        var second = new GenericRecord { Id = Guid.NewGuid() };
        first.Values["1000"] = JsonSerializer.SerializeToElement(Array.Empty<Guid>());
        var types = ImmutableDictionary<int, int>.Empty.Add(1000, 28);
        var coverage = NativeImportCoverage.Capture([new(first.Id, 0, null, 0), new(second.Id, 0, null, 0)],
            ImmutableDictionary<int, ImmutableDictionary<int, int>>.Empty.Add(0, types), "native import fixture");
        await using var store = new Store(await PrepareEmptyStoreAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportNativeAsync(
            [new(first, types), new(second, types)], Guid.NewGuid(), coverage));
        Assert.Empty(await store.CommitsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(store.ReadAsync);
        second.Values["1000"] = first.Values["1000"];
        await store.ImportNativeAsync([new(first, types), new(second, types)], Guid.NewGuid(), coverage);
        Assert.Equal(3, (await store.ReadAsync()).Count);
    }

    [Fact]
    public async Task GranularImportRollsBackWhenPublicationFailsAndCanBeRetried()
    {
        var path = await PrepareEmptyStoreAsync();
        var target = new GenericRecord { Id = Guid.NewGuid() };
        var record = new GenericRecord { Id = Guid.NewGuid() };
        record.Values["1000"] = JsonSerializer.SerializeToElement(Enumerable.Repeat(target.Id, 501));
        var types = ImmutableDictionary<int, int>.Empty.Add(1000, 28);
        var coverage = NativeImportCoverage.Capture([new(record.Id, 0, null, 0), new(target.Id, 0, null, 0)],
            ImmutableDictionary<int, ImmutableDictionary<int, int>>.Empty.Add(0, types), "native import fixture");
        var records = new RecordImport[] { new(record, types), new(target, types) };
        using var connection = new SqliteConnection(RecordSqlite.ConnectionString(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER refuse_index BEFORE INSERT ON IncomingReferences
            BEGIN SELECT RAISE(ABORT, 'refuse publication'); END
            """;
        command.ExecuteNonQuery();

        Task Import(Store store) => store.ImportAsync(records, Guid.NewGuid(), coverage);

        await using (var store = new Store(path))
        {
            await Assert.ThrowsAsync<SqliteException>(() => Import(store));
            Assert.Empty(await store.CommitsAsync());
        }
        command.CommandText = "DROP TRIGGER refuse_index";
        command.ExecuteNonQuery();
        await using var reopened = new Store(path);
        await Import(reopened);
        Assert.Equal(2, (await reopened.CommitsAsync()).Count);
        Assert.Equal(501, reopened.Lists.Read(Assert.Single(await reopened.ReadAsync(), r => r.Id == record.Id), 1000).Count);
    }

    [Fact]
    public async Task ReadValuesAndCloneAreIsolatedAndRepeatedImportIsRefused()
    {
        var record = new GenericRecord { Id = Guid.NewGuid() };
        record.Values["name"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString());
        await using var store = new Store(await PrepareEmptyStoreAsync());
        await store.ImportAsync([new(record, new Dictionary<int, int>())], Guid.NewGuid());
        var original = LcmGraphReader.Canonical(Assert.Single(await store.ReadAsync()));
        Assert.Single(await store.ReadAsync()).Values.Clear();
        Assert.Equal(original, LcmGraphReader.Canonical(Assert.Single(await store.ReadAsync())));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ImportAsync([], Guid.NewGuid()));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("/absolute")]
    [InlineData("C:/absolute")]
    [InlineData("WritingSystemStore\\escape.ldml")]
    [InlineData("WritingSystemStore//escape.ldml")]
    public void ExportRefusesUnsafeResourcePaths(string relative) =>
        Assert.Throws<InvalidDataException>(() => LcmRecordBridge.ResourcePath(root.FullName, relative));

    [Fact]
    public void CanonicalGateDetectsChangedScalarAndMissingObject()
    {
        var original = new GenericRecord { Id = Guid.NewGuid() };
        original.Values["name"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString());
        var schema = JsonSerializer.SerializeToElement(new { fields = Array.Empty<object>() });
        var changed = (GenericRecord)original.Copy();
        changed.Values["name"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString());
        Assert.NotEmpty(GraphComparison.Differences([original], [changed], schema));
        Assert.NotEmpty(GraphComparison.Differences([original], [], schema));
        var clone = (GenericRecord)original.Copy();
        Assert.Empty(GraphComparison.Differences([original], [clone], schema));
    }

    [Fact]
    public void LinkedFilesExemptionDoesNotHideClearedOrMissingFields()
    {
        var original = new GenericRecord { Id = Guid.NewGuid(), ClassId = 6001 };
        var sourceRoot = root.Combine("before");
        var destinationRoot = root.Combine("after");
        original.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(sourceRoot, "LinkedFiles")));
        var schema = JsonSerializer.SerializeToElement(new { fields = new[] { new { id = 6001042, name = "LinkedFilesRootDir", owner = "LangProject", type = 15 } } });
        var changed = (GenericRecord)original.Copy();
        changed.Values.Remove("6001042");
        Assert.NotEmpty(GraphComparison.Differences([original], [changed], schema, sourceRoot, destinationRoot));
        changed.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(""));
        Assert.NotEmpty(GraphComparison.Differences([original], [changed], schema, sourceRoot, destinationRoot));
        changed.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(destinationRoot, "LinkedFiles")));
        Assert.Empty(GraphComparison.Differences([original], [changed], schema, sourceRoot, destinationRoot));
    }

    [Fact]
    public void StreamedCanonicalGateAcceptsAnExactOrProjectRelativeLinkedFilesRoot()
    {
        Directory.CreateDirectory(root.FullName);
        var canonical = root.Combine("source.jsonl");
        var sourceRoot = root.Combine("before");
        var destinationRoot = root.Combine("after");
        var original = new GenericRecord { Id = Guid.NewGuid(), ClassId = 6001 };
        original.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(sourceRoot, "LinkedFiles")));
        var schema = JsonSerializer.SerializeToElement(new { fields = new[] { new { id = 6001042, name = "LinkedFilesRootDir", owner = "LangProject", type = 15 } } });
        GraphComparison.WriteCanonical(canonical, [original]);

        GraphComparison.AssertCanonical(canonical, [original], schema, sourceRoot, destinationRoot);
        var changed = (GenericRecord)original.Copy();
        changed.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(destinationRoot, "LinkedFiles")));
        GraphComparison.AssertCanonical(canonical, [changed], schema, sourceRoot, destinationRoot);
        changed.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(destinationRoot, "Unrelated")));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            GraphComparison.AssertCanonical(canonical, [changed], schema, sourceRoot, destinationRoot));
    }

    [Fact]
    public void StreamedCanonicalGateAcceptsOnlyTheExactImportedLinkedFilesRoot()
    {
        Directory.CreateDirectory(root.FullName);
        var canonical = root.Combine("imported.jsonl");
        var sourceRoot = root.Combine("verify-source");
        var destinationRoot = root.Combine("restored");
        var importedRoot = root.Combine("import-source");
        var original = new GenericRecord { Id = Guid.NewGuid(), ClassId = 6001 };
        original.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(sourceRoot, "LinkedFiles")));
        var schema = JsonSerializer.SerializeToElement(new { fields = new[] { new { id = 6001042, name = "LinkedFilesRootDir", owner = "LangProject", type = 15 } } });
        GraphComparison.WriteCanonical(canonical, [original]);

        var changed = (GenericRecord)original.Copy();
        changed.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(Path.Combine(importedRoot, "LinkedFiles")));
        GraphComparison.AssertCanonical(canonical, [changed], schema, sourceRoot, destinationRoot, importedRoot);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            GraphComparison.AssertCanonical(canonical, [changed], schema, sourceRoot, destinationRoot));
        foreach (var rejected in new[]
        {
            Path.Combine(root.FullName, "other-source", "LinkedFiles"),
            Path.Combine(importedRoot, "Nested", "LinkedFiles"),
            Path.Combine(importedRoot, "LinkedFiles", "Sub"),
            importedRoot
        })
        {
            changed.Values["6001042"] = JsonSerializer.SerializeToElement(RawPath(rejected));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                GraphComparison.AssertCanonical(canonical, [changed], schema, sourceRoot, destinationRoot, importedRoot));
        }
    }

    private static object RawPath(string path) => new
    {
        text = path, utf16le = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(path))
    };

    [Fact]
    public void ResourcesAreDeduplicatedOutsideTheLogAndCorruptionIsRefused()
    {
        var database = Database;
        var content = new ResourceContentStore(database);
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64);
        var hash = content.Put(bytes);
        Assert.Equal(hash, content.Put(bytes));
        Assert.Equal(bytes, content.Read(hash));
        Assert.Single(Directory.GetFiles(database + ".resources"));
        File.WriteAllBytes(Path.Combine(database + ".resources", hash), []);
        Assert.Throws<InvalidDataException>(() => content.Read(hash));
        Assert.Throws<InvalidDataException>(() => content.Read("../escape"));
    }

    [Fact]
    public void PutRewritesADamagedExistingBlobInsteadOfFailingEveryRetry()
    {
        var content = new ResourceContentStore(Database);
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64);
        var hash = content.Put(bytes);
        var blob = Path.Combine(Database + ".resources", hash);
        foreach (var damaged in new byte[][] { [], bytes[..10], System.Security.Cryptography.RandomNumberGenerator.GetBytes(64) })
        {
            File.WriteAllBytes(blob, damaged);
            Assert.Equal(hash, content.Put(bytes));
            Assert.Equal(bytes, content.Read(hash));
            Assert.Single(Directory.GetFiles(Database + ".resources"));
        }
    }

    // Keeps the instant's offset as given, so a store that reads Ticks instead of UtcTicks is caught.
    private sealed class FixedClock(DateTimeOffset time) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => time;
    }

    public void Dispose()
    {
        TryDeleteDirectory(root.FullName);
        root.Dispose();
    }
}
