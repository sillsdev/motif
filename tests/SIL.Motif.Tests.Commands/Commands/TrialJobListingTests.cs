using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Listing a project's Trial jobs must not read their input or Dry Run documents into memory (#1170).</summary>
public sealed class TrialJobListingTests : IDisposable
{
    private const int JobCount = 8;
    private const int PadBytes = 2_000_000;

    private readonly string _root = MachineScope.Scratch("SIL.Motif.TrialJobListingTests",
        Guid.NewGuid().ToString("N"));

    public TrialJobListingTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void TheListingQueryNamesNoPayloadColumnAndNoJsonFunction()
    {
        var sql = JobRepository.TrialListingSql;

        Assert.DoesNotContain("InputJson", sql);
        Assert.DoesNotContain("JobPayloads", sql);
        Assert.DoesNotContain("ProgressJson", sql);
        Assert.DoesNotContain("DryRunJson", sql);
        Assert.DoesNotContain("json_", sql);
    }

    [Theory]
    [InlineData("trial", "{\"proposalJson\":\"{\\\"proposalId\\\":\\\"p1\\\"}\",\"sample\":\"working-set\"}", "p1", "working-set")]
    [InlineData("trial", "{\"proposalJson\":\"{\\\"proposalId\\\":\\\"p1\\\"}\"}", "p1", null)]
    [InlineData("trial", "{\"proposalJson\":\"not json\"}", null, null)]
    [InlineData("trial", "{\"proposalJson\":{\"proposalId\":\"p1\"}}", null, null)]
    [InlineData("trial", "[]", null, null)]
    [InlineData("dry-run", "{\"proposalJson\":\"{\\\"proposalId\\\":\\\"p1\\\"}\"}", null, null)]
    public void ATrialJobStoresItsProposalAndSampleOnTheRowAndNoOtherJobDoes(string kind, string input, string? proposal, string? sample)
    {
        var record = new SIL.Motif.Contract.Jobs.JobRecord("job", "project", kind, SIL.Motif.Contract.Jobs.JobStatus.Queued, 1, input,
            null, "2026-01-01T00:00:00Z", "2026-01-01T00:00:00Z");

        Assert.Equal((proposal, sample), JobRepository.TrialFacts(record));
    }

    [Fact]
    public void ListingTrialJobsReadsTheProposalAndSampleButNoBlob()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        for (var index = 0; index < JobCount; index++)
            fixture.CreateJob(proposal.Json, $"2026-09-24T11:{index:00}:00Z", "job" + index, ["a"],
                sample: index == 3 ? "working-set" : null);
        Pad(fixture.Database, PadBytes);
        var jobs = new JobRepository(fixture.Database);
        var projectKey = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(fixture.Project);

