using Microsoft.Data.Sqlite;
using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Worker.Store;

internal static class ReviewRowArtifacts
{
    internal static string Write(MotifDatabase database, ReviewReportId reportId, ReviewRow reading)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(reading, ReviewJson.Options);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var directory = DirectoryFor(database, reportId.Value);
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, digest + ".json");
        if (!File.Exists(destination))
        {
            var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try { File.Move(temporary, destination, overwrite: false); }
                catch (IOException) when (File.Exists(destination)) { }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        if (!StringComparer.Ordinal.Equals(digest, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(destination)))))
            throw new InvalidDataException("A retained review reading no longer matches its digest.");
        return digest;
    }

    internal static ReviewRow Read(MotifDatabase database, ReviewReportId reportId, string digest)
    {
        if (digest.Length != 64 || digest.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("Invalid review reading digest.");
        var path = Path.Combine(DirectoryFor(database, reportId.Value), digest + ".json");
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ReviewDetailUnavailableException("artifact-missing");
        }
        if (!StringComparer.Ordinal.Equals(digest, Convert.ToHexStringLower(SHA256.HashData(bytes))))
            throw new InvalidDataException("A retained review reading no longer matches its digest.");
        return JsonSerializer.Deserialize<ReviewRow>(bytes, ReviewJson.Options) ?? throw new InvalidDataException("Invalid retained review reading.");
    }

    internal static void DeleteReleased(MotifDatabase database, string proposalId)
    {
        var reports = new List<string>();
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ReportId FROM ReviewReports WHERE ProposalId=$proposal AND DetailAvailable=0;";
            command.Parameters.AddWithValue("$proposal", proposalId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) reports.Add(reader.GetString(0));
        }
        foreach (var report in reports) Delete(database, report);
    }

    internal static WorkerMutexOwner Lock(MotifDatabase database, string reportId)
    {
        return MachineScope.Lock(LockKind.ReviewReading, database.FullPath, reportId);
    }

    internal static WorkerMutexOwner Acquire(MotifDatabase database, string reportId)
    {
        var lease = Lock(database, reportId);
        try
        {
            while (!lease.TryAcquire()) Thread.Sleep(20);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static readonly TimeSpan OrphanAge = TimeSpan.FromHours(1);

    internal static void Delete(MotifDatabase database, string reportId)
    {
        using var lease = Acquire(database, reportId);
        try
        {
            var directory = DirectoryFor(database, reportId);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Returns <c>.review-readings/&lt;hash&gt;</c> directories whose report is released (<c>DetailAvailable = 0</c>),
    /// planned for eviction by <c>RetentionPlan</c>, or orphaned beyond <see cref="OrphanAge"/>.
    /// </summary>
    internal static IReadOnlyList<string> Unretained(SqliteConnection connection, SqliteTransaction? transaction,
        string databasePath, DateTime? nowUtc = null)
    {
        var root = MotifDataPaths.ReviewReadings(databasePath);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return [];
        var retained = new HashSet<string>(StringComparer.Ordinal);
        var released = new HashSet<string>(StringComparer.Ordinal);
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='ReviewReports';";
            if (exists.ExecuteScalar() is not null)
            {
                using var reports = connection.CreateCommand();
                reports.Transaction = transaction;
                reports.CommandText = "SELECT ReportId, DetailAvailable FROM ReviewReports;";
                using var reader = reports.ExecuteReader();
                while (reader.Read())
                {
                    var hash = ReportHash(reader.GetString(0));
                    if (reader.GetInt64(1) != 0) retained.Add(hash);
                    else released.Add(hash);
                }
                // When RetentionPlan is active, rows hidden behind temp.ReviewReports are evicted on apply.
                using var hasPlan = connection.CreateCommand();
                hasPlan.Transaction = transaction;
                hasPlan.CommandText = "SELECT 1 FROM sqlite_temp_master WHERE type='view' AND name='ReviewReports';";
                if (hasPlan.ExecuteScalar() is not null)
                {
                    using var planned = connection.CreateCommand();
                    planned.Transaction = transaction;
                    planned.CommandText = "SELECT ReportId FROM main.ReviewReports WHERE ReportId NOT IN (SELECT ReportId FROM ReviewReports);";
                    using var plannedReader = planned.ExecuteReader();
                    while (plannedReader.Read()) released.Add(ReportHash(plannedReader.GetString(0)));
                }
            }
        }
        var now = nowUtc ?? DateTime.UtcNow;
        var doomed = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (name.Length != 64 || name.Any(c => !Uri.IsHexDigit(c)) || retained.Contains(name)) continue;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            if (released.Contains(name) || now - NewestWriteTimeUtc(directory) >= OrphanAge)
                doomed.Add(directory);
        }
        return doomed;
    }

    internal static string DirectoryFor(MotifDatabase database, string reportId) => Path.Combine(
        MotifDataPaths.ReviewReadings(database.FullPath), ReportHash(reportId));

    private static string ReportHash(string reportId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reportId)));

    private static DateTime NewestWriteTimeUtc(string directory)
    {
        var newest = Directory.GetLastWriteTimeUtc(directory);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
            if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
        return newest;
    }
}
