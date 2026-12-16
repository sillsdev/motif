using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>One folder beside a project's store: what it holds and what a prune frees (or would free) from it.</summary>
/// <param name="Folder">The folder's suffix after the store's name, such as <c>review-readings</c>.</param>
/// <param name="Files">The files it holds before the prune.</param>
/// <param name="Bytes">The bytes it holds before the prune.</param>
/// <param name="BytesFreed">The bytes nothing referenced that the prune removes, or for a Plan would remove.</param>
public sealed record ProjectFolderUsage(string Folder, int Files, long Bytes, long BytesFreed);

/// <summary>
/// The folders beside a project's store that hold derived evidence: Trial exports, the review evidence, inputs and
/// before-states, the retained review readings and the job word lists. Each file is named by a digest or an id that a
/// stored row cites, so what no row cites is unreferenced.
/// </summary>
public static class ProjectSidecarFolders
{
    /// <summary>The age below which an unreferenced file stays, because its writer may not have recorded it yet.</summary>
    public static readonly TimeSpan UnreferencedAge = TimeSpan.FromHours(1);

    private static readonly string[] Folders =
        ["trial-exports", "review-evidence", "review-inputs", "review-before", "review-readings", "job-inputs"];

    private static readonly Regex Digest = new("(?<![0-9a-zA-Z])[0-9a-f]{64}(?![0-9a-zA-Z])", RegexOptions.Compiled);

    private static string FolderOf(string databasePath, string name) => Path.GetFullPath(databasePath) + "." + name;

    /// <summary>Lists, as in a Plan, the review reading folders and job word lists that no stored row names; deletes nothing.</summary>
    public static IReadOnlyList<string> Unreferenced(SqliteConnection connection, SqliteTransaction? transaction, string databasePath)
    {
        var doomed = new List<string>();
        var now = DateTime.UtcNow;
        var readings = FolderOf(databasePath, "review-readings");
        if (IsPlainFolder(readings))
        {
            var kept = new HashSet<string>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT ReportId FROM ReviewReports WHERE DetailAvailable <> 0;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    kept.Add(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reader.GetString(0)))));
            }
            foreach (var directory in SafeEnumerate(() => Directory.EnumerateDirectories(readings)))
                if (!kept.Contains(Path.GetFileName(directory)) && !IsLink(directory) &&
                    now - NewestWrite(directory) >= UnreferencedAge)
                    doomed.Add(directory);
        }
        var inputs = FolderOf(databasePath, "job-inputs");
        if (IsPlainFolder(inputs))
        {
            var files = SafeEnumerate(() => Directory.EnumerateFiles(inputs))
                .Where(path => now - File.GetLastWriteTimeUtc(path) >= UnreferencedAge).ToArray();
            if (files.Length > 0)
            {
                var named = new HashSet<string>(StringComparer.Ordinal);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT InputJson FROM JobPayloads;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    foreach (Match match in Digest.Matches(reader.GetString(0))) named.Add(match.Value);
                foreach (var path in files)
                {
                    var name = Path.GetFileName(path);
                    var key = name.Split('.')[0];
                    var isList = name.EndsWith(".words.json", StringComparison.Ordinal);
                    // A leftover temporary file never names a list a job needs.
                    if (isList ? !named.Contains(key) : name.EndsWith(".tmp", StringComparison.Ordinal)) doomed.Add(path);
                }
            }
        }
        return doomed;
    }

    /// <summary>Removes what <see cref="Unreferenced"/> lists, only those in <paramref name="allowed"/> when given.</summary>
    public static void Sweep(MotifDatabase database, IReadOnlySet<string>? allowed)
    {
        IReadOnlyList<string> doomed;
        using (var connection = database.OpenConnection()) doomed = Unreferenced(connection, null, database.FullPath);
        foreach (var path in doomed.Where(path => allowed is null || allowed.Contains(path)))
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>What each folder holds now; <paramref name="planned"/> are the paths a prune removes, counted as freed.</summary>
    public static IReadOnlyList<ProjectFolderUsage> Measure(string databasePath, IEnumerable<string> planned)
    {
        var plan = planned.Select(Path.GetFullPath).ToArray();
        var usage = new List<ProjectFolderUsage>();
        foreach (var name in Folders)
        {
            var folder = FolderOf(databasePath, name);
            if (!IsPlainFolder(folder)) continue;
            var files = 0;
            long bytes = 0;
            long freed = 0;
            foreach (var file in SafeEnumerate(() => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)))
            {
                files++;
                bytes += file.Length;
                if (plan.Any(path => IsUnder(file.FullName, path))) freed += file.Length;
            }
            usage.Add(new ProjectFolderUsage(name, files, bytes, freed));
        }
        return usage;
    }

    /// <summary>The folders after a prune, with what it freed from each, taken from the usage before it.</summary>
    public static IReadOnlyList<ProjectFolderUsage> Freed(IReadOnlyList<ProjectFolderUsage> before, string databasePath) =>
        before.Select(item =>
        {
            var after = Measure(databasePath, []).FirstOrDefault(other => other.Folder == item.Folder);
            return item with { BytesFreed = Math.Max(0, item.Bytes - (after?.Bytes ?? 0)) };
        }).ToArray();

    private static bool IsUnder(string file, string path) =>
        string.Equals(file, path, SIL.Motif.Host.Platform.HostPaths.Comparison) ||
        file.StartsWith(path + Path.DirectorySeparatorChar, SIL.Motif.Host.Platform.HostPaths.Comparison);

    private static bool IsPlainFolder(string path)
    {
        try { return Directory.Exists(path) && !IsLink(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static DateTime NewestWrite(string directory)
    {
        var newest = Directory.GetLastWriteTimeUtc(directory);
        foreach (var file in SafeEnumerate(() => new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories)))
            if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
        return newest;
    }

    private static IEnumerable<T> SafeEnumerate<T>(Func<IEnumerable<T>> source)
    {
        try { return source().ToArray(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }
}