        // Warm the code paths so only the read itself is measured.
        _ = jobs.ListTrialListings(projectKey);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var listings = jobs.ListTrialListings(projectKey);
        var listed = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        var full = jobs.ListByProjectAndKind(projectKey, TrialJobHandler.TrialKind);
        var materialised = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(JobCount, listings.Count);
        Assert.All(listings, listing => Assert.Equal(proposal.Id.Value, listing.ProposalId));
        Assert.Equal("working-set", Assert.Single(listings, listing => listing.Sample is not null).Sample);
        Assert.Equal(full.Select(job => job.JobId), listings.Select(listing => listing.JobId));
        // The full listing builds a string for each of two padded documents per job; the slim one builds none.
        Assert.True(materialised > (long)JobCount * PadBytes * 2, $"the full read allocated {materialised:N0} bytes");
        Assert.True(listed < PadBytes, $"the slim listing allocated {listed:N0} bytes");
    }

    [Fact]
    public void SelectingATrialDoesNotMaterialiseTheOtherTrialsBlobs()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        for (var index = 0; index < JobCount; index++)
            fixture.CreateJob(proposal.Json, $"2026-09-24T11:{index:00}:00Z", "job" + index, ["a"]);
        Pad(fixture.Database, PadBytes);
        var projectKey = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(fixture.Project);
        _ = Trials.SelectGateJob(fixture.Database, projectKey, proposal.Id.Value);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var gate = Trials.SelectGateJob(fixture.Database, projectKey, proposal.Id.Value);
        var newer = Trials.NewerWorkingSetJob(fixture.Database, projectKey, proposal.Id.Value, "job0");
        var selected = Trials.SelectJob(fixture.Database, projectKey, proposal.Id.Value, "job2");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal("job7", gate!.JobId);
        Assert.Null(newer);
        Assert.Equal("job2", selected!.JobId);
        Assert.True(allocated < PadBytes, $"selecting allocated {allocated:N0} bytes");
    }

    [Fact]
    public void TheGateTrialReadHandsBackTheDryRunItParsedOnce()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "a", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "only", ["a"], baselineAssessmentIds: [before]);

        var read = Trials.GateTrialReadFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath);

        Assert.NotNull(read);
        Assert.Equal("only", read.Record.JobId);
        Assert.Equal(read.Record.DryRun!.IntentDigest, read.DryRun!.IntentDigest);
        Assert.Equal(proposal.Digest, read.DryRun.IntentDigest);
    }

    /// <summary>
    /// Hand measurement of the read paths' peak resident memory over a store of many large Trial jobs. Run it alone
    /// in its own process with <c>MOTIF_TRIAL_MEMORY_MEASURE=review</c> or <c>apply</c>, so the process peak is the path's.
    /// </summary>
    [Fact]
    public void MeasurePeakMemoryOfReviewAndApplyReads()
    {
        var path = Environment.GetEnvironmentVariable("MOTIF_TRIAL_MEMORY_MEASURE");
        if (path is not ("review" or "apply")) return;
        var jobs = int.Parse(Environment.GetEnvironmentVariable("MOTIF_TRIAL_MEMORY_JOBS") ?? "12");
        var padMb = int.Parse(Environment.GetEnvironmentVariable("MOTIF_TRIAL_MEMORY_PAD_MB") ?? "8");
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "a", AssessmentKinds.Coverage);
        for (var index = 0; index < jobs; index++)
            fixture.CreateJob(proposal.Json, $"2026-09-24T11:{index:00}:00Z", "job" + index, ["a"],
                baselineAssessmentIds: [before]);
        Pad(fixture.Database, padMb * 1_000_000);
        GC.Collect();
        var floor = PeakKiloBytes();

        if (path == "review")
            _ = ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value, TestActors.Person,
                FakeParser.ExecutablePath);
        else
        {
            var record = new SIL.Motif.Worker.Store.ProposalRepository(fixture.Database).Get(proposal.Id);
            var anchor = ProposalCommands.TrialDryRun(fixture.Database, fixture.Project, proposal.Id, FakeParser.ExecutablePath)!.Anchor;
            var manifest = ProposalRecordMapping.ToManifest(record);
            manifest.Anchor = anchor;
            _ = ApplyAuthorization.Evaluate(fixture.Database, fixture.Project, record,
                ProposalJsonParser.Parse(proposal.Json), manifest, TestActors.Person, FakeParser.ExecutablePath);
        }

        File.AppendAllText(Environment.GetEnvironmentVariable("MOTIF_TRIAL_MEMORY_OUT") ?? Path.Combine(_root, "peak.txt"),
            $"{path} jobs={jobs} padMb={padMb} peakBeforeKb={floor} peakAfterKb={PeakKiloBytes()}\n");
    }

    private static long PeakKiloBytes() => File.ReadLines("/proc/self/status").Where(line => line.StartsWith("VmHWM:"))
        .Select(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])).Single();

    // Grows each job's input and Dry Run document by a string of this many bytes, as a large Proposal does.
    private static void Pad(MotifDatabase database, int bytes)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.padding', $pad), " +
            "DryRunJson = json_set(DryRunJson, '$.padding', $pad);";
        command.Parameters.AddWithValue("$pad", new string('x', bytes));
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
