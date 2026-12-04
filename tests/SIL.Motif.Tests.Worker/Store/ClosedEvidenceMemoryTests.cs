using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>Eviction of closed-Proposal Trial evidence must not read the Trial jobs' large inputs (#1170).</summary>
public sealed class ClosedEvidenceMemoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-closed-memory-" + Guid.NewGuid().ToString("N"));

    public ClosedEvidenceMemoryTests() => Directory.CreateDirectory(_root);

    /// <summary>
    /// Hand measurement of the peak resident memory of one eviction over many large Trial jobs. Run it twice in
    /// separate processes against one folder, <c>MOTIF_EVICT_MEMORY_MEASURE=seed</c> and then <c>=evict</c>, with
    /// <c>MOTIF_EVICT_MEMORY_ROOT</c> naming the folder, so the evict process's peak is the eviction's alone.
    /// </summary>
    [Fact]
    public void MeasurePeakMemoryOfOneEviction()
    {
        var phase = Environment.GetEnvironmentVariable("MOTIF_EVICT_MEMORY_MEASURE");
        if (phase is not ("seed" or "evict")) return;
        var root = Environment.GetEnvironmentVariable("MOTIF_EVICT_MEMORY_ROOT") ?? _root;
        Directory.CreateDirectory(root);
        var jobs = int.Parse(Environment.GetEnvironmentVariable("MOTIF_EVICT_MEMORY_JOBS") ?? "12");
        var padMb = int.Parse(Environment.GetEnvironmentVariable("MOTIF_EVICT_MEMORY_PAD_MB") ?? "20");
        var database = Open(root);
        if (phase == "seed")
        {
            SeedClosedTrials(database, jobs);
            PadInputs(database, padMb * 1_000_000);
            database.Dispose();
            return;
        }
        GC.Collect();
        var floor = PeakKiloBytes();

        var eviction = Evict(database);

        File.AppendAllText(Environment.GetEnvironmentVariable("MOTIF_EVICT_MEMORY_OUT") ?? Path.Combine(root, "peak.txt"),
            $"evict jobs={jobs} padMb={padMb} evicted={eviction.Jobs} peakBeforeKb={floor} peakAfterKb={PeakKiloBytes()}\n");
        Assert.Equal(jobs, eviction.Jobs);
        database.Dispose();
    }

    [Fact]
    public void TheOwnerSelectReadsJobRowsOnly()
    {
        Assert.DoesNotContain("InputJson", ClosedProposalEvidence.OwnersSql);
        Assert.DoesNotContain("JobPayloads", ClosedProposalEvidence.OwnersSql);
        Assert.DoesNotContain("json_", ClosedProposalEvidence.OwnersSql);
    }

    [Fact]
    public void EvictionNamesTheTrialsOfAClosedProposalWithoutParsingAnyInput()
    {
        var database = Open(_root);
        SeedClosedTrials(database, 3);
        using (var connection = database.OpenConnection())
        using (var corrupt = connection.CreateCommand())
        {
            // The inputs are no longer valid JSON; only the stored column can still name each Trial's Proposal.
            corrupt.CommandText = "UPDATE JobPayloads SET InputJson = '{';";
            corrupt.ExecuteNonQuery();
        }

        var eviction = Evict(database);

        Assert.Equal(3, eviction.Jobs);
        database.Dispose();
    }

    private static MotifDatabase Open(string root)
    {
        var project = new ProjectLocator(Path.Combine(root, "memory.fwdata"), "memory");
        return MotifDatabase.OpenOwned(Path.Combine(root, "memory.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
    }

    private static void SeedClosedTrials(MotifDatabase database, int count)
    {
        var repository = new JobRepository(database);
        using var connection = database.OpenConnection();
        for (var index = 0; index < count; index++)
        {
            var proposal = CanonicalId.Mint("proposal/");
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'rejected');";
                insert.Parameters.AddWithValue("$id", proposal.Value);
                insert.ExecuteNonQuery();
            }
            var proposalJson = System.Text.Json.JsonSerializer.Serialize(new { proposalId = proposal.Value });
            var input = System.Text.Json.JsonSerializer.Serialize(new { proposalJson, baselineAssessmentIds = Array.Empty<string>() });
            repository.Create("job-" + index, "project", "trial", input, "2026-01-01T00:00:00Z");
            using var finish = connection.CreateCommand();
            finish.CommandText = "UPDATE Jobs SET Status = 'completed' WHERE JobId = $id;";
            finish.Parameters.AddWithValue("$id", "job-" + index);
            finish.ExecuteNonQuery();
        }
    }

    private static void PadInputs(MotifDatabase database, int bytes)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.padding', $pad);";
        command.Parameters.AddWithValue("$pad", new string('x', bytes));
        command.ExecuteNonQuery();
    }

    private static ClosedEvidenceEviction Evict(MotifDatabase database, bool dryRun = false)
    {
        using var lease = ProjectParseLease.TryAcquire(database)!;
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var eviction = ClosedProposalEvidence.Evict(connection, transaction, lease, []);
        if (dryRun) transaction.Rollback(); else transaction.Commit();
        return eviction;
    }

    private static long PeakKiloBytes() => File.ReadLines("/proc/self/status").Where(line => line.StartsWith("VmHWM:"))
        .Select(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])).Single();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
