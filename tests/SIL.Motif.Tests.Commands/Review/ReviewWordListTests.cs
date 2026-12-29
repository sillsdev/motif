using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>A word that several cases hold is one word in every number and list a report gives.</summary>
public sealed class ReviewWordListTests : IDisposable
{
    private const string Form = "11111111-1111-1111-1111-111111111111";
    private const string Msa = "33333333-3333-3333-3333-333333333333";
    private const string Job = "job/words";
    private readonly string _root = MachineScope.UniqueScratch("motif-review-words-");
    private readonly MotifDatabase _database;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    public ReviewWordListTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task EveryNumberAndListCountsAWordOnce()
    {
        var id = await Publish();
        var repository = new ReviewReportRepository(_database);
        var summary = repository.ReadManifest(id)!.Summary.Summary;

        Assert.Equal(3, summary.Wordforms.Requested);
        Assert.Equal(2, summary.Wordforms.NewNoParseWords);
        var losses = Assert.IsType<ReadingLossFacts>(
            Assert.Single(summary.Flags, flag => flag.Id == ReviewFlagId.ConfirmedReadingsLost).Facts);
        Assert.Equal((1L, 1L), (losses.UniqueReadings, losses.OverlapWithWordFailures));

        ReviewPage Page(ReviewFlagId? flag = null, string? cursor = null, int limit = 50) => repository.ReadPage(
            new ReviewPageRequest("project", id, "wordforms", Flag: flag, Cursor: cursor, Limit: limit));
        var all = Page();
        Assert.Equal((3L, 3L), (all.TotalInSection, all.TotalMatching));
        var rows = all.Items.Cast<ReviewWordRow>().ToDictionary(row => row.Word, StringComparer.Ordinal);
        Assert.Equal(["cat", "dog", "owl"], rows.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(2, rows["cat"].OtherCases!.Count);
        Assert.Null(rows["owl"].OtherCases);
        // The case that failed leads its word, and the one that did not is still there.
        Assert.Equal("dog/fails", rows["dog"].CaseKey);
        Assert.Equal("dog/parses", Assert.Single(rows["dog"].OtherCases!).CaseKey);

        var paged = new List<string>();
        string? next = null;
        do
        {
            var page = Page(cursor: next, limit: 1);
            paged.AddRange(page.Items.Cast<ReviewWordRow>().Select(row => row.Word));
            next = page.NextCursor;
        } while (next is not null);
        Assert.Equal(["cat", "dog", "owl"], paged);

        var failed = Page(ReviewFlagId.NewWordFailures);
        Assert.Equal(2, failed.TotalMatching);
        Assert.Equal(["cat", "dog"], failed.Items.Cast<ReviewWordRow>().Select(row => row.Word));

        var commands = new TrialReviewCommands(_database);
        TrialReviewResult Read(DetailLevel detail) =>
            commands.Read(new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value, Detail: detail)).Value!;
        var read = Assert.IsType<AvailableTrialResult>(Read(DetailLevel.Summary));
        var group = Assert.Single(read.Report.Regressions!.Groups, item => item.Cause == "new-word-failures");
        Assert.Equal(2, group.Total);
        Assert.Contains("new-word-failures: 2:", TrialReviewTextRenderer.Render(read), StringComparison.Ordinal);
        var failures = TrialReviewTextRenderer.Render(Read(DetailLevel.Failures));
        Assert.Contains("no-parse: 2 words", failures, StringComparison.Ordinal);
        Assert.Contains("also case cat/", failures, StringComparison.Ordinal);

        // "same result" is claimed only of a case that differs in nothing, its Reference result included.
        var cat = rows["cat"];
        var twin = cat.OtherCases![0] with { Before = cat.Before, After = cat.After, FlagIds = cat.FlagIds };
        var lost = twin with { CaseKey = "cat/lost", After = cat.After with { ReferenceMissing = 1 } };
        var listed = TrialReviewTextRenderer.Render(read with
        {
            Report = read.Report with { Page = all with { Items = [cat with { OtherCases = [twin, lost] }] } },
        });
        Assert.Contains(twin.CaseKey + (twin.SetIds.Count > 0 ? " in " + string.Join(", ", twin.SetIds) : "") + ": same result",
            listed, StringComparison.Ordinal);
        var lostText = listed[listed.IndexOf("also case cat/lost", StringComparison.Ordinal)..];
        Assert.Contains("missing 1", lostText, StringComparison.Ordinal);
        Assert.DoesNotContain("same result", lostText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshingAReportMadeUnderAnEarlierCountingRuleCountsAgain()
    {
        TrialReviewPublisher.AlgorithmForTests.Value = "review-v4";
        var old = await Publish();
        TrialReviewPublisher.AlgorithmForTests.Value = null;
        Overstate(old);
        var repository = new ReviewReportRepository(_database);

        var refreshed = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), Ledger());

        Assert.NotEqual(old, refreshed);
        Assert.Equal(3, repository.ReadManifest(refreshed)!.Summary.Summary.Wordforms.Requested);
        Assert.Equal(99, repository.ReadManifest(old)!.Summary.Summary.Wordforms.Requested);
    }

