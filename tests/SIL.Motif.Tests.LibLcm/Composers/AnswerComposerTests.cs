using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class AnswerComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly IWfiWordform _sita;
    private readonly ReadingSignature _reading;

    public AnswerComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _sita = Seed("sita");
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .First(item => item.LexemeFormOA is not null && item.MorphoSyntaxAnalysesOC.Any());
        var morphs = $$"""[{"form":"{{CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value}}","msa":"{{CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value}}"}]""";
        var added = EditAnalysisDecisionComposer.Build(_cache, EditAnalysisDecisionIntentParser.Parse(
            JsonDocument.Parse($$"""{"decision":"add-reading","wordform":"{{CanonicalId.FromGuid(_sita.Guid).Value}}","morphs":{{morphs}}}""").RootElement));
        Apply(added);
        _reading = ReadingSignatureReader.Read(_sita.AnalysesOC.Single())!;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void APersonsApprovalOfAChangeIsTheDefaultUsersEvaluation()
    {
        var composed = Build(Change("sita"), Intent("approve"), assistant: false);
        Apply(composed.Operations);

        Assert.Equal(Opinions.approves, _sita.AnalysesOC.Single().GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        Assert.Equal(AnswerAuthors.Person, composed.Record.By);
        Assert.False(composed.Record.Correction);
        Assert.Contains(composed.Operations, operation => operation.Kind == AnswerOperationKinds.Record);
        Assert.All(composed.Operations, operation => Assert.True(AnswerOperations.IsAnswer(operation)));
    }

    [Fact]
    public void ADisapprovalAndAMisspellingAreRecordedByAPerson()
    {
        Apply(Build(Change("sita"), Intent("disapprove"), assistant: false).Operations);
        Assert.Equal(Opinions.disapproves, _sita.AnalysesOC.Single().GetAgentOpinion(_cache.LangProject.DefaultUserAgent));

        Apply(Build(Change("sita"), Intent("misspelled"), assistant: false).Operations);
        Assert.Equal(2, _sita.SpellingStatus);
    }

    [Fact]
    public void AnApprovalOfAReadingTheWordLacksCreatesTheAnalysis()
    {
        var kitu = Seed("kitu");
        var composed = Build(Change("kitu"), Intent("approve"), assistant: false);
        Apply(composed.Operations);

        var made = Assert.Single(kitu.AnalysesOC);
        Assert.Equal(Opinions.approves, made.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
    }

    [Fact]
    public void AnAssistantApprovalIsNeverTheDefaultUsers()
    {
        var composed = Build(Change("sita"), Intent("approve"), assistant: true);
        Apply(composed.Operations);

        var analysis = _sita.AnalysesOC.Single();
        Assert.Equal(Opinions.noopinion, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        var assistant = MotifAssistantAgent.IdentityOf(_cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version);
        Assert.True(analysis.EvaluationsRC.Single(item => item.Owner.Guid == assistant).Approves);
        Assert.Equal(AnswerAuthors.Assistant, composed.Record.By);
    }

    [Fact]
    public void AnAssistantApprovalOfAMissingReadingCreatesTheAnalysisAndStillNeverTheDefaultUsers()
    {
        var kitu = Seed("kitu");
        Apply(Build(Change("kitu"), Intent("approve"), assistant: true).Operations);

        var made = Assert.Single(kitu.AnalysesOC);
        Assert.Equal(Opinions.noopinion, made.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        var assistant = MotifAssistantAgent.IdentityOf(_cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version);
        Assert.True(made.EvaluationsRC.Single(item => item.Owner.Guid == assistant).Approves);
    }

    [Fact]
    public void OverturningAPersonsDecisionNeedsARationale()
    {
        Apply(Build(Change("sita"), Intent("approve"), assistant: false).Operations);

        var person = Assert.Throws<AnswerRefusal>(() => Build(Change("sita"), Intent("disapprove"), assistant: false));
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, person.Code);
        var assistant = Assert.Throws<AnswerRefusal>(() => Build(Change("sita"), Intent("disapprove"), assistant: true));
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, assistant.Code);

        var recorded = Build(Change("sita"), Intent("disapprove", "the gloss is wrong"), assistant: false);
        Assert.True(recorded.Record.Correction);
    }

    [Fact]
    public void AnAssistantsCorrectionIsRecordedButChangesNothingInTheProject()
    {
        Apply(Build(Change("sita"), Intent("approve"), assistant: false).Operations);

        var composed = Build(Change("sita"), Intent("disapprove", "the gloss is wrong"), assistant: true);

        Assert.True(composed.Record.Correction);
        var only = Assert.Single(composed.Operations);
        Assert.Equal(AnswerOperationKinds.Record, only.Kind);
        Apply(composed.Operations);
        Assert.Equal(Opinions.approves, _sita.AnalysesOC.Single().GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
    }

    [Fact]
    public void AnAssistantsMisspelledAgainstAPersonsApprovalOfAnotherReadingOfAHeldWordIsACorrection()
    {
        Apply(Build(Change("sita"), Intent("approve"), assistant: false).Operations);
        string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        var other = new ReadingSignature([new ReadingMorpheme(Id(5), Id(900001), [], ReadingSenseStatus.Resolved, Id(105), Id(205), null, true, null, [])]);
        var change = new TrialChange("sita", ReadingChangeIds.Of("sita", ReadingChangeIds.Added, other),
            ReadingChangeIds.GroupOf(ReadingChangeIds.Added, other), ReadingChangeIds.Added, other);

        var refused = Assert.Throws<AnswerRefusal>(() => Build(change, Intent("misspelled"), assistant: true));
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, refused.Code);
        Assert.True(Build(change, Intent("misspelled", "it is a typo"), assistant: true).Record.Correction);
    }

    [Fact]
    public void ARecordedCorrectionRemovesNoObject()
    {
        Apply(Build(Change("sita"), Intent("approve"), assistant: false).Operations);
        var objects = _cache.ServiceLocator.GetInstance<ICmObjectRepository>().Count;

        // An Answer that removed anything would stop this Apply, so it also shows the Answer removes nothing.
        Apply(Build(Change("sita"), Intent("disapprove", "the gloss is wrong"), assistant: false).Operations);

        Assert.True(_cache.ServiceLocator.GetInstance<ICmObjectRepository>().Count >= objects);
    }

    private TrialChange OtherReadingChange()
    {
        string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        var other = new ReadingSignature([new ReadingMorpheme(Id(5), Id(900001), [], ReadingSenseStatus.Resolved, Id(105), Id(205), null, true, null, [])]);
        return new TrialChange("sita", ReadingChangeIds.Of("sita", ReadingChangeIds.Added, other),
            ReadingChangeIds.GroupOf(ReadingChangeIds.Added, other), ReadingChangeIds.Added, other);
    }

    [Fact]
    public void AnAssistantsMisspelledOnAHeldWordIsACorrectionWhenAPersonApprovedAReadingWhileItWasWordListOnly()
    {
        var change = OtherReadingChange();

        var bare = AnswerComposer.Build(_cache, change, Intent("misspelled"), true, _ => null, _ => null, null, personApprovesAny: _ => false);
        Assert.False(bare.Record.Correction);
        var refused = Assert.Throws<AnswerRefusal>(() =>
            AnswerComposer.Build(_cache, change, Intent("misspelled"), true, _ => null, _ => null, null, personApprovesAny: _ => true));
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, refused.Code);
    }

    [Fact]
    public void AnAssistantsMisspelledIsACorrectionWhenAHumanAgentOtherThanTheDefaultUserApprovedAReading()
    {
        var other = Seed("sita2");
        var analysis = _sita.AnalysesOC.Single();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var agent = _cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create();
            _cache.LangProject.AnalyzingAgentsOC.Add(agent);
            agent.Human = true;
            analysis.SetAgentOpinion(agent, Opinions.approves);
        });
        Assert.NotNull(other);

        var refused = Assert.Throws<AnswerRefusal>(() => Build(OtherReadingChange(), Intent("misspelled"), assistant: true));
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, refused.Code);
    }

    [Fact]
    public void APersonPromotesTheAssistantsAgentApprovalAsTheirOwn()
    {
        Apply(Build(Change("sita"), Intent("approve"), assistant: true).Operations);
        var analysis = _sita.AnalysesOC.Single();
        Assert.Equal(Opinions.noopinion, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));

        var promoted = Build(Change("sita"), new AnswerIntent(null, Change("sita").Id, null, null, true), assistant: false);
        Apply(promoted.Operations);

        Assert.Equal(Opinions.approves, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        Assert.Equal("analysis-decision.promote-person-only", Assert.IsType<AnswerRefusal>(Assert.ThrowsAny<InvalidOperationException>(() =>
            Build(Change("sita"), new AnswerIntent(null, Change("sita").Id, null, null, true), assistant: true))).Code);
    }

    [Fact]
    public void AChangeOrGroupTheTrialDoesNotHoldIsRefused()
    {
        var trial = new[] { Change("sita") };
        Assert.Single(AnswerComposer.Select(trial, new AnswerIntent("approve", trial[0].Id, null, null, false)));
        Assert.Single(AnswerComposer.Select(trial, new AnswerIntent("approve", null, trial[0].Group, null, false)));
        Assert.Equal(RefusalCodes.AnalysisDecisionChangeNotInTrial,
            Assert.Throws<AnswerRefusal>(() => AnswerComposer.Select(trial, new AnswerIntent("approve", "nope", null, null, false))).Code);
        Assert.Equal(RefusalCodes.AnalysisDecisionChangeNotInTrial,
            Assert.Throws<AnswerRefusal>(() => AnswerComposer.Select(trial, new AnswerIntent("approve", null, "nope", null, false))).Code);
    }

    [Fact]
    public void AnAnswerDoesNotChangeTheIntentDigestAndTheAnswersDigestIgnoresOrder()
    {
        var one = Build(Change("sita"), Intent("approve"), assistant: false);
        var two = Build(Change("sita"), Intent("disapprove", "no"), assistant: true);
        var bare = new Proposal(new Dictionary<string, string>(), CanonicalId.Parse("a1b2c3d4-0000-4000-8000-000000000001"), null, []);
        Proposal With(IEnumerable<OperationEnvelope> operations) => new(bare.ContractVersions, bare.ProposalId, null, [.. operations]);

        Assert.Equal(IntentDigest.Compute(bare), IntentDigest.Compute(With(one.Operations)));
        Assert.Equal(IntentDigest.Compute(bare), IntentDigest.Compute(With(one.Operations.Concat(two.Operations))));
        Assert.Equal(AnswerOperations.Digest(With(one.Operations.Concat(two.Operations))),
            AnswerOperations.Digest(With(two.Operations.Concat(one.Operations))));
        Assert.NotEqual(AnswerOperations.Digest(With(one.Operations)), AnswerOperations.Digest(With(two.Operations)));
        Assert.NotEqual(AnswerOperations.Digest(bare), AnswerOperations.Digest(With(one.Operations)));
    }

    private ComposedAnswer Build(TrialChange change, AnswerIntent intent, bool assistant) =>
        AnswerComposer.Build(_cache, change, intent, assistant, _ => null, _ => null, null);

    private TrialChange Change(string word)
    {
        var id = ReadingChangeIds.Of(word, ReadingChangeIds.Added, _reading);
        return new(word, id, ReadingChangeIds.GroupOf(ReadingChangeIds.Added, _reading), ReadingChangeIds.Added, _reading);
    }

    private static AnswerIntent Intent(string decision, string? rationale = null) => new(decision, "x", null, rationale, false);

    private void Apply(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["analysis"] = "1.0", ["texts"] = "1.0" },
            CanonicalId.Mint(), null, operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    private IWfiWordform Seed(string form)
    {
        IWfiWordform created = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => created = _cache.ServiceLocator
            .GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(form, _cache.DefaultVernWs)));
        return created;
    }
}
