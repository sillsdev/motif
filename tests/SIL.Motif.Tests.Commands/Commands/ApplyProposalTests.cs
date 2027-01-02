using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed partial class ApplyProposalTests(
    PristineProjectFixture pristine, ApplyProposalTests.TriedTemplate template, ITestOutputHelper output)
    : IClassFixture<ApplyProposalTests.TriedTemplate>
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);
    private const string TemplateWord = "template-pending";

    public sealed class TriedTemplate : IDisposable
    {
        private readonly PristineProjectFixture _pristine;
        private readonly string _root = MachineScope.UniqueScratch("motif-apply-template-");
        private readonly string _workDir;
        private readonly string _snapshotDir;
        private readonly string _scratchSnapshotDir;
        private readonly List<string> _trialScratchDirs = [];
        private bool _built;
        private PendingChangesSnapshot? _pending;

        public string ParserPath { get; }
        public CommandCost? CaptureCost { get; private set; }
        public CommandCost? TrialCost { get; private set; }

        public TriedTemplate(PristineProjectFixture pristine)
        {
            _pristine = pristine;
            _workDir = Path.Combine(_root, "work");
            _snapshotDir = Path.Combine(_root, "snapshot");
            _scratchSnapshotDir = Path.Combine(_root, "scratch-snapshot");
            Directory.CreateDirectory(_root);
            ParserPath = FakeParser.Copy(Path.Combine(_root, "parser"));
            FakeParser.WriteGrammarDigest(ParserPath, new string('b', 64));
        }

        public async Task<(string Path, PendingChangesSnapshot Pending)> RestoreAsync()
        {
            if (!_built) await BuildAsync();
            if (Directory.Exists(_workDir)) Directory.Delete(_workDir, true);
            CopyDirectory(_snapshotDir, _workDir);
            for (var index = 0; index < _trialScratchDirs.Count; index++)
            {
                var target = _trialScratchDirs[index];
                if (Directory.Exists(target)) Directory.Delete(target, true);
                CopyDirectory(Path.Combine(_scratchSnapshotDir, index.ToString()), target);
            }
            return (Path.Combine(_workDir, NewLangProjFixture.ProjectName + ".fwdata"), _pending!);
        }

        private async Task BuildAsync()
        {
            Directory.CreateDirectory(_workDir);
            var projectPath = Path.Combine(_workDir, NewLangProjFixture.ProjectName + ".fwdata");
            Guid wordformId = Guid.Empty;
            using (var scratch = _pristine.NewScratch())
            {
                var scratchDir = Path.GetDirectoryName(scratch.ProjectId.Path)!;
                NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                    wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(TemplateWord, scratch.DefaultVernWs)).Guid);
                new FwDataProjectLoader().SavePrivate(scratch);
                PristineProjectFixture.CopyFieldWorksProjectFiles(scratchDir, _workDir);
            }
            var root = RootFor(projectPath);
            var (captured, captureCost) = await CommandCost.OfAsync(() => Task.FromResult(
                BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root)), () => [_workDir]);
            Assert.True(captured.Succeeded);
            CaptureCost = captureCost;
            var pending = PendingChanges.Put(new PutPendingChangeRequest(projectPath, ProductVersion,
                PendingChanges.Load(new PendingChangesRequest(projectPath, ProductVersion)).Value!.Revision,
                new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                    TemplateWord, OriginPage: "Texts")), TestActors.Person).Value!;
            await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root, ParserPath)))
            {
                // Drain the source-index job queued by Capture above before measuring Trial's own cost.
                runner.Start(projectPath);
                await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to finish Capture's source-index", StepBound);
                var (_, trialCost) = await CommandCost.OfAsync(async () =>
                {
                    var jobId = await DraftTrials.RunAsync(projectPath, pending.DraftId!, [TemplateWord], runner);
                    await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle after Trial", StepBound);
                    return jobId;
                }, () => [_workDir, .. TrialScratchDirs(projectPath)]);
                TrialCost = trialCost;
            }
            // Checkpoint and release SQLite before snapshotting the directory.
            using (var database = ProjectMotifDatabase.Open(projectPath))
            {
                using (var connection = database.OpenConnection())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    command.ExecuteNonQuery();
                }
            }
            _trialScratchDirs.AddRange(TrialScratchDirs(projectPath));
            _pending = PendingChanges.Load(new PendingChangesRequest(projectPath, ProductVersion)).Value!;
            CopyDirectory(_workDir, _snapshotDir);
            for (var index = 0; index < _trialScratchDirs.Count; index++)
                CopyDirectory(_trialScratchDirs[index], Path.Combine(_scratchSnapshotDir, index.ToString()));
            _built = true;
        }

        private static string[] TrialScratchDirs(string projectPath)
        {
            using var database = ProjectMotifDatabase.Open(projectPath);
            return new SIL.Motif.Worker.Jobs.JobRepository(database).ListByProjectAndKind(
                    SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(database.Project), "trial")
                .Select(job => SIL.Motif.Worker.Jobs.TrialScratchPath.ForJob(job.JobId))
                .Where(Directory.Exists).ToArray();
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            foreach (var dir in Directory.EnumerateDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }

        public void Dispose()
        {
            foreach (var dir in _trialScratchDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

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
                parserPath: template.ParserPath)), "Apply to finish after simulated disposal", StepBound);
        }
        finally { ProposalCommands.DisposedInApplyForTest.Value = null; }

        Assert.False(applied.Succeeded);
        Assert.Equal(HostRefusalCodes.CliUnexpected, applied.Refusal!.Code);
        Assert.Equal(FailureReason.InternalError, applied.Refusal.Reason);
    }

    [Fact]
    public async Task FinalizesADraftThenApplies()
    {
        var (path, pending) = await TriedPendingChange("finalize-then-apply");

        var (applied, applyCost) = await CommandCost.OfAsync(() => Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath)),
            "Apply to finish", StepBound), () => [Path.GetDirectoryName(path)!]);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
        Assert.Equal(pending.DraftId, applied.Value.Receipt!.ProposalId);
        Assert.Equal("Marked 1 word as incorrectly spelled.", applied.Value.Summary);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Changes);
        Assert.Equal(1, applied.Value.Timings!.ProjectLoads);
        Assert.Equal(1, applyCost.ProjectLoads);
        Assert.True(applied.Value.Timings.Stages.ContainsKey("apply-admission"));
        Assert.True(applied.Value.Timings.Stages.ContainsKey("baseline-match"));
        Assert.True(applied.Value.Timings.Stages.ContainsKey("stale-links-snapshot"));
        Assert.True(applied.Value.Timings.Stages.ContainsKey("projection-build"));
        output.WriteLine(template.CaptureCost!.Line("capture"));
        output.WriteLine(template.TrialCost!.Line("trial"));
        output.WriteLine(applyCost.Line("apply"));
    }

    [Fact]
    public async Task AppliesAFinalizedProposalFromItsCurrentTrial()
    {
        var (path, pending) = await TriedPendingChange("apply-finalized");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, null, TestActors.Person), parserPath: template.ParserPath)),
            "Apply to apply the proposal", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
    }

    // A project with issue fields, a Baseline over it, and two finalizable Drafts, returning the first one's id.
    private async Task<(string Path, string First)> TrackedProject()
    {
        var (path, pending) = await TriedPendingChange("tracked");
        // A waiting pending change would block the single-Proposal Apply below.
        Assert.True(PendingChanges.Remove(new RemovePendingChangeRequest(path, ProductVersion, pending.Revision,
            pending.Changes.Single().ChangeId), TestActors.Person).Succeeded);
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(new FwDataProjectLoader().LoadCache(path)))
        {
            SIL.Motif.LiveHost.Issues.MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache, path);
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var ids = new List<string>();
        foreach (var (name, gloss) in new[] { ("first", "hello"), ("second", "goodbye") })
        {
            Assert.True(ProposalCommands.New(new NewDraftRequest(path, ProductVersion, name, "Gloss " + name), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion, name,
                CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", gloss), TestActors.Person).Succeeded);
            DraftRationale.Author(path, name, "Gloss " + name, "Changes a gloss.");
            ids.Add(ProposalCommands.Show(new ShowProposalRequest(path, ProductVersion, name), TestActors.Person).Value!.ProposalId);
        }
        return (path, ids[0]);
    }

    private static void FinalizeAndFileAnIssue(string path, string draft)
    {
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, ProductVersion, draft), TestActors.Person);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(finalized.Value!.ItemFiled, finalized.Value.TrackingProblem);
    }

    private async Task AssertTrialStillCurrentAndApplies(string path, string proposalId, string parserPath)
    {
        // The standing is read against the parser this process finds, so it must be the one that ran the Trial.
        using var found = AmbientEnvironment.Push(new Dictionary<string, string?> { [SIL.Motif.Host.Parser.PanGlossExecutable.PathVariable] = parserPath });
        var shown = IssueCommands.Show(new ShowIssueRequest(path, ProductVersion, "BI-1"));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var standing = Assert.Single(shown.Value!.Item.Proposals!).Trial;
        Assert.True(standing?.Kind == TrialStandingKind.Current, $"{standing}");

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, proposalId, null, TestActors.Person), parserPath: parserPath)),
            "Apply to apply the proposal", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);
        Assert.True(applied.Value.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);
    }

    [Fact]
    public async Task FinalizingAnotherProposalWritesAnIssueAndLeavesATriedProposalCurrentAndApplicable()
    {
        var (path, first) = await TrackedProject();
        FinalizeAndFileAnIssue(path, "first");
        await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path), template.ParserPath)))
        {
            await DraftTrials.RunAsync(path, first, [TemplateWord], runner);
            await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle", StepBound);
        }
        var before = File.ReadAllBytes(path);
        FinalizeAndFileAnIssue(path, "second");

        Assert.NotEqual(before, File.ReadAllBytes(path));
        await AssertTrialStillCurrentAndApplies(path, first, template.ParserPath);
    }

    [Fact]
    public async Task FinalizingAnotherProposalWhileATrialRunsLeavesThatTrialValid()
    {
        var (path, first) = await TrackedProject();
        FinalizeAndFileAnIssue(path, "first");
        var folder = Path.Combine(Path.GetDirectoryName(path)!, "held-parser");
        Directory.CreateDirectory(folder);
        var parser = FakeParser.Copy(folder);
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var started = Path.Combine(folder, "started");
        var release = Path.Combine(folder, "release");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            subcommands = new Dictionary<string, object>
            {
                ["batch"] = new { startedPath = started, holdUntilPath = release, holdTimeoutMs = 120_000 },
            },
        });
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path), parser));
        var trial = DraftTrials.RunAsync(path, first, [TemplateWord], runner);
        await Wait.ForAsync(() => File.Exists(started) || trial.IsCompleted, Wait.Default);
        Assert.False(trial.IsCompleted);

        FinalizeAndFileAnIssue(path, "second");
        Assert.False(trial.IsCompleted);
        File.WriteAllText(release, "");
        await Wait.Bound(trial, "the held Trial to finish", StepBound);
        await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle", StepBound);

        await AssertTrialStillCurrentAndApplies(path, first, parser);
    }

    [Fact]
    public async Task AppliedCandidateCanBeReusedAsTheNextBeforeAssessment()
    {
        const string word = TemplateWord;
        var (path, pending) = await TriedPendingChange(word);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath)),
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

        var before = TrialBaselines.Assess(path, [word], RootFor(path), template.ParserPath,
            CancellationToken.None, new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit));

        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.Equal([bound], before.Value!.AssessmentIds);
        Assert.True(before.Value.ReusedEvidence);
        Assert.Equal(new ParseReuseReport(1, 0, null), before.Value.ParseReuse);
        var fresh = SIL.Motif.Commands.Assess.AssessCommand.AssessWithLimits(
            new AssessRequest(path, new SelectionRequest(false, [], [word], false, null)),
            RootFor(path), template.ParserPath, null, CancellationToken.None,
            new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit), reuseBefore: false);
        Assert.True(fresh.Succeeded, fresh.Refusal?.Message);
        var repo = new AssessmentRepository(database);
        var freshCoverage = repo.Get(fresh.Value!.Measurements.Single(m => m.Kind == AssessmentKinds.Coverage).AssessmentId);
        var reusedRow = Assert.Single(record.Words!);
        var freshRow = Assert.Single(freshCoverage.Words!);
        Assert.Equal(freshRow.Word, reusedRow.Word);
        Assert.Equal(freshRow.Outcome, reusedRow.Outcome);
        Assert.Equal(freshRow.IsIncomplete, reusedRow.IsIncomplete);
        Assert.Equal(freshRow.LowercaseOf, reusedRow.LowercaseOf);
        Assert.Equal(freshRow.ProjectStanding, reusedRow.ProjectStanding);
        Assert.Equal(freshRow.ParserWork, reusedRow.ParserWork);
        Assert.Equal(JsonSerializer.Serialize(freshRow.Correctness), JsonSerializer.Serialize(reusedRow.Correctness));
        Assert.Equal(JsonSerializer.Serialize(freshRow.Morphology), JsonSerializer.Serialize(reusedRow.Morphology));
    }

    [Fact]
    public async Task ALongerBeforeListAfterAnApplyParsesOnlyTheNewWords()
    {
        const string word = TemplateWord;
        var (path, pending) = await TriedPendingChange(word);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(path);
        var bound = new BeforeAssessmentBindingRepository(database).Find(captured.Value!.Token.SemanticIdentity, AssessmentKinds.Coverage);
        var scope = ScopeCodec.ReadTrial(new AssessmentRepository(database).Get(bound!).ScopeJson, "test");

        var before = TrialBaselines.Assess(path, [word, "reuse-brand-new"], RootFor(path), template.ParserPath,
            CancellationToken.None, new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit));

        Assert.True(before.Succeeded, before.Refusal?.Code + ": " + before.Refusal?.Message);
        Assert.Equal(1, before.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(1, before.Value.ParseReuse.ParsedWords);
        Assert.Contains(bound, before.Value.AssessmentIds);
    }

    [Theory]
    [InlineData("grammar")]
    [InlineData("malformed-digest")]
    [InlineData("parser")]
    [InlineData("unretained-no-digest")]
    [InlineData("older-digest-rule")]
    [InlineData("intent")]
    [InlineData("expectations")]
    public async Task ApplyRefusesBindingAndPromotionWhenTrialEvidenceDoesNotMatch(string reason)
    {
        var (path, pending) = await TriedPendingChange("mismatch-" + reason);
        var parserPath = template.ParserPath;
        string? priorCurrentId;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var assessments = new AssessmentRepository(database);
            priorCurrentId = assessments.GetCurrent()?.AssessmentId;
            var candidate = assessments.ListByProposal(CanonicalId.Parse(pending.DraftId!))
                .Last(record => record.Invocation is not null);
            using var conn = database.OpenConnection();
            using var cmd = conn.CreateCommand();
            if (reason == "grammar")
            {
                var altDir = Path.Combine(Path.GetDirectoryName(path)!, "alt-parser-" + Guid.NewGuid().ToString("N"));
                parserPath = FakeParser.Copy(altDir);
                FakeParser.WriteGrammarDigest(parserPath, new string('c', 64));
                FakeParser.TakeBuildOf(parserPath, template.ParserPath);
                var updatedEvidence = JsonSerializer.Serialize(candidate.Invocation! with
                {
                    ExecutableBytesSha256 = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestFile(parserPath),
                    ExecutableVersion = FakeParser.ReadVersion(parserPath),
                    SourcePath = null, WordsPath = null, TsvPath = null, StandardErrorPath = null,
                    AnalysesPath = null, AnalysesSha256 = null,
                    ImportedSnapshotPath = null, ImportedSnapshotSha256 = null,
                    GrammarDigest = "sha256:" + new string('d', 64),
                    GrammarDigestSemantics = SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.GrammarDigestSemantics,
                });
                cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
                cmd.Parameters.AddWithValue("$json", updatedEvidence);
                cmd.Parameters.AddWithValue("$id", candidate.Invocation!.InvocationId);
                cmd.ExecuteNonQuery();
            }
            else if (reason == "malformed-digest")
            {
                var altDir = Path.Combine(Path.GetDirectoryName(path)!, "empty-digest-parser-" + Guid.NewGuid().ToString("N"));
                parserPath = FakeParser.Copy(altDir);
                FakeParser.WriteGrammarDigest(parserPath, "");
                FakeParser.TakeBuildOf(parserPath, template.ParserPath);
                var updatedEvidence = JsonSerializer.Serialize(candidate.Invocation! with
                {
                    ExecutableBytesSha256 = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestFile(parserPath),
                    ExecutableVersion = FakeParser.ReadVersion(parserPath),
                    SourcePath = null, WordsPath = null, TsvPath = null, StandardErrorPath = null,
                    AnalysesPath = null, AnalysesSha256 = null,
                    ImportedSnapshotPath = null, ImportedSnapshotSha256 = null,
                    GrammarDigest = "",
                    GrammarDigestSemantics = SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.GrammarDigestSemantics,
                });
                cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
                cmd.Parameters.AddWithValue("$json", updatedEvidence);
                cmd.Parameters.AddWithValue("$id", candidate.Invocation!.InvocationId);
                cmd.ExecuteNonQuery();
            }
            else if (reason == "parser")
            {
                var altDir = Path.Combine(Path.GetDirectoryName(path)!, "other-parser-" + Guid.NewGuid().ToString("N"));
                parserPath = FakeParser.Copy(altDir);
                File.AppendAllText(parserPath, " ");
                FakeParser.WriteGrammarDigest(parserPath, new string('b', 64));
            }
            else if (reason == "unretained-no-digest")
            {
                var updatedEvidence = JsonSerializer.Serialize(candidate.Invocation! with
                {
                    SourcePath = null, WordsPath = null, TsvPath = null, StandardErrorPath = null,
                    AnalysesPath = null, AnalysesSha256 = null,
                    ImportedSnapshotPath = null, ImportedSnapshotSha256 = null,
                    GrammarDigest = null, GrammarDigestSemantics = null,
                });
                cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
                cmd.Parameters.AddWithValue("$json", updatedEvidence);
                cmd.Parameters.AddWithValue("$id", candidate.Invocation!.InvocationId);
                cmd.ExecuteNonQuery();
            }
            else if (reason == "older-digest-rule")
            {
                // The saved digest equals what the parser now reports, so only the rule it names can refuse it.
                var altDir = Path.Combine(Path.GetDirectoryName(path)!, "older-rule-parser-" + Guid.NewGuid().ToString("N"));
                parserPath = FakeParser.Copy(altDir);
                FakeParser.WriteGrammarDigest(parserPath, new string('c', 64));
                FakeParser.TakeBuildOf(parserPath, template.ParserPath);
                var updatedEvidence = JsonSerializer.Serialize(candidate.Invocation! with
                {
                    ExecutableBytesSha256 = SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestFile(parserPath),
                    ExecutableVersion = FakeParser.ReadVersion(parserPath),
                    SourcePath = null, WordsPath = null, TsvPath = null, StandardErrorPath = null,
                    AnalysesPath = null, AnalysesSha256 = null,
                    ImportedSnapshotPath = null, ImportedSnapshotSha256 = null,
                    GrammarDigest = "sha256:" + new string('c', 64),
                    GrammarDigestSemantics = "snapshot-grammar-sha256-v1",
                });
                cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
                cmd.Parameters.AddWithValue("$json", updatedEvidence);
                cmd.Parameters.AddWithValue("$id", candidate.Invocation!.InvocationId);
                cmd.ExecuteNonQuery();
            }
            else if (reason == "intent")
            {
                cmd.CommandText = "UPDATE Assessments SET ProposalIntentDigest = 'sha256:" + new string('0', 64) +
                    "' WHERE ProposalId = $proposal;";
                cmd.Parameters.AddWithValue("$proposal", pending.DraftId!);
                cmd.ExecuteNonQuery();
            }
            else if (reason == "expectations")
            {
                var updatedEvidence = JsonSerializer.Serialize(candidate.Invocation! with
                {
                    ApprovedExpectationsSha256 = "sha256:" + new string('f', 64),
                });
                cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
                cmd.Parameters.AddWithValue("$json", updatedEvidence);
                cmd.Parameters.AddWithValue("$id", candidate.Invocation!.InvocationId);
                cmd.ExecuteNonQuery();
            }
        }

        if (reason is "intent" or "parser")
        {
            Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
                PendingChanges.DraftName, pending.Revision)).Succeeded);
            Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);
        }
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, reason is "intent" or "parser" ? null : pending.Revision,
                TestActors.Person, Force: reason is "intent" or "parser"), parserPath: parserPath)),
            "Apply to finish without binding mismatched evidence", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.False(applied.Value!.Receipt!.BeforeEvidence!.Bound);
        if (reason == "older-digest-rule")
            Assert.Equal("the Trial's after-state grammar digest is unavailable or uses another rule",
                applied.Value.Receipt.BeforeEvidence.Reason);
        using var verifyDb = ProjectMotifDatabase.Open(path);
        Assert.Equal(priorCurrentId, new AssessmentRepository(verifyDb).GetCurrent()?.AssessmentId);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        Assert.Null(new BeforeAssessmentBindingRepository(verifyDb).Find(
            captured.Value!.Token.SemanticIdentity, AssessmentKinds.Coverage));
    }

    [Fact]
    public async Task AnOutOfBandEditAfterApplyForcesAFreshParse()
    {
        const string word = TemplateWord;
        var (path, pending) = await TriedPendingChange(word);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);

        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("post-apply-edit", cache.DefaultVernWs)));
            loader.Save(cache);
        }

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        using (var database = ProjectMotifDatabase.Open(path))
            Assert.Null(new BeforeAssessmentBindingRepository(database).Find(
                captured.Value!.Token.SemanticIdentity, AssessmentKinds.Coverage));
        var before = TrialBaselines.Assess(path, [word], RootFor(path), template.ParserPath, CancellationToken.None);
        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.False(before.Value!.ReusedEvidence);
        Assert.Equal(0, before.Value.ParseReuse!.ReusedWords);
        Assert.Equal(1, before.Value.ParseReuse.ParsedWords);
    }

    [Fact]
    public async Task WhenTheLiveProjectMovedBeforeApply_PromotionAndBeforeBindingAreBothSkipped()
    {
        var (path, pending) = await TriedPendingChange("moved-before-apply");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);
        string? priorCurrentId;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            priorCurrentId = new AssessmentRepository(database).GetCurrent()?.AssessmentId;
        }
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString("external-word", cache.DefaultVernWs)));
            loader.Save(cache);
        }

        var applied = ProposalCommands.Apply(new ApplyRequest(
            path, ProductVersion, pending.DraftId!, TestActors.Person, Force: true));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var receipt = applied.Value!;
        Assert.False(receipt.BeforeEvidence!.Bound);
        Assert.Contains("differed from the Trial's Baseline before Apply", receipt.BeforeEvidence.Reason,
            StringComparison.Ordinal);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var assessments = new AssessmentRepository(database);
            Assert.Equal(priorCurrentId, assessments.GetCurrent()?.AssessmentId);
            Assert.Null(new BeforeAssessmentBindingRepository(database).Find(
                BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path))
                    .Value!.Token.SemanticIdentity,
                AssessmentKinds.Coverage));
        }
    }

    [Fact]
    public async Task WhenTheTrialSourceFileChangedBeforeApply_BeforeBindingIsUnboundWithoutFailingApply()
    {
        var (path, pending) = await TriedPendingChange("source-changed");
        var missingSourcePath = Path.Combine(Path.GetDirectoryName(path)!, "deleted-source.fwdata");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var candidate = new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!))
                .Last(record => record.Invocation is not null);
            var updatedEvidence = System.Text.Json.JsonSerializer.Serialize(
                candidate.Invocation! with { SourcePath = missingSourcePath });
            using var conn = database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
            cmd.Parameters.AddWithValue("$json", updatedEvidence);
            cmd.Parameters.AddWithValue("$id", candidate.Invocation.InvocationId);
            cmd.ExecuteNonQuery();
        }

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath)),
            "Apply to finish", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var report = applied.Value!.Receipt!.BeforeEvidence;
        Assert.False(report!.Bound);
        Assert.Contains("source grammar file changed", report.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedBeforeEvidenceBindingDoesNotFailTheApplyAndIsReported()
    {
        var (path, pending) = await TriedPendingChange("bind-failure");
        using (TestPoints.FailBindFor.Set(path))
        {
            var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
                new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath)),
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
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        var reopened = ProposalCommands.Reopen(new ReopenRequest(path, ProductVersion, "review/" + pending.DraftId,
            pending.DraftId!), TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, null, TestActors.Person), parserPath: template.ParserPath)),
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
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", "a gloss"), TestActors.Person).Succeeded);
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
    public async Task ANewDryRunKeepsTheTrialCurrent()
    {
        var (path, pending) = await TriedPendingChange("dry-run-again");
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person),
            parserPath: template.ParserPath)), "Apply to finish", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public async Task ApplyTakesADryRunMadeSinceTheTrial()
    {
        var (path, pending) = await TriedPendingChange("newer-dry-run");
        // Anchors are stamped to the second, so the Dry Run waits for one the Trial did not use.
        var tried = AppliedLogFormat.FormatTimestamp(DateTime.UtcNow);
        await Wait.UntilAsync(() => AppliedLogFormat.FormatTimestamp(DateTime.UtcNow) != tried);
        var dryRun = DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var newest = AnchorOf(path, pending.DraftId!);
        Assert.NotNull(newest);

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person),
            parserPath: template.ParserPath)), "Apply to finish", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(newest, AnchorOf(path, pending.DraftId!));
    }

    [Fact]
    public async Task AnUnreadableDryRunJobIsSkippedForTheNextNewest()
    {
        var (path, pending) = await TriedPendingChange("unreadable-dry-run");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        for (var run = 0; run < 2; run++)
            Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);
        using var database = ProjectMotifDatabase.Open(path);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE JobPayloads SET DryRunJson = '{' WHERE JobId = " +
                "(SELECT JobId FROM Jobs WHERE Kind = 'dry-run' ORDER BY CreatedUtc DESC, JobId DESC LIMIT 1);";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var record = new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!));

        var found = ProposalCommands.FindNewestDryRun(database,
            new ProjectLocator(path, Path.GetFileNameWithoutExtension(path)), record.ProposalId.Value,
            record.IntentDigest!, proposalJson: null, boundAnchor: null, out _);

        Assert.NotNull(found);
    }

    [Fact]
    public async Task FindNewestDryRunFetchesDryRunJsonOnlyForTheMatchingNewestJob()
    {
        var (path, pending) = await TriedPendingChange("dry-run-lazy-fetch");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        for (var run = 0; run < 2; run++)
            Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);

        using var database = ProjectMotifDatabase.Open(path);
        var record = new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!));
        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var key = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project);
        var newestId = jobs.ListHeadersByProjectAndKind(key, JobCommands.DryRunKind)
            .OrderByDescending(header => header.CreatedUtc, StringComparer.Ordinal)
            .ThenByDescending(header => header.JobId, StringComparer.Ordinal)
            .First().JobId;

        var fetched = new List<string>();
        var found = ProposalCommands.FindNewestDryRun(database, project, record.ProposalId.Value,
            record.IntentDigest!, record.ProposalJson, boundAnchor: null, out _,
            readDryRunJson: id =>
            {
                fetched.Add(id);
                return jobs.GetDryRunJson(id);
            });

        Assert.NotNull(found);
        Assert.Equal([newestId], fetched);
    }

    [Fact]
    public async Task FindNewestDryRunSkipsUnrelatedJobsWithoutReadingOrValidatingTheirSources()
    {
        var (path, pending) = await TriedPendingChange("dry-run-skip-unrelated");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);

        using var database = ProjectMotifDatabase.Open(path);
        var record = new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!));
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var key = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project);
        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
        var matchingId = jobs.ListHeadersByProjectAndKind(key, JobCommands.DryRunKind).Single().JobId;
        var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(key)!;
        var projectDir = Path.GetDirectoryName(path)!;
        var missingPath = Path.Combine(projectDir, "does-not-exist.fwdata");
        var unrelatedId = "job/unrelated-dry-run-newer";
        var futureUtc = "2099-01-01T00:00:00.0000000Z";
        var unrelatedInput = System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            proposal = new
            {
                proposalId = "prop/other",
                intentDigest = "sha256:other",
                contentSha256 = "sha256:other-content",
            },
            prerequisites = Array.Empty<object>(),
            sourceBaseline = new
            {
                Token = baseline.Token,
                RootDirectory = projectDir,
                FwDataPath = missingPath,
                SourceSha256 = "sha256:deadbeef",
                SourceFiles = new Dictionary<string, string>(),
            },
        });
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO Jobs (JobId, ProjectKey, Kind, Status, Attempt, LineageId, ResultJson, ProgressJson,
                    CancellationRequested, CreatedUtc, UpdatedUtc, Version, DryRunPublished, FailureCategory,
                    NotBeforeUtc, ArchivedUtc)
                VALUES ($id, $project, 'dry-run', 'completed-dry-run-only', 1, $id, '{}', NULL,
                    0, $utc, $utc, 1, 1, 'none', NULL, $utc);
                INSERT INTO JobPayloads (JobId, InputJson, DryRunJson)
                VALUES ($id, $input, '{}');
                """;
            command.Parameters.AddWithValue("$id", unrelatedId);
            command.Parameters.AddWithValue("$project", key);
            command.Parameters.AddWithValue("$utc", futureUtc);
            command.Parameters.AddWithValue("$input", unrelatedInput);
            command.ExecuteNonQuery();
        }

        var unreadable = new List<string>();
        var fetched = new List<string>();
        using var scope = SIL.Motif.Worker.Store.RepositoryReadCounters.BeginScope();
        var found = ProposalCommands.FindNewestDryRun(database, project, record.ProposalId.Value,
            record.IntentDigest!, record.ProposalJson, boundAnchor: null, out _, unreadable,
            readDryRunJson: id =>
            {
                fetched.Add(id);
                return jobs.GetDryRunJson(id);
            });
        var payloadReads = scope.Snapshot().JobPayloads;

        Assert.NotNull(found);
        Assert.Equal([matchingId], fetched);
        Assert.Empty(unreadable);
        // Only the matching job's payload (GetWithoutDryRun) and DryRunJson (via delegate) are read.
        Assert.Equal(2, payloadReads);
    }

    [Fact]
    public async Task FindNewestDryRunRefusesMatchingDryRunWhoseSourceBaselineChanged()
    {
        var (path, pending) = await TriedPendingChange("dry-run-tampered-source");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);

        using var database = ProjectMotifDatabase.Open(path);
        var record = new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!));
        var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var key = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project);
        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
        var matchingId = jobs.ListHeadersByProjectAndKind(key, JobCommands.DryRunKind).Single().JobId;
        var input = SIL.Motif.Worker.Jobs.DryRunJobInput.ParseWithoutSourceCheck(
            jobs.GetWithoutDryRun(matchingId)!.InputJson);
        File.AppendAllText(input.SourceBaseline!.FwDataPath, "<!-- tampered -->");

        var unreadable = new List<string>();
        var fetched = new List<string>();
        var found = ProposalCommands.FindNewestDryRun(database, project, record.ProposalId.Value,
            record.IntentDigest!, record.ProposalJson, boundAnchor: null, out _, unreadable,
            readDryRunJson: id =>
            {
                fetched.Add(id);
                return jobs.GetDryRunJson(id);
            });

        Assert.Null(found);
        Assert.Equal([matchingId], unreadable);
        Assert.Empty(fetched);
    }

    private static string? AnchorOf(string path, string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)).AnchorJson;
    }

    [Fact]
    public async Task AnUnlistedRemovalLeavesTheFileAsItWasEvenWhenForced()
    {
        var (path, pending) = await TriedPendingChange("unlisted-removal");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);
        var bytes = File.ReadAllBytes(path);
        var refusals = new List<Refusal>();
        SIL.Motif.Runner.Apply.ProposalApplier.BeforeRemovalCheckForTest.Value = cache =>
            cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.SecondSenseId).Delete();
        try
        {
            foreach (var force in new[] { false, true })
                refusals.Add(ProposalCommands.Apply(new ApplyRequest(
                    path, ProductVersion, pending.DraftId!, TestActors.Person, Force: force)).Refusal!);
        }
        finally { SIL.Motif.Runner.Apply.ProposalApplier.BeforeRemovalCheckForTest.Value = null; }

        Assert.All(refusals, refusal => Assert.Equal("unlisted-removal", refusal.Facts["precondition"]));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task RefusesWhenTheTrialIsNotCurrent()
    {
        var (path, pending) = await TriedPendingChange("stale-trial");
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, ProductVersion,
            PendingChanges.DraftName, CanonicalId.FromGuid(pristine.Seed.SecondSenseId).Value, "en", "a gloss added after the Trial"), TestActors.Person);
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

    [Fact]
    public async Task AssessWithSlotWaitReopensBaselineOnceForIdentityAndJudgments()
    {
        var (path, _) = await TriedPendingChange("slot-wait-baseline-reopen");
        var previous = OpenProjects.WatchedForTests.Value;
        var watched = new OpenProjects { FindsSlotsBusy = true };
        OpenProjects.WatchedForTests.Value = watched;
        try
        {
            using var scope = SIL.Motif.Host.Baselines.BaselineReadScope.Begin();
            var assessed = SIL.Motif.Commands.Assess.AssessCommand.AssessWithLimits(
                new AssessRequest(path, new SelectionRequest(false, [], ["slot-wait-word"], false, null)),
                RootFor(path), template.ParserPath, null, CancellationToken.None, limits: null,
                recordBudgetStop: false, followScopeCollect: true);

            Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
            Assert.NotEmpty(watched.Waits);
            Assert.Empty(watched.Held);
            // Initial Baseline load + 1 reopen shared across PanGlossAssessor and WordJudgments.
            Assert.Equal(2, watched.Loads);
        }
        finally
        {
            OpenProjects.WatchedForTests.Value = previous;
        }
    }

    private Task<(string Path, PendingChangesSnapshot Pending)> TriedPendingChange(string _) =>
        template.RestoreAsync();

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
