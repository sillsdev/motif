using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class EvidenceCommandsTests : IDisposable
{
    private const string Version = "0.1.0";
    static EvidenceCommandsTests() => System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
        typeof(WfiAnalysisOperationKinds).Module.ModuleHandle);

    private readonly string _fwDataPath = PlaceholderProject.Create("SIL.Motif.Tests.EvidenceCommands");

    public void Dispose()
    {
        var projectDir = Path.GetDirectoryName(_fwDataPath)!;
        if (Directory.Exists(projectDir)) Directory.Delete(projectDir, recursive: true);
    }

    private (CanonicalId Proposal, CanonicalId Subject) Stage(string subjectOperationTier, string? other = null,
        bool apply = true)
    {
        var subject = CanonicalId.Mint();
        var proposalId = CanonicalId.Mint();
        var evidence = subjectOperationTier == "none" ? "" :
            ",\"provenance\":[{\"type\":\"decisionEvidence\",\"tier\":\"" + subjectOperationTier +
            "\",\"sources\":[],\"detail\":{\"intendedForm\":\"sita\",\"editType\":\"vowel\"," +
            "\"violatedRule\":\"r\",\"standardForm\":\"s\"}}]";
        var json = $$"""
            {"contractVersions":{"lexical":"1.0"},"proposalId":"{{proposalId.Value}}","requires":[],
             "operations":[{"operationId":"{{CanonicalId.Mint().Value}}","kind":"{{LexicalSenseOperationKinds.SetGloss}}",
             "target":"{{subject.Value}}","after":{"ws":"en","text":"x"}{{evidence}}}]}
            """;
        var proposal = ProposalJsonParser.Parse(json);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new ProposalRepository(database);
        repository.SaveRevision(new ProposalRevisionRecord(
            proposalId, IntentDigest.Compute(proposal), json, "proposed", null, null, null), TestActors.Person.Identity);
        if (apply) repository.SetStatus(proposalId, "applied", null);
        return (proposalId, subject);
    }

    [Fact]
    public void ARecordOperationWithNoEvidenceParsesAndShowsOnTheProposalsPageLeavingTheDryRunToRefuseIt()
    {
        var subject = CanonicalId.Mint();
        var proposalId = CanonicalId.Mint();
        var json = $$"""
            {"contractVersions":{"analysis":"1.0"},"proposalId":"{{proposalId.Value}}","requires":[],
             "operations":[{"operationId":"{{CanonicalId.Mint().Value}}","kind":"{{DecisionEvidenceOperationKinds.Record}}",
             "target":"{{subject.Value}}","after":{} }]}
            """;

        var proposal = ProposalJsonParser.Parse(json);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(
                proposalId, IntentDigest.Compute(proposal), json, "proposed", null, null, null), TestActors.Person.Identity);

        var standings = ProposalStandingsCommand.Read(new ProposalStandingsRequest(_fwDataPath));
        Assert.True(standings.Succeeded, standings.Refusal?.Message);
        Assert.Equal(proposalId.Value, Assert.Single(standings.Value!.Proposals).ProposalId);
        var shown = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, Version, proposalId.Value), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
    }

    [Fact]
    public void ShowReturnsTheRecordsForOneSubjectLabelledNotHuman()
    {
        var (proposal, subject) = Stage("misspelled-typo");
        Stage("ill-formed");

        var shown = ProposalCommands.EvidenceShow(new EvidenceShowRequest(_fwDataPath, Version, subject.Value));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var row = Assert.Single(shown.Value!.Records);
        Assert.Equal(proposal.Value, row.ProposalId);
        Assert.Equal("misspelled-typo", row.Tier);
        Assert.False(row.Human);
        Assert.Equal("source-validated", row.Label);
        Assert.Equal("sita", row.Detail["intendedForm"]);
    }

    [Fact]
    public void ShowIsEmptyForASubjectWithNoEvidence()
    {
        Stage("undecided");
        var shown = ProposalCommands.EvidenceShow(new EvidenceShowRequest(_fwDataPath, Version, CanonicalId.Mint().Value));
        Assert.True(shown.Succeeded, shown.Refusal?.Code + shown.Refusal?.Message);
        Assert.Empty(shown.Value!.Records);
    }

    [Fact]
    public void AProposalThatIsNotAppliedIsNotEvidence()
    {
        var (_, subject) = Stage("undecided", apply: false);
        Assert.Empty(ProposalCommands.EvidenceShow(new EvidenceShowRequest(_fwDataPath, Version, subject.Value)).Value!.Records);
    }

    [Fact]
    public void AnOperationWithNoEvidenceIsNotListed()
    {
        Stage("none");
        var listed = ProposalCommands.EvidenceList(new EvidenceListRequest(_fwDataPath, Version));
        Assert.Equal(0, listed.Value!.Total);
        Assert.Equal(1, listed.Value.AppliedProposals);
    }

    [Fact]
    public void ListCountsPerTierThenPagesAndFilters()
    {
        Stage("ill-formed");
        Stage("ill-formed");
        Stage("undecided");

        var all = ProposalCommands.EvidenceList(new EvidenceListRequest(_fwDataPath, Version, Limit: 2)).Value!;
        Assert.Equal(3, all.Total);
        Assert.Equal(2, all.TierCounts["ill-formed"]);
        Assert.Equal(1, all.TierCounts["undecided"]);
        Assert.Equal(2, all.Rows.Count);
        var second = ProposalCommands.EvidenceList(new EvidenceListRequest(_fwDataPath, Version, Cursor: SIL.Motif.Contract.Responses.ResultPaging.Cursor(2), Limit: 2)).Value!;
        Assert.Single(second.Rows);
        var filtered = ProposalCommands.EvidenceList(new EvidenceListRequest(_fwDataPath, Version, "undecided")).Value!;
        Assert.Equal(1, filtered.Total);
        Assert.Equal("undecided", Assert.Single(filtered.Rows).Tier);
    }

    [Fact]
    public void ListWithNoLimitFillsTheReadBudgetNamesTheTotalAndPagesToEveryRow()
    {
        var subjects = Enumerable.Range(0, 60).Select(_ => Stage("ill-formed").Subject.Value).ToList();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = ProposalCommands.EvidenceList(new EvidenceListRequest(_fwDataPath, Version, Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page.Value!) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
            Assert.Equal(60, page.Value!.Total);
            seen.AddRange(page.Value.Rows.Select(row => row.Subject));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "sixty evidence rows must not fit one 8 KB page");
        Assert.Equal(subjects.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("gold", 0, 10, "evidence.unknown-tier")]
    [InlineData(null, -1, 10, "paging.invalid")]
    [InlineData(null, 0, 0, "paging.invalid")]
    [InlineData(null, 0, 501, "paging.invalid")]
    public void ListRefusesABadTierOrPage(string? tier, int offset, int limit, string code) =>
        Assert.Equal(code, ProposalCommands.EvidenceList(
            new EvidenceListRequest(_fwDataPath, Version, tier, SIL.Motif.Contract.Responses.ResultPaging.Cursor(offset), limit)).Refusal?.Code);

    [Fact]
    public void ADraftWithAnEvidenceRecordWithoutEvidenceStillFinalizesAndLeavesTheDryRunToRefuseIt()
    {
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, Version, "evidence-draft", "Record evidence"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var evidence = JsonDocument.Parse(
            """{"type":"decisionEvidence","tier":"undecided","sources":[]}""").RootElement.Clone();

        string Save(bool withEvidence)
        {
            var document = new SIL.Motif.Commands.Store.DraftDocument
            {
                ProposalId = created.Value!.ProposalId,
                ContractVersions = new Dictionary<string, string> { ["analysis"] = "1.0" },
                Operations =
                [
                    new SIL.Motif.Commands.Store.DraftOperation
                    {
                        OperationId = CanonicalId.Mint().Value,
                        Kind = DecisionEvidence.RecordKind,
                        Target = CanonicalId.Mint().Value,
                        Provenance = withEvidence ? [evidence] : [],
                    },
                ],
            };
            var json = JsonSerializer.Serialize(document, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            new ProposalRepository(database).SaveDraft("evidence-draft", json);
            DraftRationale.Author(_fwDataPath, "evidence-draft", "Record evidence", "Why the evidence is right.");
            return json;
        }

        Save(withEvidence: false);
        var accepted = ProposalCommands.Finalize(new FinalizeRequest(_fwDataPath, Version, "evidence-draft", null));
        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
    }

    [Fact]
    public void AnAgentEvaluationRowNamesTheNonHumanAgentItsVersionAndItsOpinion()
    {
        var subject = CanonicalId.Mint();
        var agent = CanonicalId.Mint();
        var proposalId = CanonicalId.Mint();
        var json = "{\"contractVersions\":{\"analysis\":\"1.0\"},\"proposalId\":\"" + proposalId.Value +
            "\",\"requires\":[],\"operations\":[{\"operationId\":\"" + CanonicalId.Mint().Value +
            "\",\"kind\":\"analysis/wfiAnalysis/addAgentEvaluations\",\"target\":\"" + subject.Value +
            "\",\"after\":{\"agent\":{\"id\":\"" + agent.Value + "\",\"name\":\"Source validation\"," +
            "\"version\":\"swh-2026-10\"},\"member\":\"disapproves\"},\"provenance\":[{\"type\":\"decisionEvidence\"," +
            "\"tier\":\"ill-formed\",\"sources\":[],\"detail\":{\"violatedRule\":\"class prefix\"}}]}]}";
        var proposal = ProposalJsonParser.Parse(json);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var repository = new ProposalRepository(database);
            repository.SaveRevision(new ProposalRevisionRecord(
                proposalId, IntentDigest.Compute(proposal), json, "proposed", null, null, null), TestActors.Person.Identity);
            repository.SetStatus(proposalId, "applied", null);
        }

        var row = Assert.Single(ProposalCommands.EvidenceShow(
            new EvidenceShowRequest(_fwDataPath, Version, subject.Value)).Value!.Records);

        Assert.Equal(new DecisionEvidenceAgent(agent.Value, "Source validation", "swh-2026-10", "disapproves"), row.Agent);
        Assert.False(row.Human);
    }

    [Theory]
    [InlineData("gold")]
    [InlineData("both")]
    public void DifferenceProduceRefusesAnInvalidReferenceWithItsCodeAndTheTwoValidOnes(string reference)
    {
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "machine");

        var result = CliInProcess.Run(root, null, true, "difference", "produce", "--project", _fwDataPath,
            "--proposal", CanonicalId.Mint().Value, "--text", Guid.NewGuid().ToString("D"), "--reference", reference,
            "--json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("", result.Output.Trim());
        using var failure = JsonDocument.Parse(result.Error);
        Assert.Equal("difference.invalid-reference", failure.RootElement.GetProperty("code").GetString());
        Assert.Contains("human or source-validated", failure.RootElement.GetProperty("message").GetString(),
            StringComparison.Ordinal);
    }
}
