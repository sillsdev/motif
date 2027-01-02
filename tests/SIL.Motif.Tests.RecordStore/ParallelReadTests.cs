using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.RecordStore;
using Xunit;
using Store = SIL.Motif.RecordStore.RecordStore;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.RecordStore;

/// <summary>Parallel decoding and digesting return and refuse exactly what the sequential read did.</summary>
public sealed class ParallelReadTests(ParallelReadTests.StoreTemplates templates)
    : IClassFixture<ParallelReadTests.StoreTemplates>, IDisposable
{
    public sealed class StoreTemplates : IDisposable
    {
        private readonly string root = MachineScope.UniqueScratch("motif-parallel-template-");
        private readonly Lazy<Task<(string Path, Guid[] Ids)>> corrupt;
        private readonly Lazy<Task<EqualTemplate>> equal;
        private readonly Lazy<Task<FourHundredTemplate>> fourHundred;
        private readonly Lazy<Task<(string Path, Guid[] Ids)>> single;

        public StoreTemplates()
        {
            corrupt = new(BuildCorruptAsync);
            equal = new(BuildEqualAsync);
            fourHundred = new(BuildFourHundredAsync);
            single = new(BuildSingleAsync);
        }

        public Task<(string Path, Guid[] Ids)> GetCorruptAsync() => corrupt.Value;
        public Task<EqualTemplate> GetEqualAsync() => equal.Value;
        internal Task<FourHundredTemplate> GetFourHundredAsync() => fourHundred.Value;
        public Task<(string Path, Guid[] Ids)> GetSingleAsync() => single.Value;

        private async Task<(string Path, Guid[] Ids)> BuildCorruptAsync()
        {
            var path = await BuildSnapshotAsync("corrupt", 80, batchListEdits: true);
            await using var reader = new Store(path);
            var ids = (await reader.ReadAsync()).Select(r => r.Id).ToArray();
            return (path, ids);
        }

        private async Task<EqualTemplate> BuildEqualAsync()
        {
            var path = await BuildSnapshotAsync("equal", 300, batchListEdits: true);
            await using var sequential = new Store(path) { Workers = 1, DecodeChunkSize = 1_000_000 };
            var expected = await sequential.ReadAsync();
            var revision = (await sequential.ReferencesAsync()).Revision;
            return new EqualTemplate(
                path,
                expected.Select(r => r.Id).ToArray(),
                Items(expected),
                expected.Select(r => r.Lists.Count).ToArray(),
                revision);
        }

        private async Task<FourHundredTemplate> BuildFourHundredAsync()
        {
            // 120 records and 6 list commits give >=6 commits, 24 chunks of 5, and >1 batch of 64.
            var path = await BuildSnapshotAsync("four-hundred", 120, batchListEdits: false, listEdits: 6);
            await using var store = new Store(path) { Workers = 1 };
            var expected = await store.ScanHistoryAsync();
            return new FourHundredTemplate(path, expected);
        }

        private async Task<(string Path, Guid[] Ids)> BuildSingleAsync()
        {
            var path = await BuildSnapshotAsync("single", 1, batchListEdits: true);
            await using var sequential = new Store(path) { Workers = 1 };
            var ids = (await sequential.ReadAsync()).Select(r => r.Id).ToArray();
            return (path, ids);
        }

        private async Task<string> BuildSnapshotAsync(string name, int count, bool batchListEdits, int listEdits = 12)
        {
            var finalDir = Path.Combine(root, name);
            var stagingDir = finalDir + ".staging";
            QuiesceAndDelete(stagingDir);
            try
            {
                var stagedPath = await BuildAt(stagingDir, name, count, batchListEdits, listEdits);
                CheckpointSqlite(stagedPath);
                QuiesceAndDelete(finalDir);
                Directory.Move(stagingDir, finalDir);
                return Path.Combine(finalDir, Path.GetFileName(stagedPath));
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        public void Dispose() => TryDeleteDirectory(root);
    }

    public sealed record EqualTemplate(
        string Path,
        Guid[] Ids,
        byte[][] Items,
        int[] ListCounts,
        string Revision);

    internal sealed record FourHundredTemplate(
        string Path,
        ReplayState ExpectedScan);

    private const int ListField = 1000;
    private readonly string root = MachineScope.UniqueScratch("motif-parallel-read-");

    public void Dispose() => TryDeleteDirectory(root);

    private string CopyTemplate(string templatePath, string name)
    {
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, name + ".sqlite");
        TryQuiesce(destination);
        if (File.Exists(destination)) File.Delete(destination);
        TryDeleteOrphanSidecars(destination);
        File.Copy(templatePath, destination, overwrite: true);
        return destination;
    }

    private static void CheckpointSqlite(string path)
    {
        TryQuiesce(path);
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
        if (reader.Read() && (reader.GetInt64(0) != 0 || reader.GetInt64(1) > 0))
            throw new IOException("The record store WAL could not be fully checkpointed.");
    }

    private static void TryQuiesce(string path)
    {
        try { StoreFiles.Quiesce(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteOrphanSidecars(string path)
    {
        try { StoreFiles.DeleteOrphanSidecars(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void QuiesceDatabasesUnder(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            foreach (var pattern in new[] { "*.sqlite", "*.motif.db", "motif.db" })
                foreach (var db in Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories))
                    TryQuiesce(db);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void QuiesceAndDelete(string path)
    {
        QuiesceDatabasesUnder(path);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private static void TryDeleteDirectory(string path)
    {
        QuiesceDatabasesUnder(path);
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Plain, nested, text-shaped and list records; some lists are edited.</summary>
    private Task<string> Build(string name, int count = 300, bool batchListEdits = true) =>
        BuildAt(root, name, count, batchListEdits);

    private static async Task<string> BuildAt(
        string directory,
        string name,
        int count,
        bool batchListEdits = false,
        int listEdits = 12)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".sqlite");
        var random = new Random(7);
        var imports = new List<RecordImport>();
        for (var i = 0; i < count; i++)
        {
            var record = new GenericRecord { Id = Guid.NewGuid(), Kind = "test", ClassId = i % 7 };
            record.Values["name"] = JsonSerializer.SerializeToElement("name " + i);
            record.Values["n"] = JsonSerializer.SerializeToElement(i * 31);
            record.Values["ref"] = JsonSerializer.SerializeToElement(Guid.NewGuid());
            record.Values["nested"] = JsonSerializer.SerializeToElement(new { a = new { b = new[] { 1, 2, i } }, t = "x" + i % 11 });
            if (i % 9 == 0) record.Values["rich"] = JsonSerializer.SerializeToElement(new { text = "t" + i, utf16le = (string?)null });
            if (i % 4 == 0)
                record.Values[ListField.ToString()] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 3 + random.Next(5)).Select(_ => Guid.NewGuid()).ToArray());
            imports.Add(new(record, new Dictionary<int, int> { [ListField] = 27 }));
        }
        await using var store = new Store(path);
        await store.ImportAsync(imports, Guid.NewGuid());
        var lists = (await store.ReadAsync()).Where(r => r.Values.ContainsKey(ListField.ToString())).Take(listEdits).ToArray();
        if (batchListEdits)
        {
            var ops = lists.Select(record =>
                ListAuthoring.Insert(record, ListField, Guid.NewGuid(), Guid.NewGuid(), 1)).ToArray();
            if (ops.Length > 0)
                await store.CommitListOperationsAsync(ops, Guid.NewGuid());
        }
        else
        {
            foreach (var record in lists)
                await store.CommitListOperationsAsync([ListAuthoring.Insert(record, ListField, Guid.NewGuid(), Guid.NewGuid(), 1)], Guid.NewGuid());
        }
        return path;
    }

    private static byte[][] Items(IEnumerable<GenericRecord> records) => records.Select(Store.SnapshotItem).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task EveryWorkerCountReadsTheSameRecordsInTheSameOrderAndVerifiesTheSameDigest(int workers)
    {
        var expected = await templates.GetEqualAsync();
        var path = CopyTemplate(expected.Path, $"equal-{workers}");
        await using var store = new Store(path) { Workers = workers, DecodeChunkSize = 7, CertifiedAcquisitionAllowed = false };
        // ReadAsync verifies the state row's digest, written by the sequential import path, against the fused one.
        var actual = await store.ReadAsync();
        Assert.Equal(expected.Ids, actual.Select(r => r.Id));
        Assert.Equal(expected.Items, Items(actual));
        Assert.Equal(expected.ListCounts, actual.Select(r => r.Lists.Count));
        Assert.Contains(actual, r => r.Lists.Any(l => l.Value.Ops.Count > 0));
        var point = await store.ReferencesAsync();
        Assert.Equal(expected.Revision, point.Revision);
        Assert.Equal(actual.Count * 2, store.SnapshotsDecoded);
    }

    [Fact]
    public void PartialDigestsCombineToTheSequentialDigest()
    {
        var random = new Random(3);
        var items = Enumerable.Range(0, 500).Select(_ => random.GetItems<byte>(Enumerable.Range(0, 255).Select(x => (byte)x).ToArray(), 1 + random.Next(80))).ToArray();
        var whole = new SetDigest();
        foreach (var item in items) whole = whole.Add(item);
        foreach (var parts in new[] { 1, 2, 3, 8, 500 })
        {
            var sum = new SetDigest();
            for (var part = 0; part < parts; part++)
            {
                var partial = new SetDigest();
                for (var i = part; i < items.Length; i += parts) partial = partial.Add(items[i]);
                sum = sum.Combine(partial);
            }
            Assert.Equal(whole, sum);
            Assert.Equal(whole.Final("x"), sum.Final("x"));
        }
        var edited = whole.Remove(items[0]).Add([1, 2, 3]);
        var rebuilt = new SetDigest();
        foreach (var item in items.Skip(1)) rebuilt = rebuilt.Add(item);
        Assert.Equal(edited, rebuilt.Add([1, 2, 3]));
    }

    private static void Tamper(string path, Action<SqliteCommand> change)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=OFF";
        command.ExecuteNonQuery();
        change(command);
    }

    private static async Task<(Type, string)> Refusal(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(action);
        return (error.GetType(), error.Message);
    }

    [Theory]
    [InlineData("snapshot-version", "Unknown record codec version.")]
    [InlineData("snapshot-digest", "The snapshot projection is corrupt; regenerate it from history before use.")]
    [InlineData("replay-digest", "History is corrupt; the existing snapshot projection has been preserved.")]
    [InlineData("change-row", "History is corrupt; the existing snapshot projection has been preserved.")]
    [InlineData("two-snapshots", "Truncated record payload.")]
    public async Task ACorruptedTableIsRefusedWithTheErrorTheSequentialReadGave(string kind, string message)
    {
        var (templatePath, ids) = await templates.GetCorruptAsync();
        var path = CopyTemplate(templatePath, $"corrupt-{kind}");
        Tamper(path, command =>
        {
            switch (kind)
            {
                case "snapshot-version":
                    command.CommandText = "UPDATE Snapshots SET Entity = x'04' || substr(Entity, 2) WHERE rowid = (SELECT max(rowid) FROM Snapshots)";
                    break;
                case "snapshot-digest":
                    command.CommandText = "UPDATE RecordStoreState SET SnapshotDigest='" + new string('0', 64) + "'";
                    break;
                case "replay-digest":
                    command.CommandText = "UPDATE RecordStoreState SET ReplayDigest='" + new string('0', 64) + "'";
                    break;
                case "change-row":
                    command.CommandText = "UPDATE ChangeEntities SET Change = x'ff' WHERE rowid = (SELECT max(rowid) FROM ChangeEntities)";
                    break;
                default:
                    // An early truncation and a later bad version: the sequential read meets the truncation first.
                    command.CommandText = $"""
                        UPDATE Snapshots SET Entity = substr(Entity, 1, 3) WHERE EntityId = x'{ids[2].ToString("N")}';
                        UPDATE Snapshots SET Entity = x'04' || substr(Entity, 2) WHERE EntityId = x'{ids[^3].ToString("N")}'
                        """;
                    break;
            }
            command.ExecuteNonQuery();
        });
        var results = new List<(Type, string)>();
        foreach (var workers in new[] { 1, 4, 8 })
        {
            await using var store = new Store(path) { Workers = workers, DecodeChunkSize = 3 };
            results.Add(await Refusal(kind is "replay-digest" or "change-row" ? () => store.RegenerateAsync() : () => store.ReadAsync()));
        }
        // Type and message are those the code gave before parallel decoding.
        Assert.All(results, result => Assert.Equal((typeof(InvalidDataException), message), result));
    }

    [Fact]
    public async Task TheReplayScanAgreesAtEveryWorkerCountAndBatchSize()
    {
        var template = await templates.GetFourHundredAsync();
        var path = CopyTemplate(template.Path, "replay");
        var expected = template.ExpectedScan;
        await using var store = new Store(path);
        var state = (await store.ReferencesAsync()).Revision;
        foreach (var workers in new[] { 1, 2, 4, 8 })
        foreach (var batch in new[] { 1, 5, 64, 100_000 })
        {
            store.Workers = workers;
            var scan = await store.ScanHistoryAsync(batch);
            Assert.Equal(expected.Final(), scan.Final());
            Assert.Equal(expected.Digest, scan.Digest);
            Assert.True(expected.Commits.SetEquals(scan.Commits));
        }
        Assert.NotEmpty(state);
    }

    [Fact]
    public async Task ABadCommitInALateRangeIsReportedAsTheSequentialScanReportsIt()
    {
        var template = await templates.GetFourHundredAsync();
        var path = CopyTemplate(template.Path, "badcommit");
        Tamper(path, command =>
        {
            command.CommandText = "SELECT count(*) FROM Commits";
            var commits = (long)command.ExecuteScalar()!;
            Assert.True(commits >= 6);
            // Two failures of different kinds: the lower rowid's wins on every worker count.
            command.CommandText = $"""
                UPDATE Commits SET Id = x'abcd' WHERE rowid = (SELECT rowid FROM Commits ORDER BY rowid LIMIT 1 OFFSET {commits - 3});
                UPDATE Commits SET Id = 'text' WHERE rowid = (SELECT max(rowid) FROM Commits)
                """;
            command.ExecuteNonQuery();
        });
        await using var store = new Store(path);
        var results = new List<(Type, string)>();
        foreach (var workers in new[] { 1, 2, 4, 8 })
        {
            store.Workers = workers;
            results.Add(await Refusal(() => store.ScanHistoryAsync(batchRows: 1)));
        }
        Assert.All(results, result => Assert.Equal(results[0], result));
        Assert.Equal(typeof(ArgumentException), results[0].Item1);
    }

    [Fact]
    public async Task CancellingMidDecodeThrowsAndLeavesTheHandleReusable()
    {
        var template = await templates.GetFourHundredAsync();
        var path = CopyTemplate(template.Path, "cancel-decode");
        await using var store = new Store(path) { Workers = 4, DecodeChunkSize = 5, CertifiedAcquisitionAllowed = false };
        using var cancel = new CancellationTokenSource();
        store.DecodeChunkStarted = chunk => { if (chunk == 6) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.VerifiedPointAsync(cancel.Token));
        Assert.Equal(0, store.PointAcquisitions);
        store.DecodeChunkStarted = null;
        var index = await store.ReferencesAsync();
        Assert.Equal(1, store.PointAcquisitions);
        Assert.NotEmpty(index.Revision);
    }

    [Fact]
    public async Task CancellingMidScanThrows()
    {
        var template = await templates.GetFourHundredAsync();
        var path = CopyTemplate(template.Path, "cancel-scan");
        foreach (var workers in new[] { 1, 4 })
        {
            await using var store = new Store(path) { Workers = workers };
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ScanHistoryAsync(batchRows: 3, cancel.Token,
                (table, batch) => { if (table == "ChangeEntities" && batch == 4) cancel.Cancel(); }));
            Assert.Equal(template.ExpectedScan.Final(), (await store.ScanHistoryAsync(1)).Final());
        }
    }

    [Fact]
    public async Task ASecondReferencesCallOnTheSameHandleDoesNotDecodeAgainButAnotherHandlesWriteDoes()
    {
        var path = await Build("reuse", 200);
        await using var store = new Store(path) { CertifiedAcquisitionAllowed = false };
        var first = await store.ReferencesAsync();
        var decoded = store.SnapshotsDecoded;
        Assert.True(decoded > 0);
        Assert.Equal(1, store.PointAcquisitions);
        for (var n = 0; n < 3; n++)
        {
            Assert.Equal(first.Revision, (await store.ReferencesAsync()).Revision);
            Assert.Equal(first.Revision, (await store.ReferencesAsync(new ReferenceEvidence(first.Revision, "a", "h", "p", []))).Revision);
        }
        Assert.Equal(decoded, store.SnapshotsDecoded);
        Assert.Equal(1, store.PointAcquisitions);
        // Neither a local write nor another handle's write leaves a reusable point.
        var target = (await store.ReadAsync()).First(r => r.Values.ContainsKey(ListField.ToString()));
        await store.CommitListOperationsAsync([ListAuthoring.Insert(target, ListField, Guid.NewGuid(), Guid.NewGuid(), 0)], Guid.NewGuid());
        var second = await store.ReferencesAsync();
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Equal(2, store.PointAcquisitions);
        await using (var other = new Store(path))
        {
            var again = (await other.ReadAsync()).First(r => r.Id == target.Id);
            await other.CommitListOperationsAsync([ListAuthoring.Insert(again, ListField, Guid.NewGuid(), Guid.NewGuid(), 0)], Guid.NewGuid());
        }
        var before = store.SnapshotsDecoded;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => store.ReferencesAsync());
        Assert.Equal(before, store.SnapshotsDecoded);
        await using var fresh = new Store(path);
        Assert.NotEqual(second.Revision, (await fresh.ReferencesAsync()).Revision);
    }

    [Fact]
    public async Task ContentLookupsAndTheCodecAreSafeFromManyThreads()
    {
        var path = await Build("threads", 150);
        // Every stored snapshot, decoded once on one thread and then by many threads sharing one content cache.
        var blobs = new List<byte[]>();
        var rows = new List<ContentRow>();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Entity FROM Snapshots";
            using (var reader = command.ExecuteReader()) while (reader.Read()) blobs.Add((byte[])reader[0]);
            command.CommandText = "SELECT Id, Data FROM RecordContent";
            using (var reader = command.ExecuteReader()) while (reader.Read()) rows.Add(new ContentRow { Id = (int)reader.GetInt64(0), Data = (byte[])reader[1] });
        }
        var reference = new RecordContent();
        reference.Load(rows.Select(r => new ContentRow { Id = r.Id, Data = r.Data }).ToArray());
        var expected = new RecordCodec(reference);
        var wanted = blobs.Select(blob => Store.SnapshotItem((GenericRecord)expected.Snapshot(blob))).ToArray();
        var shared = new RecordContent();
        shared.Load(rows);
        var codec = new RecordCodec(shared);
        var seen = new ConcurrentDictionary<int, JsonElement>();
        var failures = new ConcurrentQueue<string>();
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 16 }, thread =>
        {
            var random = new Random(thread);
            for (var round = 0; round < 3; round++)
            for (var n = 0; n < blobs.Count; n++)
            {
                var index = (n * 7 + thread * 13 + round) % blobs.Count;
                var record = (GenericRecord)codec.Snapshot(blobs[index]);
                if (!Store.SnapshotItem(record).AsSpan().SequenceEqual(wanted[index])) failures.Enqueue("record " + index);
                var id = rows[random.Next(rows.Count)].Id;
                var value = shared.Get(id);
                if (!seen.GetOrAdd(id, value).Equals(value)) failures.Enqueue("content " + id + " decoded to two elements");
            }
        });
        Assert.Empty(failures);
        // Every decoded row is counted once however many threads raced to decode it.
        Assert.True(shared.DecodedCount <= rows.Count);
    }

    [Fact]
    public async Task AFailureFollowedByCancellationThrowsCancellationOrTheFailureNeverAnAggregate()
    {
        var path = await Build("fail-cancel", 40);
        Guid[] ids;
        await using (var reader = new Store(path)) ids = (await reader.ReadAsync()).Select(r => r.Id).ToArray();
        Tamper(path, command =>
        {
            command.CommandText = $"UPDATE Snapshots SET Entity = x'04' || substr(Entity, 2) WHERE EntityId = x'{ids[7].ToString("N")}'";
            command.ExecuteNonQuery();
        });
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await using var store = new Store(path) { Workers = 4, DecodeChunkSize = 2, CertifiedAcquisitionAllowed = false };
            using var cancel = new CancellationTokenSource();
            using var failed = new ManualResetEventSlim();
            using var cancelled = new ManualResetEventSlim();
            store.DecodeChunkStarted = chunk =>
            {
                if (chunk == 3)
                {
                    failed.Set();
                    _ = cancelled.Wait(Wait.Scaled(TimeSpan.FromSeconds(3)));
                }
                if (chunk == 0)
                {
                    try
                    {
                        _ = failed.Wait(Wait.Scaled(TimeSpan.FromSeconds(3)));
                        cancel.Cancel();
                    }
                    finally { cancelled.Set(); }
                }
            };
            var error = await Assert.ThrowsAnyAsync<Exception>(() => store.VerifiedPointAsync(cancel.Token));
            Assert.True(error is OperationCanceledException || error is InvalidDataException, error.GetType() + ": " + error.Message);
        }
    }

    [Theory]
    [InlineData(0, 4, 1024)]
    [InlineData(1, 4, 1024)]
    [InlineData(1, 4, 1)]
    [InlineData(3, 8, 1000)]
    public async Task EmptySingleAndShortStoresReadAndVerifyAtSeveralWorkers(int count, int workers, int chunk)
    {
        string path;
        Guid[] expectedIds;
        if (count == 1)
        {
            var single = await templates.GetSingleAsync();
            path = CopyTemplate(single.Path, $"small-{count}-{workers}-{chunk}");
            expectedIds = single.Ids;
        }
        else
        {
            path = await Build($"small-{count}-{workers}-{chunk}", count);
            if (count == 0) expectedIds = [];
            else
            {
                await using var sequential = new Store(path) { Workers = 1 };
                expectedIds = (await sequential.ReadAsync()).Select(r => r.Id).ToArray();
            }
        }
        await using var store = new Store(path) { Workers = workers, DecodeChunkSize = chunk };
        var records = await store.ReadAsync();
        Assert.Equal(count, records.Count);
        Assert.Equal(expectedIds, records.Select(r => r.Id));
        Assert.NotEmpty((await store.ReferencesAsync()).Revision);
    }
}