    // The same evidence and rule give the stored report back with its figures, so only a new rule recounts.
    [Fact]
    public async Task RefreshingUnderTheSameRuleKeepsTheStoredFigures()
    {
        var first = await Publish();
        Overstate(first);

        var again = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), Ledger());

        Assert.Equal(first, again);
        Assert.Equal(99, new ReviewReportRepository(_database).ReadManifest(again)!.Summary.Summary.Wordforms.Requested);
    }

    [Fact]
    public async Task AReportSavedWithoutTypedHoldsKeepsItsReasonAndARefreshGivesThem()
    {
        TrialReviewPublisher.AlgorithmForTests.Value = "review-v5";
        var old = await Publish();
        TrialReviewPublisher.AlgorithmForTests.Value = null;
        Rewrite(old, "json_remove(SummaryJson,'$.gate.holds','$.gate.reasonEndsWithRemedy')");
        var repository = new ReviewReportRepository(_database);
        var saved = repository.ReadManifest(old)!.Summary.Gate!;

        var refreshed = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), Ledger());

        Assert.NotEqual(TrialGateState.Green, saved.State);
        Assert.Null(saved.Holds);
        var gate = repository.ReadManifest(refreshed)!.Summary.Gate!;
        Assert.NotEmpty(gate.Holds!);
        Assert.Equal((saved.State, saved.Reason), (gate.State, gate.Reason));
        Assert.Null(repository.ReadManifest(old)!.Summary.Gate!.Holds);
    }

    private void Overstate(ReviewReportId id) => Rewrite(id, "json_set(SummaryJson,'$.summary.wordforms.requested',99)");

    private void Rewrite(ReviewReportId id, string change)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$id", id.Value);
        command.CommandText = "SELECT " + change + " FROM ReviewReports WHERE ReportId=$id;";
        var summary = Assert.IsType<string>(command.ExecuteScalar());
        command.CommandText = "UPDATE ReviewReports SET SummaryJson=$summary,SummaryDigest=$digest WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$summary", summary);
        command.Parameters.AddWithValue("$digest", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(summary))));
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private ReviewInputReference? _reference;

    // "cat" is two wordforms and a reference member; "dog" is two wordforms, one of which the change breaks.
    private async Task<ReviewReportId> Publish()
    {
        var approved = new ReviewAssertion(Form, Form, new ApprovedMorphology([new ApprovedMorph(Form, Msa, null, [])]),
            ReferenceAuthority.Human, "actor", "revision", true, false, true, []);
        ReviewPlannedCase Case(string key, string word, string? ws = "ws") => new(key, key, word, ws, null, [], []);
        var cases = new[]
        {
            Case("cat/text", "cat") with { Assertions = [approved] },
            Case("cat/other", "cat"),
            Case("cat/set", "cat", null) with
            {
                Assertions = [approved],
                Memberships = [new ReviewMembership("refs", "member", "reference", 1, null, null, [Form])],
            },
            Case("dog/parses", "dog"), Case("dog/fails", "dog"), Case("owl", "owl"),
        };
        var set = new ReviewSetBinding("refs", "References", "reference", "members", "expectations", "source", []);
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [set], [], cases);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        _reference = ReviewInputArtifacts.Store(_database,
            new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(),
            proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: _reference);
        new JobRepository(_database).RecordInterrupted(Job, "project", "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
        return await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), Ledger());
    }

    private TrialReviewLedger Ledger()
    {
        TrialReviewObservation Observe(string key, bool parses)
        {
            var word = key.Split('/')[0];
            return new(key, word, "complete", new ParseWordEvidence("pangloss.parse-analysis", 0, word, 0, false, false, false,
                parses ? [new ParseAnalysis([new ParseMorph(Form, Msa, null, null)])] : [], []));
        }
        string[] keys = ["cat/text", "cat/other", "cat/set", "dog/parses", "dog/fails", "owl"];
        return new TrialReviewLedger(Job, _reference!, [.. keys.Select(key => Observe(key, true))],
            [.. keys.Select(key => Observe(key, key is "dog/parses" or "owl"))], []);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
