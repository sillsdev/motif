using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>A Trial over tens of thousands of word types is published and paged inside a small hard limit, which holding the whole set would exceed.</summary>
[Collection(BudgetedWorkCollection.Name)]
public sealed class ReviewScaleBudgetTests : IDisposable
{
    private const int Words = 60_000;
    private const long Headroom = 640L << 20;
    // The report keeps every stopped case in its summary by contract, so reading the manifest costs about 16 KB of heap per stopped
    // word. One in 200 words stopped (200 here) is a bad Trial; one in three (13,000, 21 MB of summary) is not what the page budget covers.
    private const int StoppedEvery = 200;
    private const long PageHeadroom = 48L << 20;
    private const string Job = "job/review";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-review-scale-" + Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    private readonly ITestOutputHelper _output;

    public ReviewScaleBudgetTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.db"), new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _database.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task PublishingAndPagingAFortyThousandWordTrialStaysWithinTheBudget()
    {
        var planned = Enumerable.Range(0, Words).Select(i => new ReviewPlannedCase($"c/{i}", $"k/{i}", $"word{i}", "ws", null, [], [])).ToList();
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference);
        new JobRepository(_database).RecordInterrupted(Job, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
        var empty = new ParseWordEvidence("pangloss.parse-analysis", 0, "word", 0, false, false, false, [], []);
        var before = planned.Select(c => new TrialReviewObservation(c.CaseKey, c.Word, "analysed", empty)).ToList();
        var after = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, c.Word, i % StoppedEvery == 0 ? "no-analysis" : "analysed", empty)).ToList();
        TrialReviewEvidence.Save(_database, new TrialReviewLedger(Job, reference, before, after, []));
        before = after = null!;
        planned = null!;
        GC.Collect();
        var baselineHeap = GC.GetTotalMemory(true);

        ReviewReportId id;
        using (var peak = new HeapPeak())
        using (new BudgetedWork(Headroom))
        {
            id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), CancellationToken.None);
            _output.WriteLine($"publish peak above start: {(peak.Peak - baselineHeap) >> 20} MB for {Words} words");
        }

        var repository = new ReviewReportRepository(_database);
        GC.Collect();
        var pagingBaseline = GC.GetTotalMemory(true);
        using var pagePeak = new HeapPeak();
        using (new BudgetedWork(PageHeadroom))
        {
            Assert.NotNull(repository.ReadManifest(id)!.Summary);
            Assert.NotNull(repository.ReadPage(new ReviewPageRequest("project", id, "wordforms", Limit: 50)));
        }
        _output.WriteLine($"page peak above start: {(pagePeak.Peak - pagingBaseline) >> 20} MB");
    }
}

/// <summary>The highest managed heap seen while it is alive, sampled often.</summary>
public sealed class HeapPeak : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _sampler;
    private long _peak;

    public HeapPeak()
    {
        _sampler = new Thread(() =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var now = GC.GetTotalMemory(false);
                if (now > Interlocked.Read(ref _peak)) Interlocked.Exchange(ref _peak, now);
                Thread.Sleep(2);
            }
        }) { IsBackground = true };
        _sampler.Start();
    }

    public long Peak => Math.Max(Interlocked.Read(ref _peak), GC.GetTotalMemory(false));

    public void Dispose()
    {
        _stop.Cancel();
        _sampler.Join();
    }
}
