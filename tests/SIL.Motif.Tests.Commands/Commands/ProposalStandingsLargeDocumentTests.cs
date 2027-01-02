using System.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>#2050: a list reads the fields it shows from a stored Proposal and does not build the whole of it.</summary>
public sealed class ProposalStandingsLargeDocumentTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalStandingsLarge", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(null)]
    [InlineData("draft")]
    public void APageOverLargeProposalsStaysUnderAMemoryCeiling(string? status)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var repository = new ProposalRepository(fixture.Database);
        long stored = Save(repository, operations: 40, dependencies: 4000, "very large");
        long firstRow = 0;
        for (var i = 0; i < 6; i++)
        {
            var size = Save(repository, operations: 20, dependencies: 1000, "large " + i);
            if (i == 0) firstRow = size;
            stored += size;
        }
        Assert.True(stored > 7 * 1024 * 1024, $"the documents are only {stored} bytes");

        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var page = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false, status: status)
            .Value!.Window(0, 1);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var count = reads.Snapshot();

        Assert.Equal(status is null ? 1 : 0, page.Proposals.Count);
        Assert.Empty(page.Unreadable);
        Assert.Equal(status is null ? 1 : 0, count.ProposalDocuments);
        // Only the matching page reads a document (never building it whole), and an empty status filter reads none.
        var ceiling = status is null ? 2 * firstRow + 4 * 1024 * 1024 : 2 * 1024 * 1024;
        Assert.True(allocated < ceiling,
            $"listing {stored} bytes of Proposals (status={status ?? "open"}, firstRow={firstRow}) allocated {allocated} bytes (limit {ceiling})");
    }

    [Fact]
    public void OverlapCheckDoesNotFullyParseExcludedOpenProposalsWithTrials()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var repository = new ProposalRepository(fixture.Database);
        var excluded = Changing("cat");
        repository.SaveRevision(excluded.Record, TestActors.Person.Identity);
        fixture.CreateJob(excluded.Json, "2026-09-24T11:00:00Z", "excluded-trial", [], allWords: false);
        var labelled = Changing("cat");
        repository.SaveRevision(labelled.Record, TestActors.Person.Identity);
        new BacklogRepository(fixture.Database).AddLabel(labelled.Record.ProposalId.Value, "area:noun");

        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        var page = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false,
            onlyLabel: "area:noun").Value!.Window(0, 10);
        var count = reads.Snapshot();

        var card = Assert.Single(page.Proposals);
        Assert.Equal([excluded.Record.ProposalId.Value], card.AlsoChangedBy);
        // Each Proposal is read at most once: excluded is in known so ReadStandings never calls Proposals.Get on it.
        Assert.Equal(2, count.ProposalDocuments);
    }

    [Fact]
    public void AnUnreadableProposalWithAChosenWordTrialDoesNotLeakIntoOverlapAndIsReadOnce()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var repository = new ProposalRepository(fixture.Database);
        var good = Changing("cat");
        repository.SaveRevision(good.Record, TestActors.Person.Identity);
        var broken = Changing("cat");
        fixture.CreateJob(broken.Json, "2026-09-24T11:00:00Z", "broken-trial", [], allWords: false);
        repository.SaveRevision(broken.Record with { ProposalJson = broken.Json[..^10] }, TestActors.Person.Identity);

        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        var page = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false)
            .Value!.Window(0, 10);
        var count = reads.Snapshot();

        var card = Assert.Single(page.Proposals);
        Assert.Equal(good.Record.ProposalId.Value, card.ProposalId);
        Assert.Empty(card.AlsoChangedBy);
        Assert.Equal(broken.Record.ProposalId.Value, Assert.Single(page.Unreadable).ProposalId);
        Assert.Equal(2, count.ProposalDocuments);
    }

    [Fact]
    public void ExcludedSetAsideProposalsAreCountedWithoutReadingTheirContent()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var repository = new ProposalRepository(fixture.Database);
        for (var i = 0; i < 4; i++)
        {
            var id = CanonicalId.Mint("proposal/");
            var json = $$$"""{"contractVersions":{"lexical":"1.0"},"proposalId":"{{{id.Value}}}","operations":[{"operationId":"{{{CanonicalId.Mint("operation/").Value}}}","kind":"lexical/lexSense/setGloss","target":"{{{CanonicalId.Mint("lexSense/").Value}}}","after":{"ws":"en","text":"x"}}]}""";
            repository.SaveRevision(Record(id, json, "closed " + i) with { Status = "applied" }, TestActors.Person.Identity);
        }
        var open = fixture.SaveProposal();

        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        var page = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false)
            .Value!.Window(0, 50);
        var count = reads.Snapshot();

        Assert.Equal(4, page.SetAsideCount);
        Assert.Equal(open.Id.Value, Assert.Single(page.Proposals).ProposalId);
        Assert.Equal(1, count.ProposalDocuments);
    }

    [Fact]
    public void TheListedFieldsAreThoseTheWholeProposalGives()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var repository = new ProposalRepository(fixture.Database);
        var first = Changing("cat", "dog");
        var second = Changing("dog", "eel");
        repository.SaveRevision(first.Record, TestActors.Person.Identity);
        repository.SaveRevision(second.Record, TestActors.Person.Identity);

        var (entries, unreadable) = ProposalStandingsCommand.LoadEntries(repository, repository.ListIds());

        Assert.Empty(unreadable);
        foreach (var (record, json) in new[] { first, second })
        {
            var whole = ProposalJsonParser.Parse(json);
            var entry = Assert.Single(entries, item => item.Record.ProposalId == record.ProposalId);
            Assert.Equal(ProposalStandingsCommand.ChangeKinds(whole), entry.ChangeKinds);
            Assert.Equal(ProposalCommands.ChangedWords(whole).Order(), entry.ChangedWords.Order());
            Assert.Equal(2, entry.ChangedWords.Count);
            Assert.Equal(("a builder", "a model", "a question"), (entry.Builder, entry.Model, entry.Question));
            Assert.Equal(record.IntentDigest, entry.IntentDigest);
        }
        var cards = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!;
        Assert.All(cards.Proposals, card => Assert.Single(card.AlsoChangedBy));
    }

    [Fact]
    public void RunningOutOfMemoryWhileShowingIsNotAStoreRefusal()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = fixture.SaveProposal().Id.Value;

        Assert.Throws<OutOfMemoryException>(() => ProposalCommands.BuildProposalDetail(
            new ProposalRepository(fixture.Database), id, fixture.Database,
            _ => throw new OutOfMemoryException("injected memory failure")));
    }

    [Theory]
    [InlineData("cut off")]
    [InlineData("trailing text")]
    [InlineData("unknown kind")]
    [InlineData("unknown property")]
    [InlineData("unknown operation property")]
    [InlineData("repeated operation id")]
    [InlineData("no contract version")]
    [InlineData("dependsOn not a list")]
    public void ADocumentTheListCannotTrustIsReportedAndNotShown(string damage)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var good = fixture.SaveProposal();
        var (record, json) = Changing("cat", "dog");
        var broken = damage switch
        {
            "cut off" => json[..^40],
            "trailing text" => json + " x",
            "unknown kind" => json.Replace("lexical/lexSense/setGloss", "lexical/lexSense/nope"),
            "unknown property" => "{\"surprise\":1," + json[1..],
            "unknown operation property" => json.Replace("\"kind\":", "\"surprise\":1,\"kind\":"),
            "repeated operation id" => json.Replace("operation/", "operation/", StringComparison.Ordinal)
                .Replace("\"operations\":[", "\"operations\":[" + Operation(json) + ","),
            "no contract version" => json.Replace("\"lexical\":\"1.0\"", ""),
            "dependsOn not a list" => json.Replace("\"kind\":", "\"dependsOn\":1,\"kind\":"),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        Assert.NotEqual(json, broken);
        new ProposalRepository(fixture.Database).SaveRevision(record with { ProposalJson = broken }, TestActors.Person.Identity);

        var standings = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!;

        Assert.Equal(good.Id.Value, Assert.Single(standings.Proposals).ProposalId);
        Assert.Equal(record.ProposalId.Value, Assert.Single(standings.Unreadable).ProposalId);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static string Operation(string json)
    {
        var start = json.IndexOf("\"operations\":[", StringComparison.Ordinal) + "\"operations\":[".Length;
        return json[start..(json.IndexOf("} } }", start, StringComparison.Ordinal) + 5)];
    }

    // A Proposal of glosses, each naming the word it changes.
    private static (ProposalRevisionRecord Record, string Json) Changing(params string[] words)
    {
        var id = CanonicalId.Mint("proposal/");
        var operations = words.Select(word =>
            $$$"""{"operationId":"{{{CanonicalId.Mint("operation/").Value}}}","kind":"lexical/lexSense/setGloss","target":"{{{CanonicalId.Mint("lexSense/").Value}}}","after":{"ws":"en","text":"x"},"extensions":{"changeFit":{"wordformForm":"{{{word}}}"} } }""");
        var json = $$$"""{"contractVersions":{"lexical":"1.0"},"proposalId":"{{{id.Value}}}","operations":[{{{string.Join(',', operations)}}}],"extensions":{"builtBy":"a builder","model":"a model","question":"a question"}}""";
        return (Record(id, json, "words"), json);
    }

    private static long Save(ProposalRepository repository, int operations, int dependencies, string label)
    {
        var id = CanonicalId.Mint("proposal/");
        var shared = string.Join(',', Enumerable.Range(0, dependencies)
            .Select(_ => "\"" + CanonicalId.Mint("operation/").Value + "\""));
        var json = new StringBuilder($$$"""{"contractVersions":{"lexical":"1.0"},"proposalId":"{{{id.Value}}}","operations":[""");
        for (var i = 0; i < operations; i++)
            json.Append(i == 0 ? "" : ",").Append(
                $$$"""{"operationId":"{{{CanonicalId.Mint("operation/").Value}}}","kind":"lexical/lexSense/setGloss","target":"{{{CanonicalId.Mint("lexSense/").Value}}}","after":{"ws":"en","text":"x"},"dependsOn":[{{{shared}}}]}""");
        json.Append("]}");
        repository.SaveRevision(Record(id, json.ToString(), label), TestActors.Person.Identity);
        return json.Length;
    }

    private static ProposalRevisionRecord Record(CanonicalId id, string json, string label) =>
        new(id, "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(json))),
            json, "proposed", label, null, null);
}
