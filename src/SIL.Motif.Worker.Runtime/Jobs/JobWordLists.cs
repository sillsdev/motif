using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>A word list a job reads from a file beside the project's store, named by its content digest.</summary>
/// <param name="Sha256">Lower-case hex SHA-256 of the file's compressed UTF-8 JSON array of words.</param>
/// <param name="Count">How many words the list holds.</param>
public sealed record JobWordList(
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("count")] int Count);

/// <summary>
/// Keeps word lists too large for a job's input document as files in a folder beside the project's store, so a long Trial
/// word list never pushes the job past its structured JSON bound.
/// </summary>
/// <remarks>
/// Files are content-addressed and shared by every job that names the same list. A file no remaining job names is
/// removed when archived jobs are purged, once it is older than <see cref="UnreferencedGrace"/>, so a list written
/// for a job still being created is never taken from under it.
/// </remarks>
public static class JobWordLists
{
    /// <summary>How long an unreferenced list file is kept, covering the moment between writing it and its job.</summary>
    public static readonly TimeSpan UnreferencedGrace = TimeSpan.FromHours(1);

    private const string Suffix = ".words.json.gz";

    /// <summary>The file name for a stored word list reference.</summary>
    internal static string FileName(JobWordList list) => list.Sha256 + Suffix;

    /// <summary>Writes the list, or refreshes the existing identical file, and returns the reference to it.</summary>
    public static JobWordList Store(MotifDatabase database, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(words);
        byte[] bytes;
        using (var output = new MemoryStream())
        {
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                JsonSerializer.Serialize(gzip, words);
            bytes = output.ToArray();
        }
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var directory = DirectoryOf(database);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, sha256 + Suffix);
        if (File.Exists(path))
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        else
        {
            var temporary = Path.Combine(directory, $"{sha256}.{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(temporary, bytes);
            try
            {
                File.Move(temporary, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(temporary);
            }
        }
        return new JobWordList(sha256, words.Count);
    }

    /// <summary>Reads a stored list, refusing one that is missing or no longer matches its reference.</summary>
    /// <exception cref="InvalidOperationException">The file is missing, altered, or not the named list.</exception>
    public static IReadOnlyList<string> Read(MotifDatabase database, JobWordList list)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(list);
        var path = Path.Combine(DirectoryOf(database), list.Sha256 + Suffix);
        if (!File.Exists(path))
            throw new InvalidOperationException($"The job's word list {list.Sha256} is no longer stored.");
        var bytes = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), list.Sha256, StringComparison.Ordinal))
            throw new InvalidOperationException($"The job's word list {list.Sha256} was altered after it was stored.");
        string[] words;
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            var jsonBytes = StoredPayload.DecompressBounded(gzip);
            words = JsonSerializer.Deserialize<string[]>(jsonBytes)
                ?? throw new InvalidOperationException($"The job's word list {list.Sha256} is not a list of words.");
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            throw new InvalidOperationException($"The job's word list {list.Sha256} is not a valid compressed list of words.", exception);
        }
        if (words.Length != list.Count)
            throw new InvalidOperationException(
                $"The job's word list {list.Sha256} holds {words.Length} words, not {list.Count}.");
        return words;
    }

    /// <summary>Deletes list files older than the grace period that no remaining job input names.</summary>
    /// <returns>The number of files removed.</returns>
    public static int RemoveUnreferenced(MotifDatabase database, IEnumerable<string> remainingInputs, DateTime nowUtc,
        IReadOnlySet<string>? allowed = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(remainingInputs);
        var removed = 0;
        foreach (var path in FindUnreferenced(DirectoryOf(database), remainingInputs, nowUtc))
        {
            if (allowed is not null && !allowed.Contains(path)) continue;
            try
            {
                File.Delete(path);
                removed++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>Lists <c>.job-inputs</c> files older than the grace period that no remaining job input names.</summary>
    internal static IReadOnlyList<string> Unretained(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction? transaction, string databasePath, DateTime nowUtc)
    {
        var directory = SIL.Motif.Host.MotifDataPaths.JobInputs(databasePath);
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            return [];
        var unconditional = new List<string>();
        var candidates = new List<(string Path, string Sha256)>();
        var remainingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            if (nowUtc - File.GetLastWriteTimeUtc(path) < UnreferencedGrace) continue;
            var name = Path.GetFileName(path);
            if (IsNamedByDigest(name))
            {
                var sha256 = name.Split('.')[0];
                candidates.Add((path, sha256));
                remainingKeys.Add(sha256);
            }
            else
            {
                unconditional.Add(path);
            }
        }
        if (remainingKeys.Count == 0) return unconditional;
        var keys = remainingKeys.ToList();
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='JobPayloads';";
            if (exists.ExecuteScalar() is not null)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT InputJson FROM JobPayloads;";
                using var reader = command.ExecuteReader();
                while (reader.Read() && keys.Count > 0)
                {
                    var input = reader.GetString(0);
                    for (var index = keys.Count - 1; index >= 0; index--)
                    {
                        if (!input.Contains(keys[index], StringComparison.Ordinal)) continue;
                        remainingKeys.Remove(keys[index]);
                        keys.RemoveAt(index);
                    }
                }
            }
        }
        foreach (var (path, sha256) in candidates)
            if (remainingKeys.Contains(sha256)) unconditional.Add(path);
        return unconditional;
    }

    private static IEnumerable<string> FindUnreferenced(string directory, IEnumerable<string> remainingInputs, DateTime nowUtc)
    {
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) yield break;
        var inputs = remainingInputs.ToArray();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            if (nowUtc - File.GetLastWriteTimeUtc(path) < UnreferencedGrace) continue;
            var name = Path.GetFileName(path);
            var sha256 = name.Split('.')[0];
            if (IsNamedByDigest(name) &&
                inputs.Any(input => input.Contains(sha256, StringComparison.Ordinal)))
                continue;
            yield return path;
        }
    }

    // The files a job input names by digest; anything else old in the folder is leftover.
    private static bool IsNamedByDigest(string name) => name.EndsWith(Suffix, StringComparison.Ordinal) ||
        name.EndsWith(".words.json", StringComparison.Ordinal) || ProposalContentStore.Owns(name);

    // One folder per store, because several projects' stores may share a parent folder.
    private static string DirectoryOf(MotifDatabase database) =>
        SIL.Motif.Host.MotifDataPaths.JobInputs(database.FullPath);
}
