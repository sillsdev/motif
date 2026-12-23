using SIL.Motif.Host;
using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class PendingApplyArgvTests(PristineProjectFixture pristine)
{
    private readonly IDisposable? _parser = FakeParser.WhenNoneInstalled();
    [Theory]
    [InlineData("dry-run", true)]
    [InlineData("dry-run", false)]
    public async Task EffectsSwitchKeepsTheProposalPositionalBeforeOrAfterIt(string verb, bool before)
    {
        var (path, _) = ReleasedProjectWithWord("effects-switch");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "effects-switch-worker");
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var id = CanonicalId.Mint().Value;
        var arguments = new List<string> { verb };
        if (before) arguments.Add("--effects");
        arguments.Add(id);
        if (!before) arguments.Add("--effects");
        arguments.AddRange(["--project", path, "--json"]);
        if (verb == "dry-run") arguments.Add("--wait");

        var result = await CliInProcess.RunAsync(root, null, true, arguments.ToArray());

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.DoesNotContain("Usage:", result.Error);
        using var failure = JsonDocument.Parse(result.Error);
        Assert.Equal("proposal.not-found", failure.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PendingWordApprovalRefusesBothCliAndEngineApply()
    {
        var (path, wordformId) = ReleasedProjectWithWord("pending-approval");
        Guid analysisId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = entry.LexemeFormOA;
                bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "pending-refusal");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var draft = ProposalCommands.New(new NewDraftRequest(path, "1.0", "other", "Other changes"), TestActors.Person);
        Assert.True(draft.Succeeded, draft.Refusal?.Message);
        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        var staged = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", pending.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "approve", CanonicalId.FromGuid(wordformId).Value,
                "pending-approval", StoredAnalysisId: CanonicalId.FromGuid(analysisId).Value)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var id = draft.Value!.ProposalId;
        var engine = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, id, null, TestActors.Person));
        var cli = await CliInProcess.RunAsync(root, null, false,
            "apply", "--proposal", id, "--project", path, "--json");
        Assert.Equal(RefusalCodes.ApplyPendingChanges, engine.Refusal?.Code);
        Assert.Contains("pending-approval", engine.Refusal!.Message);
        Assert.True(cli.ExitCode != 0, cli.Error);
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(cli.Error)!;
        Assert.Equal(engine.Refusal.Code, failure.Code);
        Assert.Contains("pending-approval", cli.Error);
    }

    [Fact]
    public async Task EmptyPendingDraftAllowsCliApplyOfARealProposal()
    {
        var (path, _) = ReleasedProjectWithWord("empty-pending", out var senseId);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "empty-pending-apply");
        var target = CanonicalId.FromGuid(senseId).Value;
        var created = ProposalCommands.New(new NewDraftRequest(path, "1.0", "other", "Other changes"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "other", target, "en", "new gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "other", "Edit a gloss", "Clarify the intended lexical meaning.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "other"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId).Succeeded);
        Assert.True(ProposalCommands.New(new NewDraftRequest(path, "1.0", PendingChanges.DraftName, "Pending"), TestActors.Person).Succeeded);
        await using var launcher = NewInProcessRunner(root);
        var outcome = await RunInProcessAsync(launcher.Options,
            ["apply", "--proposal", finalized.Value.ProposalId, "--project", path, "--force", "--json"], launcher);
        Assert.True(outcome.ExitCode == 0, outcome.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliApplyCanReopenWhileItsWorkerStartsIndexing(bool stallWorker)
    {
        const string gloss = "Gloss saved before Source indexing";
        var (path, _) = ReleasedProjectWithWord("apply-reopen", out var senseId);
        var root = Path.Combine(Directory.GetParent(Path.GetDirectoryName(path)!)!.FullName, "apply-reopen-worker");
        var created = ProposalCommands.New(new NewDraftRequest(path, "1.0", "edit", "Edit a gloss"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edit = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "edit",
            CanonicalId.FromGuid(senseId).Value, "en", gloss), TestActors.Person);
        Assert.True(edit.Succeeded, edit.Refusal?.Message);
        DraftRationale.Author(path, "edit", "Edit a gloss", "Clarify the intended lexical meaning.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "edit"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);

        var marker = Path.Combine(root, "source-index-reading");
        var timeout = TimeSpan.FromMinutes(2);
        var apply = CliProcess.Start(IsolatedRunner.Options(root), "apply", "--proposal", finalized.Value.ProposalId,
            "--project", path, "--force", "--json");
        CliProcess.RunnerUnderFaultHost(apply, "--source-index-read-marker", marker);
        // The startup gate's mutex lives under the native TMPDIR on macOS, so the child shares this process's.
        ShareStartupGate(apply);

        try
        {
            var result = await CliProcess.RunAsync(apply);
            Assert.True(result.ExitCode == 0, result.Error);
            await Wait.UntilAsync(() => File.Exists(marker), "The worker did not open the saved project for indexing.",
                timeout);

            if (stallWorker)
            {
                var open = CliProcess.Start(IsolatedRunner.Options(root), "project", "word-forming",
                    "--project", path, "--add", "7", "--json");
                open.Environment[MotifSettings.DeveloperCommands] = "1";
                ShareStartupGate(open);
                var opening = CliProcess.RunAsync(open);
                try
                {
                    Assert.True(await Wait.ForAsync(() => opening.IsCompleted, TimeSpan.FromSeconds(20)),
                        "The CLI did not refuse while the Source index worker held the project.");
                    var refusal = await opening;
                    Assert.True(refusal.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.Busy), refusal.Error);
                    using var json = JsonDocument.Parse(refusal.Error);
                    Assert.Equal("project.startup-busy", json.RootElement.GetProperty("code").GetString());
                    Assert.Contains("Source index worker", json.RootElement.GetProperty("message").GetString());
                    Assert.False(File.Exists(marker + ".release"));
                }
                finally
                {
                    File.WriteAllText(marker + ".release", "");
                    await opening;
                }
                return;
            }

            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ProjectStartupGate.WaitingForWorkerRead.Value = () => waiting.TrySetResult();
            Task<string> reopened;
            try
            {
                reopened = Task.Run(() =>
                {
                    using var cache = new FwDataProjectLoader().LoadCache(path);
                    var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senseId);
                    return sense.Gloss.get_String(cache.DefaultAnalWs).Text;
                });
            }
            finally { ProjectStartupGate.WaitingForWorkerRead.Value = null; }

            if (await Task.WhenAny(reopened, waiting.Task).WaitAsync(Wait.Scaled(timeout)) == waiting.Task)
                File.WriteAllText(marker + ".release", "");
            Assert.Equal(gloss, await Wait.Bound(reopened, "the reopened project read to return the saved gloss", timeout));
            Assert.True(waiting.Task.IsCompletedSuccessfully, "The opener did not wait for the worker's read.");

            IsolatedRunner.WaitUntilExited(root);
            using var database = ProjectMotifDatabase.Open(path);
            var jobs = new JobRepository(database).ListByProjectAndKind(ProjectWorkspaceKey.Compute(database.Project),
                SourceIndexRefresh.JobKind);
            Assert.Contains(jobs, job => job.Status == JobStatus.Completed);
        }
        finally
        {
            if (!File.Exists(marker + ".release")) File.WriteAllText(marker + ".release", "");
            IsolatedRunner.TryWaitUntilExited(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAllPendingWritesOneReceiptWithOptionalRevision(bool includeRevision)
    {
        var (path, wordformId) = ReleasedProjectWithWord("review-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "pending-apply-worker");
        var parser = FakeParser.Copy(root);
        var runner = IsolatedRunner.Process(root, parser);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var measured = await PendingChangesWorkflow.Measure(new MeasurePendingRequest(
            path, added.Value!.DraftId!, added.Value.Revision, ["review-word"]),
            new Progress<MeasureProgress>(), CancellationToken.None, runnerLauncher: runner);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        Assert.True(measured.Value!.EvidenceComplete);

        // `apply --all-pending` calls FromEnvironment internally, so run both variants via CliProcess.
        var apply = CliProcess.Start(runner.Options, "apply", "--all-pending", "--project", path);
        if (includeRevision)
        {
            apply.ArgumentList.Add("--revision");
            apply.ArgumentList.Add(added.Value.Revision);
        }
        apply.ArgumentList.Add("--json");
        var (exitCode, output, error) = await CliProcess.RunAsync(apply);

        Assert.True(exitCode == 0, $"CLI failed with {exitCode}: {error}{output}");
        ApplyAllPendingContract.Match("applied", exitCode, output, error);
        using var response = JsonDocument.Parse(output);
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(response.RootElement.GetProperty("applied").GetBoolean());
        Assert.Equal(added.Value.DraftId,
            response.RootElement.GetProperty("receipt").GetProperty("proposalId").GetString());
        Assert.Equal("Marked 1 word as incorrectly spelled.",
            response.RootElement.GetProperty("summary").GetString());

        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
        command.Parameters.AddWithValue("$proposal", added.Value.DraftId);
        Assert.Equal(1L, (long)command.ExecuteScalar()!);

        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            Assert.Contains("review-word", ApprovedMorphologyReader.ReadIncorrectSpellings(cache));
    }

    [Fact]
    public async Task AfterMotifsOwnApplyTheCliDryRunAndTrialRecaptureByThemselvesButAnOutsideSaveIsRefused()
    {
        var (path, wordformId) = ReleasedProjectWithWord("review-word", out var senseId);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "recapture-worker");
        var runner = IsolatedRunner.Process(root, FakeParser.Copy(root));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0",
            PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var measured = await PendingChangesWorkflow.Measure(new MeasurePendingRequest(
            path, added.Value!.DraftId!, added.Value.Revision, ["review-word"]),
            new Progress<MeasureProgress>(), CancellationToken.None, runnerLauncher: runner);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        var later = ProposalCommands.New(new NewDraftRequest(path, "1.0", "later", "A later gloss"), TestActors.Person);
        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "later",
            CanonicalId.FromGuid(senseId).Value, "en", "a later gloss"), TestActors.Person).Succeeded);
        var laterId = later.Value!.ProposalId;

        // Runner-backed verbs go through the real daemon because ReconcileParkedJobs owns Baseline recapture.
        async Task<(int ExitCode, string Output, string Error)> Cli(params string[] arguments)
        {
            var start = CliProcess.Start(runner.Options, arguments);
            return await CliProcess.RunAsync(start);
        }
        Task<(int ExitCode, string Output, string Error)> ReadCli(params string[] arguments) =>
            CliInProcess.RunAsync(CliProcess.CreateStartInfo(runner.Options.Root, runner.Options.ParserPath, false, arguments));

        var apply = await Cli("apply", "--all-pending", "--project", path, "--json");
        Assert.True(apply.ExitCode == 0, apply.Error + apply.Output);
        using (var applied = JsonDocument.Parse(apply.Output))
        {
            var receipt = applied.RootElement.GetProperty("receipt");
            Assert.True(receipt.GetProperty("effectsSummary").GetProperty("operationCount").GetInt32() > 0);
            Assert.True(File.Exists(receipt.GetProperty("effectsSummary").GetProperty("effectsFile").GetString()));
            Assert.True(receipt.GetProperty("effects").GetArrayLength() > 0);
        }

        var dryRun = await Cli("dry-run", "--project", path, laterId, "--wait", "--json");
        Assert.True(dryRun.ExitCode == 0, dryRun.Error + dryRun.Output);
        using (var dryRunResult = JsonDocument.Parse(dryRun.Output))
        {
            var projection = dryRunResult.RootElement;
            Assert.True(projection.GetProperty("effectsSummary").GetProperty("operationCount").GetInt32() > 0);
            Assert.True(File.Exists(projection.GetProperty("effectsSummary").GetProperty("effectsFile").GetString()));
            Assert.True(projection.GetProperty("operations").GetArrayLength() > 0);
            Assert.True(projection.GetProperty("effects").GetArrayLength() > 0);
        }
        var trial = await Cli("trial", "--project", path, laterId, "--wait", "--json");
        Assert.True(trial.ExitCode == 0, trial.Error + trial.Output);
        // A waited Trial prints its review summary with the gate, not the job's status.
        using (var summary = System.Text.Json.JsonDocument.Parse(trial.Output))
        {
            Assert.Equal("report", summary.RootElement.GetProperty("state").GetString());
            Assert.Equal("green", summary.RootElement.GetProperty("gate").GetProperty("state").GetString());
        }
        await AssertTheFourOutputsCarryTheAffectedAndCanaryRecords(ReadCli, path, laterId, trial.Output);
        // The first Trial's job went with its applied Proposal at Apply; the Dry Run and Trial after it stay.
        Assert.Equal(3, CompletedMeasureJobs(path).Length);
        Assert.All(CompletedMeasureJobs(path), status => Assert.StartsWith("completed", status));

        // A save made outside Motif: `dry-run` is refused until a capture.
        new FieldWorksSimulator(path).AddWordform("outside-word");
        var refusedDryRun = await ReadCli("dry-run", "--project", path, laterId, "--json");
        Assert.NotEqual(0, refusedDryRun.ExitCode);
        Assert.Contains("change.refresh-required", refusedDryRun.Error);
        var capture = await ReadCli("baseline", "capture", "--project", path, "--json");
        Assert.True(capture.ExitCode == 0, capture.Error + capture.Output);
        var accepted = await Cli("dry-run", "--project", path, laterId, "--wait", "--json");
        Assert.True(accepted.ExitCode == 0, accepted.Error + accepted.Output);

        // `trial` measures the Baseline before it queues, so it recaptures a saved project by itself.
        new FieldWorksSimulator(path).AddWordform("another-outside-word");
        var recaptured = await Cli("trial", "--project", path, laterId, "--wait", "--json");
        Assert.True(recaptured.ExitCode == 0, recaptured.Error + recaptured.Output);
    }

    [Fact]
    public async Task AWaitedTrialThatLosesAWordExitsWithTheLossCodeEvenWithNoReviewSets()
    {
        var (path, _) = ReleasedProjectWithWord("lost-word", out var senseId);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "loss-worker");
        var parser = FakeParser.Copy(root);
        var runnerOptions = IsolatedRunner.Options(root, parser);
        var analysis = JsonDocument.Parse(
            "{\"morphs\":[{\"form\":\"11111111-1111-1111-1111-111111111111\",\"msa\":\"33333333-3333-3333-3333-333333333333\",\"inflType\":null,\"guessedString\":null}]}").RootElement;
        object Phase(bool analysed) => new
        {
            words = new object[] { analysed
                ? new { word = "lost-word", outcome = "complete", analyses = new[] { analysis } }
                : new { word = "lost-word", outcome = "complete", signature = "-" } },
        };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", Phase(true), Phase(false));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var later = ProposalCommands.New(new NewDraftRequest(path, "1.0", "later", "A later gloss"), TestActors.Person);
        Assert.True(later.Succeeded, later.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "later",
            CanonicalId.FromGuid(senseId).Value, "en", "a later gloss"), TestActors.Person).Succeeded);

        await using var inProcess = new InProcessRunnerLauncher(runnerOptions);
        var trial = await RunInProcessAsync(runnerOptions, ["trial", "--project", path, later.Value!.ProposalId,
            "--wait", "--json"], inProcess);

        Assert.True(trial.ExitCode == SIL.Motif.Contract.Responses.FailureEnvelope.TrialLossExitCode, trial.Error + trial.Output);
        using var summary = JsonDocument.Parse(trial.Output);
        Assert.Equal("loss", summary.RootElement.GetProperty("gate").GetProperty("state").GetString());
    }

    [Fact]
    public async Task MeasuringPendingChangesAfterAnOutsideSaveIsRefusedUntilANewCapture()
    {
        var (path, wordformId) = ReleasedProjectWithWord("review-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "pending-refused-worker");
        var runner = IsolatedRunner.Process(root, FakeParser.Copy(root));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0",
            PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "review-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        new FieldWorksSimulator(path).AddWordform("outside-word");

        // `trial --pending` uses ProcessRunnerLauncher.FromEnvironment directly, so the accepted run uses CliProcess.
        Task<(int ExitCode, string Output, string Error)> InProcessCli(params string[] arguments) =>
            CliInProcess.RunAsync(CliProcess.CreateStartInfo(runner.Options.Root, runner.Options.ParserPath, true, arguments));
        async Task<(int ExitCode, string Output, string Error)> SubprocessCli(params string[] arguments)
        {
            var start = CliProcess.Start(runner.Options, arguments);
            start.Environment[MotifSettings.DeveloperCommands] = "1";
            return await CliProcess.RunAsync(start);
        }

        var refused = await InProcessCli("trial", "--pending", "--project", path, "--words", "review-word", "--wait", "--json");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("change.refresh-required", refused.Error + refused.Output);
        Assert.True((await InProcessCli("baseline", "capture", "--project", path, "--json")).ExitCode == 0);
        var accepted = await SubprocessCli("trial", "--pending", "--project", path, "--words", "review-word", "--wait", "--json");
        Assert.True(accepted.ExitCode == 0, accepted.Error + accepted.Output);
    }

    [Fact]
    public async Task ApplyAllPendingRefusesWhileTheProjectCarriesAReconciliationWarning()
    {
        var (path, _) = ReleasedProjectWithWord("marked-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "marked-pending-apply-worker");
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        ProjectReconciliationMarker.Mark(path);
        var projectBytes = File.ReadAllBytes(path);

        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, null, false, "apply", "--all-pending", "--project", path, "--json"));

        Assert.Equal(4, exitCode);
        Assert.Empty(output);
        using var failure = JsonDocument.Parse(error);
        Assert.Equal("apply.reconciliation-needed", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("StoreInconsistent", failure.RootElement.GetProperty("reason").GetString());
        Assert.Contains("Open Motif", failure.RootElement.GetProperty("message").GetString());
        Assert.Equal(projectBytes, File.ReadAllBytes(path));
        Assert.True(ProjectReconciliationMarker.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAllPendingWithNothingPendingSucceedsWithoutWritingAReceipt(bool asJson)
    {
        var (path, _) = ReleasedProjectWithWord("unchanged-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "empty-pending-apply-worker");
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var projectBytes = File.ReadAllBytes(path);

        var arguments = asJson
            ? new[] { "apply", "--all-pending", "--project", path, "--json" }
            : new[] { "apply", "--all-pending", "--project", path };
        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, null, false, arguments));

        Assert.Equal(0, exitCode);
        Assert.Empty(error);
        Assert.Equal(projectBytes, File.ReadAllBytes(path));
        if (asJson)
        {
            ApplyAllPendingContract.Match("empty", exitCode, output, error);
            using var response = JsonDocument.Parse(output);
            Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(response.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal("Nothing to apply.", response.RootElement.GetProperty("summary").GetString());
            Assert.DoesNotContain("code", response.RootElement.EnumerateObject().Select(property => property.Name));
        }
        else
        {
            Assert.Equal("Nothing to apply.", output.Trim());
        }
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts;";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
        command.CommandText = "SELECT COUNT(*) FROM Proposals;";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public async Task ApplyAllPendingReturnsBusyExitWhenFieldWorksHoldsTheProject()
    {
        var (path, wordformId) = ReleasedProjectWithWord("busy-apply-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "busy-pending-apply-worker");
        var parser = FakeParser.Copy(root);
        await using var runner = NewInProcessRunner(root, parser);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "busy-apply-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var measured = await PendingChangesWorkflow.Measure(new MeasurePendingRequest(
            path, added.Value!.DraftId!, added.Value.Revision, ["busy-apply-word"]),
            new Progress<MeasureProgress>(), CancellationToken.None, runnerLauncher: runner);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);

        using var held = new FieldWorksSimulator(path).Hold();
        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, parser, false, "apply", "--all-pending", "--project", path, "--json"));

        Assert.Equal(3, exitCode);
        ApplyAllPendingContract.Match("project-in-use", exitCode, output, error);
        Assert.Empty(output);
        using var failure = JsonDocument.Parse(error);
        Assert.Equal("project.in-use", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("Busy", failure.RootElement.GetProperty("reason").GetString());
        var unchanged = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(unchanged.Succeeded, unchanged.Refusal?.Message);
        Assert.Single(unchanged.Value!.Changes);
        // The lock is refused first: the Draft was never finalized and no Dry Run was queued.
        Assert.False(HasDryRunJob(path));
        Assert.Equal(0L, CountRows(path, "ProposalRevisions"));
    }

    private static long CountRows(string projectPath, string table)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task ApplyAllPendingReturnsRefusedExitAndCodeForAnUncertainOccurrence()
    {
        string path;
        SeededText text;
        using (var cache = pristine.NewScratch())
        {
            text = SeededProject.SeedText(cache, pristine.Seed);
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                .GetObject(text.FirstParagraphId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var contextWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("context-word", cache.DefaultVernWs));
                paragraph.SegmentsOS[0].AnalysesRS.Insert(1, contextWordform);
                paragraph.Contents = TsStringUtils.MakeString(
                    $"{SeededProject.AnalysedWordForm} context-word{SeededProject.PunctuationForm}",
                    cache.DefaultVernWs);
                paragraph.ParseIsCurrent = true;
            });
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "uncertain-pending-apply-worker");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
            new ChangeIntent("uncertain-apply-change", AnalysisChangeKinds.Reject,
                CanonicalId.FromGuid(text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(text.ApprovedAnalysisId).Value,
                Occurrence: new OccurrenceAnchor(text.TextId, text.FirstParagraphId, text.FirstSegmentId, 0))), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);

        using (var editCache = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            var editParagraph = editCache.ServiceLocator.GetInstance<IStTxtParaRepository>()
                .GetObject(text.FirstParagraphId);
            var segment = editCache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(text.FirstSegmentId);
            NonUndoableUnitOfWorkHelper.Do(editCache.ActionHandlerAccessor, () =>
            {
                var replacement = editCache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("changed-context-word", editCache.DefaultVernWs));
                segment.AnalysesRS.RemoveAt(1);
                segment.AnalysesRS.Insert(1, replacement);
                editParagraph.Contents = TsStringUtils.MakeString(
                    $"{SeededProject.AnalysedWordForm} changed-context-word{SeededProject.PunctuationForm}",
                    editCache.DefaultVernWs);
                editParagraph.ParseIsCurrent = true;
            });
            new FwDataProjectLoader().SavePrivate(editCache);
        }
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var rechecked = PendingChanges.Recheck(new RecheckPendingChangesRequest(path, "1.0", added.Value!.Revision));
        Assert.True(rechecked.Succeeded, rechecked.Refusal?.Message);
        Assert.Equal("uncertain", Assert.Single(rechecked.Value!.FitSummary).Status);

        using var noKick = TestPoints.SuppressKick.Set(true);
        var (exitCode, output, error) = await CliInProcess.RunAsync(
            CliProcess.CreateStartInfo(root, null, false, "apply", "--all-pending", "--project", path, "--json"));

        Assert.Equal(2, exitCode);
        Assert.Empty(output);
        using var failure = JsonDocument.Parse(error);
        Assert.Equal("apply.change-uncertain", failure.RootElement.GetProperty("code").GetString());
        Assert.Equal("Refused", failure.RootElement.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedPendingApplyReportsReceiptBoundaryOutcome(bool failAfterReceipt)
    {
        var (path, wordformId) = ReleasedProjectWithWord("reconciliation-word");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "reconciliation-pending-worker");
        var parser = FakeParser.Copy(root);
        var runner = IsolatedRunner.Process(root, parser);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var initial = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        var added = PendingChanges.Put(new PutPendingChangeRequest(path, "1.0", initial.Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "reconciliation-word", OriginPage: "Texts")), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var measured = await PendingChangesWorkflow.Measure(new MeasurePendingRequest(
            path, added.Value!.DraftId!, added.Value.Revision, ["reconciliation-word"]),
            new Progress<MeasureProgress>(), CancellationToken.None, runnerLauncher: runner);
        Assert.True(measured.Succeeded, measured.Refusal?.Message);

        string databasePath;
        using (var database = ProjectMotifDatabase.Open(path))
            databasePath = database.FullPath;
        var apply = CliProcess.Start(runner.Options, "apply", "--all-pending", "--project", path, "--json");
        CliProcess.UnderFaultHost(apply, "--no-runner",
            failAfterReceipt ? "--fail-after-receipt" : "--fail-receipt-write", path);
        using var process = TestChildren.Start(apply);
        TestChild? worker = null;
        try
        {
            // Started as the CLI's own kick would be, so a runner still retiring from Measure hands the job over.
            await WaitForDryRunJobAsync(path, process);
            worker = StartWorker(runner.Options with { IdleTimeout = TimeSpan.FromMinutes(5) }, path);
            await WaitForPendingProposalAnchorAsync(path, added.Value.DraftId!, process);
            await Wait.Bound(process.Exited, "the pending apply CLI to exit", TimeSpan.FromMinutes(30));
            var output = await process.Output;
            var error = await process.Error;

            if (failAfterReceipt)
            {
                Assert.True(process.ExitCode == 0,
                    $"Expected successful Apply exit 0, got {process.ExitCode}. stderr: {error} stdout: {output}");
                ApplyAllPendingContract.Match("applied", process.ExitCode, output, error);
                using var success = JsonDocument.Parse(output);
                Assert.True(success.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(success.RootElement.GetProperty("applied").GetBoolean());
                Assert.Empty(error);
            }
            else
            {
                Assert.True(process.ExitCode == 4,
                    $"Expected reconciliation exit 4, got {process.ExitCode}. stderr: {error} stdout: {output}");
                ApplyAllPendingContract.Match("reconciliation-needed", process.ExitCode, output, error);
                Assert.Empty(output);
                using var failure = JsonDocument.Parse(error);
                Assert.Equal("apply.reconciliation-needed", failure.RootElement.GetProperty("code").GetString());
                Assert.Equal("StoreInconsistent", failure.RootElement.GetProperty("reason").GetString());
                Assert.Contains("applied and saved to the project", failure.RootElement.GetProperty("message").GetString());
                Assert.Contains("recording that in the proposal store failed",
                    failure.RootElement.GetProperty("message").GetString());
            }

            using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
                Assert.Contains("reconciliation-word", ApprovedMorphologyReader.ReadIncorrectSpellings(cache));
            using var store = ProjectMotifDatabase.Open(path);
            using var connection = store.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $proposal;";
            command.Parameters.AddWithValue("$proposal", added.Value.DraftId);
            Assert.Equal(failAfterReceipt ? 1L : 0L, (long)command.ExecuteScalar()!);
            Assert.Equal(!failAfterReceipt, ProjectReconciliationMarker.Exists(path));
            Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
            if (failAfterReceipt)
                Assert.Equal("applied",
                    new ProposalRepository(store).Get(CanonicalId.Parse(added.Value.DraftId!)).Status);
            if (!failAfterReceipt) Assert.True(ProjectReconciliationMarker.Clear(path));
        }
        finally
        {
            worker?.Dispose();
        }
    }

    private static InProcessRunnerLauncher NewInProcessRunner(string root, string? parserPath = null) =>
        new(IsolatedRunner.Options(root, parserPath));

    private static async Task<(int ExitCode, string Output, string Error)> RunInProcessAsync(
        JobRunnerLaunchOptions options, string[] arguments, InProcessRunnerLauncher launcher,
        bool developerCommands = false)
    {
        var start = CliProcess.CreateStartInfo(options.Root, options.ParserPath, developerCommands);
        start.Environment[RunnerOptions.NamespaceVariable] = options.OwnerNamespace;
        start.Environment[RunnerOptions.IdleVariable] = "1";
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in start.Environment) environment[entry.Key] = entry.Value;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await Task.Run(() =>
        {
            using var noKick = TestPoints.SuppressKick.Set(true);
            return global::SIL.Motif.Cli.Program.Run(
                arguments, output, error, environment, (project, warn) => launcher.Start(project, warn));
        });
        await launcher.WhenIdleAsync();
        return (exitCode, output.ToString(), error.ToString());
    }

    private static TestChild StartWorker(JobRunnerLaunchOptions options, string wakeProjectPath)
    {
        var start = new ProcessStartInfo(options.WorkerExecutable!) { UseShellExecute = false };
        foreach (var argument in ProcessRunnerLauncher.LaunchArguments(options))
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(RunnerOptions.WakeProjectArgument);
        start.ArgumentList.Add(wakeProjectPath);
        return TestChildren.Start(start);
    }

    // Any state counts: a runner still alive from an earlier job may already have taken it.
    private static async Task WaitForDryRunJobAsync(string projectPath, TestChild process)
    {
        if (await Wait.ForAsync(() => HasDryRunJob(projectPath) || process.HasExited, TimeSpan.FromSeconds(60)) &&
            HasDryRunJob(projectPath)) return;
        if (process.HasExited)
        {
            await Wait.Bound(process.Exited, "the exited CLI to finish draining");
            throw new InvalidOperationException(
                $"The CLI exited with code {process.ExitCode} before queueing its Dry Run. stderr: {await process.Error}");
        }
        throw new TimeoutException("The CLI never queued its Dry Run.");
    }

    private static string[] CompletedMeasureJobs(string projectPath)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM Jobs WHERE Kind IN ('dry-run', 'trial') ORDER BY CreatedUtc;";
        using var reader = command.ExecuteReader();
        var statuses = new List<string>();
        while (reader.Read()) statuses.Add(reader.GetString(0));
        return [.. statuses];
    }

    private static bool HasDryRunJob(string projectPath)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = 'dry-run';";
        return (long)command.ExecuteScalar()! > 0;
    }

    private static async Task WaitForPendingProposalAnchorAsync(
        string projectPath, string proposalId, TestChild process)
    {
        if (await Wait.ForAsync(() => PendingProposalHasAnchor(projectPath, proposalId) || process.HasExited,
                TimeSpan.FromSeconds(60)) && PendingProposalHasAnchor(projectPath, proposalId)) return;
        if (process.HasExited)
        {
            await Wait.Bound(process.Exited, "the exited CLI to finish draining");
            throw new InvalidOperationException(
                $"The CLI exited with code {process.ExitCode} before writing the pending Proposal's Dry Run " +
                $"anchor. stderr: {await process.Error}");
        }
        throw new TimeoutException("The CLI never wrote the pending Proposal's Dry Run anchor.");
    }

    private static bool PendingProposalHasAnchor(string projectPath, string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT AnchorJson FROM Proposals WHERE ProposalId = $proposalId;";
        command.Parameters.AddWithValue("$proposalId", proposalId);
        return command.ExecuteScalar() is string { Length: > 0 };
    }

    // The save-boundary contract has FieldWorks release the project before it calls the verb.
    private static void ShareStartupGate(ProcessStartInfo start)
    {
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" })
            start.Environment[name] = TestTempDirectory.OriginalTempPath;
    }

    private (string Path, Guid WordformId) ReleasedProjectWithWord(string word) =>
        ReleasedProjectWithWord(word, out _);

    private (string Path, Guid WordformId) ReleasedProjectWithWord(string word, out Guid senseId)
    {
        using var cache = pristine.NewScratch();
        Guid wordformId = Guid.Empty, sense = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid;
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var lexSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(lexSense);
            sense = lexSense.Guid;
        });
        senseId = sense;
        new FwDataProjectLoader().Save(cache);
        return (cache.ProjectId.Path, wordformId);
    }

    // One record shape in the waited Trial, the summary, --latest, and the --out report row.
    private static async Task AssertTheFourOutputsCarryTheAffectedAndCanaryRecords(
        Func<string[], Task<(int ExitCode, string Output, string Error)>> cli, string path, string proposal, string waitedOutput)
    {
        var waited = System.Text.Json.Nodes.JsonNode.Parse(waitedOutput)!.AsObject();
        var jobId = waited["report"]!["pins"]!["trialJobId"]!.GetValue<string>();
        var rows = Path.Combine(Path.GetDirectoryName(path)!, "records.jsonl");
        var summary = await cli(["proposal", "trial", "--project", path, proposal, "--job", jobId, "--json"]);
        var latest = await cli(["proposal", "trial", "--project", path, proposal, "--latest", "--json"]);
        var written = await cli(["proposal", "trial", "--project", path, proposal, "--job", jobId, "--out", rows, "--select", "report", "--json"]);
        Assert.True(summary.ExitCode == 0 && latest.ExitCode == 0 && written.ExitCode == 0,
            summary.Error + latest.Error + written.Error + written.Output);
        var reportRow = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllLines(rows)[0])!["row"]!;
        var latestWhole = System.Text.Json.Nodes.JsonNode.Parse(latest.Output)!;
        var latestNode = latestWhole;
        var waitedReport = waited["report"]!;
        var expected = waitedReport["affected"]!.ToJsonString();
        var canary = waitedReport["canary"]!.ToJsonString();
        // Whole results hold them in their report; the summary and --latest hold them at top level.
        var carriers = new (string Name, System.Text.Json.Nodes.JsonNode Node)[] { ("waited", waitedReport),
            ("summary", System.Text.Json.Nodes.JsonNode.Parse(summary.Output)!), ("out", reportRow["report"] ?? reportRow), ("latest", latestNode) };
        foreach (var (name, carrier) in carriers)
        {
            Assert.True(carrier["affected"] is not null && carrier["canary"] is not null, name + ": " + carrier.ToJsonString()[..Math.Min(1500, carrier.ToJsonString().Length)]);
            Assert.Equal(expected, carrier["affected"]!.ToJsonString());
            Assert.Equal(canary, carrier["canary"]!.ToJsonString());
        }
        var affected = waitedReport["affected"]!.AsObject();
        foreach (var field in new[] { "universe", "count", "universeWords", "digest", "fallbacks", "gateWords", "scope", "marks", "screen" })
            Assert.True(affected.ContainsKey(field), field);
        var drawn = waitedReport["canary"]!.AsObject();
        foreach (var field in new[] { "size", "seed", "digest", "method", "requested" })
            Assert.True(drawn.ContainsKey(field), field);
    }

}
