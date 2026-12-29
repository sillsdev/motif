using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// Keeps the Proposal content that jobs work on as one compressed file per content digest beside the project's store,
/// so every job that names the same content shares one copy.
/// </summary>
/// <remarks>
/// This is the one place that names, writes and reads those files. They are released with the other job input files:
/// a file no remaining job input names goes once it is older than <see cref="JobWordLists.UnreferencedGrace"/>.
/// </remarks>
public static class ProposalContentStore
{
    private const string Suffix = ".proposal.json.gz";
    private const string DigestPrefix = "sha256:";

    /// <summary>True for a file name this store wrote.</summary>
    internal static bool Owns(string fileName) => fileName.EndsWith(Suffix, StringComparison.Ordinal);

    /// <summary>Makes the content present and returns the reference to it.</summary>
    public static ProposalRevisionReference Write(MotifDatabase database, FrozenProposalRevision revision)
    {
        var prepared = Prepare(database, revision);
        prepared.Keep();
        return prepared.Reference;
    }

    /// <summary>Compresses the content ahead of time, so that keeping it under a lock only compares or writes bytes.</summary>
    public static PreparedProposalContent Prepare(MotifDatabase database, FrozenProposalRevision revision)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(revision);
        var reference = ProposalRevisionReference.Of(revision);
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(revision.ProposalJson));
        return new PreparedProposalContent(reference, PathOf(database.FullPath, reference), buffer.ToArray());
    }

    // Lets another process read, rewrite or replace the file while it is open here.
    internal static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>Reads the named content, checking it against its digest.</summary>
    /// <exception cref="ProposalContentUnavailableException">The file is missing or does not hold that content.</exception>
    public static FrozenProposalRevision Read(MotifDatabase database, ProposalRevisionReference reference)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(reference);
        TestPoints.ProposalContentRead.Value?.Invoke();
        var path = PathOf(database.FullPath, reference);
        if (!File.Exists(path)) throw ProposalContentUnavailableException.Missing(reference.ProposalId);
        return ReadIntact(path, reference) ?? throw ProposalContentUnavailableException.Damaged(reference.ProposalId);
    }

    private static FrozenProposalRevision? ReadIntact(string path, ProposalRevisionReference reference)
    {
        try
        {
            using var file = OpenShared(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            var bytes = StoredPayload.DecompressBounded(gzip);
            if (FrozenProposalRevision.Digest(bytes) != reference.ContentSha256) return null;
            var revision = FrozenProposalRevision.Create(Encoding.UTF8.GetString(bytes));
            return revision.ProposalId == reference.ProposalId && revision.IntentDigest == reference.IntentDigest
                ? revision : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or ContractParseException
            or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies the content that a copied store's completed Trials name from beside its source. A file the source no
    /// longer holds is left out, and the copy then reads that Trial as the source does.
    /// </summary>
    /// <param name="sourceStore">The store the copy was made from.</param>
    /// <param name="copiedStore">The copy, whose rows say what is needed.</param>
    /// <param name="destinationStore">Where the copy will stand, which decides the folder.</param>
    /// <param name="copying">Called with each target path before it is written.</param>
    public static void CopyForCompletedTrials(string sourceStore, string copiedStore, string destinationStore,
        Action<string> copying)
    {
        var inputs = new List<string>();
        using (var connection = new MotifSqliteConnection(
                   new SqliteConnectionStringBuilder { DataSource = copiedStore, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT InputJson FROM Jobs JOIN JobPayloads USING (JobId) " +
                "WHERE Kind = $kind AND Status = 'completed';";
            command.Parameters.AddWithValue("$kind", TrialJobHandler.TrialKind);
            using var reader = command.ExecuteReader();
            while (reader.Read()) inputs.Add(reader.GetString(0));
        }
        foreach (var reference in inputs.SelectMany(NamedBy).Distinct())
        {
            var from = PathOf(sourceStore, reference);
            var to = PathOf(destinationStore, reference);
            if (!File.Exists(from) || File.Exists(to)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            copying(to);
            using var source = OpenShared(from);
            using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
            source.CopyTo(target);
        }
    }

    // An input another build wrote, or one naming no usable digest, names no content this store holds.
    private static IEnumerable<ProposalRevisionReference> NamedBy(string inputJson)
    {
        TrialJobInput input;
        try { input = TrialJobInput.Parse(inputJson); }
        catch (Exception exception) when (exception is JsonException or InvalidDataException) { return []; }
        return (input.Prerequisites ?? []).Append(input.Proposal).OfType<ProposalRevisionReference>()
            .Where(reference => IsDigest(reference.ContentSha256));
    }

    // The digest becomes a file name, so a stored input cannot name a file outside the folder.
    private static bool IsDigest(string? digest) =>
        digest is not null && digest.StartsWith(DigestPrefix, StringComparison.Ordinal) &&
        digest.Length == DigestPrefix.Length + 64 && digest.AsSpan(DigestPrefix.Length).ContainsOnlyHexDigits();

    private static string PathOf(string storePath, ProposalRevisionReference reference)
    {
        var digest = reference.ContentSha256;
        if (!IsDigest(digest)) throw ProposalContentUnavailableException.Damaged(reference.ProposalId);
        return Path.Combine(MotifDataPaths.JobInputs(storePath), digest[DigestPrefix.Length..] + Suffix);
    }

    private static bool ContainsOnlyHexDigits(this ReadOnlySpan<char> text)
    {
        foreach (var character in text)
            if (!char.IsAsciiHexDigitLower(character)) return false;
        return true;
    }
}

/// <summary>One Proposal content ready to be stored: its reference and the exact bytes of its file.</summary>
public sealed class PreparedProposalContent
{
    private readonly string _path;
    private readonly byte[] _bytes;

    internal PreparedProposalContent(ProposalRevisionReference reference, string path, byte[] bytes) =>
        (Reference, _path, _bytes) = (reference, path, bytes);

    public ProposalRevisionReference Reference { get; }

    /// <summary>
    /// Makes the file present. It is written aside, flushed and renamed, so a job that names it never finds part of it.
    /// </summary>
    public void Keep()
    {
        if (IsStored())
        {
            Touch();
            return;
        }
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                output.Write(_bytes);
                output.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another writer of the same content got there first and holds its file open.
                if (!IsStored()) throw;
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private bool IsStored()
    {
        if (!File.Exists(_path)) return false;
        using var file = ProposalContentStore.OpenShared(_path);
        if (file.Length != _bytes.Length) return false;
        var stored = new byte[_bytes.Length];
        file.ReadExactly(stored);
        return stored.AsSpan().SequenceEqual(_bytes);
    }

    // A release spares a recently touched file, which covers the moment before the naming job is stored.
    private void Touch()
    {
        try
        {
            File.SetLastWriteTimeUtc(_path, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Harmless: the job's insert keeps the content again under the write lock, and no sweep drops a named file.
        }
    }
}
