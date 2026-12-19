using System.Diagnostics;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

/// <summary>#642: listing Proposals must not read the Baseline's words again for every Proposal.</summary>
public sealed class ProposalStandingsScaleTests(ITestOutputHelper output) : IDisposable
{
    private const int BaselineWords = 400;
    private const int TrialWords = 20;
    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalStandingsScale",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void TheRowsReadGrowWithTheTrialsAndNotWithTheBaselineTheyShare()
    {
        var few = Measure(5);
        var many = Measure(20);
        var perProposal = (many.RecordsDeserialized - few.RecordsDeserialized) / 15;
        output.WriteLine($"rows per added Proposal {perProposal}; baseline words {BaselineWords}");
        // One Baseline read costs several rows a word; a Trial of TrialWords words must cost far less than that.
        Assert.True(perProposal < BaselineWords, $"each added Proposal read {perProposal} rows, as if it re-read the Baseline.");
    }

    private ScaleRepositoryReadCount Measure(int proposals)
    {
        var directory = Path.Combine(_root, proposals.ToString());
        Directory.CreateDirectory(directory);
        using var fixture = new TrialsTests.ProjectFixture(directory);
        var baseline = Enumerable.Range(0, BaselineWords).Select(i => new AssessedWord("w" + i, "analysed", [])).ToArray();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.Coverage, baseline);
        for (var i = 0; i < proposals; i++)
        {
            var proposal = fixture.SaveProposal();
            fixture.RecordAssessment(proposal, "trial-root-" + i, AssessmentKinds.Coverage, words: baseline[..TrialWords]);
            fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial-" + i, ["trial-root-" + i], allWords: true,
                baselineAssessmentIds: ["project-root"]);
        }
        using var reads = ScaleCountHarness.ObserveRepositoryReads();
        var watch = Stopwatch.StartNew();
        var standings = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false).Value!;
        var count = reads.Snapshot();
        Assert.Equal(proposals, standings.Proposals.Count);
        var line = $"PROBE n={proposals} ms={watch.ElapsedMilliseconds} queries={count.Queries} deserialized={count.RecordsDeserialized}";
        output.WriteLine(line);
        return count;
    }

    [Fact]
    public void ReadSkipsDryRunAndDoesNotOpenWordContextForApprovedNoAnalysisWords()
    {
        var directory = Path.Combine(_root, "lean-standings");
        Directory.CreateDirectory(directory);
        using var fixture = new TrialsTests.ProjectFixture(directory, includeSecondWord: true);
        fixture.SetDefaultSelection([fixture.TextId], []);
        var baseline = new[]
        {
            new AssessedWord("cat", "no-analysis", []) { ProjectStanding = ProjectStanding.Approved },
            new AssessedWord("dog", "no-analysis", []) { ProjectStanding = ProjectStanding.Approved },
        };
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.Coverage, baseline);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.Coverage, words: baseline);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial-lean", ["trial-root"], allWords: true,
            baselineAssessmentIds: ["project-root"]);
        using (var connection = fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE JobPayloads SET DryRunJson = '{not-json' WHERE JobId = 'trial-lean';";
            command.ExecuteNonQuery();
        }

        var standings = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false);

        Assert.True(standings.Succeeded, standings.Refusal?.Message);
        var card = Assert.Single(standings.Value!.Proposals);
        Assert.NotNull(card.Trial);
        Assert.True(card.Trial.ApprovedKept.HasBefore);
        Assert.Equal(2, card.Trial.ApprovedTotal.Before);
    }

    [Fact]
    public void SingleTargetLostApprovedMatchesMixedNfcAndNfdWords()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        const string decomposed = "\u0BAA\u0BC6\u0BBE\u0BA9\u0BCD";
        var directory = Path.Combine(_root, "nfc-nfd-lost");
        Directory.CreateDirectory(directory);
        using var fixture = new TrialsTests.ProjectFixture(directory);
        fixture.SetDefaultSelection([fixture.TextId], []);
        var tokenJson = System.Text.Json.JsonSerializer.Serialize(fixture.Token, SIL.Motif.Contract.MotifJson.CreateOptions());
        var scopeJson = SIL.Motif.Host.Assess.ScopeCodec.Write(new SIL.Motif.Host.Assess.StoredScope.Trial(
            "all", [], [], TimeSpan.FromSeconds(1), SIL.Motif.Contract.Assess.ParserWorkLimit.Default));
        var inv = new SIL.Motif.Host.PanGloss.BatchInvocationEvidence("inv-shared", "src", "sh", "exe",
            "w", "wh", "t", "th", "e", "eh", null, SIL.Motif.Contract.Assess.ParserWorkLimit.Default, 1);
        var repo = new SIL.Motif.Worker.Store.AssessmentRepository(fixture.Database);
        repo.Record(new SIL.Motif.Worker.Store.NewAssessmentRecord(
            "base-cov", null, null, "pangloss", AssessmentKinds.Coverage, "{}", "sha256:s",
            new SIL.Motif.Host.Assess.AssessmentSubject.Words(
                SIL.Motif.Host.Corpus.Selection.Create("Default", ["cat"]), "whitespace", "1"),
            tokenJson, "o", "sem", "g", "mf", "p", 0,
            new SIL.Motif.Worker.Store.AssessmentRecordMaterial.Words([new AssessedWord("cat", "analysed", [])])
                { Invocation = inv }, "2026-09-24T10:45:00Z"));
        repo.Record(new SIL.Motif.Worker.Store.NewAssessmentRecord(
            "base-corr", null, null, "pangloss", AssessmentKinds.Correctness, scopeJson, "sha256:s",
            new SIL.Motif.Host.Assess.AssessmentSubject.Words(
                SIL.Motif.Host.Corpus.Selection.Create("Default", [composed]), "none", "1"),
            tokenJson, "o", "sem", "g", "mf", "p", 0,
            new SIL.Motif.Worker.Store.AssessmentRecordMaterial.Words(
                [SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word(composed, true)])
                { Invocation = inv }, "2026-09-24T10:45:00Z"));
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-cov", AssessmentKinds.Coverage);
        repo.Record(new SIL.Motif.Worker.Store.NewAssessmentRecord(
            "trial-corr", proposal.Id, proposal.Digest, "pangloss", AssessmentKinds.Correctness, scopeJson, "sha256:s",
            new SIL.Motif.Host.Assess.AssessmentSubject.Words(
                SIL.Motif.Host.Corpus.Selection.Create("Default", [decomposed]), "none", "1"),
            tokenJson, "o", "sem", "g", "mf", "p", 0,
            new SIL.Motif.Worker.Store.AssessmentRecordMaterial.Words(
                [SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word(decomposed, false)]),
            "2026-09-24T11:00:00Z"));
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial-nfc", ["trial-cov", "trial-corr"],
            allWords: true, baselineAssessmentIds: ["base-cov"]);

        var standings = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside: false);

        Assert.True(standings.Succeeded, standings.Refusal?.Message);
        var card = Assert.Single(standings.Value!.Proposals);
        Assert.NotNull(card.Trial);
        Assert.Equal(1, card.Trial.LostApproved);
        Assert.True(card.Trial.LostApprovedKnown);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }
}
