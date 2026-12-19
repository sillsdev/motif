using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Reads and writes content-addressed Baseline word-identity catalogs shared across Trials.</summary>
/// <remarks>
/// Catalog digests hash the canonical uncompressed <c>MRIC</c> payload bytes, so identical word universes across
/// OSes share one digest.
/// </remarks>
internal static class ReviewInputCatalog
{
    internal const string FolderName = "catalogs";
    internal const string FileExtension = ".gz";
    internal const int MaxCompressedFileBytes = 128 * 1024 * 1024;
    internal const int MaxDecompressedBytes = 256 * 1024 * 1024;

    private static readonly byte[] Magic = "MRIC"u8.ToArray();
    private const byte FormatVersion = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions CaptureJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] TouchedPrefix = "{\"wordKey\":\""u8.ToArray();
    private static readonly byte[] TouchedSuffix = "\",\"source\":\"touched\"}"u8.ToArray();

    internal readonly record struct Entry(string WritingSystemId, string Word, string WordformId);

    internal static string DirectoryFor(string reviewInputsDirectory) =>
        Path.Combine(reviewInputsDirectory, FolderName);

    internal static string FilePath(string reviewInputsDirectory, string catalogSha256) =>
        Path.Combine(reviewInputsDirectory, FolderName, catalogSha256 + FileExtension);

    internal static bool IsHexDigest(string value) =>
        value.Length == 64 && value.All(char.IsAsciiHexDigitLower);

    internal static byte[] ReadBoundedFile(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.CanSeek && stream.Length > maxBytes)
            throw new InvalidDataException("The review input file exceeds the maximum allowed size.");
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (output.Length + read > maxBytes)
                throw new InvalidDataException("The review input file exceeds the maximum allowed size.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static void WriteAtomicFile(string destination, string temporary, byte[] bytes)
    {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        try { File.Move(temporary, destination, overwrite: false); }
        catch (IOException) when (File.Exists(destination)) { }
    }

    internal static byte[] CompressGZip(byte[] rawBytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(rawBytes, 0, rawBytes.Length);
        return output.ToArray();
    }

    internal static byte[] DecompressGZip(byte[] compressedBytes, int maxDecompressedBytes)
    {
        using var input = new MemoryStream(compressedBytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = gzip.Read(buffer)) != 0)
        {
            if (output.Length + read > maxDecompressedBytes)
                throw new InvalidDataException("The compressed review input payload exceeds the size limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static string IdentityWordKey(string writingSystemId, string wordformId)
    {
        var guid = CanonicalId.Parse(wordformId).ToGuid().ToString("D");
        return "sha256:" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(writingSystemId + "\0" + guid)));
    }

    internal static string OrdinaryCaseKey(string wordKey)
    {
        // Fast ASCII path avoids per-word anonymous-type JSON allocation across 280k cases.
        if (wordKey.Length == 71 && wordKey.StartsWith("sha256:", StringComparison.Ordinal))
        {
            Span<byte> json = stackalloc byte[TouchedPrefix.Length + 71 + TouchedSuffix.Length];
            TouchedPrefix.CopyTo(json);
            if (Encoding.UTF8.TryGetBytes(wordKey, json.Slice(TouchedPrefix.Length, 71), out var written) &&
                written == 71)
            {
                TouchedSuffix.CopyTo(json.Slice(TouchedPrefix.Length + 71));
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(json, hash);
                return "sha256:" + Convert.ToHexStringLower(hash);
            }
        }
        return CaptureHash(new { wordKey, source = "touched" });
    }

    internal static string MembershipCaseKey(string wordKey, string caseId) =>
        CaptureHash(new { wordKey, caseId });

    internal static bool IsCatalogEligible(ReviewPlannedCase item)
    {
        if (item.WritingSystemId is null || item.WordformId is null) return false;
        if (!CanonicalId.TryParse(item.WordformId, out var cid) || cid.Prefix.Length != 0 ||
            !string.Equals(CanonicalId.FromGuid(cid.ToGuid()).Value, item.WordformId, StringComparison.Ordinal))
            return false;
        var wordKey = IdentityWordKey(item.WritingSystemId, item.WordformId);
        if (!string.Equals(item.WordKey, wordKey, StringComparison.Ordinal)) return false;
        var caseKey = item.Memberships.Count > 0
            ? MembershipCaseKey(wordKey, item.Memberships[0].CaseId)
            : OrdinaryCaseKey(wordKey);
        return string.Equals(item.CaseKey, caseKey, StringComparison.Ordinal);
    }

    internal static bool IsStrictlySortedByCaseKey(IReadOnlyList<ReviewPlannedCase> cases)
    {
        for (var i = 1; i < cases.Count; i++)
            if (string.CompareOrdinal(cases[i - 1].CaseKey, cases[i].CaseKey) >= 0) return false;
        return true;
    }

    internal static string EnsureStored(string reviewInputsDirectory, IReadOnlyList<Entry> entries)
    {
        var payload = BuildPayload(entries);
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        var path = FilePath(reviewInputsDirectory, digest);
        if (!File.Exists(path))
        {
            var catalogDirectory = DirectoryFor(reviewInputsDirectory);
            Directory.CreateDirectory(catalogDirectory);
            var compressed = CompressGZip(payload);
            var temporary = Path.Combine(catalogDirectory, $"{digest}.{Guid.NewGuid():N}.tmp");
            try { WriteAtomicFile(path, temporary, compressed); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        var existing = ReadBoundedFile(path, MaxCompressedFileBytes);
        VerifyCatalogBytes(existing, digest);
        return digest;
    }

    internal static Entry[] Read(string reviewInputsDirectory, string catalogSha256)
    {
        if (!IsHexDigest(catalogSha256))
            throw new InvalidOperationException("The shared review input catalog reference is invalid.");
        var path = FilePath(reviewInputsDirectory, catalogSha256);
        if (!File.Exists(path))
            throw new InvalidOperationException($"The shared review input catalog '{catalogSha256}' is missing.");
        try
        {
            var compressed = ReadBoundedFile(path, MaxCompressedFileBytes);
            var payload = VerifyCatalogBytes(compressed, catalogSha256);
            return ParsePayload(payload);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException("The shared review input catalog is invalid.", exception);
        }
    }

    private static byte[] VerifyCatalogBytes(byte[] compressed, string expectedDigest)
    {
        var payload = DecompressGZip(compressed, MaxDecompressedBytes);
        if (compressed.Length < 18 ||
            BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(compressed.Length - 4)) != unchecked((uint)payload.Length))
            throw new InvalidDataException("The shared review input catalog is invalid.");
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(payload)), expectedDigest, StringComparison.Ordinal))
            throw new InvalidDataException("The shared review input catalog no longer matches its digest.");
        return payload;
    }

    private static byte[] BuildPayload(IReadOnlyList<Entry> entries)
    {
        var writingSystems = entries.Select(item => item.WritingSystemId).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var wsIndex = new Dictionary<string, int>(writingSystems.Length, StringComparer.Ordinal);
        for (var i = 0; i < writingSystems.Length; i++) wsIndex[writingSystems[i]] = i;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write7BitEncodedInt(writingSystems.Length);
        foreach (var ws in writingSystems) writer.Write(ws);
        writer.Write7BitEncodedInt(entries.Count);
        foreach (var entry in entries)
        {
            writer.Write7BitEncodedInt(wsIndex[entry.WritingSystemId]);
            writer.Write(entry.Word);
            writer.Write(CanonicalId.Parse(entry.WordformId).ToBytes());
        }
        writer.Flush();
        return stream.ToArray();
    }

    private static Entry[] ParsePayload(byte[] payload)
    {
        try
        {
            using var stream = new MemoryStream(payload);
            using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);
            Span<byte> magic = stackalloc byte[Magic.Length];
            if (reader.Read(magic) != Magic.Length || !magic.SequenceEqual(Magic))
                throw new InvalidOperationException("The shared review input catalog header is invalid.");
            if (reader.ReadByte() != FormatVersion)
                throw new InvalidOperationException("The shared review input catalog version is unsupported.");
            var wsCount = reader.Read7BitEncodedInt();
            if (wsCount < 0 || wsCount > stream.Length - stream.Position)
                throw new InvalidOperationException("The shared review input catalog is invalid.");
            var writingSystems = new string[wsCount];
            for (var i = 0; i < wsCount; i++) writingSystems[i] = reader.ReadString();
            var count = reader.Read7BitEncodedInt();
            if (count < 0 || (long)count * (1 + CanonicalId.ByteLength) > stream.Length - stream.Position)
                throw new InvalidOperationException("The shared review input catalog is invalid.");
            var entries = new Entry[count];
            Span<byte> idBytes = stackalloc byte[CanonicalId.ByteLength];
            for (var i = 0; i < count; i++)
            {
                var wsIdx = reader.Read7BitEncodedInt();
                if ((uint)wsIdx >= (uint)writingSystems.Length)
                    throw new InvalidOperationException("The shared review input catalog is invalid.");
                var word = reader.ReadString();
                if (reader.Read(idBytes) != CanonicalId.ByteLength)
                    throw new InvalidOperationException("The shared review input catalog is invalid.");
                var guid = Guid.ParseExact(Convert.ToHexStringLower(idBytes), "N");
                entries[i] = new Entry(writingSystems[wsIdx], word, CanonicalId.FromGuid(guid).Value);
            }
            if (stream.Position != stream.Length)
                throw new InvalidOperationException("The shared review input catalog contains trailing data.");
            return entries;
        }
        catch (Exception exception) when (exception is EndOfStreamException or FormatException or IOException)
        {
            throw new InvalidOperationException("The shared review input catalog is invalid.", exception);
        }
    }

    private static string CaptureHash<T>(T value) => "sha256:" + Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, CaptureJsonOptions)));
}
