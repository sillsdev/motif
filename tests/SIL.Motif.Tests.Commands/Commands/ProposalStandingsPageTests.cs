using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>#2050: a page of <c>motif proposals</c> costs what its own rows do.</summary>
public sealed class ProposalStandingsPageTests : IDisposable
{
    private const int TrialWords = 200;
    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalStandingsPage", Guid.NewGuid().ToString("N"));

    [Fact]
    public void AnEmptyPageReadsNoAssessment()
    {
        using var fixture = Store("empty", 4);
        using var reads = ScaleCountHarness.ObserveRepositoryReads();

        var noMatch = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false,
            status: "draft").Value!.Window(0, 50);
        var pastTheEnd = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false,
            status: ManifestStatus.Rejected).Value!.Window(50, 50);

        Assert.Empty(noMatch.Proposals);
        Assert.Empty(pastTheEnd.Proposals);
        Assert.Equal(0, reads.Snapshot().RecordsDeserialized);
    }

    [Fact]
    public void APageReadsNoAssessmentWordsOfTheRowsOutsideIt()
    {
        var few = ReadsForFirstRow("few", 3);
        var many = ReadsForFirstRow("many", 9);

        Assert.True((many - few) / 6 < TrialWords,
            $"each Proposal outside the page read {(many - few) / 6} rows, as if its words were loaded.");
    }

    [Fact]
    public void EveryPageOfAMixedStoreHoldsTheSameRowsAsTheWholeList()
    {
        using var fixture = Store("mixed", 3);
        var repository = new ProposalRepository(fixture.Database);
        var rejected = fixture.SaveProposal();
        repository.SetStatus(rejected.Id, ManifestStatus.Rejected, null);
        fixture.SaveProposal();
        var stale = fixture.SaveProposal();
        fixture.CreateJob(stale.Json, "2026-09-24T11:00:00Z", "stale", [], baseline:
            new BaselineToken("project-id", "sha256:" + new string('9', 64), "projection-v1",
            fixture.Token.CapturedUtc, fixture.Token.BundleDigest));
        repository.CreateDraft("broken", CanonicalId.Mint("proposal/"), "not json", TestActors.Person.Identity);
        ProposalStandings Read() => ProposalStandingsCommand.Read(fixture.Database, fixture.Project,
            includeSetAside: true).Value!;
        var whole = Read();
        var rows = whole.Proposals.Select(card => JsonSerializer.Serialize(card)).ToArray();

        Assert.Equal(6, rows.Length);
        Assert.Equal(1, whole.SetAsideCount);
        Assert.Single(whole.Unreadable);
        for (var offset = 0; offset <= rows.Length; offset++)
            Assert.Equal(rows.Skip(offset).Take(2),
                Read().Window(offset, 2).Proposals.Select(card => JsonSerializer.Serialize(card)));
    }

    [Fact]
    public void SeparatePageReadsSkipAnUnreadableCommittedProposalWithoutDuplicatingRows()
    {
        using var fixture = Store("unreadable-paged", 0);
        var repository = new ProposalRepository(fixture.Database);
        var labels = new[] { "a-bad", "b-good", "c-good" };
        var ids = new List<CanonicalId>();
        foreach (var label in labels)
        {
            var id = CanonicalId.Mint("proposal/");
            ids.Add(id);
            var json = $$$"""{"contractVersions":{"lexical":"1.0"},"proposalId":"{{{id.Value}}}","operations":[{"operationId":"{{{CanonicalId.Mint("operation/").Value}}}","kind":"lexical/lexSense/setGloss","target":"{{{CanonicalId.Mint("lexSense/").Value}}}","after":{"ws":"en","text":"x"}}]}""";
            if (label == "a-bad") json = json[..^10];
            var digest = "sha256:" + Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));
            repository.SaveRevision(new ProposalRevisionRecord(id, digest, json, "proposed", label, null, null),
                TestActors.Person.Identity);
        }

        ProposalStandings ReadPage(int offset, int limit) =>
            ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!
                .Window(offset, limit);

        var page1 = ReadPage(0, 1);
        Assert.Equal([ids[1].Value], page1.Proposals.Select(card => card.ProposalId));
        Assert.Equal([ids[0].Value], page1.Unreadable.Select(item => item.ProposalId));
        Assert.Equal(3, page1.Total);
        Assert.NotNull(page1.NextCursor);
        Assert.True(ResultPaging.TryOffset(page1.NextCursor, out var nextOffset));
        Assert.Equal(2, nextOffset);

        var page2 = ReadPage(nextOffset, 1);
        Assert.Equal([ids[2].Value], page2.Proposals.Select(card => card.ProposalId));
        Assert.Empty(page2.Unreadable);
        Assert.Equal(3, page2.Total);
        Assert.Null(page2.NextCursor);
    }

    [Fact]
    public void SeparatePageReadsReportATrailingUnreadableCommittedProposalAtTheEnd()
    {
        using var fixture = Store("trailing-unreadable-paged", 0);
        var repository = new ProposalRepository(fixture.Database);
        var labels = new[] { "a-good", "b-good", "c-bad" };
        var ids = new List<CanonicalId>();
        foreach (var label in labels)
        {
            var id = CanonicalId.Mint("proposal/");
            ids.Add(id);
            var json = $$$"""{"contractVersions":{"lexical":"1.0"},"proposalId":"{{{id.Value}}}","operations":[{"operationId":"{{{CanonicalId.Mint("operation/").Value}}}","kind":"lexical/lexSense/setGloss","target":"{{{CanonicalId.Mint("lexSense/").Value}}}","after":{"ws":"en","text":"x"}}]}""";
            if (label == "c-bad") json = json[..^10];
            var digest = "sha256:" + Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));
            repository.SaveRevision(new ProposalRevisionRecord(id, digest, json, "proposed", label, null, null),
                TestActors.Person.Identity);
        }

        ProposalStandings ReadPage(int offset, int limit) =>
            ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!
                .Window(offset, limit);

        var seen = new List<string>();
        var unreadable = new List<string>();
        int offset = 0;
        while (true)
        {
            var page = ReadPage(offset, 1);
            Assert.Equal(3, page.Total);
            seen.AddRange(page.Proposals.Select(card => card.ProposalId));
            unreadable.AddRange(page.Unreadable.Select(item => item.ProposalId));
            if (page.NextCursor is null) break;
            Assert.True(ResultPaging.TryOffset(page.NextCursor, out offset));
        }

        Assert.Equal([ids[0].Value, ids[1].Value], seen);
        Assert.Equal([ids[2].Value], unreadable);
    }

    [Fact]
    public void AMissingRevisionRowOnACommittedProposalFailsClosed()
    {
        using var fixture = Store("missing-revision", 0);
        var proposal = fixture.SaveProposal();
        using (var connection = fixture.Database.OpenConnection())
        {
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys = OFF;";
                pragma.ExecuteNonQuery();
            }
            using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM ProposalRevisions WHERE ProposalId = $id;";
            delete.Parameters.AddWithValue("$id", proposal.Id.Value);
            Assert.Equal(1, delete.ExecuteNonQuery());
        }

        Assert.Throws<InvalidDataException>(() =>
            ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false));
    }

    [Fact]
    public void APageHoldsOneDocumentAtATimeAndReadsEachDocumentAndTrialOnce()
    {
        using var fixture = Store("once", 6);
        using var reads = ScaleCountHarness.ObserveRepositoryReads();

        var page = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!
            .Window(0, 1);
        var count = reads.Snapshot();

        Assert.Single(page.Proposals);
        Assert.Equal(1, count.MostProposalDocumentsAtOnce);
        Assert.Equal(1, count.ProposalDocuments);
        Assert.Equal(6, count.JobPayloads);
    }

    [Fact]
    public void AProposalDiscardedOrFinalizedWhileListingIsLeftOutOrReadAsItStandsNow()
    {
        using var fixture = Store("race", 0);
        var repository = new ProposalRepository(fixture.Database);
        var kept = fixture.SaveProposal();
        var discarded = CanonicalId.Mint("proposal/");
        repository.CreateDraft("discarded", discarded, "not read", TestActors.Person.Identity);
        var finalized = fixture.SaveProposal();
        repository.ReopenAsDraft(finalized.Id, "finalized", "{}");
        var ids = repository.ListIds();

        repository.DiscardDraft("discarded");
        repository.DiscardDraft("finalized");
        var (entries, unreadable) = ProposalStandingsCommand.LoadEntries(repository, ids);

        Assert.Empty(unreadable);
        Assert.Equal(new[] { kept.Id.Value, finalized.Id.Value }.Order(StringComparer.Ordinal),
            entries.Select(entry => entry.Record.ProposalId.Value));
        Assert.All(entries, entry => Assert.Null(entry.Record.DraftName));
    }

    [Fact]
    public void ATrialWhoseAssessmentWordsAreDamagedKeepsTheGroupsTogetherOnEveryPage()
    {
        using var fixture = Store("damaged", 3);
        using (var connection = fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE WordResults SET Readings = X'05' WHERE LayerId = " +
                "(SELECT LayerId FROM Assessments ORDER BY AssessmentId LIMIT 1);";
            Assert.NotEqual(0, command.ExecuteNonQuery());
        }
        ProposalStandings Read() => ProposalStandingsCommand.Read(fixture.Database, fixture.Project,
            includeSetAside: false).Value!;
        var rows = Read().Proposals.ToArray();

        Assert.Equal(rows.Select(card => card.Group).Order(), rows.Select(card => card.Group));
        Assert.Single(rows, card => card.Trial is null);
        for (var offset = 0; offset < rows.Length; offset++)
            Assert.Equal(JsonSerializer.Serialize(rows[offset]),
                JsonSerializer.Serialize(Assert.Single(Read().Window(offset, 1).Proposals)));
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private long ReadsForFirstRow(string name, int proposals)
    {
        using var fixture = Store(name, proposals);
        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        var page = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!
            .Window(0, 1);
        var count = reads.Snapshot();
        Assert.Single(page.Proposals);
        Assert.Equal(proposals, page.Total);
        return count.RecordsDeserialized;
    }

    private TrialsTests.ProjectFixture Store(string name, int tried)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var fixture = new TrialsTests.ProjectFixture(directory);
        var words = Enumerable.Range(0, TrialWords).Select(i => new AssessedWord("w" + i, "analysed", [])).ToArray();
        for (var i = 0; i < tried; i++)
        {
            var proposal = fixture.SaveProposal();
            fixture.RecordAssessment(proposal, name + i, AssessmentKinds.Coverage, words: words);
            fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "job-" + name + i, [name + i], allWords: true);
        }
        return fixture;
    }
}
