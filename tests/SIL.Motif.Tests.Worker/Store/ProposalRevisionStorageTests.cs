using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class ProposalRevisionStorageTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-rev-storage-");

    public ProposalRevisionStorageTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void IsCompressedDetectsOnlyRfc1952GzipHeader()
    {
        Assert.False(ProposalRevisionStorage.IsCompressed([]));
        Assert.False(ProposalRevisionStorage.IsCompressed([0x00]));
        Assert.False(ProposalRevisionStorage.IsCompressed([0xFF, 0xFE]));
        Assert.False(ProposalRevisionStorage.IsCompressed([0xC3, 0x28]));
        Assert.False(ProposalRevisionStorage.IsCompressed(Encoding.UTF8.GetBytes("{\"a\":1}")));
        Assert.False(ProposalRevisionStorage.IsCompressed([0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}']));
        Assert.False(ProposalRevisionStorage.IsCompressed(Encoding.UTF8.GetBytes("   {}")));
        Assert.False(ProposalRevisionStorage.IsCompressed([0x1F, 0x8B, 0x09]));
        Assert.True(ProposalRevisionStorage.IsCompressed(ProposalRevisionStorage.Encode(Encoding.UTF8.GetBytes("{}"))));
    }

    [Theory]
    [MemberData(nameof(RoundTripSamples))]
    public void EncodeDecodePreservesBytesVerbatim(byte[] raw)
    {
        var encoded = ProposalRevisionStorage.Encode(raw);
        if (raw.Length > 0) Assert.True(ProposalRevisionStorage.IsCompressed(encoded));
        Assert.Equal(raw, ProposalRevisionStorage.Decode(encoded));
    }

    public static TheoryData<byte[]> RoundTripSamples() => new()
    {
        Encoding.UTF8.GetBytes("{\"proposalId\":\"p1\"}"),
        Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"bom\":true}")).ToArray(),
        Encoding.UTF8.GetBytes("{\n  \"proposalId\": \"p1\",\n  \"operations\": []\n}\n"),
        Array.Empty<byte>(),
        new byte[] { 0xC3, 0x28 },
        new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02 },
    };

    [Fact]
    public void DecodePassesLegacyPlainJsonThroughAndRejectsCorruptOrOversizedGzip()
    {
        var plain = Encoding.UTF8.GetBytes("{\"legacy\":true}");
        Assert.Same(plain, ProposalRevisionStorage.Decode(plain));

        var corruptHeader = new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xDE, 0xAD };
        Assert.Throws<InvalidDataException>(() => ProposalRevisionStorage.Decode(corruptHeader));

        var big = Encoding.UTF8.GetBytes(new string('a', 4096));
        var encoded = ProposalRevisionStorage.Encode(big);
        var truncated = encoded[..^4];
        Assert.Throws<InvalidDataException>(() => ProposalRevisionStorage.Decode(truncated));
        var flipped = (byte[])encoded.Clone();
        flipped[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => ProposalRevisionStorage.Decode(flipped));
        Assert.Throws<InvalidDataException>(() => ProposalRevisionStorage.Decode(encoded, maxBytes: 1024));
    }

    [Fact]
    public void OpenDecodeStreamWorksOnNonSeekableOneByteReadsAndEnforcesLimit()
    {
        var raw = Encoding.UTF8.GetBytes("{\"hello\":\"" + new string('x', 500) + "\"}");
        var encoded = ProposalRevisionStorage.Encode(raw);

        using (var decodedPlain = ProposalRevisionStorage.OpenDecodeStream(new OneByteNonSeekableStream(raw)))
            Assert.Equal(raw, ReadAll(decodedPlain));

        using (var decodedGzip = ProposalRevisionStorage.OpenDecodeStream(new OneByteNonSeekableStream(encoded)))
            Assert.Equal(raw, ReadAll(decodedGzip));

        using var limited = ProposalRevisionStorage.OpenDecodeStream(new OneByteNonSeekableStream(encoded), maxBytes: 100);
        Assert.Throws<InvalidDataException>(() => ReadAll(limited));

        var corruptHeader = new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xDE, 0xAD };
        using (var corruptStream = ProposalRevisionStorage.OpenDecodeStream(new OneByteNonSeekableStream(corruptHeader)))
            Assert.Throws<InvalidDataException>(() => ReadAll(corruptStream));

        using (var truncatedStream = ProposalRevisionStorage.OpenDecodeStream(new OneByteNonSeekableStream(encoded[..^4])))
            Assert.Throws<InvalidDataException>(() => ReadAll(truncatedStream));

        var flipped = (byte[])encoded.Clone();
        flipped[^1] ^= 0xFF;
        using (var flippedStream = ProposalRevisionStorage.OpenDecodeStream(new OneByteNonSeekableStream(flipped)))
            Assert.Throws<InvalidDataException>(() => ReadAll(flippedStream));
    }

    [Fact]
    public void CompressPlainRevisionsSerializesPerRowWithImmediateTransaction()
    {
        var project = new ProjectLocator(Path.Combine(_root, "lock.fwdata"), "lock");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "lock.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var p1 = CanonicalId.Mint("proposal/").Value;
        var plainLarge = Encoding.UTF8.GetBytes("{\"operations\":[\"" + new string('a', 1024) + "\"]}");
        using (var seed = database.OpenConnection())
        using (var insert = seed.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'd1', 'proposed');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($id, 'd1', $b, '2026-12-01T00:00:00Z');
                """;
            insert.Parameters.AddWithValue("$id", p1);
            insert.Parameters.AddWithValue("$b", plainLarge);
            insert.ExecuteNonQuery();
        }

        using var writer = database.OpenConnection();
        using var tx = writer.BeginTransaction(deferred: false);
        using var backfill = database.OpenConnection();
        using (SqliteConnections.TemporaryBusyTimeout(backfill, SqliteConnections.NoWaitBusyTimeoutMilliseconds))
        {
            var busy = Assert.Throws<SqliteException>(() => ProposalRevisionStorage.CompressPlainRevisions(backfill));
            Assert.True(SqliteConnections.IsBusy(busy));
        }
        tx.Commit();
    }

    [Fact]
    public void CompressPlainRevisionsIsIdempotentAndSkipsAlreadyCompressedAndTinyRows()
    {
        var project = new ProjectLocator(Path.Combine(_root, "backfill.fwdata"), "backfill");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "backfill.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var plainLarge = Encoding.UTF8.GetBytes("{\"operations\":[\"" + new string('a', 1024) + "\"]}");
        var plainTiny = Encoding.UTF8.GetBytes("{}");
        var alreadyCompressed = ProposalRevisionStorage.Encode(plainLarge);
        var p1 = CanonicalId.Mint("proposal/").Value;
        var p2 = CanonicalId.Mint("proposal/").Value;
        var p3 = CanonicalId.Mint("proposal/").Value;

        using var connection = database.OpenConnection();
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($p1, 'd1', 'proposed');
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($p2, 'd2', 'proposed');
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($p3, 'd3', 'proposed');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($p1, 'd1', $b1, '2026-12-01T00:00:00Z');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($p2, 'd2', $b2, '2026-12-01T00:00:00Z');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($p3, 'd3', $b3, '2026-12-01T00:00:00Z');
                """;
            insert.Parameters.AddWithValue("$p1", p1);
            insert.Parameters.AddWithValue("$p2", p2);
            insert.Parameters.AddWithValue("$p3", p3);
            insert.Parameters.AddWithValue("$b1", plainLarge);
            insert.Parameters.AddWithValue("$b2", plainTiny);
            insert.Parameters.AddWithValue("$b3", alreadyCompressed);
            insert.ExecuteNonQuery();
        }

        var first = ProposalRevisionStorage.CompressPlainRevisions(connection);
        Assert.Equal(1, first.RowsCompressed);
        Assert.True(first.BytesSaved > 0);

        using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = $id;";
            check.Parameters.AddWithValue("$id", p1);
            var stored1 = (byte[])check.ExecuteScalar()!;
            Assert.True(ProposalRevisionStorage.IsCompressed(stored1));
            Assert.Equal(plainLarge, ProposalRevisionStorage.Decode(stored1));

            check.Parameters["$id"].Value = p2;
            var stored2 = (byte[])check.ExecuteScalar()!;
            Assert.False(ProposalRevisionStorage.IsCompressed(stored2));
            Assert.Equal(plainTiny, stored2);

            check.Parameters["$id"].Value = p3;
            Assert.Equal(alreadyCompressed, (byte[])check.ExecuteScalar()!);
        }

        var second = ProposalRevisionStorage.CompressPlainRevisions(connection);
        Assert.Equal(0, second.RowsCompressed);
        Assert.Equal(0, second.BytesSaved);
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private sealed class OneByteNonSeekableStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= data.Length || count == 0) return 0;
            buffer[offset] = data[_offset++];
            return 1;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
