using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyProposalTests(PristineProjectFixture pristine, Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task ADisposedObjectDuringApplyIsARefusalNotAFaultedJob()
    {
        var (path, pending) = await TriedPendingChange("apply-disposed");
        ProposalCommands.DisposedInApplyForTest.Value = path;
        CommandOutcome<ApplyPendingResult> applied;
        try
        {
            applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
                new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person),
                parserPath: FakeParser.ExecutablePath)), "Apply to finish after simulated disposal", StepBound);
        }
        finally { ProposalCommands.DisposedInApplyForTest.Value = null; }

        Assert.False(applied.Succeeded);
        Assert.Equal(HostRefusalCodes.CliUnexpected, applied.Refusal!.Code);
        Assert.Equal(FailureReason.StoreInconsistent, applied.Refusal.Reason);
    }

    [Fact]
    public async Task FinalizesADraftThenApplies()
    {
        var (path, pending) = await TriedPendingChange("finalize-then-apply");

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to finish", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
        Assert.Equal(pending.DraftId, applied.Value.Receipt!.ProposalId);
        Assert.Equal("Marked 1 word as incorrectly spelled.", applied.Value.Summary);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Changes);
    }

    [Fact]
    public async Task AppliesAFinalizedProposalFromItsCurrentTrial()
    {
        var (path, pending) = await TriedPendingChange("apply-finalized");
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, null, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to apply the proposal", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
    }

    [Fact]
    public async Task AppliedCandidateCanBeReusedAsTheNextBeforeAssessment()
    {
        const string word = "reuse-after-apply";
        var (path, pending) = await TriedPendingChange(word);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var evidence = applied.Value!.Receipt!.BeforeEvidence;
        Assert.True(evidence?.Bound, evidence?.Reason);
        Assert.Equal(1, evidence!.Words);
        Assert.NotNull(evidence.AssessmentId);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(path);
        var bindings = new BeforeAssessmentBindingRepository(database);
        var identity = captured.Value!.Token.SemanticIdentity;
        var bound = bindings.Find(identity, AssessmentKinds.Coverage);
        Assert.NotNull(bound);
        var record = new AssessmentRepository(database).Get(bound!);
        var scope = ScopeCodec.ReadTrial(record.ScopeJson, "test");

        var before = TrialBaselines.Assess(path, [word], RootFor(path), FakeParser.ExecutablePath,
            CancellationToken.None, new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit));

        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.Equal([bound], before.Value!.AssessmentIds);
    }

    [Fact]
    public async Task ALongerBeforeListAfterAnApplyParsesOnlyTheNewWords()
    {
        const string word = "reuse-longer-list";
        var (path, pending) = await TriedPendingChange(word);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.Parity!.Equal);
        Assert.True(applied.Value.Receipt.BeforeEvidence?.Bound);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(path);
        var bound = new BeforeAssessmentBindingRepository(database).Find(captured.Value!.Token.SemanticIdentity, AssessmentKinds.Coverage);
        var scope = ScopeCodec.ReadTrial(new AssessmentRepository(database).Get(bound!).ScopeJson, "test");

        var before = TrialBaselines.Assess(path, [word, "reuse-brand-new"], RootFor(path), FakeParser.ExecutablePath,
            CancellationToken.None, new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit));

        Assert.True(before.Succeeded, before.Refusal?.Code + ": " + before.Refusal?.Message);
        Assert.Equal(1, before.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(1, before.Value.ParseReuse.ParsedWords);
        Assert.Contains(bound, before.Value.AssessmentIds);
    }

    [Fact]
    public async Task AppliedTrialledProposalReportsGrammarParityWithTheTrial()
    {
        var (path, pending) = await TriedPendingChange("parity-equal");
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var parity = applied.Value!.Receipt!.Parity;
        Assert.NotNull(parity);
        Assert.True(parity!.Equal, parity.Reason);
        Assert.Matches("^sha256:[0-9a-f]{64}$", parity.TrialGrammarDigest);
        Assert.Equal(parity.TrialGrammarDigest, parity.AppliedGrammarDigest);
        Assert.Null(parity.DifferingObjects);

        var json = JsonSerializer.SerializeToElement(applied.Value.Receipt, SIL.Motif.Contract.MotifJson.CreateOptions())
            .GetProperty("parity");
        Assert.Equal(["trialGrammarDigest", "appliedGrammarDigest", "equal", "excluded"],
            json.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(GrammarParityReport.ExcludedFromDigest.ToArray(),
            json.GetProperty("excluded").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.True(json.GetProperty("equal").GetBoolean());
    }

    [Fact]
    public async Task AGrammarThatDiffersFromTheTrialsReportsNotEqualAndNamesTheObjects()
    {
        var (path, pending) = await TriedPendingChange("parity-trial");
        var (otherPath, _) = await NewPendingChange("parity-other");
        using var database = ProjectMotifDatabase.Open(path);
        var candidate = new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!))
            .Last(record => record.Invocation?.SourcePath is not null);
        var other = candidate.Invocation! with
        {
            SourcePath = otherPath,
            SourceBytesSha256 = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(otherPath),
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var parity = ProposalCommands.MeasureGrammarParity(other, path);
        output.WriteLine($"parity measurement (saved reload + both digests + diff): {clock.ElapsedMilliseconds} ms");

        Assert.False(parity.Equal);
        Assert.NotNull(parity.TrialGrammarDigest);
        Assert.NotEqual(parity.TrialGrammarDigest, parity.AppliedGrammarDigest);
        Assert.NotEmpty(parity.DifferingObjects!);
    }

    [Fact]
    public async Task ParityNamesWhyTheTrialsGrammarCouldNotBeMeasured()
    {
        var (path, pending) = await TriedPendingChange("parity-reasons");
        using var database = ProjectMotifDatabase.Open(path);
        var invocation = new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!))
            .Last(record => record.Invocation?.SourcePath is not null).Invocation!;

        var none = ProposalCommands.MeasureGrammarParity(null, path);
        Assert.False(none.Equal);
        Assert.Null(none.TrialGrammarDigest);
        Assert.Matches("^sha256:[0-9a-f]{64}$", none.AppliedGrammarDigest);
        Assert.Contains("names no grammar file", none.Reason, StringComparison.Ordinal);

        var changed = ProposalCommands.MeasureGrammarParity(
            invocation with { SourceBytesSha256 = "sha256:" + new string('0', 64) }, path);
        Assert.False(changed.Equal);
        Assert.Contains("changed since it was parsed", changed.Reason, StringComparison.Ordinal);

        var missing = ProposalCommands.MeasureGrammarParity(
            invocation with { SourcePath = Path.Combine(Path.GetDirectoryName(path)!, "no-such-grammar.fwdata") }, path);
        Assert.False(missing.Equal);
        Assert.Null(missing.TrialGrammarDigest);
        Assert.NotNull(missing.Reason);
    }

    [Fact]
    public async Task AFailedBeforeEvidenceBindingDoesNotFailTheApplyAndIsReported()
    {
        var (path, pending) = await TriedPendingChange("bind-failure");
        using (TestPoints.FailBindFor.Set(path))
        {
            var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
                new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
                "Apply to finish despite injected bind failure", StepBound);

            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            var report = applied.Value!.Receipt!.BeforeEvidence;
            Assert.False(report!.Bound);
            Assert.Contains("Injected before-evidence binding failure.", report.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AProposalReopenedForReviewIsAppliedUnderItsOwnId()
    {
        var (path, pending) = await TriedPendingChange("apply-reopened");
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        var reopened = ProposalCommands.Reopen(new ReopenRequest(path, ProductVersion, "review/" + pending.DraftId,
            pending.DraftId!), TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, null, TestActors.Person), parserPath: FakeParser.ExecutablePath)),
            "Apply to apply the proposal", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(pending.DraftId, applied.Value!.Receipt!.ProposalId);
    }

    [Fact]
    public void ARefusedApplyReopensANamedDraftUnderItsOwnNameAndId()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();
        var created = ProposalCommands.New(new NewDraftRequest(path, ProductVersion, "assistant-draft", "A gloss"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion, "assistant-draft",
            CanonicalId.Mint().Value, "en", "a gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "assistant-draft", "A gloss", "Why the gloss is right.");

        var outcome = PendingChangesWorkflow.Apply(new ApplyRequest(path, ProductVersion,
            created.Value!.ProposalId, TestActors.Person));

        Assert.Equal("apply.dry-run-missing", outcome.Refusal?.Code);
        using var database = ProjectMotifDatabase.Open(path);
        Assert.Equal(created.Value.ProposalId, new ProposalRepository(database).GetDraft("assistant-draft")
            .ProposalId.Value);
    }

    [Fact]
    public void TheTwoReleasedApplyRoutesShareOneResponseShape() =>
        Assert.All(new[] { "apply --proposal", "apply --all-pending" }, name =>
            Assert.Equal(typeof(ApplyPendingResult), SIL.Motif.Commands.Catalog.CommandCatalog.All
                .Single(command => command.Name == name).ResponseType));

    [Fact]
    public async Task RefusesWhenTheTrialIsNotCurrent()
    {
        var (path, pending) = await TriedPendingChange("stale-trial");
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion,
            PendingChanges.DraftName, CanonicalId.Mint().Value, "en", "a gloss added after the Trial"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        var outcome = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, pending.DraftId!, null, TestActors.Person),
            parserPath: FakeParser.ExecutablePath);

        Assert.Equal("apply.trial-stale", outcome.Refusal?.Code);
        Assert.NotEmpty(PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Changes);
    }

    [Fact]
    public async Task RefusesWithoutATrial()
    {
        var (path, pending) = await NewPendingChange("no-trial");

        var outcome = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, pending.DraftId!, null, TestActors.Person));

        Assert.Equal("apply.trial-missing", outcome.Refusal?.Code);
        Assert.Equal(pending.DraftId, PendingChanges.Load(new PendingChangesRequest(path, ProductVersion))
            .Value!.DraftId);
    }

    [Fact]
    public void AStaleRevisionIsRefusedEvenWhenTheProposalIsEmpty()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();
        var created = ProposalCommands.New(new NewDraftRequest(path, ProductVersion, "emptied", "Emptied"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);

        var outcome = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, created.Value!.ProposalId, "sha256:stale", TestActors.Person));

        Assert.Equal("apply.changes-changed", outcome.Refusal?.Code);
    }

    [Fact]
    public void AllPendingKeepsItsResponseShape()
    {
        using var response = JsonDocument.Parse(ProjectionJson.Serialize(ApplyPendingResult.NothingPending));

        Assert.Equal(["ok", "applied", "summary"],
            response.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.False(response.RootElement.GetProperty("applied").GetBoolean());
        Assert.Equal("Nothing to apply.", response.RootElement.GetProperty("summary").GetString());
    }

    private async Task<(string Path, PendingChangesSnapshot Pending)> TriedPendingChange(
        string word)
    {
        var (path, pending) = await NewPendingChange(word);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        var measured = await Wait.Bound(PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, pending.DraftId,
            pending.Revision, [word]), new Progress<MeasureProgress>(), CancellationToken.None, StepBound, runner),
            "Trial measurement to finish", StepBound + TimeSpan.FromSeconds(30));
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle after Trial", StepBound);
        return (path, PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!);
    }

    private Task<(string Path, PendingChangesSnapshot Pending)> NewPendingChange(string word)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = RootFor(path);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion,
            PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                word, OriginPage: "Texts")), TestActors.Person).Value!;
        return Task.FromResult((path, pending));
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "apply-proposal-root");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;
}
