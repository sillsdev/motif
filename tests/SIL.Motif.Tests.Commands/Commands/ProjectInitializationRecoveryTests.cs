using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Reflection;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.HumanJudgments;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectInitializationRecoveryTests : IClassFixture<ProjectInitializationRecoveryTests.SharedInitializationFixture>, IDisposable
{
    public sealed class SharedInitializationFixture : IDisposable
    {
        private readonly string? _snapshotRoot;
        private readonly string _unseededSnapshotDir;
        private bool _unseededBuilt;

        public SharedInitializationFixture()
        {
            try
            {
                _snapshotRoot = MachineScope.UniqueScratch("motif-project-init-snapshots-");
                _unseededSnapshotDir = Path.Combine(_snapshotRoot, "unseeded-snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string CopyUnseededProject(string targetRoot)
        {
            EnsureUnseededBuilt();
            var targetProjectDir = Path.Combine(targetRoot, NewLangProjFixture.ProjectName);
            if (Directory.Exists(targetProjectDir))
                Directory.Delete(targetProjectDir, recursive: true);
            CopyProjectDirectory(_unseededSnapshotDir, targetProjectDir);
            return Path.Combine(targetProjectDir, NewLangProjFixture.ProjectName + ".fwdata");
        }

        private void EnsureUnseededBuilt()
        {
            if (_unseededBuilt) return;
            var buildRoot = Path.Combine(_snapshotRoot!, "unseeded-build");
            var stagingDir = _unseededSnapshotDir + ".staging";
            try
            {
                if (Directory.Exists(buildRoot))
                    Directory.Delete(buildRoot, recursive: true);
                Directory.CreateDirectory(buildRoot);
                using (var cache = NewLangProjFixture.CreateCache(buildRoot))
                {
                    new FwDataProjectLoader().Save(cache);
                }
                if (Directory.Exists(stagingDir))
                    Directory.Delete(stagingDir, recursive: true);
                CopyProjectDirectory(Path.Combine(buildRoot, NewLangProjFixture.ProjectName), stagingDir);
                if (Directory.Exists(_unseededSnapshotDir))
                    Directory.Delete(_unseededSnapshotDir, recursive: true);
                Directory.Move(stagingDir, _unseededSnapshotDir);
                _unseededBuilt = true;
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                TryDeleteDirectory(_unseededSnapshotDir);
                _unseededBuilt = false;
                throw;
            }
            finally
            {
                TryDeleteDirectory(buildRoot);
            }
        }

        private static void CopyProjectDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                if (ShouldSkipCopyFile(file)) continue;
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            }
        }

        private static bool ShouldSkipCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_snapshotRoot is not null)
                TryDeleteDirectory(_snapshotRoot);
        }
    }

    private const string Confirmation = "Initialize this project to work with Motif Proposals?";
    private const string CrashChildVariable = "MOTIF_INITIALIZATION_CRASH_CHILD";
    private const string CrashProjectVariable = "MOTIF_INITIALIZATION_CRASH_PROJECT";
    private const string CrashWorkerRootVariable = "MOTIF_INITIALIZATION_CRASH_WORKER_ROOT";
    private const string ChildParentIdVariable = "MOTIF_INITIALIZATION_PARENT_ID";
    private const string ChildReadyPathVariable = "MOTIF_INITIALIZATION_CHILD_READY";
    private const string ChildReleasePathVariable = "MOTIF_INITIALIZATION_CHILD_RELEASE";
    private readonly PristineProjectFixture _pristine;
    private readonly SharedInitializationFixture _shared;
    private readonly string _root = MachineScope.UniqueScratch("motif-project-initialization-");
    private readonly string _workerRoot;

    public ProjectInitializationRecoveryTests(PristineProjectFixture pristine, SharedInitializationFixture shared)
    {
        _pristine = pristine;
        _shared = shared;
        Directory.CreateDirectory(_root);
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
    }

    [Fact]
    public void InitializationXmlSaveReopensOneCompatibleDefinition()
    {
        var project = CreateProject(seed: true);
        var before = ReadProjectIdentity(project);

        var outcome = Initialize(project);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("initialized", outcome.Value!.Status);
        Assert.Equal(before, ReadProjectIdentity(project));
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var field = Assert.Single(ReservedFields(cache));
        Assert.Equal("RnGenericRec", cache.MetaDataCacheAccessor.GetClassName(
            cache.MetaDataCacheAccessor.GetOwnClsId(field)));
        Assert.Equal((int)CellarPropertyType.String, metadata.GetFieldType(field));
        Assert.Equal(WritingSystemServices.kwsAnal, cache.MetaDataCacheAccessor.GetFieldWs(field));
        Assert.Equal(0, cache.MetaDataCacheAccessor.GetDstClsId(field));
        Assert.Equal(Guid.Empty, metadata.GetFieldListRoot(field));
    }

    [Fact]
    public void InitializationCreatesTheVisibleIdFieldBesideTheDataField()
    {
        var project = CreateProject(seed: true);

        var outcome = Initialize(project);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("MotifJudgmentData, MotifJudgmentId, MotifIssueNumber, MotifIssueStatus, MotifIssueParent, MotifIssuePos, MotifIssueData", outcome.Value!.FieldName);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        Assert.Equal(HumanJudgmentFieldState.Compatible, HumanJudgmentFieldDefinition.Inspect(cache).State);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var idField = Assert.Single(metadata.GetFieldIds(), flid => metadata.GetFieldName(flid) == "MotifJudgmentId");
        Assert.Equal((int)CellarPropertyType.String, metadata.GetFieldType(idField));
        Assert.Equal("RnGenericRec", metadata.GetOwnClsName(idField));
    }

    [Fact]
    public void InitializationRefusesAProjectWithTheOldSingleFieldWithoutWriting()
    {
        var project = CreateProject(seed: true);
        AddUnrelatedField(project, "RnGenericRec", "MotifHumanJudgment", CellarPropertyType.String);
        var before = File.ReadAllBytes(project);

        var outcome = Initialize(project);

        Assert.False(outcome.Succeeded);
        Assert.Equal("judgment.old-format", outcome.Refusal!.Code);
        Assert.Contains("Delete Motif's test/demo judgment records", outcome.Refusal.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Fact]
    public void InitializationPersistsMetadataWhenNoOrdinaryProjectDataChanged()
    {
        var project = CreateProject(seed: false);
        var before = File.ReadAllBytes(project);

        var outcome = Initialize(project);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.NotEqual(before, File.ReadAllBytes(project));
        Assert.Single(ReservedFields(project));
    }

    [Fact]
    public void InitializationCreatesTheIssueFieldsAndRecordType()
    {
        var project = CreateProject(seed: true);

        var outcome = Initialize(project);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        Assert.Equal(MotifIssueSchemaState.Compatible, MotifIssueSchema.Inspect(cache));
    }

    [Fact]
    public void InitializingAProjectThatHasOnlyTheJudgmentFieldsAddsTheIssueSchema()
    {
        var project = CreateProject(seed: true);
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease))
        {
            HumanJudgmentFieldDefinition.CreateDefinition(cache);
            new FwDataProjectLoader().Save(cache);
        }

        var outcome = Initialize(project);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("initialized", outcome.Value!.Status);
        using var verified = new FwDataProjectLoader().LoadScratchCopy(project);
        Assert.Equal(MotifIssueSchemaState.Compatible, MotifIssueSchema.Inspect(verified));
        Assert.Equal(HumanJudgmentFieldState.Compatible, HumanJudgmentFieldDefinition.Inspect(verified).State);
    }

    [Fact]
    public void InitializationRefusesAnIncompatibleIssueFieldWithoutWriting()
    {
        var project = CreateProject(seed: true);
        AddUnrelatedField(project, "RnGenericRec", MotifIssueSchema.StatusField, CellarPropertyType.Integer);
        var before = File.ReadAllBytes(project);

        var outcome = Initialize(project);

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.issue-schema-incompatible", outcome.Refusal!.Code);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Fact]
    public void InitializationTwiceDoesNotWrite()
    {
        var project = CreateProject(seed: true);
        Assert.True(Initialize(project).Succeeded);
        var before = SHA256.HashData(File.ReadAllBytes(project));

        var loader = new CountingSaveLoader();
        var outcome = Initialize(project, loader);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("already-initialized", outcome.Value!.Status);
        Assert.Equal(0, loader.SaveCount);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(project)));
    }

    [Fact]
    public void InitializationFailureBeforeSaveLeavesOriginalUnchanged()
    {
        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);
        var outcome = Initialize(project, new FailingSaveLoader(project, corruptAfterSave: false));

        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Refusal);
        Assert.Equal(original, File.ReadAllBytes(project));
        Assert.Empty(ReservedFields(project));
        Assert.False(Directory.Exists(Path.Combine(_workerRoot, "initialization-recovery")));
    }

    [Fact]
    public void InitializationRequiresTheExactConfirmationBeforeReadingOrWritingTheProject()
    {
        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);

        var outcome = ProjectInitializationCommand.Initialize(
            new ProjectInitializationRequest(project, "yes"), _workerRoot);

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.confirmation-required", outcome.Refusal!.Code);
        Assert.Equal(original, File.ReadAllBytes(project));
        Assert.False(Directory.Exists(Path.Combine(_workerRoot, "initialization-recovery")));
    }

    [Fact]
    public void InitializationCancellationBeforeMutationLeavesOriginalUnchanged()
    {
        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var loader = new CountingLoadLoader();

        var outcome = ProjectInitializationCommand.Initialize(
            new ProjectInitializationRequest(project, Confirmation), _workerRoot, loader, cancellation.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.cancelled", outcome.Refusal!.Code);
        Assert.Equal(0, loader.LoadCount);
        Assert.Equal(original, File.ReadAllBytes(project));
        Assert.False(Directory.Exists(Path.Combine(_workerRoot, "initialization-recovery")));
    }

    [Fact]
    public void InitializationDoesNotSaveWhileAUnitOfWorkIsOpen()
    {
        var project = CreateProject(seed: true);
        var loader = new ClosedUnitSaveLoader();

        var outcome = Initialize(project, loader);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(1, loader.SaveCount);
        Assert.False(loader.UnitWasOpenAtSave, loader.UnitStateAtSave);
    }

    [Fact]
    public void InitializationRefusesWhenTheProjectHasNoAnalysisWritingSystem()
    {
        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);
        var outcome = Initialize(project, new NoAnalysisWritingSystemLoader());

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.analysis-writing-system-required", outcome.Refusal!.Code);
        Assert.Equal(original, File.ReadAllBytes(project));
        Assert.Empty(ReservedFields(project));
    }

    [Fact]
    public void OrdinaryDataRollbackDoesNotUndoMetadataMutation()
    {
        var project = CreateProject(seed: false);
        using var cache = new FwDataProjectLoader().LoadCache(project);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;

        Assert.Throws<InvalidOperationException>(() => UndoableUnitOfWorkHelper.Do(
            "Rollback metadata control", "Rollback metadata control", cache.ActionHandlerAccessor, () =>
            {
                metadata.AddCustomField("RnGenericRec", "MotifRollbackControl", CellarPropertyType.String,
                    0, "control", WritingSystemServices.kwsAnal, Guid.Empty);
                throw new InvalidOperationException("Rollback the ordinary data unit of work.");
            }));

        Assert.Contains(metadata.GetFieldIds(), flid =>
            metadata.GetFieldName(flid) == "MotifRollbackControl");
    }

    [Fact]
    public void InitializationSaveFailureRetainsRecoveryAndClassifiesOutcome()
    {
        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);
        var identity = ReadProjectIdentity(project);

        var outcome = Initialize(project, new FailingSaveLoader(project, corruptAfterSave: true));

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.outcome-unknown", outcome.Refusal!.Code);
        Assert.True(outcome.Refusal.Facts!.TryGetValue("recoveryCopyPath", out var recoveryPath));
        Assert.Equal(original, File.ReadAllBytes(recoveryPath!));
        using var recovery = new FwDataProjectLoader().LoadScratchCopy(recoveryPath!);
        Assert.Equal(identity, recovery.LangProject.Guid);

        var retry = Initialize(project);
        Assert.False(retry.Succeeded);
        Assert.Equal("initialization.outcome-unknown", retry.Refusal!.Code);
        Assert.Equal(recoveryPath, retry.Refusal.Facts!["recoveryCopyPath"]);
        Assert.Equal(original, File.ReadAllBytes(recoveryPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWritingSystemFailureReopeningAfterTheSaveIsAnUnknownOutcomeThatKeepsTheRecoveryCopy(bool partialSave)
    {
        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);

        var outcome = Initialize(project, new WritingSystemFailsAfterFirstLoadLoader(project, partialSave));

        Assert.False(outcome.Succeeded);
        Assert.Equal("initialization.outcome-unknown", outcome.Refusal!.Code);
        Assert.Equal(FailureReason.StoreInconsistent, outcome.Refusal.Reason);
        Assert.Contains("WritingSystemStore", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.True(outcome.Refusal.Facts!.TryGetValue("recoveryCopyPath", out var recoveryPath));
        Assert.Equal(original, File.ReadAllBytes(recoveryPath!));

        var retry = Initialize(project, new WritingSystemFailsAfterFirstLoadLoader(project, partialSave, failFirst: true));
        Assert.Equal("initialization.outcome-unknown", retry.Refusal!.Code);
        Assert.Equal(recoveryPath, retry.Refusal.Facts!["recoveryCopyPath"]);
        Assert.Equal(original, File.ReadAllBytes(recoveryPath!));
    }

    [Fact]
    public async Task InitializationCrashAfterSaveRetriesAsNoOp()
    {
        var childMode = Environment.GetEnvironmentVariable(CrashChildVariable);
        if (childMode == "hold-project-open")
        {
            using var heldCache = new FwDataProjectLoader().LoadCache(
                Environment.GetEnvironmentVariable(CrashProjectVariable)!);
            await File.WriteAllTextAsync(Environment.GetEnvironmentVariable(ChildReadyPathVariable)!, string.Empty);
            await WaitForFileAsync(Environment.GetEnvironmentVariable(ChildReleasePathVariable)!,
                int.Parse(Environment.GetEnvironmentVariable(ChildParentIdVariable)!));
            return;
        }
        if (childMode == "after-save")
        {
            var childProject = Environment.GetEnvironmentVariable(CrashProjectVariable)!;
            var childWorkerRoot = Environment.GetEnvironmentVariable(CrashWorkerRootVariable)!;
            ProjectInitializationCommand.Initialize(
                new ProjectInitializationRequest(childProject, Confirmation),
                childWorkerRoot,
                new ExitAfterSaveLoader());
            throw new InvalidOperationException("The initialization crash point was not reached.");
        }

        var project = CreateProject(seed: true);
        var original = File.ReadAllBytes(project);
        var recoveryCopy = ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot);
        using var child = StartChild("after-save", project);
        var output = child.Output;
        var error = child.Error;
        await child.WaitForExitAsync();
        var childOutput = await output;
        var childError = await error;
        Assert.True(child.ExitCode != 0, $"Crash child unexpectedly succeeded: {childError}{Environment.NewLine}{childOutput}");
        Assert.Equal(original, File.ReadAllBytes(recoveryCopy));

        var beforeRetry = SHA256.HashData(File.ReadAllBytes(project));
        var loader = new CountingSaveLoader();
        var retry = Initialize(project, loader);

        Assert.True(retry.Succeeded, retry.Refusal?.Message);
        Assert.Equal("already-initialized", retry.Value!.Status);
        Assert.Equal(0, loader.SaveCount);
        Assert.Equal(beforeRetry, SHA256.HashData(File.ReadAllBytes(project)));
        Assert.NotEqual(original, File.ReadAllBytes(project));
        Assert.False(File.Exists(recoveryCopy));
        Assert.Contains("crash", childOutput + childError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InitializationRefusesLockedProject()
    {
        var project = CreateProject(seed: true);
        var readyPath = Path.Combine(_root, "child-ready");
        var releasePath = Path.Combine(_root, "child-release");
        using var child = StartChild("hold-project-open", project, readyPath, releasePath);
        var output = child.Output;
        var error = child.Error;
        try
        {
            await WaitForChildFileAsync(child, readyPath, output, error);
            var outcome = Initialize(project);

            Assert.False(outcome.Succeeded);
            Assert.Equal("project.in-use", outcome.Refusal!.Code);
        }
        finally
        {
            await File.WriteAllTextAsync(releasePath, string.Empty);
            await child.WaitForExitAsync();
        }

        Assert.True(child.ExitCode == 0,
            $"Lock-holding child failed: {await error}{Environment.NewLine}{await output}");
    }

    [Fact]
    public void InitializationRefusesIncompatibleAndAmbiguousReservedDefinitions()
    {
        var incompatible = CreateProject(seed: false);
        AddReservedField(incompatible, "RnGenericRec", CellarPropertyType.Integer);
        var incompatibleResult = Initialize(incompatible);
        Assert.False(incompatibleResult.Succeeded);
        Assert.Equal("judgment.field-incompatible", incompatibleResult.Refusal!.Code);

        var wrongOwner = CreateProject(seed: false);
        AddReservedField(wrongOwner, "LexEntry", CellarPropertyType.String);
        var wrongOwnerResult = Initialize(wrongOwner);
        Assert.False(wrongOwnerResult.Succeeded);
        Assert.Equal("judgment.field-incompatible", wrongOwnerResult.Refusal!.Code);

        var wrongWritingSystemSelector = CreateProject(seed: false);
        AddReservedField(wrongWritingSystemSelector, "RnGenericRec", CellarPropertyType.String,
            WritingSystemServices.kwsVern);
        var wrongSelectorResult = Initialize(wrongWritingSystemSelector);
        Assert.False(wrongSelectorResult.Succeeded);
        Assert.Equal("judgment.field-incompatible", wrongSelectorResult.Refusal!.Code);

        var ambiguous = CreateProject(seed: false);
        AddReservedField(ambiguous, "RnGenericRec", CellarPropertyType.String);
        AddReservedField(ambiguous, "LexEntry", CellarPropertyType.String);
        var ambiguousResult = Initialize(ambiguous);
        Assert.False(ambiguousResult.Succeeded);
        Assert.Equal("judgment.field-ambiguous", ambiguousResult.Refusal!.Code);
    }

    [Fact]
    public void InitializationIdentityDoesNotDependOnFieldOrderLabelOrCurrentAnalysisDefault()
    {
        var first = CreateProject(seed: false);
        var second = CreateProject(seed: false);
        AddUnrelatedField(second, "RnGenericRec", "MotifBeforeJudgment", CellarPropertyType.Integer);
        Assert.True(Initialize(first).Succeeded);
        Assert.True(Initialize(second).Succeeded);
        Assert.NotEqual(Assert.Single(ReservedFields(first)), Assert.Single(ReservedFields(second)));

        RenameReservedField(first);
        ChangeFirstAnalysisWritingSystem(first);
        var before = SHA256.HashData(File.ReadAllBytes(first));

        var outcome = Initialize(first);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("already-initialized", outcome.Value!.Status);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(first)));
    }

    [Theory]
    [InlineData("save-outcome-unknown")]
    [InlineData("reopened-save-outcome-unknown")]
    [InlineData("definition-incompatible")]
    [InlineData("definition-ambiguous")]
    [InlineData("copy-no-longer-matches")]
    public void EveryRefusalNamingTheRecoveryCopyGivesTheRestoreStep(string scenario) =>
        AssertRefusalGivesTheRestoreStep(scenario);

    // Cleanup keeps the copy only when its directory is read-only to this process.
    [ReadOnlyDirectoryFact]
    public void ARefusalAfterAnUnsavedRunThatKeptTheCopyGivesTheRestoreStep() =>
        AssertRefusalGivesTheRestoreStep("not-saved-with-retained-copy");

    private void AssertRefusalGivesTheRestoreStep(string scenario)
    {
        var (project, outcome, before) = RunRefusalScenario(scenario);
        var copy = ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot);
        var fullProject = Path.GetFullPath(project);

        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Refusal);
        Assert.Equal(copy, outcome.Refusal.Facts!["recoveryCopyPath"]);
        Assert.Contains($"Close FieldWorks, then copy {Path.GetFileName(copy)} over {Path.GetFileName(fullProject)}.", outcome.Refusal.Message);
        Assert.DoesNotContain(copy, outcome.Refusal.Message);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    // Cleanup keeps the copy only when its directory is read-only to this process.
    [ReadOnlyDirectoryTheory]
    [InlineData("initialized")]
    [InlineData("already-initialized")]
    public void SuccessKeepingACopyNamesItWithoutTheRestoreStep(string status)
    {
        // The attribute already skips Windows; this guard is what the platform analyzer can see.
        if (HostPlatform.IsWindows) throw new PlatformNotSupportedException("The attribute skips this test on Windows.");

        string project;
        CommandOutcome<ProjectInitializationResponse> outcome;
        var recoveryDirectory = string.Empty;
        try
        {
            if (status == "initialized")
            {
                project = CreateProject(seed: true);
                recoveryDirectory = Path.GetDirectoryName(
                    ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot))!;
                outcome = Initialize(project, new ReadOnlyRecoveryDirectoryAfterSaveLoader(recoveryDirectory));
            }
            else
            {
                project = CreateProject(seed: false);
                Assert.True(Initialize(project).Succeeded);
                PlantRecoveryCopy(project, project);
                recoveryDirectory = Path.GetDirectoryName(
                    ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot))!;
                File.SetUnixFileMode(recoveryDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                outcome = Initialize(project);
            }
        }
        finally
        {
            if (recoveryDirectory.Length > 0)
                File.SetUnixFileMode(recoveryDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var copy = ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(status, outcome.Value!.Status);
        Assert.Equal(copy, outcome.Value.RecoveryCopyPath);
    }

    private (string Project, CommandOutcome<ProjectInitializationResponse> Outcome, byte[] Before)
        RunRefusalScenario(string scenario)
    {
        switch (scenario)
        {
            case "save-outcome-unknown":
            {
                // Motif restores nothing after the failing save, so the bytes must be the ones it left.
                var project = CreateProject(seed: true);
                var outcome = Initialize(project, new FailingSaveLoader(project, corruptAfterSave: true));
                return (project, outcome, File.ReadAllBytes(project));
            }
            case "reopened-save-outcome-unknown":
            {
                var project = CreateProject(seed: true);
                Initialize(project, new FailingSaveLoader(project, corruptAfterSave: true));
                var before = File.ReadAllBytes(project);
                return (project, Initialize(project), before);
            }
            case "definition-incompatible":
            {
                var project = CreateProject(seed: false);
                AddReservedField(project, "RnGenericRec", CellarPropertyType.Integer);
                PlantRecoveryCopy(project, project);
                var before = File.ReadAllBytes(project);
                return (project, Initialize(project), before);
            }
            case "definition-ambiguous":
            {
                var project = CreateProject(seed: false);
                AddReservedField(project, "RnGenericRec", CellarPropertyType.String);
                AddReservedField(project, "LexEntry", CellarPropertyType.String);
                PlantRecoveryCopy(project, project);
                var before = File.ReadAllBytes(project);
                return (project, Initialize(project), before);
            }
            case "copy-no-longer-matches":
            {
                var project = CreateProject(seed: true);
                var other = CreateProject(seed: false);
                PlantRecoveryCopy(project, other);
                var before = File.ReadAllBytes(project);
                return (project, Initialize(project), before);
            }
            case "not-saved-with-retained-copy":
            {
                var project = CreateProject(seed: true);
                var before = File.ReadAllBytes(project);
                var recoveryDirectory = Path.GetDirectoryName(
                    ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot))!;
                try
                {
                    var outcome = Initialize(project, new ReadOnlyRecoveryDirectorySaveFailure(recoveryDirectory));
                    return (project, outcome, before);
                }
                finally
                {
                    if (!HostPlatform.IsWindows)
                        File.SetUnixFileMode(recoveryDirectory,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private void PlantRecoveryCopy(string project, string sourceProject)
    {
        var copy = ProjectInitializationRecovery.GetRecoveryCopyPath(project, _workerRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(sourceProject, copy);
    }

    private CommandOutcome<ProjectInitializationResponse> Initialize(
        string project, FwDataProjectLoader? loader = null) =>
        ProjectInitializationCommand.Initialize(
            new ProjectInitializationRequest(project, Confirmation), _workerRoot, loader);

    private string CreateProject(bool seed)
    {
        if (seed) return _pristine.CopyProjectFile();
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return _shared.CopyUnseededProject(root);
    }

    private static Guid ReadProjectIdentity(string project)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        return cache.LangProject.Guid;
    }

    private TestChild StartChild(string mode, string project, string? readyPath = null, string? releasePath = null)
    {
        var testAssembly = Path.Combine(AppContext.BaseDirectory, "SIL.Motif.Tests.Commands.dll");
        var childStart = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        childStart.ArgumentList.Add("vstest");
        childStart.ArgumentList.Add(testAssembly);
        childStart.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName=SIL.Motif.Tests.Commands.ProjectInitializationRecoveryTests.InitializationCrashAfterSaveRetriesAsNoOp");
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value is not null) childStart.Environment[name] = value;
        }
        childStart.Environment.Remove("ICU_DATA");
        // Child redirects its own temp root, so start from the real temp directory.
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" })
            childStart.Environment[name] = TestTempDirectory.OriginalTempPath;
        childStart.Environment.Remove(SIL.Motif.Contract.Settings.MotifSettings.TempRoot);
        childStart.Environment.Remove(ShardedTestFramework.ShardVariable);
        childStart.Environment.Remove(TestClassSelection.Variable);
        childStart.Environment.Remove(ShardedTestFramework.WeightsVariable);
        childStart.Environment[CrashChildVariable] = mode;
        childStart.Environment[CrashProjectVariable] = project;
        childStart.Environment[CrashWorkerRootVariable] = _workerRoot;
        childStart.Environment[ChildParentIdVariable] = Environment.ProcessId.ToString();
        if (readyPath is not null) childStart.Environment[ChildReadyPathVariable] = readyPath;
        if (releasePath is not null) childStart.Environment[ChildReleasePathVariable] = releasePath;
        return TestChildren.Start(childStart);
    }

    private static async Task WaitForChildFileAsync(TestChild child, string path, Task<string> output, Task<string> error)
    {
        if (await Wait.ForAsync(() => File.Exists(path) || child.HasExited, TimeSpan.FromSeconds(60)) && File.Exists(path)) return;
        if (!child.HasExited) throw new TimeoutException($"The lock-holding child never created '{path}'.");
        await child.WaitForExitAsync();
        throw new InvalidOperationException($"The lock-holding child exited early with code {child.ExitCode}. " +
            $"Standard error: {await error}{Environment.NewLine}Standard output: {await output}");
    }

    private static async Task WaitForFileAsync(string path, int parentId)
    {
        using var parent = Process.GetProcessById(parentId);
        if (!await Wait.ForAsync(() => File.Exists(path) || parent.HasExited, TimeSpan.FromSeconds(120)) || !File.Exists(path))
            throw new InvalidOperationException("The parent exited without releasing the project lock.");
    }

    private static int[] ReservedFields(LcmCache cache) =>
        ((IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor).GetFieldIds()
            .Where(flid => cache.MetaDataCacheAccessor.GetFieldName(flid) == "MotifJudgmentData")
            .ToArray();

    private static int[] ReservedFields(string project)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        return ReservedFields(cache);
    }

    private static void AddReservedField(
        string project, string ownerClass, CellarPropertyType type, int writingSystemSelector = WritingSystemServices.kwsAnal) =>
        AddUnrelatedField(project, ownerClass, "MotifJudgmentData", type, writingSystemSelector);

    private static void AddUnrelatedField(
        string project, string ownerClass, string name, CellarPropertyType type,
        int writingSystemSelector = WritingSystemServices.kwsAnal)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            metadata.AddCustomField(ownerClass, name, type, 0, "field label",
                writingSystemSelector, Guid.Empty));
        new FwDataProjectLoader().Save(cache);
    }

    private static void RenameReservedField(string project)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var field = Assert.Single(ReservedFields(cache));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            metadata.UpdateCustomField(field, string.Empty, WritingSystemServices.kwsAnal, "A renamed label"));
        new FwDataProjectLoader().Save(cache);
    }

    private static void ChangeFirstAnalysisWritingSystem(string project)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease);
        var systems = cache.ServiceLocator.WritingSystems;
        cache.ServiceLocator.WritingSystemManager.GetOrSet("de", out var changed);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var original = systems.AnalysisWritingSystems.Single();
            systems.AnalysisWritingSystems.Add(changed);
            systems.CurrentAnalysisWritingSystems.Add(changed);
            systems.CurrentAnalysisWritingSystems.Remove(original);
        });
        new FwDataProjectLoader().Save(cache);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // The first open succeeds; every later one fails as a project whose writing system cannot be loaded.
    private sealed class WritingSystemFailsAfterFirstLoadLoader(string project, bool partialSave, bool failFirst = false)
        : FwDataProjectLoader
    {
        private int _loads;

        public override LcmCache LoadCache(string fwDataFilePath, string? templatesFolder = null)
        {
            if (failFirst || _loads++ > 0)
                throw SIL.Motif.Projection.ProjectWritingSystemsUnavailableException.MissingStore(fwDataFilePath);
            return base.LoadCache(fwDataFilePath, templatesFolder);
        }

        internal override LcmCache LoadCacheForWrite(string fwDataFilePath, ProjectApplyLease lease, string? templatesFolder = null)
        {
            if (failFirst || _loads++ > 0)
                throw SIL.Motif.Projection.ProjectWritingSystemsUnavailableException.MissingStore(fwDataFilePath);
            return base.LoadCacheForWrite(fwDataFilePath, lease, templatesFolder);
        }

        public override void Save(LcmCache cache)
        {
            base.Save(cache);
            if (partialSave) File.WriteAllText(project, "<languageproject><incomplete>");
        }
    }

    private sealed class FailingSaveLoader(string project, bool corruptAfterSave) : FwDataProjectLoader
    {
        public override void Save(LcmCache cache)
        {
            if (!corruptAfterSave)
                throw new IOException("Injected failure before the XML save.");

            base.Save(cache);
            File.WriteAllText(project, "<languageproject><incomplete>");
            throw new IOException("Injected failure after the XML save.");
        }
    }

    private sealed class ReadOnlyRecoveryDirectorySaveFailure(string recoveryDirectory) : FwDataProjectLoader
    {
        public override void Save(LcmCache cache)
        {
            // Keeps the recovery copy in place because its deletion now lacks write permission.
            if (!HostPlatform.IsWindows)
                File.SetUnixFileMode(recoveryDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            throw new IOException("Injected failure before the XML save.");
        }
    }

    private sealed class ReadOnlyRecoveryDirectoryAfterSaveLoader(string recoveryDirectory) : FwDataProjectLoader
    {
        public override void Save(LcmCache cache)
        {
            base.Save(cache);
            // Keeps the recovery copy in place after a successful save because its deletion lacks write permission.
            if (!HostPlatform.IsWindows)
                File.SetUnixFileMode(recoveryDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    private sealed class CountingSaveLoader : FwDataProjectLoader
    {
        public int SaveCount { get; private set; }

        public override void Save(LcmCache cache)
        {
            SaveCount++;
            base.Save(cache);
        }
    }

    private sealed class CountingLoadLoader : FwDataProjectLoader
    {
        public int LoadCount { get; private set; }

        public override LcmCache LoadCache(string fwDataFilePath, string? templatesFolder = null)
        {
            LoadCount++;
            return base.LoadCache(fwDataFilePath, templatesFolder);
        }

        internal override LcmCache LoadCacheForWrite(string fwDataFilePath, ProjectApplyLease lease, string? templatesFolder = null)
        {
            LoadCount++;
            return base.LoadCacheForWrite(fwDataFilePath, lease, templatesFolder);
        }
    }

    private sealed class ClosedUnitSaveLoader : FwDataProjectLoader
    {
        public int SaveCount { get; private set; }
        public bool UnitWasOpenAtSave { get; private set; }
        public string UnitStateAtSave { get; private set; } = string.Empty;

        public override void Save(LcmCache cache)
        {
            var activeTask = cache.ActionHandlerAccessor.GetType().GetProperty(
                "IsUndoTaskActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var nonUndoableStack = cache.ActionHandlerAccessor.GetType().GetProperty(
                "NonUndoableStack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var activeUndoTask = activeTask is not null &&
                Convert.ToBoolean(activeTask.GetValue(cache.ActionHandlerAccessor));
            var activeUnits = nonUndoableStack?.GetValue(cache.ActionHandlerAccessor);
            var count = activeUnits?.GetType().GetProperty("Count")?.GetValue(activeUnits);
            var activeUnitCount = Convert.ToInt32(count);
            UnitWasOpenAtSave = activeUndoTask || activeUnitCount != 0;
            UnitStateAtSave = $"Undo task active: {activeUndoTask}; non-undoable stack count: {activeUnitCount}; " +
                $"handler type: {cache.ActionHandlerAccessor.GetType().FullName}.";
            SaveCount++;
            base.Save(cache);
        }
    }

    private sealed class ExitAfterSaveLoader : FwDataProjectLoader
    {
        public override void Save(LcmCache cache)
        {
            base.Save(cache);
            Environment.Exit(86);
        }
    }

    private sealed class NoAnalysisWritingSystemLoader : FwDataProjectLoader
    {
        internal override LcmCache LoadCacheForWrite(string fwDataFilePath, ProjectApplyLease lease, string? templatesFolder = null)
        {
            var cache = base.LoadCacheForWrite(fwDataFilePath, lease, templatesFolder);
            var systems = cache.ServiceLocator.WritingSystems;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var writingSystem in systems.AnalysisWritingSystems.ToArray())
                    systems.AnalysisWritingSystems.Remove(writingSystem);
                foreach (var writingSystem in systems.CurrentAnalysisWritingSystems.ToArray())
                    systems.CurrentAnalysisWritingSystems.Remove(writingSystem);
            });
            return cache;
        }
    }
}
