using System.Buffers.Binary;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>Result of compressing legacy plain-JSON rows in <c>ProposalRevisions</c>.</summary>
public readonly record struct ProposalRevisionCompressionResult(int RowsCompressed, long BytesSaved);

/// <summary>Encodes and decodes <c>ProposalRevisions.ProposalJson</c> blobs using RFC 1952 gzip.</summary>
public static class ProposalRevisionStorage
{
    /// <summary>Maximum uncompressed size allowed when decoding a gzip revision (512 MiB).</summary>
    public const int MaxDecompressedBytes = 512 * 1024 * 1024;

    /// <summary>True when <paramref name="bytes"/> begins with the RFC 1952 gzip DEFLATE header (<c>1F 8B 08</c>).</summary>
    public static bool IsCompressed(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 3 && bytes[0] == 0x1F && bytes[1] == 0x8B && bytes[2] == 0x08;

    /// <summary>Wraps <paramref name="rawBytes"/> in a single gzip layer at <see cref="CompressionLevel.Fastest"/>.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> rawBytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(rawBytes);
        return output.ToArray();
    }

    /// <summary>
    /// Decodes a stored revision blob. Gzip blobs are decompressed up to <paramref name="maxBytes"/>;
    /// legacy plain-JSON (or non-gzip corrupt) blobs are returned unchanged.
    /// </summary>
    public static byte[] Decode(byte[] storedBytes, int maxBytes = MaxDecompressedBytes)
    {
        ArgumentNullException.ThrowIfNull(storedBytes);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (!IsCompressed(storedBytes)) return storedBytes;
        if (storedBytes.Length < 18)
            throw new InvalidDataException("Compressed Proposal revision is truncated.");
        using var input = new MemoryStream(storedBytes, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        var decoded = StoredPayload.DecompressBounded(gzip, maxBytes);
        // .NET's GZipStream can return EOF silently when a single-member trailer is truncated.
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(storedBytes.AsSpan(storedBytes.Length - 8, 4));
        var expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(storedBytes.AsSpan(storedBytes.Length - 4, 4));
        if (ComputeCrc32(decoded) != expectedCrc || unchecked((uint)decoded.Length) != expectedSize)
            throw new InvalidDataException("Compressed Proposal revision is truncated or corrupted.");
        return decoded;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    /// <summary>
    /// Returns a readable stream over the decoded revision bytes without requiring <paramref name="rawStream"/>
    /// to support seeking. Gzip streams are decompressed with a <paramref name="maxBytes"/> cap.
    /// </summary>
    public static Stream OpenDecodeStream(Stream rawStream, int maxBytes = MaxDecompressedBytes)
    {
        ArgumentNullException.ThrowIfNull(rawStream);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var header = new byte[3];
        var read = 0;
        while (read < header.Length)
        {
            var count = rawStream.Read(header, read, header.Length - read);
            if (count == 0) break;
            read += count;
        }
        var prefixed = new PrefixedStream(rawStream, header, read);
        if (read == 3 && IsCompressed(header))
            return new BoundedReadStream(new GZipStream(prefixed, CompressionMode.Decompress), maxBytes);
        return prefixed;
    }

    /// <summary>
    /// Compresses legacy plain-JSON rows in <c>ProposalRevisions</c> one row at a time, skipping rows that are
    /// already compressed or would not shrink. The caller holds the project's parse lease.
    /// </summary>
    public static ProposalRevisionCompressionResult CompressPlainRevisions(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var keys = new List<(string ProposalId, string IntentDigest)>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT ProposalId, IntentDigest FROM ProposalRevisions;";
            using var reader = list.ExecuteReader();
            while (reader.Read()) keys.Add((reader.GetString(0), reader.GetString(1)));
        }

        var compressedRows = 0;
        long bytesSaved = 0;
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = $id AND IntentDigest = $digest;";
        var selectId = select.Parameters.Add("$id", SqliteType.Text);
        var selectDigest = select.Parameters.Add("$digest", SqliteType.Text);

        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE ProposalRevisions SET ProposalJson = $bytes WHERE ProposalId = $id AND IntentDigest = $digest;";
        var updateId = update.Parameters.Add("$id", SqliteType.Text);
        var updateDigest = update.Parameters.Add("$digest", SqliteType.Text);
        var updateBytes = update.Parameters.Add("$bytes", SqliteType.Blob);

        foreach (var (proposalId, intentDigest) in keys)
        {
            selectId.Value = proposalId;
            selectDigest.Value = intentDigest;
            if (select.ExecuteScalar() is not byte[] raw || IsCompressed(raw)) continue;
            var compressed = Encode(raw);
            if (compressed.Length >= raw.Length) continue;
            updateId.Value = proposalId;
            updateDigest.Value = intentDigest;
            updateBytes.Value = compressed;
            update.ExecuteNonQuery();
            compressedRows++;
            bytesSaved += raw.Length - compressed.Length;
        }
        return new ProposalRevisionCompressionResult(compressedRows, bytesSaved);
    }

    private sealed class PrefixedStream(Stream inner, byte[] prefix, int prefixLength) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (_position < prefixLength)
            {
                var copy = Math.Min(buffer.Length, prefixLength - _position);
                prefix.AsSpan(_position, copy).CopyTo(buffer);
                _position += copy;
                return copy;
            }
            return inner.Read(buffer);
        }

        public override int ReadByte() =>
            _position < prefixLength ? prefix[_position++] : inner.ReadByte();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class BoundedReadStream(Stream inner, int maxBytes) : Stream
    {
        private long _totalRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            RecordBytes(read);
            return read;
        }

        public override int ReadByte()
        {
            var value = inner.ReadByte();
            if (value >= 0) RecordBytes(1);
            return value;
        }

        private void RecordBytes(int read)
        {
            _totalRead += read;
            if (_totalRead > maxBytes)
                throw new InvalidDataException($"Compressed payload exceeds the {maxBytes}-byte decompressed limit.");
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
