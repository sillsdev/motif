using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>One file of a manifest set: where it is, how many rows and Reading copies it holds, and the hash of its bytes.</summary>
/// <param name="Kind">retired or added.</param>
/// <param name="Path">The file.</param>
/// <param name="Rows">Rows in the file.</param>
/// <param name="Readings">Reading copies across the rows.</param>
/// <param name="Sha256">The hash of the file's bytes, as <c>sha256:</c> and lower-case hex.</param>
public sealed record ReadingManifestFile(string Kind, string Path, long Rows, long Readings, string Sha256);

/// <summary>The sense-changes file of a manifest set; with no sense change there is no file, so path and digest are null.</summary>
/// <param name="Path">The file.</param>
/// <param name="Rows">Rows in the file.</param>
/// <param name="Pairs">Reading copies that changed only in sense resolution, across the rows.</param>
/// <param name="Digest">The hash of the file's bytes, as <c>sha256:</c> and lower-case hex.</param>
public sealed record ReadingSenseChangesFile(string? Path, long Rows, long Pairs, string? Digest);

/// <summary>The four manifest files of one Trial, as written.</summary>
/// <param name="Directory">The directory the files are in.</param>
/// <param name="Manifests">The retired and added manifests, in that order.</param>
/// <param name="Remapped">The remapped file.</param>
/// <param name="SenseChanges">The sense-changes file.</param>
public sealed record ReadingManifestSet(string Directory, IReadOnlyList<ReadingManifestFile> Manifests,
    ReadingRemappedManifest Remapped, ReadingSenseChangesFile SenseChanges);

