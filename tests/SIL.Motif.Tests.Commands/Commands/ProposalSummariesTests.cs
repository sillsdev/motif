using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>#2050: what <c>motif proposals</c> keeps beside the store never changes what it lists.</summary>
public sealed class ProposalSummariesTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalSummaries", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ASecondListReadsNoDocumentAndNoTrialInputAndAnswersTheSame()
    {
        using var fixture = Store();
        var first = Listing(fixture);
        using var reads = ScaleCountHarness.ObserveRepositoryReads();

        var second = Listing(fixture);

        Assert.Equal(first, second);
        Assert.Equal(0, reads.Snapshot().ProposalDocuments);
        Assert.Equal(0, reads.Snapshot().JobPayloads);
    }

    [Fact]
    public void AStoreWrittenByABuildThatKnowsNoSummariesIsListedAsAFullReadListsIt()
    {
        using var fixture = Store();
        var before = Listing(fixture);
        var repository = new ProposalRepository(fixture.Database);
        var ids = repository.ListIds().Select(id => repository.Get(id)).ToArray();
        var proposed = ids.Where(record => record.DraftName is null && record.Status == ManifestStatus.Proposed).ToArray();

        // None of these writers touches the summaries.
        repository.SetStatus(proposed[0].ProposalId, ManifestStatus.Rejected, null);
        repository.ReopenAsDraft(proposed[1].ProposalId, "reopened",
            JsonSerializer.Serialize(new { ProposalId = proposed[1].ProposalId.Value, Label = "Renamed" }));
        repository.SaveDraft("changing", Draft("Changed"));
        repository.DiscardDraft("discarded");
        var added = fixture.SaveProposal();
        fixture.CreateJob(added.Json, "2026-09-24T11:00:00Z", "added", []);
        fixture.CreateJob(proposed[2].ProposalJson!, "2026-09-24T12:00:00Z", "newer", [], baseline: Moved(fixture));
        Execute(fixture, "UPDATE Jobs SET ResultJson = replace(ResultJson, '\"allWords\":false', '\"allWords\":true') " +
            "WHERE JobId = 'job-3';");
        var summarized = Listing(fixture);

        Assert.NotEqual(before, summarized);
        Assert.Equal(FullRead(fixture), summarized);
    }

    [Theory]
    [InlineData("UPDATE ProposalRevisions SET ProposalJson = CAST(replace(CAST(ProposalJson AS TEXT), '{', '[') AS BLOB);")]
    [InlineData("UPDATE Proposals SET DraftJson = replace(DraftJson, '{', '[') WHERE DraftName IS NOT NULL;")]
    [InlineData("UPDATE JobPayloads SET InputJson = replace(InputJson, 'proposalJson', 'proposalJsxn');")]
    [InlineData("UPDATE Jobs SET ResultJson = replace(ResultJson, 'baselineToken', 'baselineTokex') WHERE Kind = 'trial';")]
    public void SourceDamagedInPlaceAfterItWasSummarizedIsReadAgain(string damage)
    {
        using var fixture = Store();
        var before = Listing(fixture);

        Execute(fixture, damage);
        var summarized = Listing(fixture);

        Assert.NotEqual(before, summarized);
        Assert.Equal(FullRead(fixture), summarized);
    }

    [Theory]
    [InlineData("UPDATE ProposalSummaries SET Payload = X'0BADF00D';")]
    [InlineData("UPDATE TrialSummaries SET Payload = X'0BADF00D';")]
    [InlineData("UPDATE ProposalSummaries SET Build = 'another build';")]
    [InlineData("DROP TABLE TrialSummaries;")]
    [InlineData(null)]
    public void ADamagedOrOtherBuildsSummaryIsMadeAgain(string? damage)
    {
        using var fixture = Store();
        var first = Listing(fixture);
        var path = ProposalSummaries.PathFor(fixture.Database.FullPath);
        Assert.True(File.Exists(path));
        if (damage is null) File.WriteAllText(path, new string('x', 8192));
        else
        {
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = damage;
            command.ExecuteNonQuery();
        }

        Assert.Equal(first, Listing(fixture));
        // A damaged file is dropped and made again by the next list that writes.
        Assert.Equal(first, Listing(fixture));
        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        Assert.Equal(first, Listing(fixture));
        Assert.Equal(0, reads.Snapshot().ProposalDocuments);
    }

    [Fact]
    public void SummariesThatCannotBeWrittenAreMadeInMemory()
    {
        using var fixture = Store();
        Directory.CreateDirectory(ProposalSummaries.PathFor(fixture.Database.FullPath));

        var first = Listing(fixture);

        Assert.Equal(first, Listing(fixture));
    }

    [Fact]
    public void AListThatDoesNotFinishLeavesWhatItSummarizedForTheNext()
    {
        using var fixture = Store();
        var expected = Listing(fixture);
        File.Delete(ProposalSummaries.PathFor(fixture.Database.FullPath));
        var records = new ProposalRepository(fixture.Database);
        var ids = records.ListIds().OrderBy(id => id.Value, StringComparer.Ordinal).ToArray();
        var last = ids.Last(id => records.Get(id).DraftName is null);
        var damaged = "UPDATE ProposalRevisions SET ProposalJson = CAST(ProposalJson AS {0}) WHERE ProposalId = '" +
            last.Value + "';";
        Execute(fixture, string.Format(damaged, "TEXT"));
        Assert.ThrowsAny<Exception>(() => ProposalStandingsCommand.Read(fixture.Database, fixture.Project, true));
        Execute(fixture, string.Format(damaged, "BLOB"));
        using var reads = ScaleCountHarness.ObserveRepositoryReads();

        ProposalStandingsCommand.Read(fixture.Database, fixture.Project, true);

        // Only the Proposal that stopped the first list, and those after it, are read again.
        Assert.Equal(ids.Length - Array.IndexOf(ids, last), reads.Snapshot().ProposalDocuments);
        Assert.Equal(expected, Listing(fixture));
    }

    [Fact]
    public async Task TwoStoreHandlesListingAtOnceBothAnswerInFull()
    {
        using var fixture = Store();
        var expected = Listing(fixture);
        var other = MotifDatabase.OpenExistingReadOnly(fixture.Database.FullPath, fixture.Project);

        for (var round = 0; round < 5; round++)
        {
            File.Delete(ProposalSummaries.PathFor(fixture.Database.FullPath));
            using var together = new Barrier(2);
            var answers = await Task.WhenAll(new[] { fixture.Database, other }.Select(database => Task.Run(() =>
            {
                together.SignalAndWait();
                return Listing(database, fixture.Project);
            })));

            Assert.All(answers, answer => Assert.Equal(expected, answer));
        }
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static string FullRead(TrialsTests.ProjectFixture fixture)
    {
        File.Delete(ProposalSummaries.PathFor(fixture.Database.FullPath));
        return Listing(fixture);
    }

    // Every filter, order and page the command takes, as the text a caller would get.
    private static string Listing(TrialsTests.ProjectFixture fixture) => Listing(fixture.Database, fixture.Project);

    private static string Listing(MotifDatabase database, ProjectLocator project)
    {
        ProposalStandings Read(bool setAside = true, string? status = null, bool applied = false, string? label = null) =>
            ProposalStandingsCommand.Read(database, project, setAside, status: status,
                attributed: applied, onlyLabel: label).Value!;
        var reads = new List<object> { Read(), Read(setAside: false), Read(applied: true, status: ManifestStatus.Applied),
            Read(label: "no such label") };
        reads.AddRange(ProposalStandingsCommand.Statuses.Select(status => Read(status: status)));
        var whole = Read();
        for (var offset = 0; offset <= whole.Proposals.Count; offset += 2)
            reads.Add(Read().Window(offset, 2));
        return JsonSerializer.Serialize(reads);
    }

    private static string Draft(string label) => JsonSerializer.Serialize(new
    {
        ProposalId = CanonicalId.Mint("proposal/").Value,
        Label = label,
    });

    private static BaselineToken Moved(TrialsTests.ProjectFixture fixture) =>
        new("project-id", "sha256:" + new string('9', 64), "projection-v1", fixture.Token.CapturedUtc,
            fixture.Token.BundleDigest);

    private static void Execute(TrialsTests.ProjectFixture fixture, string sql)
    {
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Assert.NotEqual(0, command.ExecuteNonQuery());
    }

    private TrialsTests.ProjectFixture Store()
    {
        Directory.CreateDirectory(_root);
        var fixture = new TrialsTests.ProjectFixture(_root);
        var repository = new ProposalRepository(fixture.Database);
        for (var i = 0; i < 5; i++)
        {
            var proposal = fixture.SaveProposal();
            fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "job-" + i, [],
                sample: i == 4 ? "working-set" : null);
        }
        repository.SetStatus(fixture.SaveProposal().Id, ManifestStatus.Applied, null);
        fixture.SaveProposal();
        repository.CreateDraft("changing", CanonicalId.Mint("proposal/"), Draft("First"), TestActors.Person.Identity);
        repository.CreateDraft("discarded", CanonicalId.Mint("proposal/"), Draft("Gone"), TestActors.Person.Identity);
        repository.CreateDraft("broken", CanonicalId.Mint("proposal/"), "not json", TestActors.Person.Identity);
        return fixture;
    }
}
