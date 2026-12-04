using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class JobArchiveCapTests
{
    [Fact]
    public void FiveHundredOneFinishedJobsLeaveFiveHundredOldestDropped()
    {
        using var fixture = new Fixture();
        var ids = InsertArchivedJobs(fixture.Database, 501);

        var purged = fixture.Jobs.PurgeArchived(ArchivePolicy.Default);

        Assert.Equal(1, purged);
        var remaining = fixture.Jobs.ListArchived().Select(job => job.JobId).ToArray();
        Assert.Equal(500, remaining.Length);
        Assert.DoesNotContain(ids[0], remaining);
        Assert.All(ids.Skip(1), id => Assert.Contains(id, remaining));
    }

    [Fact]
    public void ActiveJobsAreNeverPurgedRegardlessOfCount()
    {
        using var fixture = new Fixture();
        var active = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var id = "active-" + i.ToString("D3");
            active.Add(id);
            fixture.Jobs.Create(new JobRecord(id, "project", "dry-run", JobStatus.Queued, 1,
                "{}", null, "2026-08-23T11:00:00Z", "2026-08-23T11:00:00Z"));
        }
        var running = fixture.Jobs.Create(new JobRecord("running-1", "project", "dry-run", JobStatus.Queued, 1,
            "{}", null, "2026-08-23T11:00:00Z", "2026-08-23T11:00:00Z"));
        fixture.Jobs.Transition(running.JobId, JobStatus.Running, running.Version);

        var purged = fixture.Jobs.PurgeArchived(new ArchivePolicy(0));

        Assert.Equal(0, purged);
        Assert.All(active, id => Assert.NotNull(fixture.Jobs.Get(id)));
        Assert.NotNull(fixture.Jobs.Get("running-1"));
    }

    [Fact]
    public void LiveLaterAttemptKeepsEarlier()
    {
        using var fixture = new Fixture();
        var failed = Fail(fixture.Jobs, "pinned");
        SetArchive(fixture.Database, failed.JobId, "2026-07-24T12:00:00+00:00", "2026-07-24T12:00:00+00:00",
            "2026-07-24T12:00:00+00:00");
        var retry = fixture.Jobs.RetryInfrastructure(failed.JobId, failed.Version,
            DateTimeOffset.Parse("2026-08-23T12:00:00Z"), "pinned-retry");
        var ordinary = Complete(fixture.Jobs, "ordinary");
        SetArchive(fixture.Database, ordinary.JobId, "2026-07-24T12:00:00Z", "2026-07-24T12:00:00Z",
            "2026-07-24T12:00:00Z");
        _ = retry;

        // A retained count of zero would purge every finished row except one pinned by a live later attempt.
        var eligible = fixture.Jobs.ListEligibleArchived(new ArchivePolicy(0)).Select(job => job.JobId).ToArray();

        Assert.Contains(ordinary.JobId, eligible);
        Assert.DoesNotContain(failed.JobId, eligible);
        Assert.Equal(1, fixture.Jobs.PurgeArchived(new ArchivePolicy(0)));
        Assert.Null(fixture.Jobs.Get(ordinary.JobId));
        Assert.NotNull(fixture.Jobs.Get(failed.JobId));
        Assert.NotNull(fixture.Jobs.Get(retry.JobId));
    }

    [Fact]
    public void AJobsInputAndDryRunLiveInTheirOwnTableAndGoWhenTheJobGoes()
    {
        using var fixture = new Fixture();
        var queued = fixture.Jobs.Create(new JobRecord("payload-job", "project", "dry-run", JobStatus.Queued, 1,
            "{\"in\":1}", null, "2026-08-23T11:00:00Z", "2026-08-23T11:00:00Z"));
        var running = fixture.Jobs.Transition(queued.JobId, JobStatus.Running, queued.Version);
        var published = fixture.Jobs.PublishDryRun(running.JobId, "{\"effects\":[]}", running.Version);
        Assert.Equal("{\"in\":1}", fixture.Jobs.Get("payload-job")!.InputJson);
        Assert.Equal("{\"effects\":[]}", fixture.Jobs.Get("payload-job")!.DryRunJson);
        Assert.Equal(("{\"in\":1}", "{\"effects\":[]}"), ReadPayload(fixture.Database, "payload-job"));
        using (var connection = fixture.Database.OpenConnection())
        using (var columns = connection.CreateCommand())
        {
            columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Jobs') WHERE name IN ('InputJson', 'DryRunJson');";
            Assert.Equal(0L, columns.ExecuteScalar());
        }

        var done = fixture.Jobs.Transition(published.JobId, JobStatus.CompletedDryRunOnly, published.Version, "{}");
        _ = done;
        SetArchive(fixture.Database, "payload-job", "2026-07-24T12:00:00Z", "2026-07-24T12:00:00Z", "2026-07-24T12:00:00Z");
        Assert.Equal(1, fixture.Jobs.PurgeArchived(new ArchivePolicy(0)));

        using var count = fixture.Database.OpenConnection();
        using var rows = count.CreateCommand();
        rows.CommandText = "SELECT COUNT(*) FROM JobPayloads;";
        Assert.Equal(0L, rows.ExecuteScalar());
    }

    private static (string Input, string? DryRun) ReadPayload(MotifDatabase database, string jobId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT InputJson, DryRunJson FROM JobPayloads WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static JobRecord Complete(JobRepository jobs, string id)
    {
        var queued = jobs.Create(new JobRecord(id, "project", "dry-run", JobStatus.Queued, 1,
            "{}", null, "2026-08-23T11:00:00Z", "2026-08-23T11:00:00Z"));
        var running = jobs.Transition(queued.JobId, JobStatus.Running, queued.Version);
        return jobs.Transition(running.JobId, JobStatus.Completed, running.Version);
    }

    private static JobRecord Fail(JobRepository jobs, string id)
    {
        var queued = jobs.Create(new JobRecord(id, "project", "dry-run", JobStatus.Queued, 1,
            "{}", null, "2026-08-23T11:00:00Z", "2026-08-23T11:00:00Z"));
        var running = jobs.Transition(queued.JobId, JobStatus.Running, queued.Version);
        return jobs.Transition(running.JobId, JobStatus.Failed, running.Version,
            JobFailureCategory.Infrastructure, "{\"error\":true}");
    }

    private static IReadOnlyList<string> InsertArchivedJobs(MotifDatabase database, int count)
    {
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, Attempt, LineageId,
                CreatedUtc, UpdatedUtc, Version, FailureCategory, ArchivedUtc)
            VALUES ($id, 'project', 'dry-run', $status, 1, $id, $created, $created,
                3, 'none', $archived);
            INSERT INTO JobPayloads (JobId, InputJson) VALUES ($id, '{}');
            """;
        command.Parameters.AddWithValue("$id", string.Empty);
        command.Parameters.AddWithValue("$status", JobStatusJson.ToWire(JobStatus.Completed));
        command.Parameters.AddWithValue("$created", "2026-01-01T00:00:00Z");
        command.Parameters.AddWithValue("$archived", string.Empty);

        var ids = new List<string>(count);
        var archiveStart = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        for (var i = 0; i < count; i++)
        {
            var id = "job-" + i.ToString("D4");
            ids.Add(id);
            command.Parameters["$id"].Value = id;
            command.Parameters["$archived"].Value = archiveStart.AddMinutes(i).ToString("O");
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return ids;
    }

    // Mixed "+00:00"/"Z" spellings, matched against ValidateUtc's own acceptance of both.
    private static void SetArchive(MotifDatabase database, string jobId, string createdUtc, string updatedUtc,
        string archivedUtc)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET CreatedUtc = $created, UpdatedUtc = $updated, ArchivedUtc = $archived " +
            "WHERE JobId = $id;";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$created", createdUtc);
        command.Parameters.AddWithValue("$updated", updatedUtc);
        command.Parameters.AddWithValue("$archived", archivedUtc);
        command.ExecuteNonQuery();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-job-cap-" + Guid.NewGuid().ToString("N"));
        public MotifDatabase Database { get; }
        public JobRepository Jobs { get; }

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            var locator = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
            Database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), locator,
                MotifSchema.CurrentSchema, new Version(1, 0));
            Jobs = new JobRepository(Database);
        }

        public void Dispose()
        {
            Database.Dispose();
            try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
        }
    }
}