/// <summary>Streams UTF-8 bytes to an inner stream while computing SHA-256 incrementally without buffering the whole file.</summary>
internal sealed class HashingWriteStream(Stream inner) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private string? _digest;

    public string CompleteDigest() =>
        _digest ??= "sha256:" + Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return;
        _hash.AppendData(buffer, offset, count);
        inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty) return;
        _hash.AppendData(buffer);
        inner.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
        _hash.AppendData([value]);
        inner.WriteByte(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
            inner.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Incrementally streams the four manifest files to temporary names with bounded memory and commits them atomically
/// (replacing old files only when all staged files are complete, and removing any stale sense-changes file when empty).
/// </summary>
internal sealed class ReadingManifestSetStream : IDisposable
{
    private const int BufferBytes = 1 << 16;
    private const int MaxMergeFanIn = 64;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string[] Names =
    [
        ReadingManifestFormat.RetiredFile,
        ReadingManifestFormat.AddedFile,
        ReadingManifestFormat.RemappedFile,
        ReadingManifestFormat.SenseChangesFile,
    ];

    private readonly string _directory;
    private readonly string _jobId;
    private readonly IReadOnlyDictionary<string, string>? _aliases;
    private readonly bool _keepCase;
    private readonly int _remappedSortLimit;
    private readonly string _prefix;
    private readonly string _backup;
    private readonly string _runPrefix;
    private readonly HashSet<string> _seenManifestWords = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenSenseWords = new(StringComparer.Ordinal);
    private readonly List<string> _remappedBuffer = [];
    private readonly List<string> _remappedSpillPaths = [];
    private int _nextSpillId;

    private HashingWriteStream? _retiredHash;
    private StreamWriter? _retiredWriter;
    private HashingWriteStream? _addedHash;
    private StreamWriter? _addedWriter;
    private HashingWriteStream? _senseHash;
    private StreamWriter? _senseWriter;

    private long _retiredRows;
    private long _retiredReadings;
    private long _addedRows;
    private long _addedReadings;
    private long _remappedRows;
    private long _remappedReadings;
    private long _senseRows;
    private long _sensePairs;
    private bool _disposed;

    internal ReadingManifestSetStream(string directory, string jobId, IReadOnlyDictionary<string, string>? aliases,
        bool keepCase, int remappedSortLimit = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(remappedSortLimit, 1);
        _directory = MachineScope.FullPath(directory);
        _jobId = jobId;
        _aliases = aliases;
        _keepCase = keepCase;
        _remappedSortLimit = remappedSortLimit;
        var token = Guid.NewGuid().ToString("N");
        _prefix = ".tmp-" + token + "-";
        _backup = ".bak-" + token + "-";
        _runPrefix = ".run-" + token + "-";

        Directory.CreateDirectory(_directory);
        try
        {
            (_retiredHash, _retiredWriter) = OpenWriter(StagedPath(Names[0]));
            (_addedHash, _addedWriter) = OpenWriter(StagedPath(Names[1]));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Appends one joined <see cref="ReadingDeltaForm"/> in NFC <see cref="StringComparer.Ordinal"/> order.</summary>
    internal void Add(ReadingDeltaForm form)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var manifestWord = _keepCase ? form.Word : ManifestWriter.ManifestWord(form.Word);

        if (!form.Classes.Contains(ReadingDeltaClasses.Rejected) && _seenManifestWords.Add(manifestWord))
        {
            WriteSide(_retiredWriter!, manifestWord, form.Retired, form.Added, isRetired: true, form.EntryMerges, ref _retiredRows, ref _retiredReadings);
            WriteSide(_addedWriter!, manifestWord, form.Added, form.Retired, isRetired: false, form.EntryMerges, ref _addedRows, ref _addedReadings);
        }

        if (form.SenseChanges is { Count: > 0 } senseChanges && _seenSenseWords.Add(manifestWord))
        {
            if (_senseWriter is null) (_senseHash, _senseWriter) = OpenWriter(StagedPath(Names[3]));
            foreach (var (before, after, count) in senseChanges)
            {
                _senseWriter.Write(ReadingManifestFormat.SenseChangeRow(manifestWord, before, after, count, _jobId, _aliases));
                _senseWriter.Write('\n');
                _senseRows++;
                _sensePairs += count;
            }
        }

        if (form.EntryMergedPairs.Count > 0)
        {
            foreach (var pair in form.EntryMergedPairs)
            {
                _remappedBuffer.Add(ReadingManifestFormat.RemappedRow(manifestWord, pair.Retired, pair.Added, pair.Count, _aliases));
                _remappedRows++;
                _remappedReadings += pair.Count;
                if (_remappedBuffer.Count >= _remappedSortLimit) SpillRemappedRun();
            }
        }
    }

    /// <summary>Finalizes all staged files, computes their digests, and swaps them atomically into the target directory.</summary>
    internal ReadingManifestSet Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var moved = new List<string>();
        var backed = new List<string>();
        try
        {
            var retiredSha = CloseAndDigest(ref _retiredWriter, ref _retiredHash)!;
            var addedSha = CloseAndDigest(ref _addedWriter, ref _addedHash)!;
            var senseSha = _senseRows > 0 ? CloseAndDigest(ref _senseWriter, ref _senseHash) : null;
            var remappedSha = WriteSortedRemapped();
            DeleteSpillFiles();

            var staged = Names.Where(name => File.Exists(StagedPath(name))).ToArray();
            var digests = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Names[0]] = retiredSha,
                [Names[1]] = addedSha,
                [Names[2]] = remappedSha,
            };
            if (senseSha is not null) digests[Names[3]] = senseSha;

            // Every old file leaves first, so a failed rename can put the whole old set back.
            foreach (var name in Names.Where(name => File.Exists(FinalPath(name))))
            {
                File.Move(FinalPath(name), BackupPath(name));
                backed.Add(name);
            }
            foreach (var name in staged)
            {
                File.Move(StagedPath(name), FinalPath(name));
                moved.Add(name);
            }

            return new ReadingManifestSet(
                _directory,
                [
                    new ReadingManifestFile("retired", FinalPath(Names[0]), _retiredRows, _retiredReadings, digests[Names[0]]),
                    new ReadingManifestFile("added", FinalPath(Names[1]), _addedRows, _addedReadings, digests[Names[1]]),
                ],
                new ReadingRemappedManifest(FinalPath(Names[2]), _remappedRows, _remappedReadings, digests[Names[2]]),
                _senseRows == 0
                    ? new ReadingSenseChangesFile(null, 0, 0, null)
                    : new ReadingSenseChangesFile(FinalPath(Names[3]), _senseRows, _sensePairs, digests[Names[3]]));
        }
        catch
        {
            foreach (var name in moved)
                if (File.Exists(FinalPath(name))) File.Delete(FinalPath(name));
            foreach (var name in backed)
                if (File.Exists(BackupPath(name))) File.Move(BackupPath(name), FinalPath(name), overwrite: true);
            backed.Clear();
            throw;
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseQuietly(ref _retiredWriter, ref _retiredHash);
        CloseQuietly(ref _addedWriter, ref _addedHash);
        CloseQuietly(ref _senseWriter, ref _senseHash);
        DeleteSpillFiles();
        foreach (var name in Names)
        {
            TryDelete(StagedPath(name));
            TryDelete(BackupPath(name));
        }
    }

    private void WriteSide(StreamWriter writer, string word,
        IReadOnlyList<(SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature, long Count)> side,
        IReadOnlyList<(SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature, long Count)> other,
        bool isRetired, EntryMergeMap? merges, ref long rows, ref long readings)
    {
        if (side.Count == 0) return;
        var ordered = side.Count == 1
            ? [side[0]]
            : side.OrderBy(item => ReadingManifestFormat.Key(item.Signature, _aliases), StringComparer.Ordinal).ToArray();
        var otherSignatures = other.Count == 0 ? [] : other.Select(item => item.Signature).ToArray();
        var classes = ReadingMechanisms.ClassifyWithChange([.. ordered.Select(item => item.Signature)], otherSignatures, isRetired, merges);
        for (var i = 0; i < ordered.Length; i++)
        {
            var (signature, count) = ordered[i];
            writer.Write(ReadingManifestFormat.Row(word, signature, count, _aliases, classes[i].Mechanism));
            writer.Write('\n');
            rows++;
            readings += count;
        }
    }

    private string NextSpillPath()
    {
        var path = Path.Combine(_directory, _runPrefix + _nextSpillId++ + ".jsonl");
        _remappedSpillPaths.Add(path);
        return path;
    }

    private void SpillRemappedRun()
    {
        _remappedBuffer.Sort(StringComparer.Ordinal);
        // Register before opening so Dispose cleans up even if creating or writing the spill fails mid-way.
        var path = NextSpillPath();
        using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes), Utf8NoBom, BufferBytes))
        {
            foreach (var row in _remappedBuffer)
            {
                writer.Write(row);
                writer.Write('\n');
            }
        }
        _remappedBuffer.Clear();
    }

    private string WriteSortedRemapped()
    {
        if (_remappedSpillPaths.Count > 0 && _remappedBuffer.Count > 0)
            SpillRemappedRun();

        while (_remappedSpillPaths.Count > MaxMergeFanIn)
        {
            var batch = _remappedSpillPaths.GetRange(0, MaxMergeFanIn);
            var mergedPath = NextSpillPath();
            using (var mergedWriter = new StreamWriter(new FileStream(mergedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes), Utf8NoBom, BufferBytes))
                MergeRunFiles(batch, mergedWriter);
            foreach (var path in batch)
            {
                TryDelete(path);
                _remappedSpillPaths.Remove(path);
            }
        }

        var (hash, writer) = OpenWriter(StagedPath(Names[2]));
        try
        {
            if (_remappedSpillPaths.Count == 0)
            {
                _remappedBuffer.Sort(StringComparer.Ordinal);
                foreach (var row in _remappedBuffer)
                {
                    writer.Write(row);
                    writer.Write('\n');
                }
                _remappedBuffer.Clear();
            }
            else
            {
                MergeRunFiles(_remappedSpillPaths, writer);
            }
            return CloseAndDigest(ref writer, ref hash)!;
        }
        finally
        {
            CloseQuietly(ref writer, ref hash);
        }
    }

    private static void MergeRunFiles(IReadOnlyList<string> inputs, StreamWriter output)
    {
        var readers = new List<StreamReader>(inputs.Count);
        try
        {
            var queue = new PriorityQueue<(string Line, int Source), string>(inputs.Count, StringComparer.Ordinal);
            for (var i = 0; i < inputs.Count; i++)
            {
                var reader = new StreamReader(new FileStream(inputs[i], FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes), Utf8NoBom, detectEncodingFromByteOrderMarks: false, BufferBytes);
                readers.Add(reader);
                if (reader.ReadLine() is { } line) queue.Enqueue((line, i), line);
            }
            while (queue.TryDequeue(out var item, out _))
            {
                output.Write(item.Line);
                output.Write('\n');
                if (readers[item.Source].ReadLine() is { } next)
                    queue.Enqueue((next, item.Source), next);
            }
        }
        finally
        {
            foreach (var reader in readers) reader.Dispose();
        }
    }

    private static (HashingWriteStream Hash, StreamWriter Writer) OpenWriter(string path)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes);
        var hash = new HashingWriteStream(file);
        var writer = new StreamWriter(hash, Utf8NoBom, BufferBytes, leaveOpen: true);
        return (hash, writer);
    }

    private static string? CloseAndDigest(ref StreamWriter? writer, ref HashingWriteStream? hash)
    {
        if (writer is null || hash is null) return null;
        writer.Flush();
        writer.Dispose();
        writer = null;
        var digest = hash.CompleteDigest();
        hash.Dispose();
        hash = null;
        return digest;
    }

    private static void CloseQuietly(ref StreamWriter? writer, ref HashingWriteStream? hash)
    {
        try { writer?.Dispose(); }
        catch (IOException) { }
        finally { writer = null; }
        try { hash?.Dispose(); }
        catch (IOException) { }
        finally { hash = null; }
    }

    private void DeleteSpillFiles()
    {
        foreach (var path in _remappedSpillPaths) TryDelete(path);
        _remappedSpillPaths.Clear();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private string StagedPath(string name) => Path.Combine(_directory, _prefix + name);
    private string BackupPath(string name) => Path.Combine(_directory, _backup + name);
    private string FinalPath(string name) => Path.Combine(_directory, name);
}

/// <summary>Writes the four manifest files together: under temporary names first, renamed only when all four are complete.</summary>
internal static class ReadingManifestSetWriter
{
    internal static ReadingManifestSet Write(string directory, IReadOnlyList<ReadingDeltaForm> forms, string jobId,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        using var stream = new ReadingManifestSetStream(directory, jobId, aliases, keepCase);
        foreach (var form in forms) stream.Add(form);
        return stream.Commit();
    }

    /// <summary>One row per sense change, the first case context of each word, in the word order the manifests use.</summary>
    internal static (IReadOnlyList<string> Rows, long Pairs) SenseChangeRows(IReadOnlyList<ReadingDeltaForm> forms, string jobId,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        var rows = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long pairs = 0;
        foreach (var form in forms.Where(form => form.SenseChanges is { Count: > 0 }))
        {
            var word = keepCase ? form.Word : ManifestWriter.ManifestWord(form.Word);
            if (!seen.Add(word)) continue;
            foreach (var (before, after, count) in form.SenseChanges!)
            {
                rows.Add(ReadingManifestFormat.SenseChangeRow(word, before, after, count, jobId, aliases));
                pairs += count;
            }
        }
        return (rows, pairs);
    }
}
