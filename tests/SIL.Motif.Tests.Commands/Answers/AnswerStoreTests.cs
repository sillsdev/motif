using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class AnswerStoreTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.AnswerStoreTests", Guid.NewGuid().ToString("N"));
    private readonly TrialsTests.ProjectFixture _fixture;
    private readonly TrialsTests.SavedProposal _proposal;

    public AnswerStoreTests()
    {
        Directory.CreateDirectory(_root);
        _fixture = new TrialsTests.ProjectFixture(_root);
        _proposal = _fixture.SaveProposal();
    }

    public void Dispose()
    {
        _fixture.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static CorpusWordOpinion Opinion(string agent, string decision, string proposal, string signature = "{\"s\":1}") =>
        new("kitu", "kitu", signature, agent, decision, null, proposal, null);

    [Fact]
    public void ANewerAnswerOnTheSameWordAndReadingEndsTheOlderAndARepeatChangesNothing()
    {
        var repository = new CorpusWordOpinionRepository(_fixture.Database);
        repository.Record([Opinion(CorpusWordOpinionAgents.Person, "approve", "p1")], DateTime.UtcNow);
        repository.Record([Opinion(CorpusWordOpinionAgents.Person, "approve", "p1")], DateTime.UtcNow);
        Assert.Equal("approve", Assert.Single(repository.Standing(["kitu"])["kitu"]).Decision);

        repository.Record([Opinion(CorpusWordOpinionAgents.Person, "disapprove", "p2")], DateTime.UtcNow);
        Assert.Equal("disapprove", Assert.Single(repository.Standing(["kitu"])["kitu"]).Decision);
        Assert.Single(repository.ForProposal("p1"));
    }

    [Fact]
    public void APersonsAndTheAssistantsAnswersStandSideBySide()
    {
        var repository = new CorpusWordOpinionRepository(_fixture.Database);
        repository.Record([Opinion(CorpusWordOpinionAgents.Person, "approve", "p1"),
            Opinion(CorpusWordOpinionAgents.Assistant, "disapprove", "p1")], DateTime.UtcNow);
        Assert.Equal(2, repository.Standing(["kitu"])["kitu"].Count);
    }

    [Fact]
    public void AnAssistantsCorrectionInTheEnvelopeBlocksApplyUntilAPersonAnswersTheChange()
    {
        var correction = AnswerRecord(correction: true, by: AnswerAuthors.Assistant);
        var refusal = ApplyAuthorization.PendingCorrectionsRefusal(WithRecords(correction));
        Assert.Equal(RefusalCodes.ApplyPendingCorrections, refusal!.Code);

        // A person's Answer on the same change replaces the assistant's record, so nothing is pending.
        var replaced = AnswerOperations.WithoutAnswers(WithRecords(correction));
        Assert.Null(ApplyAuthorization.PendingCorrectionsRefusal(replaced));
        Assert.Null(ApplyAuthorization.PendingCorrectionsRefusal(WithRecords(AnswerRecord(correction: false, by: AnswerAuthors.Person))));
    }

    [Fact]
    public void ADiscardedReopenedDraftStillBlocksBecauseTheEnvelopeHoldsTheCorrection()
    {
        // The block reads the envelope being applied, so no store row can say "resolved" while the record stands.
        var envelope = WithRecords(AnswerRecord(correction: true, by: AnswerAuthors.Assistant));
        Assert.NotNull(ApplyAuthorization.PendingCorrectionsRefusal(envelope));
        Assert.NotNull(ApplyAuthorization.PendingCorrectionsRefusal(envelope));
    }

    [Fact]
    public void AnAnswerIntentNamesOneChangeOrGroupAndOneDecisionOrPromote()
    {
        static AnswerIntent Parse(string json) => AnswerIntentParser.Parse(JsonDocument.Parse(json).RootElement);
        Assert.Equal("approve", Parse("""{"decision":"approve","change":"c"}""").Decision);
        Assert.Equal("g", Parse("""{"decision":"misspelled","group":"g","rationale":"r"}""").Group);
        Assert.True(Parse("""{"promote":true,"change":"c"}""").Promote);
        Assert.Throws<ContractParseException>(() => Parse("""{"decision":"approve","change":"c","group":"g"}"""));
        Assert.Throws<ContractParseException>(() => Parse("""{"decision":"approve"}"""));
        Assert.Throws<ContractParseException>(() => Parse("""{"decision":"maybe","change":"c"}"""));
        Assert.Throws<ContractParseException>(() => Parse("""{"decision":"approve","promote":true,"change":"c"}"""));
        Assert.False(AnswerIntentParser.IsAnswer(JsonDocument.Parse("""{"decision":"approve","analysis":"a"}""").RootElement));
    }

    [Fact]
    public void AChangesTsvHoldsOneAnswerPerLine()
    {
        var intents = AnswerTsv.Parse("# note\nchange\tc1\tapprove\ngroup\tg1\tdisapprove\tbad gloss\nchange\tc2\tpromote\n");
        Assert.Equal(3, intents.Count);
        Assert.Equal("bad gloss", intents[1].Rationale);
        Assert.True(intents[2].Promote);
        Assert.Throws<ContractParseException>(() => AnswerTsv.Parse("change\tc1\tshrug\n"));
        Assert.Throws<ContractParseException>(() => AnswerTsv.Parse("\n"));
    }

    [Fact]
    public void TheAnswersDigestIgnoresOrderAndChangesWithAnyAnswer()
    {
        var one = AnswerRecord(false, CorpusWordOpinionAgents.Person);
        var two = one with { Change = "chg2", Decision = "approve" };
        var forward = AnswerOperations.Digest(WithRecords(one, two));
        Assert.Equal(forward, AnswerOperations.Digest(WithRecords(two, one)));
        Assert.NotEqual(forward, AnswerOperations.Digest(WithRecords(one)));
        Assert.Empty(AnswerOperations.WithoutAnswers(WithRecords(one, two)).Operations);
    }

    [Fact]
    public void AnAnswerNotInTheCurrentTrialIsRefusedBeforeApply()
    {
        var proposal = WithRecords(AnswerRecord(false, CorpusWordOpinionAgents.Person));
        var refusal = AnswerStoreWriter.Preflight(_fixture.Database, _fixture.Project, _proposal.Id.Value, proposal);
        Assert.NotNull(refusal);
        Assert.Equal("analysis-decision.change-not-in-trial", refusal!.Code);
    }

    private static AnswerRecord AnswerRecord(bool correction, string by) =>
        new("kitu", "chg1", null, "disapprove", by, true, "{}", "why", correction);

    private static Proposal WithRecords(params AnswerRecord[] records) =>
        new(new Dictionary<string, string> { ["analysis"] = "1.0" }, CanonicalId.Mint(), null,
            [.. records.Select(record => new OperationEnvelope(CanonicalId.Mint(), AnswerOperations.RecordKind,
                target: CanonicalId.Mint(), after: record.ToPayload()))]);
}
