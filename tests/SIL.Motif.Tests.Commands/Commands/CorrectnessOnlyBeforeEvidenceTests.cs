using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.Store;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed partial class CorrectnessOnlyBeforeEvidenceTests(
    PristineProjectFixture pristine, CorrectnessOnlyBeforeEvidenceTests.TriedProject shared)
    : IDisposable, IClassFixture<CorrectnessOnlyBeforeEvidenceTests.TriedProject>
{
    /// <summary>
    /// The class's one project and parser. A test that asks for a Trial starts from the saved project folder, parser
    /// folder and Trial copy left by that kind of Trial; process memory and other files carry over.
    /// </summary>
    public sealed class TriedProject : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-correctness-only-shared-");
        private readonly SavedStates _states;

        public TriedProject(PristineProjectFixture pristine)
        {
            using (var cache = pristine.NewScratch())
            {
                new FwDataProjectLoader().SavePrivate(cache);
                ProjectPath = cache.ProjectId.Path;
            }
            ParserFolder = Path.Combine(_root, "parser");
            Directory.CreateDirectory(ParserFolder);
            _states = new SavedStates(Path.GetDirectoryName(ProjectPath)!, ParserFolder);
        }

        internal string ProjectPath { get; }

        internal string ParserFolder { get; }

        internal Task<T> RestoreAsync<T>(string name, Func<Task<T>> build) where T : notnull =>
            _states.RestoreAsync(name, build);

        public void Dispose()
        {
            _states.Dispose();
            try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private readonly string _root = MachineScope.UniqueScratch("motif-correctness-only-");
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task CorrectnessOnlyTrialIsBoundOnApplyAndReusedByNextTrialWithoutReparsing()
    {
        const string word = ListedWord;
        const string extraWord = "only-correctness-extra";
        var (path, pending, trialJobId, parser) = await RunTriedProposalAsync(["Correctness"]);

        string trialCorrectnessId;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var assessments = new AssessmentRepository(database);
            var trialRecords = assessments.ListByProposal(CanonicalId.Parse(pending.DraftId!));
            Assert.DoesNotContain(trialRecords, record => record.Kind == AssessmentKinds.Coverage);
            trialCorrectnessId = Assert.Single(trialRecords, record => record.Kind == AssessmentKinds.Correctness).AssessmentId;
        }

        // ReusedBeforeCorrectness reads a Correctness-only before run directly (before Apply releases the Trial job).
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var assessments = new AssessmentRepository(database);
            var candidate = assessments.Get(trialCorrectnessId);
            var (beforeRecord, incomplete, queued) = ApplyAuthorization.ReusedBeforeCorrectness(
                database, trialJobId, assessments, candidate, writingSystemId: null);
            Assert.True(queued);
            Assert.Null(incomplete);
            Assert.NotNull(beforeRecord);
            Assert.Equal(AssessmentKinds.Correctness, beforeRecord!.Kind);
        }

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to bind Correctness-only Trial evidence", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var evidence = applied.Value!.Receipt!.BeforeEvidence;
        Assert.True(evidence?.Bound, evidence?.Reason);
        Assert.Equal(1, evidence!.Words);
        Assert.Equal(trialCorrectnessId, evidence.AssessmentId);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var identity = captured.Value!.Token.SemanticIdentity;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var bindings = new BeforeAssessmentBindingRepository(database);
            Assert.Equal(trialCorrectnessId, bindings.Find(identity, AssessmentKinds.Correctness));
            Assert.Null(bindings.Find(identity, AssessmentKinds.Coverage));
        }

        TrialLimits limits;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var boundScope = ScopeCodec.ReadTrial(new AssessmentRepository(database).Get(trialCorrectnessId).ScopeJson, "test");
            limits = new TrialLimits(boundScope.PerWordLimit, boundScope.PerWordParserWorkLimit);
        }

        // Same word list on the new Baseline reuses the bound Correctness assessment without re-parsing.
        var reused = TrialBaselines.Assess(path, [word], RootFor(path), parser, CancellationToken.None, limits);
        Assert.True(reused.Succeeded, reused.Refusal?.Message);
        Assert.True(reused.Value!.ReusedEvidence, $"refusal={reused.Value.ParseReuse?.Refusal} reused={reused.Value.ParseReuse?.ReusedWords} parsed={reused.Value.ParseReuse?.ParsedWords} ids=[{string.Join(",", reused.Value.AssessmentIds)}]");
        Assert.Equal([trialCorrectnessId], reused.Value.AssessmentIds);
        Assert.Equal(new ParseReuseReport(1, 0, null), reused.Value.ParseReuse);

        // A longer list reuses only the measured word and parses the unmeasured one.
        var grown = TrialBaselines.Assess(path, [word, extraWord], RootFor(path), parser, CancellationToken.None, limits);
        Assert.True(grown.Succeeded, grown.Refusal?.Message);
        Assert.Equal(1, grown.Value!.ParseReuse!.ReusedWords);
        Assert.Equal(1, grown.Value.ParseReuse.ParsedWords);
        Assert.Contains(trialCorrectnessId, grown.Value.AssessmentIds);
    }

    [Fact]
    public async Task CorrectnessOnlyBoundEvidenceIsNeverReusedForCoverageOrCombinedCollect()
    {
        const string word = ListedWord;
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var token = captured.Value!.Token;
        using var database = ProjectMotifDatabase.Open(path);
        var assessments = new AssessmentRepository(database);
        var boundId = new BeforeAssessmentBindingRepository(database).Find(token.SemanticIdentity, AssessmentKinds.Correctness)!;
        Assert.NotNull(boundId);
        var boundRecord = assessments.Get(boundId);
        var boundScope = ScopeCodec.ReadTrial(boundRecord.ScopeJson, "test");
        var selection = boundRecord.Selection;

        using var readScope = BaselineReadScope.Open(captured.Value.FwDataPath);
        foreach (var requested in new AssessmentKind[][]
        {
            [AssessmentKind.Coverage],
            [AssessmentKind.Coverage, AssessmentKind.Correctness],
        })
        {
            var scope = new AssessmentScope.Words([word], requested, boundScope.PerWordLimit, boundScope.PerWordParserWorkLimit);
            var exact = BeforeAssessmentReuse.Find(database, assessments, token, selection, scope, readScope.Cache, parser, CancellationToken.None);
            Assert.Null(exact.AssessmentId);
            var partial = BeforeAssessmentReuse.FindPartial(database, assessments, token, scope, readScope.Cache, parser, CancellationToken.None);
            Assert.Null(partial);
        }

        // Exact Correctness-only collect matches and reuses the bound assessment.
        var matchingScope = new AssessmentScope.Words([word], [AssessmentKind.Correctness], boundScope.PerWordLimit, boundScope.PerWordParserWorkLimit);
        var matching = BeforeAssessmentReuse.Find(database, assessments, token, selection, matchingScope, readScope.Cache, parser, CancellationToken.None);
        Assert.Equal(boundId, matching.AssessmentId);
        Assert.Null(matching.Refusal);
    }

    [Fact]
    public async Task CombinedCollectEvidenceIsNeverReusedForCorrectnessOnlyCollect()
    {
        const string word = ListedWord;
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Coverage", "Correctness"]);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var token = captured.Value!.Token;
        using var database = ProjectMotifDatabase.Open(path);
        var assessments = new AssessmentRepository(database);
        var boundId = new BeforeAssessmentBindingRepository(database).Find(token.SemanticIdentity, AssessmentKinds.Coverage)!;
        var boundRecord = assessments.Get(boundId);
        var boundScope = ScopeCodec.ReadTrial(boundRecord.ScopeJson, "test");
        var scope = new AssessmentScope.Words([word], [AssessmentKind.Correctness], boundScope.PerWordLimit, boundScope.PerWordParserWorkLimit);

        using var readScope = BaselineReadScope.Open(captured.Value.FwDataPath);
        Assert.Null(BeforeAssessmentReuse.Find(database, assessments, token, boundRecord.Selection, scope, readScope.Cache, parser, CancellationToken.None).AssessmentId);
        Assert.Null(BeforeAssessmentReuse.FindPartial(database, assessments, token, scope, readScope.Cache, parser, CancellationToken.None));
    }

    [Fact]
    public async Task MorphologyOnlyFindPartialReusesCombinedRunForCoverageWhileDefaultStaysStrict()
    {
        const string word = ListedWord;
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Coverage", "Correctness"]);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var token = captured.Value!.Token;
        using var database = ProjectMotifDatabase.Open(path);
        var assessments = new AssessmentRepository(database);
        var boundId = new BeforeAssessmentBindingRepository(database).Find(token.SemanticIdentity, AssessmentKinds.Coverage)!;
        var boundRecord = assessments.Get(boundId);
        var boundScope = ScopeCodec.ReadTrial(boundRecord.ScopeJson, "test");
        var coverageScope = new AssessmentScope.Words([word], [AssessmentKind.Coverage], boundScope.PerWordLimit, boundScope.PerWordParserWorkLimit);

        using var readScope = BaselineReadScope.Open(captured.Value.FwDataPath);
        string? defaultMiss = null;
        // Default morphologyOnly: false must not accept combined runs for [Coverage].
        Assert.Null(BeforeAssessmentReuse.FindPartial(
            database, assessments, token, coverageScope, readScope.Cache, parser, CancellationToken.None,
            onMiss: reason => defaultMiss = reason));
        Assert.NotNull(defaultMiss);
        Assert.Contains("different collect kinds", defaultMiss, StringComparison.Ordinal);

        // morphologyOnly: true (used only by advisory check) accepts the combined run.
        var reused = BeforeAssessmentReuse.FindPartial(
            database, assessments, token, coverageScope, readScope.Cache, parser, CancellationToken.None,
            morphologyOnly: true);
        Assert.NotNull(reused);
        Assert.Contains(word, reused!.ServedWords);
        Assert.Contains(boundId, reused.AssessmentIds);
    }

    [Fact]
    public async Task MissingCoverageSiblingInCombinedTrialStillReportsCoverageNotFound()
    {
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Coverage", "Correctness"]);
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var coverage = Assert.Single(
                new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!)),
                record => record.Kind == AssessmentKinds.Coverage);
            using var conn = database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM BeforeAssessmentBinding WHERE AssessmentId = $id; " +
                              "DELETE FROM Assessments WHERE AssessmentId = $id;";
            cmd.Parameters.AddWithValue("$id", coverage.AssessmentId);
            cmd.ExecuteNonQuery();
        }

        var applied = await Wait.Bound(Task.Run(() => ProposalCommands.Apply(
            new ApplyRequest(path, ProductVersion, pending.DraftId!, TestActors.Person, Force: true))),
            "Apply to report missing Coverage sibling", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var report = applied.Value!.BeforeEvidence!;
        Assert.False(report.Bound);
        Assert.Contains("coverage assessment was not found", report.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorrectnessOnlyTrialWithNoStoredCorrectnessRecordReportsAccurateReason()
    {
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, ProductVersion,
            PendingChanges.DraftName, pending.Revision)).Succeeded);
        Assert.True(DryRunJobRunner.Run(path, ProductVersion, pending.DraftId!).Succeeded);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var trialCorrectness = Assert.Single(
                new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!)),
                record => record.Kind == AssessmentKinds.Correctness);
            using var conn = database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM BeforeAssessmentBinding WHERE AssessmentId = $id; " +
                              "DELETE FROM Assessments WHERE AssessmentId = $id;";
            cmd.Parameters.AddWithValue("$id", trialCorrectness.AssessmentId);
            cmd.ExecuteNonQuery();
        }

        var applied = await Wait.Bound(Task.Run(() => ProposalCommands.Apply(
            new ApplyRequest(path, ProductVersion, pending.DraftId!, TestActors.Person, Force: true))),
            "Apply with missing Correctness record", StepBound);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var report = applied.Value!.BeforeEvidence!;
        Assert.False(report.Bound);
        Assert.Contains("no Trial after-evidence to bind", report.Reason, StringComparison.Ordinal);
        Assert.True(report.NoTrial);
        Assert.DoesNotContain("coverage assessment", report.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolveTrialLimitsAdoptsBoundCorrectnessOnlySafetyNetAndIgnoresOtherCollectSets()
    {
        const string word = ListedWord;
        const int boundTimeoutMs = 123_456;
        const int incompatibleTimeoutMs = 999_999;
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);
        string trialCorrectnessId;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var trialCorrectness = Assert.Single(
                new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!)),
                record => record.Kind == AssessmentKinds.Correctness);
            trialCorrectnessId = trialCorrectness.AssessmentId;
        }

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to bind Correctness-only Trial evidence", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);

        // Save a standalone Coverage+Correctness run on the same Baseline with a much longer timeout.
        var combined = AssessCommand.AssessWithLimits(
            new AssessRequest(path, new SelectionRequest(false, [], [word], false, null),
                Collect: ["Coverage", "Correctness"]),
            RootFor(path), parser, null, CancellationToken.None,
            new TrialLimits(TimeSpan.FromMilliseconds(incompatibleTimeoutMs), ParserWorkLimit.Default),
            reuseBefore: false);
        Assert.True(combined.Succeeded, combined.Refusal?.Message);

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var assessments = new AssessmentRepository(database);
            var bound = assessments.Get(trialCorrectnessId);
            var updatedEvidence = JsonSerializer.Serialize(bound.Invocation! with { PerWordTimeoutMs = boundTimeoutMs });
            using var conn = database.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = $json WHERE InvocationId = $id;";
            cmd.Parameters.AddWithValue("$json", updatedEvidence);
            cmd.Parameters.AddWithValue("$id", bound.Invocation.InvocationId);
            cmd.ExecuteNonQuery();

            // ResolveTrialLimits adopts the bound Correctness-only safety net, not the shorter fresh estimate.
            var resolved = JobCommands.ResolveTrialLimits(database, database.Project, scopeName: null, parserPath: parser);
            Assert.NotNull(resolved);
            Assert.Equal(TimeSpan.FromMilliseconds(boundTimeoutMs), resolved!.Limits.PerWordLimit);
            Assert.Contains("Apply-bound", resolved.Detail, StringComparison.Ordinal);
            Assert.Contains(trialCorrectnessId, resolved.Detail, StringComparison.Ordinal);

            // A caller that names no parser finds it, and follows the same kept limit.
            using (AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = parser }))
            {
                var located = JobCommands.ResolveTrialLimits(database, database.Project, scopeName: null, parserPath: null);
                Assert.Equal(TimeSpan.FromMilliseconds(boundTimeoutMs), located!.Limits.PerWordLimit);
            }

            // Without the bound Correctness-only record, an incompatible Coverage+Correctness record is ignored.
            using var drop = conn.CreateCommand();
            drop.CommandText = "DELETE FROM BeforeAssessmentBinding WHERE AssessmentId = $id;";
            drop.Parameters.AddWithValue("$id", trialCorrectnessId);
            drop.ExecuteNonQuery();
            var baselineLimits = new TrialLimits(TimeSpan.FromMilliseconds(1_000), ParserWorkLimit.Default);
            var skipped = BeforeAssessmentReuse.AdoptEarlierSafetyNet(
                database, captured.Value!.Token, baselineLimits, parser,
                AssessmentKinds.Correctness, [AssessmentKind.Correctness]);
            Assert.Equal(TimeSpan.FromMilliseconds(1_000), skipped.Limits.PerWordLimit);
            Assert.Null(skipped.Detail);
        }
    }

    [Fact]
    public async Task FindPartialPrefersPartialApplyBoundRecordOverFullNonBoundRun()
    {
        const string wordA = ListedWord;
        const string wordB = "partial-bound-b";
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to bind partial Correctness-only evidence", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Receipt!.BeforeEvidence?.Bound, applied.Value.Receipt.BeforeEvidence?.Reason);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var token = captured.Value!.Token;
        TrialLimits limits;
        string boundId;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            boundId = new BeforeAssessmentBindingRepository(database).Find(token.SemanticIdentity, AssessmentKinds.Correctness)!;
            Assert.NotNull(boundId);
            var boundScope = ScopeCodec.ReadTrial(new AssessmentRepository(database).Get(boundId).ScopeJson, "test");
            limits = new TrialLimits(boundScope.PerWordLimit, boundScope.PerWordParserWorkLimit);
        }

        // Produce a full non-bound Correctness-only run covering both words on this very Baseline.
        var fullNonBound = AssessCommand.AssessWithLimits(
            new AssessRequest(path, new SelectionRequest(false, [], [wordA, wordB], false, null)),
            RootFor(path), parser, null, CancellationToken.None, limits,
            reuseBefore: false, followScopeCollect: true);
        Assert.True(fullNonBound.Succeeded, fullNonBound.Refusal?.Message);
        var fullNonBoundId = Assert.Single(fullNonBound.Value!.Measurements, m => m.Kind == AssessmentKinds.Correctness).AssessmentId;

        using (var database = ProjectMotifDatabase.Open(path))
        using (var readScope = BaselineReadScope.Open(captured.Value.FwDataPath))
        {
            var assessments = new AssessmentRepository(database);
            var scope = new AssessmentScope.Words([wordA, wordB], [AssessmentKind.Correctness],
                limits.PerWordLimit, limits.PerWordParserWorkLimit);
            var partial = BeforeAssessmentReuse.FindPartial(
                database, assessments, token, scope, readScope.Cache, parser, CancellationToken.None);
            Assert.NotNull(partial);
            Assert.Equal([fullNonBoundId], partial!.AssessmentIds);
            Assert.True(partial.ServedWords.SetEquals([wordA, wordB]));
        }

        // On a Baseline with the same grammar identity but another bundle, the bound record still leads.
        var otherBundle = new BaselineToken(token.ProjectIdentity, token.SemanticSnapshotDigest,
            token.ProjectionVersion, token.CapturedUtc, "sha256:" + new string('c', 64),
            token.CapturedHostSessionId, token.CapturedEditGeneration);
        Assert.NotEqual(token.BundleDigest, otherBundle.BundleDigest);
        using (var database = ProjectMotifDatabase.Open(path))
        using (var readScope = BaselineReadScope.Open(captured.Value.FwDataPath))
        {
            var assessments = new AssessmentRepository(database);
            var scope = new AssessmentScope.Words([wordA, wordB], [AssessmentKind.Correctness],
                limits.PerWordLimit, limits.PerWordParserWorkLimit);
            var partial = BeforeAssessmentReuse.FindPartial(
                database, assessments, otherBundle, scope, readScope.Cache, parser, CancellationToken.None);
            Assert.NotNull(partial);
            Assert.Equal(boundId, partial!.AssessmentIds[0]);
            Assert.Contains(fullNonBoundId, partial.AssessmentIds);
            Assert.True(partial.ServedWords.SetEquals([wordA, wordB]));
        }
    }

    [Fact]
    public void StandaloneAssessCollectsCoverageEvenWhenScopeConfigListsOnlyCorrectness()
    {
        const string word = "standalone-collect-word";
        var parser = NewParser();
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(scratch);

        var locator = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var config = new ProjectConfiguration(
            [new AssessmentScopeConfiguration(
                AssessmentScopeConfiguration.DefaultName,
                AssessmentScopeConfiguration.DefaultQueryText,
                AssessmentScopeConfiguration.DefaultAssessorName,
                ["Correctness"],
                TimeSpan.FromSeconds(5),
                ParserWorkLimit.Default)],
            gateOnRegression: true);
        File.WriteAllText(ProjectConfigurationReader.PathFor(locator), ProjectConfigurationFile.Render(config));

        var run = AssessCommand.Assess(
            new AssessRequest(path, new SelectionRequest(false, [], [word], false, null)),
            RootFor(path), parser, null, CancellationToken.None);

        Assert.True(run.Succeeded, run.Refusal?.Message);
        Assert.Contains(run.Value!.Measurements, item => item.Kind == AssessmentKinds.Coverage);
        Assert.Contains(run.Value.Measurements, item => item.Kind == AssessmentKinds.Correctness);
    }

    [Fact]
    public async Task ReusedBeforeCorrectnessStillRefusesCoverageWithoutCorrectnessSibling()
    {
        var (path, pending, trialJobId, parser) = await RunTriedProposalAsync(["Coverage", "Correctness"]);
        using var database = ProjectMotifDatabase.Open(path);
        var assessments = new AssessmentRepository(database);
        var job = new JobRepository(database).Get(trialJobId)!;
        var input = TrialJobInput.Parse(job.InputJson);
        var coverageId = input.BaselineAssessmentIds!.Single(id => assessments.GetHeader(id)?.Kind == AssessmentKinds.Coverage);
        var correctnessBeforeIds = assessments.ListByInvocationAndKind(
            assessments.GetHeader(coverageId)!.Invocation!.InvocationId, AssessmentKinds.Correctness)
            .Select(record => record.AssessmentId).ToArray();
        using (var conn = database.OpenConnection())
        {
            foreach (var id in correctnessBeforeIds)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM RetainedInvocationMembers WHERE AssessmentId = $id; " +
                                  "DELETE FROM BeforeAssessmentBinding WHERE AssessmentId = $id; " +
                                  "DELETE FROM Assessments WHERE AssessmentId = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            var updatedInput = System.Text.Json.Nodes.JsonNode.Parse(job.InputJson)!.AsObject();
            updatedInput["baselineAssessmentIds"] = System.Text.Json.JsonSerializer.SerializeToNode(
                input.BaselineAssessmentIds!.Where(id => !correctnessBeforeIds.Contains(id, StringComparer.Ordinal)).ToArray());
            using var updateJob = conn.CreateCommand();
            updateJob.CommandText = "UPDATE JobPayloads SET InputJson = $json WHERE JobId = $id;";
            updateJob.Parameters.AddWithValue("$json", updatedInput.ToJsonString());
            updateJob.Parameters.AddWithValue("$id", trialJobId);
            updateJob.ExecuteNonQuery();
        }
        var candidate = assessments.ListByProposal(CanonicalId.Parse(pending.DraftId!))
            .Last(record => record.Kind == AssessmentKinds.Correctness);

        var (record, incomplete, queued) = ApplyAuthorization.ReusedBeforeCorrectness(
            database, trialJobId, assessments, candidate, writingSystemId: null);

        Assert.True(queued);
        Assert.Null(record);
        Assert.Contains("no correctness measurement", incomplete, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyBindsBeforeEvidenceWhileEveryParserSlotIsHeld()
    {
        const string word = ListedWord;
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);

        TrialLimits limits;
        CommandOutcome<ApplyPendingResult> applied;
        // A scope of its own, so that holding its slots makes no other test wait.
        using (AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.MachineScope] = "held-slots-" + Guid.NewGuid().ToString("N"),
        }))
        {
            using var holder = new MachinePanGlossQueue();
            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new[] { PanGlossJobClass.Batch, PanGlossJobClass.Small }.Select(jobClass =>
            {
                var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var run = holder.RunAsync("holder", (_, _) => { admitted.SetResult(); return release.Task; },
                    CancellationToken.None, jobClass: jobClass);
                return (admitted.Task, Run: run);
            }).ToArray();
            try
            {
                await Wait.Bound(Task.WhenAll(held.Select(lane => lane.Task)), "both parser lanes to be held", StepBound);
                applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
                    new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
                    "Apply to return while every parser slot is held", TimeSpan.FromMinutes(1));
            }
            finally
            {
                release.SetResult(0);
                await Wait.Bound(Task.WhenAll(held.Select(lane => lane.Run)), "the held lanes to end", StepBound);
            }
        }

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var evidence = applied.Value!.Receipt!.BeforeEvidence!;
        Assert.True(evidence.Bound, evidence.Reason);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var scope = ScopeCodec.ReadTrial(new AssessmentRepository(database).Get(evidence.AssessmentId!).ScopeJson, "test");
            limits = new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit);
        }
        var reused = TrialBaselines.Assess(path, [word], RootFor(path), parser, CancellationToken.None, limits);
        Assert.True(reused.Succeeded, reused.Refusal?.Message);
        Assert.Equal([evidence.AssessmentId!], reused.Value!.AssessmentIds);
    }

    [Fact]
    public async Task AFailedDigestReadLeavesTheApplySucceededAndItsEvidenceUnbound()
    {
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);
        FakeParser.BehaveBesideExecutable(parser,
            new { subcommands = new { import = new { mode = "fail", standardError = "the digest was refused" } } });

        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to finish", StepBound);

        AssertAppliedButUnbound(path, pending, applied, "the digest was refused");
        Assert.Contains("the digest was refused", File.ReadAllText(ProjectDiagnosticLog.PathFor(path)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingTheDigestReadAfterTheCommitLeavesTheApplySucceeded()
    {
        var (path, pending, _, parser) = await RunTriedProposalAsync(["Correctness"]);
        var heartbeat = Path.Combine(_root, "digest-heartbeat");
        FakeParser.BehaveBesideExecutable(parser,
            new { subcommands = new { import = new { heartbeatPath = heartbeat } } });
        using var cancellation = new CancellationTokenSource();

        var applying = Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person),
            cancellation.Token, parser));
        await Wait.UntilAsync(() => File.Exists(heartbeat) || applying.IsCompleted, "the digest read to start", StepBound);
        Assert.False(applying.IsCompleted, "the Apply ended before it read a digest");
        cancellation.Cancel();
        var applied = await Wait.Bound(applying, "Apply to return after the cancel", TimeSpan.FromMinutes(1));

        AssertAppliedButUnbound(path, pending, applied, "cancelled");
        var log = ProjectDiagnosticLog.PathFor(path);
        Assert.DoesNotContain("could not be bound", File.Exists(log) ? File.ReadAllText(log) : "",
            StringComparison.Ordinal);
    }

    private static void AssertAppliedButUnbound(string path, PendingChangesSnapshot pending,
        CommandOutcome<ApplyPendingResult> applied, string reason)
    {
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var evidence = applied.Value!.Receipt!.BeforeEvidence!;
        Assert.False(evidence.Bound);
        Assert.Contains(reason, evidence.Reason, StringComparison.Ordinal);
        using var database = ProjectMotifDatabase.Open(path);
        Assert.Equal(ManifestStatus.Applied,
            new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!)).Status);
    }

    [Fact]
    public async Task ARestoredTrialStateHasItsTrialCopy()
    {
        var first = await RunTriedProposalAsync(["Correctness"]);
        var folder = TrialScratchPath.ForJob(first.TrialJobId);
        Directory.Delete(folder, recursive: true);

        var restored = await RunTriedProposalAsync(["Correctness"]);

        Assert.NotNull(TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(restored.TrialJobId)));
    }

    private string NewParser()
    {
        Directory.CreateDirectory(_root);
        var parser = FakeParser.Copy(Path.Combine(_root, "parser-" + Guid.NewGuid().ToString("N")));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        return parser;
    }

    // The project after a Trial of one pending change, run once for each collect list and word list.
    private Task<TriedRead> RunTriedProposalAsync(IReadOnlyList<string> collect, params string[] unlistedWords)
    {
        Directory.CreateDirectory(_root);
        return shared.RestoreAsync(string.Join(',', collect) + " " + string.Join(',', unlistedWords),
            () => TryProposalAsync(collect, unlistedWords));
    }

    private async Task<TriedRead> TryProposalAsync(IReadOnlyList<string> collect, string[] unlistedWords)
    {
        var parser = FakeParser.Copy(shared.ParserFolder);
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        var path = shared.ProjectPath;
        Guid wordformId = Guid.Empty;
        using (var scratch = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
                wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString(ListedWord, scratch.DefaultVernWs)).Guid);
            new FwDataProjectLoader().SavePrivate(scratch);
        }

        var locator = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var configPath = ProjectConfigurationReader.PathFor(locator);
        var config = new ProjectConfiguration(
            [new AssessmentScopeConfiguration(
                AssessmentScopeConfiguration.DefaultName,
                AssessmentScopeConfiguration.DefaultQueryText,
                AssessmentScopeConfiguration.DefaultAssessorName,
                collect,
                TimeSpan.FromSeconds(5),
                ParserWorkLimit.Default)],
            gateOnRegression: true);
        File.WriteAllText(configPath, ProjectConfigurationFile.Render(config));

        var root = RootFor(path);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion,
            PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                ListedWord, OriginPage: "Texts")), TestActors.Person).Value!;

        string trialJobId;
        await using (var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root, parser)))
        {
            trialJobId = await DraftTrials.RunAsync(path, pending.DraftId!, [ListedWord, .. unlistedWords], runner);
            await Wait.Bound(runner.WhenIdleAsync(), "the in-process runner to go idle after Trial", StepBound);
        }
        return new TriedRead(path, PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!,
            trialJobId, parser);
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "correctness-only-root");
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed record TriedRead(
        string Path, PendingChangesSnapshot Pending, string TrialJobId, string Parser) : IKeepsFolders
    {
        public IReadOnlyList<string> Folders => [TrialScratchPath.ForJob(TrialJobId)];
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;

    public void Dispose()
    {
        _parser?.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
