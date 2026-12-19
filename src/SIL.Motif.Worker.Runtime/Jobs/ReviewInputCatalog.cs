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
    private const byte WordFormatVersion = 2;
    internal const int MinWordCatalogCount = 16;
    internal const byte WordKindUnresolved = 0;
    internal const byte WordKindScopedNullWs = 1;
    internal const byte WordKindScopedWs = 2;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal static readonly JsonSerializerOptions CaptureJsonOptions = new(JsonSerializerDefaults.Web);

    internal readonly record struct Entry(string WritingSystemId, string Word, string WordformId);
    internal readonly record struct WordEntry(byte Kind, string? WritingSystemId, string Word);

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

    internal static string OrdinaryCaseKey(string wordKey) =>
        CaptureHash(new { wordKey, source = "touched" });

    internal static string MembershipCaseKey(string wordKey, string caseId) =>
        CaptureHash(new { wordKey, caseId });

    internal static string UnresolvedWordKey(string word) =>
        CaptureHash(new { unresolved = word });

    internal static string NullWordformScopedWordKey(string? writingSystemId, string word) =>
        CaptureHash(new { writingSystemId, word });

    internal static string WordKeyFor(WordEntry entry) => entry.Kind switch
    {
        WordKindUnresolved => UnresolvedWordKey(entry.Word),
        WordKindScopedNullWs => NullWordformScopedWordKey(null, entry.Word),
        WordKindScopedWs => NullWordformScopedWordKey(entry.WritingSystemId, entry.Word),
        _ => throw new InvalidOperationException("The shared review input catalog entry kind is unsupported."),
    };

    internal static bool IsWordCatalogEligible(ReviewPlannedCase item, out WordEntry entry)
    {
        entry = default;
        if (item.WordformId is not null) return false;
        byte kind;
        string expectedWordKey;
        if (item.WritingSystemId is null)
        {
            if (string.Equals(item.WordKey, expectedWordKey = UnresolvedWordKey(item.Word), StringComparison.Ordinal))
                kind = WordKindUnresolved;
            else if (string.Equals(item.WordKey, expectedWordKey = NullWordformScopedWordKey(null, item.Word), StringComparison.Ordinal))
                kind = WordKindScopedNullWs;
            else
                return false;
        }
        else
        {
            expectedWordKey = NullWordformScopedWordKey(item.WritingSystemId, item.Word);
            if (!string.Equals(item.WordKey, expectedWordKey, StringComparison.Ordinal)) return false;
            kind = WordKindScopedWs;
        }
        var caseKey = item.Memberships.Count > 0
            ? MembershipCaseKey(expectedWordKey, item.Memberships[0].CaseId)
            : OrdinaryCaseKey(expectedWordKey);
        if (!string.Equals(item.CaseKey, caseKey, StringComparison.Ordinal)) return false;
        entry = new WordEntry(kind, item.WritingSystemId, item.Word);
        return true;
    }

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

    internal static string EnsureStored(string reviewInputsDirectory, IReadOnlyList<Entry> entries) =>
        EnsurePayloadStored(reviewInputsDirectory, BuildPayload(entries));

    internal static string EnsureWordsStored(string reviewInputsDirectory, IReadOnlyList<WordEntry> entries) =>
        EnsurePayloadStored(reviewInputsDirectory, BuildWordPayload(entries));

    private static string EnsurePayloadStored(string reviewInputsDirectory, byte[] payload)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(payload));
        var path = FilePath(reviewInputsDirectory, digest);
        if (File.Exists(path))
        {
            VerifyCatalogBytes(ReadBoundedFile(path, MaxCompressedFileBytes), digest);
            return digest;
        }
        var catalogDirectory = DirectoryFor(reviewInputsDirectory);
        Directory.CreateDirectory(catalogDirectory);
        var compressed = CompressGZip(payload);
        var temporary = Path.Combine(catalogDirectory, $"{digest}.{Guid.NewGuid():N}.tmp");
        try { WriteAtomicFile(path, temporary, compressed); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return digest;
    }

    internal static Entry[] Read(string reviewInputsDirectory, string catalogSha256) =>
        ReadCatalog(reviewInputsDirectory, catalogSha256, ParsePayload);

    internal static WordEntry[] ReadWords(string reviewInputsDirectory, string catalogSha256) =>
        ReadCatalog(reviewInputsDirectory, catalogSha256, ParseWordPayload);

    private static T ReadCatalog<T>(string reviewInputsDirectory, string catalogSha256, Func<byte[], T> parse)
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
            return parse(payload);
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

    private static byte[] BuildWordPayload(IReadOnlyList<WordEntry> entries)
    {
        var writingSystems = entries.Where(item => item.Kind == WordKindScopedWs)
            .Select(item => item.WritingSystemId!).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var wsIndex = new Dictionary<string, int>(writingSystems.Length, StringComparer.Ordinal);
        for (var i = 0; i < writingSystems.Length; i++) wsIndex[writingSystems[i]] = i;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(WordFormatVersion);
        writer.Write7BitEncodedInt(writingSystems.Length);
        foreach (var ws in writingSystems) writer.Write(ws);
        writer.Write7BitEncodedInt(entries.Count);
        foreach (var entry in entries)
        {
            writer.Write(entry.Kind);
            if (entry.Kind == WordKindScopedWs) writer.Write7BitEncodedInt(wsIndex[entry.WritingSystemId!]);
            writer.Write(entry.Word);
        }
        writer.Flush();
        return stream.ToArray();
    }

    private static WordEntry[] ParseWordPayload(byte[] payload)
    {
        try
        {
            using var stream = new MemoryStream(payload);
            using var reader = new BinaryReader(stream, StrictUtf8, leaveOpen: true);
            Span<byte> magic = stackalloc byte[Magic.Length];
            if (reader.Read(magic) != Magic.Length || !magic.SequenceEqual(Magic))
                throw new InvalidOperationException("The shared review input catalog header is invalid.");
            if (reader.ReadByte() != WordFormatVersion)
                throw new InvalidOperationException("The shared review input catalog version is unsupported.");
            var wsCount = reader.Read7BitEncodedInt();
            if (wsCount < 0 || wsCount > stream.Length - stream.Position)
                throw new InvalidOperationException("The shared review input catalog is invalid.");
            var writingSystems = new string[wsCount];
            for (var i = 0; i < wsCount; i++) writingSystems[i] = reader.ReadString();
            var count = reader.Read7BitEncodedInt();
            if (count < 0 || (long)count * 2 > stream.Length - stream.Position)
                throw new InvalidOperationException("The shared review input catalog is invalid.");
            var entries = new WordEntry[count];
            for (var i = 0; i < count; i++)
            {
                var kind = reader.ReadByte();
                string? ws = null;
                if (kind == WordKindScopedWs)
                {
                    var wsIdx = reader.Read7BitEncodedInt();
                    if ((uint)wsIdx >= (uint)writingSystems.Length)
                        throw new InvalidOperationException("The shared review input catalog is invalid.");
                    ws = writingSystems[wsIdx];
                }
                else if (kind is not (WordKindUnresolved or WordKindScopedNullWs))
                {
                    throw new InvalidOperationException("The shared review input catalog entry kind is unsupported.");
                }
                var word = reader.ReadString();
                entries[i] = new WordEntry(kind, ws, word);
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
