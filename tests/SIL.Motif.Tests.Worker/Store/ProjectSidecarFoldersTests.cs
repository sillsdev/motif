using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>The folders beside a store free what no stored row names and report their bytes one by one.</summary>
public sealed class ProjectSidecarFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-sidecars-" + Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;

    public ProjectSidecarFoldersTests()
    {
        Directory.CreateDirectory(_root);
        var fwdata = Path.Combine(_root, "p.fwdata");
        File.WriteAllText(fwdata, "fwdata");
        _database = MotifDatabase.OpenOwned(Path.ChangeExtension(fwdata, ".motif.db"), new ProjectLocator(fwdata, "p"),
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private string Folder(string name) => _database.FullPath + "." + name;

    private static string Write(string path, int bytes, int ageHours)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-ageHours));
        return path;
    }

    private void Exec(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void ReadingsAndWordListsNoRowNamesAreListedAndRemovedAndTheRestStay()
    {
        Exec("PRAGMA foreign_keys = OFF;");
        using (var connection = new SqliteConnection("Data Source=" + _database.FullPath + ";Pooling=False;Foreign Keys=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) " +
                "VALUES ('rep-live', 'k', 'p', 'j', 'm', '{}', 's', '[]', 1, 0, 'now');" +
                "INSERT INTO ReviewReports (ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson, SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc) " +
                "VALUES ('rep-released', 'k', 'p', 'j2', 'm2', '{}', 's', '[]', 0, 0, 'now');";
            command.ExecuteNonQuery();
        }
        var listed = new string('a', 64);
        var orphan = new string('b', 64);
        Exec("INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, LineageId, CreatedUtc, UpdatedUtc) VALUES ('job', 'k', 'trial', 'succeeded', 'job', 'now', 'now');" +
            $"INSERT INTO JobPayloads (JobId, InputJson) VALUES ('job', '{{\"words\":\"{listed}\"}}');");
        var kept = Write(Path.Combine(Folder("review-readings"), Hash("rep-live"), "case-1.trace"), 100, 5);
        var released = Write(Path.Combine(Folder("review-readings"), Hash("rep-released"), "case-1.trace"), 300, 5);
        var strayDirectory = Path.GetDirectoryName(Write(Path.Combine(Folder("review-readings"), Hash("rep-gone"), "case-1.trace"), 700, 5))!;
        var young = Write(Path.Combine(Folder("review-readings"), Hash("rep-new"), "case-1.trace"), 50, 0);
        var listedFile = Write(Path.Combine(Folder("job-inputs"), listed + ".words.json"), 20, 5);
        var orphanFile = Write(Path.Combine(Folder("job-inputs"), orphan + ".words.json"), 40, 5);
        var youngFile = Write(Path.Combine(Folder("job-inputs"), new string('c', 64) + ".words.json"), 10, 0);

        IReadOnlyList<string> doomed;
        using (var connection = _database.OpenConnection()) doomed = ProjectSidecarFolders.Unreferenced(connection, null, _database.FullPath);
        var plan = ProjectSidecarFolders.Measure(_database.FullPath, doomed);

        Assert.Equal(new[] { Path.GetDirectoryName(released)!, strayDirectory, orphanFile }.Order(StringComparer.Ordinal),
            doomed.Order(StringComparer.Ordinal));
        Assert.Equal(new ProjectFolderUsage("review-readings", 4, 1150, 1000), plan.Single(item => item.Folder == "review-readings"));
        Assert.Equal(new ProjectFolderUsage("job-inputs", 3, 70, 40), plan.Single(item => item.Folder == "job-inputs"));

        ProjectSidecarFolders.Sweep(_database, new HashSet<string>(doomed, StringComparer.Ordinal));

        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(young));
        Assert.True(File.Exists(listedFile));
        Assert.True(File.Exists(youngFile));
        Assert.False(File.Exists(released));
        Assert.False(Directory.Exists(strayDirectory));
        Assert.False(File.Exists(orphanFile));
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
