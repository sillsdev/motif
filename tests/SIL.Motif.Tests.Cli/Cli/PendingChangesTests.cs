using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class PendingChangesTests
{
    private readonly IDisposable? _parser = FakeParser.WhenNoneInstalled();
    private readonly string _path;
    private readonly SeededProject _seed;

    public PendingChangesTests(PristineProjectFixture pristine)
    {
        _seed = pristine.Seed;
        using var scratch = pristine.NewScratch();
        _path = scratch.ProjectId.Path;
    }

    [Fact]
    public void RecapturingAnUnchangedProjectKeepsPendingChangeFitting()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            wordformId = Guid.Empty;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("same-save", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, "same-save-managed");
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "same-save")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        File.SetLastWriteTimeUtc(_path, File.GetLastWriteTimeUtc(_path).AddMinutes(1));
        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        var reloaded = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(first.Value!.Token.HasSameSemanticIdentity(second.Value!.Token));
        Assert.Equal(first.Value.Token.BundleDigest, second.Value.Token.BundleDigest);
        using var database = ProjectMotifDatabase.Open(_path);
        var project = new ProjectLocator(
            Path.GetFullPath(_path), Path.GetFileNameWithoutExtension(_path));
        var current = new BaselineRepository(database)
            .GetCurrent(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project));
        Assert.Equal(second.Value.Token, current!.Token);
        Assert.True(Assert.Single(reloaded.Value!.FitSummary).StillFits);
    }

    [Fact]
    public void CheckingAgainRefreshesTheFingerprintWhenAnUnrelatedWordChanged()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("still-here", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, "check-again-managed");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "still-here")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("unrelated", cache.DefaultVernWs)));
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var drifted = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.False(Assert.Single(drifted.Value!.FitSummary).StillFits);

        var checkedAgain = PendingChanges.Recheck(new RecheckPendingChangesRequest(_path, "1.0",
            drifted.Value.Revision));

        Assert.True(checkedAgain.Succeeded, checkedAgain.Refusal?.Message);
        Assert.True(Assert.Single(checkedAgain.Value!.FitSummary).StillFits);
        Assert.NotEqual(drifted.Value.Revision, checkedAgain.Value.Revision);
    }

    [Fact]
    public void CheckingAgainDoesNotRenewADeletedWordform()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("gone", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, "deleted-managed");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "gone")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.Delete());
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var drifted = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var checkedAgain = PendingChanges.Recheck(new RecheckPendingChangesRequest(_path, "1.0",
            drifted.Value!.Revision));

        Assert.True(checkedAgain.Succeeded, checkedAgain.Refusal?.Message);
        Assert.False(Assert.Single(checkedAgain.Value!.FitSummary).StillFits);
        Assert.Equal(drifted.Value.Revision, checkedAgain.Value.Revision);
    }

    [Fact]
    public void CheckingAgainDoesNotRenewAChangedSpellingStatus()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("spelling-decision", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, "spelling-decision-managed");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "spelling-decision")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.SpellingStatus = 1);
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var drifted = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.False(Assert.Single(drifted.Value!.FitSummary).StillFits);
        Assert.Contains("spelling status", string.Join(" ", drifted.Value.FitSummary[0].Reasons),
            StringComparison.OrdinalIgnoreCase);

        var checkedAgain = PendingChanges.Recheck(new RecheckPendingChangesRequest(_path, "1.0",
            drifted.Value.Revision));

        Assert.True(checkedAgain.Succeeded, checkedAgain.Refusal?.Message);
        Assert.False(Assert.Single(checkedAgain.Value!.FitSummary).StillFits);
        Assert.Equal(drifted.Value.Revision, checkedAgain.Value.Revision);
    }

    [Fact]
    public void PreflightRefusesAChangedSpellingStatus()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("preflight-spelling", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, "preflight-spelling-managed");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "preflight-spelling")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.SpellingStatus = 1);
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);

        var preflight = ProposalCommands.Preflight(new PreflightRequest(_path, "1.0",
            finalized.Value!.ProposalId));

        Assert.True(preflight.Succeeded, preflight.Refusal?.Message);
        var fit = Assert.Single(preflight.Value!.Changes);
        Assert.False(fit.StillFits);
        Assert.Contains("spelling status", fit.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("candidate")]
    [InlineData("add-candidate")]
    public void CheckingAgainDoesNotRenewAChangedAnalysisDecision(string kind)
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        Guid analysisId = Guid.Empty;
        string? morphId = null;
        string? msaId = null;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("analysis-decision", cache.DefaultVernWs));
                wordformId = wordform.Guid;
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
                morphId = entry.LexemeFormOA!.Guid.ToString("D");
                msaId = entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
                if (kind == "add-candidate") return;
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = entry.LexemeFormOA;
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                analysisId = analysis.Guid;
                if (kind == "candidate")
                    cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
            });
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, kind + "-decision-managed");
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        string? assessmentId = null;
        if (kind == "add-candidate")
        {
            assessmentId = CanonicalId.Mint().Value;
            var reading = new ParseAnalysis([new ParseMorph(morphId, msaId, null, null)]);
            using var database = ProjectMotifDatabase.Open(_path);
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: "Coverage",
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("parser-change", ["analysis-decision"]), "whitespace-and-punctuation", "1"),
            BaselineToken: JsonSerializer.Serialize(captured.Value!.Token),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([new AssessedWord("analysis-decision", "parsed", [], 0)
                {
                    Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0,
                        "analysis-decision", 0, false, false, false, [reading], []),
                }])
        ));
        }
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, kind, CanonicalId.FromGuid(wordformId).Value,
                "analysis-decision", AssessmentId: assessmentId, Reading: kind == "add-candidate"
                    ? new ParseAnalysis([new ParseMorph(morphId, msaId, null, null)]) : null,
                StoredAnalysisId: kind == "add-candidate" ? null : CanonicalId.FromGuid(analysisId).Value)), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                if (kind == "add-candidate")
                {
                    var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
                    var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
                    var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                    analysis.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = entry.LexemeFormOA;
                    bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                }
                else
                {
                    var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(analysisId);
                    cache.LangProject.DefaultUserAgent.SetEvaluation(analysis,
                        kind == "reject" ? Opinions.approves : Opinions.disapproves);
                }
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed).Succeeded);
        var drifted = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.False(Assert.Single(drifted.Value!.FitSummary).StillFits);

        var checkedAgain = PendingChanges.Recheck(new RecheckPendingChangesRequest(_path, "1.0",
            drifted.Value.Revision));

        Assert.True(checkedAgain.Succeeded, checkedAgain.Refusal?.Message);
        Assert.False(Assert.Single(checkedAgain.Value!.FitSummary).StillFits);
        Assert.Equal(drifted.Value.Revision, checkedAgain.Value.Revision);
    }

    [Fact]
    public void DefaultTrialQueuesTheTouchedWordAndTheCanaryFromOutsideIt()
    {
        var loader = new FwDataProjectLoader();
        Guid changedId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                changedId = factory.Create(TsStringUtils.MakeString("trial-changed", cache.DefaultVernWs)).Guid;
                factory.Create(TsStringUtils.MakeString("trial-untouched", cache.DefaultVernWs));
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "trial-managed")).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var changed = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(changedId).Value, "trial-changed")), TestActors.Person);
        Assert.True(changed.Succeeded, changed.Refusal?.Message);

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_path, "1.0", changed.Value!.DraftId!));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_path);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson);
        // The Affected Set is the touched word; the canary is the one word outside it.
        Assert.Equal(["trial-changed", "trial-untouched"], input.Words!.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ApplyingTheReviewedPendingChangeRecordsAReceiptAndClearsTheList()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("review-word", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "review-managed"));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(ProposalCommands.Label(new LabelRequest(_path, "1.0", PendingChanges.DraftName,
            "Correct word spelling")).Succeeded);
        Assert.True(DraftRationale.Write(_path, "1.0", PendingChanges.DraftName,
            "The project's spelling status needs correction.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        Assert.All(ProposalCommands.Preflight(new PreflightRequest(_path, "1.0", proposalId)).Value!.Changes,
            fit => Assert.True(fit.StillFits, fit.Reason));
        var dryRun = DryRunJobRunner.Run(_path, "1.0", proposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        using (var database = ProjectMotifDatabase.Open(_path))
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: CanonicalId.Parse(proposalId),
            ProposalIntentDigest: finalized.Value.IntentDigest,
            Assessor: "pangloss",
            Kind: "Correctness",
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("review", ["review-word"]), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(captured.Value!.Token),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([CorrectnessFixture.Word("review-word", true)])
        ));
        }
        StoredTrialJob.Record(_path, proposalId, assessmentId);

        var applied = ProposalCommands.Apply(new ApplyRequest(_path, "1.0", proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);
        using var stored = ProjectMotifDatabase.Open(_path);
        using var connection = stored.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", proposalId);
        Assert.Equal(1L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void LaterChoiceForSameStoredReadingReplacesEarlierChoiceAndBumpsRevision()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        Guid analysisId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("chosen-word", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
                bundle.MorphRA = entry.LexemeFormOA;
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                wordformId = wordform.Guid;
                analysisId = analysis.Guid;
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "choice-managed")).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var firstId = CanonicalId.Mint().Value;
        var secondId = CanonicalId.Mint().Value;
        var wordId = CanonicalId.FromGuid(wordformId).Value;
        var storedId = CanonicalId.FromGuid(analysisId).Value;
        var first = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(firstId, "approve", wordId, "chosen-word", StoredAnalysisId: storedId)), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var second = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", first.Value!.Revision,
            new ChangeIntent(secondId, "reject", wordId, "chosen-word", StoredAnalysisId: storedId)), TestActors.Person);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.NotEqual(first.Value.Revision, second.Value!.Revision);
        Assert.Equal(secondId, Assert.Single(second.Value.Changes).ChangeId);
        using var database = ProjectMotifDatabase.Open(_path);
        var draft = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        Assert.Single(draft["operations"]!.AsArray());
        Assert.Equal("defaultUserDisapproves", draft["operations"]![0]!["after"]!["member"]!.GetValue<string>());

        var returned = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", second.Value.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "candidate", wordId, "chosen-word",
                StoredAnalysisId: storedId)), TestActors.Person);
        Assert.True(returned.Succeeded, returned.Refusal?.Message);
        Assert.NotEqual(second.Value.Revision, returned.Value!.Revision);
        Assert.Empty(returned.Value.Changes);
    }

    [Fact]
    public void PreflightFlagsStoredAnalysisWhoseHumanOpinionChanged()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        Guid analysisId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("opinion-word", cache.DefaultVernWs));
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
                bundle.MorphRA = entry.LexemeFormOA;
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
                wordformId = wordform.Guid;
                analysisId = analysis.Guid;
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "opinion-managed")).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "candidate",
                CanonicalId.FromGuid(wordformId).Value, "opinion-word",
                StoredAnalysisId: CanonicalId.FromGuid(analysisId).Value)), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(analysisId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.disapproves));
            loader.Save(cache);
        }

        var refreshed = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        Assert.All(refreshed.Value!.FitSummary, fit =>
        {
            Assert.False(fit.StillFits);
            Assert.Contains(fit.Reasons, reason => reason.Contains("opinion", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void ApplyRefusesAssessmentThatDidNotMeasureChangedWord()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("changed-word", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "coverage-managed"));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var pending = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "changed-word")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.True(ProposalCommands.Label(new LabelRequest(_path, "1.0", PendingChanges.DraftName,
            "Correct spelling")).Succeeded);
        Assert.True(DraftRationale.Write(_path, "1.0", PendingChanges.DraftName,
            "Mark the chosen word's spelling as incorrect.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_path, "1.0", PendingChanges.DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        Assert.True(DryRunJobRunner.Run(_path, "1.0", proposalId).Succeeded);
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        using (var database = ProjectMotifDatabase.Open(_path))
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: CanonicalId.Parse(proposalId),
            ProposalIntentDigest: finalized.Value.IntentDigest,
            Assessor: "pangloss",
            Kind: "Correctness",
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("other", ["other-word"]), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(captured.Value!.Token),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([CorrectnessFixture.Word("other-word", true)])
        ));
        }

        var applied = ProposalCommands.Apply(new ApplyRequest(_path, "1.0", proposalId, TestActors.Person));

        Assert.Equal("apply.not-ready", applied.Refusal?.Code);
        Assert.Contains("changed-word", applied.Refusal!.Message, StringComparison.Ordinal);
        using var stored = ProjectMotifDatabase.Open(_path);
        Assert.Equal("proposed", new ProposalRepository(stored).Get(CanonicalId.Parse(proposalId)).Status);
    }

    [Fact]
    public void ASecondChangeForTheSameSlotIsRefusedWithoutLosingTheFirst()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("pending-word", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "pending-managed")).Succeeded);

        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var wordId = CanonicalId.FromGuid(wordformId).Value;
        var firstId = CanonicalId.Mint().Value;
        var secondId = CanonicalId.Mint().Value;
        var first = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            initial.Value!.Revision, new ChangeIntent(firstId, "incorrect-spelling", wordId, "pending-word")), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var second = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            first.Value!.Revision, new ChangeIntent(secondId, "incorrect-spelling", wordId, "pending-word")), TestActors.Person);
        Assert.Equal("change.slot-occupied", second.Refusal?.Code);
        Assert.Equal(secondId, second.Refusal?.Facts["changeId"]);
        Assert.Equal(firstId, second.Refusal?.Facts["existingChangeId"]);
        Assert.All(first.Value.FitSummary, fit => Assert.True(fit.StillFits,
            string.Join(" ", fit.Reasons)));
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);

        var stale = PendingChanges.Remove(new RemovePendingChangeRequest(_path, "1.0",
            initial.Value.Revision, firstId), TestActors.Person);
        Assert.Equal("change.revision-conflict", stale.Refusal?.Code);
        Assert.Equal(firstId, stale.Refusal?.Facts["changeId"]);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);

        var json = JsonSerializer.Serialize(first.Value);
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize<PendingChangesSnapshot>(json)));

        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => wordform.Delete());
            loader.Save(cache);
        }
        var afterDeletion = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.True(afterDeletion.Succeeded, afterDeletion.Refusal?.Message);
        Assert.All(afterDeletion.Value!.FitSummary, fit =>
        {
            Assert.False(fit.StillFits);
            Assert.Contains(fit.Reasons, reason => reason.Contains("deleted", StringComparison.Ordinal));
        });

        using (var database = ProjectMotifDatabase.Open(_path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            stored["composerProvenance"]!.AsArray().Clear();
            stored["operations"]![0]!["extensions"]!["changeFit"] = null;
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }
        var unmapped = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.True(unmapped.Succeeded, unmapped.Refusal?.Message);
        Assert.Single(unmapped.Value!.Changes);
        Assert.All(unmapped.Value.FitSummary, fit =>
            Assert.Contains(fit.Reasons, reason => reason.Contains("mapping or fingerprint", StringComparison.Ordinal)));

        using (var database = ProjectMotifDatabase.Open(_path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            stored["composerProvenance"]!.AsArray().Add(new JsonObject
            {
                ["changeId"] = firstId, ["wordformId"] = wordId,
                ["word"] = "pending-word", ["kind"] = "incorrect-spelling",
                ["operationIds"] = new JsonArray(stored["operations"]![0]!["operationId"]!.GetValue<string>()),
            });
            stored["operations"]![0]!["extensions"]!.AsObject().Remove("changeId");
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }
        var orphaned = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        Assert.Single(orphaned.Value!.Changes);
        var removedOrphan = PendingChanges.Remove(new RemovePendingChangeRequest(_path, "1.0",
            orphaned.Value.Revision, firstId), TestActors.Person);
        Assert.True(removedOrphan.Succeeded, removedOrphan.Refusal?.Message);
        Assert.Empty(removedOrphan.Value!.Changes);
    }

    [Fact]
    public void AWordWithoutUniqueWordformIdentityIsRefusedWithFacts()
    {
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                factory.Create(TsStringUtils.MakeString("same-form", cache.DefaultVernWs));
                factory.Create(TsStringUtils.MakeString("same-form", cache.DefaultVernWs));
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "ambiguous-managed")).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var changeId = CanonicalId.Mint().Value;

        var outcome = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            initial.Value!.Revision, new ChangeIntent(changeId, "incorrect-spelling", "", "same-form")), TestActors.Person);

        Assert.Equal("change.wordform-ambiguous", outcome.Refusal?.Code);
        Assert.Equal(changeId, outcome.Refusal?.Facts["changeId"]);
        Assert.Equal("same-form", outcome.Refusal?.Facts["word"]);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("candidate")]
    public void OpinionRequiresAnExplicitAnalysisIdentity(string kind)
    {
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var outcome = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0",
            initial.Value!.Revision, new ChangeIntent(CanonicalId.Mint().Value, kind, "", "word",
                Reading: new ParseAnalysis([new ParseMorph(null, null, null, "word")]))), TestActors.Person);

        Assert.Equal("change.analysis-identity-required", outcome.Refusal?.Code);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("add-candidate")]
    public void AParserReadingWithoutAssessmentIsRefused(string kind)
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("pending-reading", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "reading-managed")).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));
        var firstId = CanonicalId.Mint().Value;
        var wordId = CanonicalId.FromGuid(wordformId).Value;
        var reading = new ParseAnalysis([new ParseMorph(null, null, null, "pending-reading")]);
        var result = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(firstId, kind, wordId, "pending-reading", Reading: reading,
                ReadingIndex: 0)), TestActors.Person);

        Assert.Equal("change.assessment-required", result.Refusal?.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(_path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void AnIncorrectSpellingFromAParsedWordIsAcceptedWithItsAssessment()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("misspelled", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "spelling-managed")).Succeeded);
        const string assessmentId = "spelling-assessment";
        RecordParseAssessment(_path, assessmentId, "misspelled");
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                "misspelled", assessmentId, OriginPage: "Texts")), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.Equal("incorrect-spelling", Assert.Single(put.Value!.Changes).Kind);
    }

    [Fact]
    public void AnAssessmentFromAnOlderBaselineIsRefusedNamingItAndBothCaptureTimes()
    {
        var loader = new FwDataProjectLoader();
        Guid wordformId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("stale-word", cache.DefaultVernWs)).Guid);
            loader.Save(cache);
        }
        var managed = Path.Combine(Path.GetDirectoryName(_path)!, "stale-managed");
        var older = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(older.Succeeded, older.Refusal?.Message);
        const string assessmentId = "stale-assessment";
        RecordParseAssessment(_path, assessmentId, "stale-word");
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("another-word", cache.DefaultVernWs)));
            loader.Save(cache);
        }
        var newer = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), managed);
        Assert.True(newer.Succeeded, newer.Refusal?.Message);
        Assert.NotEqual(older.Value!.Token.CapturedUtc, newer.Value!.Token.CapturedUtc);
        var initial = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                "stale-word", assessmentId, OriginPage: "Texts")), TestActors.Person);

        Assert.Equal("change.assessment-stale", put.Refusal?.Code);
        Assert.Contains(assessmentId, put.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains(older.Value.Token.CapturedUtc, put.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(newer.Value.Token.CapturedUtc, put.Refusal.Message, StringComparison.Ordinal);
    }

    private static void RecordParseAssessment(string path, string assessmentId, string word)
    {
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        var reading = new ParseAnalysis([new ParseMorph(null, null, null, word)]);
        var assessedWord = new AssessedWord(word, "analysed", [new ParsedAnalysis(null, [], 0, "sha256:spelling")])
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, false, false, false, [reading], []),
        };
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: AssessmentKind.Coverage.ToStoredKind(),
            ScopeJson: "{}",
            ScopeDigest: "sha256:spelling-scope",
            Subject: new AssessmentSubject.Words(Selection.Create("Spelling", [word]), "whitespace-and-punctuation", "1"),
            BaselineToken: JsonSerializer.Serialize(baseline.Token),
            OutcomeDigest: "sha256:spelling-outcome",
            SemanticDigest: "sha256:spelling-semantic",
            GrammarSourceSha256: "sha256:spelling-grammar",
            ModelFingerprint: "spelling-test",
            Pipeline: "spelling-test",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([assessedWord]),
            SavedUtc: "2026-09-30T12:00:00Z"
        ));
    }

    [Fact]
    public void WordformLookupAcceptsCanonicallyEquivalentUnicode()
    {
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_path)!)
        using (var cache = loader.LoadCacheForWrite(_path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("a\u0301", cache.DefaultVernWs)));
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path),
            Path.Combine(Path.GetDirectoryName(_path)!, "unicode-managed")).Succeeded);
        var current = PendingChanges.Load(new PendingChangesRequest(_path, "1.0"));

        var put = PendingChanges.Put(new PutPendingChangeRequest(_path, "1.0", current.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", "", "\u00e1")), TestActors.Person);

        Assert.True(put.Succeeded, put.Refusal?.Message);
        Assert.True(Assert.Single(put.Value!.FitSummary).StillFits);
    }
}
