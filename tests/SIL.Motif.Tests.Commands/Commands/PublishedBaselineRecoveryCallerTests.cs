using System.IO;
using System.Threading;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class PublishedBaselineRecoveryCallerTests : IDisposable
{
    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRootsParent = MachineScope.Scratch(
        "SIL.Motif.PublishedBaselineRecoveryCallerTests", Guid.NewGuid().ToString("N"));

    public PublishedBaselineRecoveryCallerTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_managedRootsParent);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRootsParent, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void SelectionCanSaveItsInputsWhenThePublishedCopyIsGone()
    {
        var project = CaptureSeededProject();
        RemovePublishedCopy(project);

        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(
            project.Path, "Default", [project.Seed.TextId], []));

        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        Assert.Equal([project.Seed.TextId], saved.Value!.Selection!.TextIds);
        AssertMissingPublishedCopyPreservedHistory(project);
    }

    [Fact]
    public void PendingChangePutRecapturesTheBaselineWhenThePublishedCopyIsGone()
    {
        var project = CaptureSeededProject();
        var created = ProposalCommands.New(new NewDraftRequest(project.Path, MotifProductVersion.CurrentText,
            "recovery-proposal", "Recovery caller fixture"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var proposalId = created.Value!.ProposalId;
        var before = PendingChanges.Load(new PendingChangesRequest(
            project.Path, MotifProductVersion.CurrentText, proposalId));
        Assert.True(before.Succeeded, before.Refusal?.Message);
        RemovePublishedFolder(project);

        using var root = UseRoot(project);
        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var attempted = PendingChanges.Put(new PutPendingChangeRequest(
            project.Path, MotifProductVersion.CurrentText, before.Value!.Revision,
            new ChangeIntent("missing-baseline-change", "incorrect-spelling",
                CanonicalId.FromGuid(project.Seed.AnalysedWordformId).Value,
                SeededProject.AnalysedWordForm), proposalId), TestActors.Person);

        Assert.True(attempted.Succeeded, attempted.Refusal?.Message);
        var notice = Assert.Single(raised.Notices);
        Assert.Equal(NoticeKinds.Info, notice.Kind);
        Assert.Contains("captured the project again", notice.Text);
        Assert.Contains("same snapshot", notice.Text);
        Assert.True(CurrentPublishedFolderExists(project.Path));
    }

    [Fact]
    public void ACommandThatMustNotWriteRefusesAndLeavesTheFolderGone()
    {
        var project = CaptureSeededProject();
        var invoker = new FakeInvoker
        {
            Respond = _ => throw new InvalidOperationException("Grammar Check must not run without a Baseline."),
        };
        RemovePublishedCopy(project);

        using var root = UseRoot(project);
        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        using var noRecapture = SIL.Motif.Host.Store.ReadVerbStoreAccess.BeginWithoutRecapture("dry-run");
        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(project.Path), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("baseline.missing", outcome.Refusal!.Code);
        Assert.Contains("baseline capture", outcome.Refusal.Message);
        Assert.Empty(invoker.Requests);
        Assert.Empty(raised.Notices);
        AssertMissingPublishedCopyPreservedHistory(project);
    }

    [Fact]
    public void ReadClassVerbsAndDryRunsNeverRecapture()
    {
        using (SIL.Motif.Host.Store.ReadVerbStoreAccess.BeginRead("status"))
            Assert.False(SIL.Motif.Host.Store.ReadVerbStoreAccess.RecaptureAllowed);
        using (SIL.Motif.Host.Store.ReadVerbStoreAccess.BeginWithoutRecapture("dry-run"))
            Assert.False(SIL.Motif.Host.Store.ReadVerbStoreAccess.RecaptureAllowed);
        Assert.True(SIL.Motif.Host.Store.ReadVerbStoreAccess.RecaptureAllowed);
    }

    [Fact]
    public void EveryRefusalCodeThatNamesABaselineIsClassifiedAsMissingOrNot()
    {
        var notMissing = new[]
        {
            "baseline.busy", "baseline.copy-unloadable", "baseline.newer-layout", "baseline.owned-root-violation", "baseline.source-incomplete",
            "baseline.text-words-unreadable", "difference.baseline-changed", "query.baseline-same-grammar",
            "query.trial-baseline-moved", "assess.baseline-changed", "phonology-examples.baseline-changed",
            "job.baseline-assessment-mismatch", "job.baseline-staging-unavailable", "word-context.baseline-changed",
            "guide.baseline-changed", "guide.at-baseline-only", "trial.review-baseline-changed", "trial.baseline-unavailable",
        };
        var codes = typeof(RefusalCodes).GetFields()
            .Where(field => field.IsLiteral && field.GetValue(null) is string).Select(field => (string)field.GetValue(null)!)
            .Where(code => code.Contains("baseline", StringComparison.Ordinal)).ToArray();

        foreach (var code in codes)
            Assert.True(MissingBaselineRecapture.NamesMissingBaseline(code) || notMissing.Contains(code),
                $"{code} names a Baseline: decide whether a store may recapture for it.");
        foreach (var code in notMissing) Assert.False(MissingBaselineRecapture.NamesMissingBaseline(code), code);
    }

    // A verb that needs the current Baseline and stops when its folder is gone.
    private static CommandOutcome<string> NeedsBaseline(MotifDatabase database, ProjectLocator locator) =>
        new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(locator)) is { } published
            ? CommandOutcome<string>.Success(published.FwDataPath)
            : CommandOutcome<string>.Refused(new Refusal("baseline.missing", FailureReason.NotFound, "gone",
                new Dictionary<string, string>()));

    private (CapturedProject First, CapturedProject Second) TwoStoresNamingOneDigest()
    {
        var first = CaptureSeededProject();
        var copyDirectory = Path.Combine(_managedRootsParent, "copy-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(Path.GetDirectoryName(first.Path)!, copyDirectory);
        var secondPath = Path.Combine(copyDirectory, Path.GetFileName(first.Path));
        File.Delete(Path.ChangeExtension(secondPath, ".motif.db"));
        File.SetLastWriteTimeUtc(secondPath, File.GetLastWriteTimeUtc(first.Path));
        // The copy captures the same bytes into the same root, so both stores name one digest folder.
        var secondCapture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(secondPath),
            ManagedRootOf(first.Baseline.FwDataPath));
        Assert.True(secondCapture.Succeeded, secondCapture.Refusal?.Message);
        Assert.Equal(first.Baseline.FwDataPath, secondCapture.Value!.FwDataPath);
        return (first, first with { Path = secondPath });
    }

    [Fact]
    public void ACopyThatRepublishedTheFolderFirstMakesTheOtherRerunWithoutCapturing()
    {
        var (first, second) = TwoStoresNamingOneDigest();
        RemovePublishedFolder(first);
        using var root = UseRoot(first);
        var calls = 0;
        var secondNotices = 0;

        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = ProjectStoreCommand.Run(first.Path, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var seen = NeedsBaseline(database, locator);
            // The other copy recaptures between this verb's refusal and the recapture that would follow it.
            if (calls++ == 0)
            {
                using var other = InvocationOutput.Begin(null, NoticeMode.Collect);
                Assert.True(ProjectStoreCommand.Run(second.Path, MotifProductVersion.CurrentText, NeedsBaseline).Succeeded);
                secondNotices = other.Notices.Count;
            }
            return seen;
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, calls);
        Assert.Equal(1, secondNotices);
        Assert.Empty(raised.Notices);
        Assert.True(CurrentPublishedFolderExists(first.Path));
    }

    [Fact]
    public void AFolderReleasedAgainBeforeTheCopyIsRegisteredIsRecapturedByTheCopyThatFindsItGone()
    {
        var (first, second) = TwoStoresNamingOneDigest();
        RemovePublishedFolder(first);
        using var root = UseRoot(first);
        var calls = 0;

        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = ProjectStoreCommand.Run(first.Path, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var seen = NeedsBaseline(database, locator);
            if (calls++ == 0)
            {
                using var other = InvocationOutput.Begin(null, NoticeMode.Collect);
                Assert.True(ProjectStoreCommand.Run(second.Path, MotifProductVersion.CurrentText, NeedsBaseline).Succeeded);
                Assert.Single(other.Notices);
                RemovePublishedFolder(first);
            }
            return seen;
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains("same snapshot", Assert.Single(raised.Notices).Text);
    }

    [Fact]
    public void ARelocatedCopyKeepsItsBaselineRowsAndRecapturesWhenTheFolderIsGone()
    {
        var first = CaptureSeededProject();
        var copyDirectory = Path.Combine(_managedRootsParent, "copy-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(Path.GetDirectoryName(first.Path)!, copyDirectory);
        var copy = Path.Combine(copyDirectory, Path.GetFileName(first.Path));
        var relocated = StoreRelocateCommand.Run(new StoreRelocateRequest(copy, StoreRelocateCommand.ConfirmationPhrase));
        Assert.True(relocated.Succeeded, relocated.Refusal?.Message);
        Assert.True(CurrentPublishedFolderExists(copy), "the rows followed the store to its new path");

        RemovePublishedFolder(first);
        using var root = UseRoot(first);
        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = ProjectStoreCommand.Run(copy, MotifProductVersion.CurrentText, NeedsBaseline);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Contains("same snapshot", Assert.Single(raised.Notices).Text);
    }

    [Fact]
    public void AStoreRelocatedBeforeItsRowsFollowedAdoptsThemOnTheFirstWrite()
    {
        var first = CaptureSeededProject();
        var copyDirectory = Path.Combine(_managedRootsParent, "copy-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(Path.GetDirectoryName(first.Path)!, copyDirectory);
        var copy = Path.Combine(copyDirectory, Path.GetFileName(first.Path));
        Assert.True(StoreRelocateCommand.Run(new StoreRelocateRequest(copy, StoreRelocateCommand.ConfirmationPhrase)).Succeeded);
        var oldKey = ProjectStoreCommand.Run(first.Path, MotifProductVersion.CurrentText, (_, locator) =>
            CommandOutcome<string>.Success(ProjectWorkspaceKey.Compute(locator))).Value!;
        // Put the rows back under the old path's key, as a relocation before rows followed would have left them.
        var undone = ProjectStoreCommand.Run(copy, MotifProductVersion.CurrentText, (database, locator) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            WorkspaceRekey.Rekey(connection, transaction, ProjectWorkspaceKey.Compute(locator), oldKey);
            transaction.Commit();
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(undone.Succeeded, undone.Refusal?.Message);

        RemovePublishedFolder(first);
        using var root = UseRoot(first);
        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var outcome = ProjectStoreCommand.Run(copy, MotifProductVersion.CurrentText, NeedsBaseline);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Single(raised.Notices);
    }

    [Fact]
    public void AVerbThatWroteBeforeItRefusedIsNeverRerunOrRecaptured()
    {
        var project = CaptureSeededProject();
        RemovePublishedFolder(project);
        using var root = UseRoot(project);
        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var calls = 0;

        var outcome = ProjectStoreCommand.Run(project.Path, MotifProductVersion.CurrentText, (database, locator) =>
        {
            calls++;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TABLE IF NOT EXISTS WriteProbe (Id INTEGER); INSERT INTO WriteProbe VALUES (1);";
                command.ExecuteNonQuery();
            }
            return NeedsBaseline(database, locator);
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal("baseline.missing", outcome.Refusal!.Code);
        Assert.Equal(1, calls);
        Assert.Empty(raised.Notices);
    }

    [Fact]
    public void ARefusalBeforeAnyWriteIsRecapturedAndRerun()
    {
        var project = CaptureSeededProject();
        RemovePublishedFolder(project);
        using var root = UseRoot(project);
        using var raised = InvocationOutput.Begin(null, NoticeMode.Collect);
        var calls = 0;

        var outcome = ProjectStoreCommand.Run(project.Path, MotifProductVersion.CurrentText, (database, locator) =>
        {
            calls++;
            return NeedsBaseline(database, locator);
        });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void TheNoticeSaysWhetherTheProjectChanged()
    {
        var same = MissingBaselineRecapture.Describe("sha256:" + new string('a', 64), "sha256:" + new string('a', 64));
        var changed = MissingBaselineRecapture.Describe("sha256:" + new string('a', 64), "sha256:" + new string('b', 64));

        Assert.Contains("same snapshot", same);
        Assert.Contains("project changed", changed);
        Assert.Contains("sha256:aaaaaaaaaaaa", changed);
        Assert.Contains("sha256:bbbbbbbbbbbb", changed);
    }

    [Fact]
    public void WordTraceRefusesWithoutCallingPanGlossWhenThePublishedCopyIsGone()
    {
        var project = CaptureSeededProject();
        var invoker = new FakeInvoker
        {
            Respond = _ => throw new InvalidOperationException("Word Trace must not run without a Baseline."),
        };
        RemovePublishedCopy(project);

        using var noRecapture = SIL.Motif.Host.Store.ReadVerbStoreAccess.BeginWithoutRecapture("word-trace");
        var outcome = WordTraceQuery.Query(new WordTraceRequest(project.Path, SeededProject.AnalysedWordForm),
            new PanGlossTracer(invoker), CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("wordtrace.no-baseline", outcome.Refusal!.Code);
        Assert.Empty(invoker.Requests);
        AssertMissingPublishedCopyPreservedHistory(project);
    }

    [Fact]
    public void ARelocatedCopyNamesTheFolderItsOwnCaptureWrote()
    {
        var original = CaptureSeededProject();
        var copyFolder = Path.Combine(_managedRootsParent, "copy");
        CopyDirectory(Path.GetDirectoryName(original.Path)!, copyFolder);
        var copy = Path.Combine(copyFolder, Path.GetFileName(original.Path));
        var copyRoot = Path.Combine(_managedRootsParent, "copy-root");
        var relocated = StoreRelocateCommand.Run(
            new StoreRelocateRequest(copy, StoreRelocateCommand.ConfirmationPhrase), copyRoot);
        Assert.True(relocated.Succeeded, relocated.Refusal?.Message);

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(copy), copyRoot);

        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        Assert.Equal(original.Baseline.Token.BundleDigest, captured.Value!.Token.BundleDigest);
        Assert.Equal(Path.GetFullPath(copyRoot), ManagedRootOf(captured.Value.FwDataPath));
        var row = CurrentBaseline(copy);
        Assert.Equal(captured.Value.FwDataPath, row.FwDataPath);
        Assert.Equal(Path.GetDirectoryName(captured.Value.FwDataPath), row.RootDirectory);
        Directory.Delete(Path.Combine(ManagedRootOf(original.Baseline.FwDataPath), "baselines"), recursive: true);
        using var root = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.WorkerRoot] = copyRoot,
        });
        var guide = GdrQuery.List(new GdrListRequest(copy), TestActors.Person);
        Assert.True(guide.Succeeded, guide.Refusal?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParsimonyRunsOnARelocatedCopyAfterItsOwnCapture(bool originalFilesRemoved)
    {
        var original = CaptureSeededProject();
        var originalRoot = ManagedRootOf(original.Baseline.FwDataPath);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRootsParent, "parser"));
        var first = await RunParsimony(original.Path, originalRoot, parser);

        var copyFolder = Path.Combine(_managedRootsParent, "copy");
        CopyDirectory(Path.GetDirectoryName(original.Path)!, copyFolder);
        var copy = Path.Combine(copyFolder, Path.GetFileName(original.Path));
        var copyRoot = Path.Combine(_managedRootsParent, "copy-root");
        var relocated = StoreRelocateCommand.Run(
            new StoreRelocateRequest(copy, StoreRelocateCommand.ConfirmationPhrase), copyRoot);
        Assert.True(relocated.Succeeded, relocated.Refusal?.Message);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(copy), copyRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        if (originalFilesRemoved) Directory.Delete(originalRoot, recursive: true);

        var second = await RunParsimony(copy, copyRoot, parser);

        // Self-contained Reports stay reusable even after the original managed root is removed.
        Assert.Equal(first.Inputs.BundleId, second.Inputs.BundleId);
        Assert.Equal(first.ReportId, second.ReportId);
    }

    private static async Task<ParsimonyReportResponse> RunParsimony(string projectPath, string workerRoot,
        string parserPath)
    {
        using var root = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.WorkerRoot] = workerRoot,
        });
        var queued = ParsimonyCommands.Enqueue(new EnqueueParsimonyReportRequest(
            projectPath, MotifProductVersion.CurrentText, "P-adhoc-duplicate"), parserPath);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        await using var runner = new InProcessRunnerLauncher(new JobRunnerLaunchOptions(workerRoot, parserPath));
        runner.Start(projectPath);
        await runner.WhenIdleAsync();
        var report = ParsimonyCommands.Wait(new WaitForParsimonyReportRequest(
            projectPath, MotifProductVersion.CurrentText, queued.Value!.JobId, TimeSpan.FromSeconds(30)));
        Assert.True(report.Succeeded, report.Refusal?.Message);
        return report.Value!;
    }

    [Fact]
    public void CapturingAProjectInPlaceAgainKeepsItsBaselineAndFolder()
    {
        var project = CaptureSeededProject();
        var before = CurrentBaseline(project.Path);

        var again = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project.Path),
            ManagedRootOf(project.Baseline.FwDataPath));

        Assert.True(again.Succeeded, again.Refusal?.Message);
        var after = CurrentBaseline(project.Path);
        Assert.Equal(before.Token, after.Token);
        Assert.Equal(before.RootDirectory, after.RootDirectory);
        Assert.Equal(before.FwDataPath, after.FwDataPath);
    }

    private static BaselineRecord CurrentBaseline(string projectPath)
    {
        var read = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, locator) =>
            CommandOutcome<BaselineRecord>.Success(
                new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(locator))!));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return read.Value!;
    }

    private static IDisposable UseRoot(CapturedProject project) =>
        AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [SIL.Motif.Contract.Settings.MotifSettings.WorkerRoot] = ManagedRootOf(project.Baseline.FwDataPath),
        });

    // The published path is <root>/baselines/<digest>/<file>.
    private static string ManagedRootOf(string fwDataPath) =>
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(fwDataPath)))!;

    private static bool CurrentPublishedFolderExists(string projectPath) =>
        ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, locator) =>
            CommandOutcome<string>.Success(new BaselineRepository(database)
                .GetCurrentPublished(ProjectWorkspaceKey.Compute(locator))?.FwDataPath ?? "")).Value!.Length > 0;

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(from))
            CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
    }

    private CapturedProject CaptureSeededProject()
    {
        string path;
        SeededText seed;
        using (var scratch = _pristine.NewScratch())
        {
            seed = SeededProject.SeedText(scratch, _pristine.Seed);
            new FwDataProjectLoader().SavePrivate(scratch);
            path = scratch.ProjectId.Path;
        }

        var managedRoot = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(managedRoot);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), managedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return new CapturedProject(path, captured.Value!, seed);
    }

    private static void RemovePublishedCopy(CapturedProject project)
    {
        Assert.True(File.Exists(project.Baseline.FwDataPath));
        File.Delete(project.Baseline.FwDataPath);
        Assert.False(File.Exists(project.Baseline.FwDataPath));
    }

    // A release removes the whole digest folder, which is what a capture of the same bytes must find gone.
    private static void RemovePublishedFolder(CapturedProject project)
    {
        Directory.Delete(Path.GetDirectoryName(project.Baseline.FwDataPath)!, recursive: true);
        Assert.False(File.Exists(project.Baseline.FwDataPath));
    }

    private static void AssertMissingPublishedCopyPreservedHistory(CapturedProject project)
    {
        var state = ProjectStoreCommand.Run(project.Path, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var repository = new BaselineRepository(database);
            var key = ProjectWorkspaceKey.Compute(locator);
            return CommandOutcome<BaselineStoreState>.Success(new BaselineStoreState(
                repository.GetCurrent(key)?.Token,
                repository.GetCurrentPublished(key)?.Token));
        });

        Assert.True(state.Succeeded, state.Refusal?.Message);
        Assert.Equal(project.Baseline.Token, state.Value!.RecordedToken);
        Assert.Null(state.Value.PublishedToken);
    }

    private sealed record CapturedProject(string Path, SIL.Motif.Contract.Responses.BaselineCaptureResponse Baseline,
        SeededText Seed);

    private sealed record BaselineStoreState(BaselineToken? RecordedToken, BaselineToken? PublishedToken);
}
