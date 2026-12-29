using System.IO.Compression;
using System.Text;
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

    /// <summary>
    /// Makes the content present and returns the reference to it. Content already stored intact is not written again.
    /// The file is written aside, flushed and renamed, so a job that names it never finds part of it.
    /// </summary>
    public static ProposalRevisionReference Write(MotifDatabase database, FrozenProposalRevision revision)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(revision);
        var reference = ProposalRevisionReference.Of(revision);
        var path = PathOf(database, reference);
        if (File.Exists(path) && ReadIntact(path, reference) is not null)
        {
            // A release spares a recently touched file, which covers the moment before the naming job is stored.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return reference;
        }
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                    gzip.Write(Encoding.UTF8.GetBytes(revision.ProposalJson));
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return reference;
    }

    /// <summary>Reads the named content, checking it against its digest.</summary>
    /// <exception cref="ProposalContentUnavailableException">The file is missing or does not hold that content.</exception>
    public static FrozenProposalRevision Read(MotifDatabase database, ProposalRevisionReference reference)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(reference);
        TestPoints.ProposalContentRead.Value?.Invoke();
        var path = PathOf(database, reference);
        if (!File.Exists(path)) throw ProposalContentUnavailableException.Missing(reference.ProposalId);
        return ReadIntact(path, reference) ?? throw ProposalContentUnavailableException.Damaged(reference.ProposalId);
    }

    private static FrozenProposalRevision? ReadIntact(string path, ProposalRevisionReference reference)
    {
        try
        {
            using var file = File.OpenRead(path);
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

    private static string PathOf(MotifDatabase database, ProposalRevisionReference reference)
    {
        var digest = reference.ContentSha256;
        // The digest becomes a file name, so a stored input cannot name a file outside the folder.
        if (digest is null || !digest.StartsWith(DigestPrefix, StringComparison.Ordinal) ||
            digest.Length != DigestPrefix.Length + 64 || !digest.AsSpan(DigestPrefix.Length).ContainsOnlyHexDigits())
            throw ProposalContentUnavailableException.Damaged(reference.ProposalId);
        return Path.Combine(MotifDataPaths.JobInputs(database.FullPath), digest[DigestPrefix.Length..] + Suffix);
    }

    private static bool ContainsOnlyHexDigits(this ReadOnlySpan<char> text)
    {
        foreach (var character in text)
            if (!char.IsAsciiHexDigitLower(character)) return false;
        return true;
    }
}
