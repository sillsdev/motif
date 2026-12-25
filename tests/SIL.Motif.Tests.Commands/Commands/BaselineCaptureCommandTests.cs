using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SIL.Motif.Commands;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins <see cref="BaselineCaptureCommand"/> over a real, file-backed seeded project: a first capture,
/// idempotent recapture of unchanged bytes, a genuinely new capture after a save, the lock-file
/// observation, and both renderings of the typed response.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class BaselineCaptureCommandTests : IDisposable
{
    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRootsParent =
        MachineScope.Scratch("SIL.Motif.BaselineCaptureCommandTests", Guid.NewGuid().ToString("N"));

    public BaselineCaptureCommandTests(PristineProjectFixture pristine)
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
    public void FirstCaptureRecordsANewBaselineFromTheSavedFile()
    {
        var fwDataPath = _pristine.CopyProjectFile();

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());

        Assert.True(outcome.Succeeded);
        var response = outcome.Value!;
        Assert.False(response.ReusedExistingBytes);
        Assert.False(response.FieldWorksHeldProject);
        Assert.True(File.Exists(response.FwDataPath));
        Assert.NotEqual(fwDataPath, response.FwDataPath);
        Assert.Equal(File.GetLastWriteTimeUtc(fwDataPath), response.SourceLastWriteUtc.UtcDateTime);
    }

    [RequiresSymbolicLinkFact]
    public void ABaselineRootThatIsALinkIsRefusedAsAnOwnedRootViolation()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var root = NewManagedRoot();
        var elsewhere = Path.Combine(_managedRootsParent, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Path.Combine(root, "baselines"), elsewhere);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), root);

        Assert.False(outcome.Succeeded);
        Assert.Equal("baseline.owned-root-violation", outcome.Refusal!.Code);
    }

    // No wait for the summary: one small job, once per Baseline, and only with a parser.
    [Fact]
    public void ACaptureQueuesOnlyTheSmallSummaryJobAndOnce()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot()).Succeeded);

        Assert.False(BaselineSummaryPrebuild.QueueAfterCapture(fwDataPath, parserPath: null));
        Assert.True(BaselineSummaryPrebuild.QueueAfterCapture(fwDataPath, "/parser/pangloss"));
        Assert.False(BaselineSummaryPrebuild.QueueAfterCapture(fwDataPath, "/parser/pangloss"));

        var queued = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(string.Join(",",
                new JobRepository(database).ListActive(ProjectWorkspaceKey.Compute(project))
                    .Select(job => job.Kind).Where(kind => kind.StartsWith("parsimony", StringComparison.Ordinal)))));
        Assert.Equal("parsimony-summary", queued.Value);
    }

    // The window lists Known projects from the same store the CLI fills, so capture itself must fill it.
    [Fact]
    public void ASuccessfulCaptureRecordsTheProjectAsKnownUnderTheManagedRoot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        Assert.Empty(KnownProjectsQuery.List(managedRoot));

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(outcome.Succeeded);
        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));
        Assert.Equal(Path.GetFullPath(fwDataPath), known.FullFwDataPath);
        Assert.Equal(outcome.Value!.Token.ProjectIdentity, known.ProjectIdentity);
        Assert.NotNull(known.WordformCount);
        Assert.Equal("Not parsed yet", known.StateText);
    }

    [Fact]
    public void AReplacedProjectKeepsItsSavedIdentityAndDoesNotShowThePreviousBaselineCounts()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(outcome.Succeeded);
        var replacementIdentity = Guid.NewGuid();
        var document = XDocument.Load(fwDataPath);
        var languageProject = document.Descendants("rt").Single(element =>
            element.Attribute("class")?.Value == "LangProject");
        languageProject.SetAttributeValue("guid", replacementIdentity.ToString("D"));
        document.Save(fwDataPath);

        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));

        Assert.Equal(replacementIdentity.ToString("D"), known.ProjectIdentity);
        Assert.Null(known.WordformCount);
        Assert.Null(known.StateText);
    }

    [Fact]
    public void ACorruptBaselineTimestampLeavesRecentMetadataEmpty()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(outcome.Succeeded);
        var locator = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current);
        using (var database = catalog.OpenOwned(locator))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Baselines SET PublishedUtc = 'invalid timestamp';";
            command.ExecuteNonQuery();
        }

        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));

        Assert.Equal(outcome.Value!.Token.ProjectIdentity, known.ProjectIdentity);
        Assert.Null(known.WordformCount);
        Assert.Null(known.StateText);
    }

    [Fact]
    public void KnownProjectStateShowsChangesNotAppliedYetWhenTheProjectStoreHasOperations()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(outcome.Succeeded);
        var fullPath = Path.GetFullPath(fwDataPath);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        var catalog = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current);
        using (var database = catalog.OpenOwned(project))
        {
            var proposalId = CanonicalId.FromGuid(Guid.NewGuid());
            var draft = new DraftDocument
            {
                ProposalId = proposalId.Value,
                Operations = [new DraftOperation { OperationId = "operation-1", Kind = "lexical/setGloss" }],
            };
            new ProposalRepository(database).CreateDraft(PendingChanges.DraftName, proposalId,
                JsonSerializer.Serialize(draft), TestActors.Person.Identity, ProposalRoles.PendingChanges);
        }

        var known = Assert.Single(KnownProjectsQuery.List(managedRoot));

        Assert.Equal("Changes not applied yet", known.StateText);
    }

    [Fact]
    public void ARecentProjectWithASaveAfterItsBaselineNeedsRefreshDespiteAnAssessmentPointer()
    {
        var path = _pristine.CopyProjectFile();
        var root = NewManagedRoot();
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(outcome.Succeeded);
        var locator = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        using (var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
                   .OpenOwned(locator))
        {
            var assessments = new AssessmentRepository(database);
            assessments.Record(new NewAssessmentRecord("recent-results", null, null, "pangloss", "parse-time",
                "{}", "sha256:scope", new SIL.Motif.Host.Assess.AssessmentSubject.Words(
                    SIL.Motif.Host.Corpus.Selection.Create("Default", ["one"]), "whitespace", "1"),
                JsonSerializer.Serialize(outcome.Value!.Token), null, null, "sha256:grammar",
                null, null, null, new AssessmentRecordMaterial.Words([])));
            assessments.PromoteToCurrent("recent-results");
        }
        Assert.Equal("Results available", Assert.Single(KnownProjectsQuery.List(root)).StateText);
        File.SetLastWriteTimeUtc(path, outcome.Value!.SourceLastWriteUtc.UtcDateTime.AddMinutes(1));

        var recent = Assert.Single(KnownProjectsQuery.List(root));

        Assert.Equal("Refresh needed", recent.StateText);
        Assert.NotNull(recent.WordformCount);
    }

    [Fact]
    public void RecapturingTheSameSavedBytesReusesTheExistingPublication()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();

        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded);
        Assert.True(second.Value!.ReusedExistingBytes);
        Assert.Equal(first.Value!.Token.BundleDigest, second.Value.Token.BundleDigest);
        Assert.Equal(first.Value.Token.SemanticSnapshotDigest, second.Value.Token.SemanticSnapshotDigest);
    }

    // The window holds whatever token a capture answers with, and an Assessment records the stored one.
    [Fact]
    public void RecapturingTheSameSavedBytesAnswersWithTheBaselineTheStoreKeepsCurrent()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded);
        var current = CurrentBaselineQuery.Query(new CurrentBaselineRequest(fwDataPath));
        Assert.True(current.Succeeded);
        Assert.Equal(current.Value!.Token, second.Value!.Token);
        Assert.Equal(first.Value!.Token, second.Value.Token);
    }

    [Fact]
    public void RecapturingAfterTheProjectIsSavedAgainProducesANewCapture()
    {
        using var cache = _pristine.NewScratch();
        var fwDataPath = cache.ProjectId.Path;
        var managedRoot = NewManagedRoot();

        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().SavePrivate(cache);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded);
        Assert.False(second.Value!.ReusedExistingBytes);
        Assert.NotEqual(first.Value!.Token.BundleDigest, second.Value.Token.BundleDigest);
        Assert.NotEqual(first.Value.Token.SemanticSnapshotDigest, second.Value.Token.SemanticSnapshotDigest);
    }

    // A file where the copy would be made proves that no copy, and so no model load, was needed.
    [Fact]
    public void AnUnchangedProjectReusesItsBaselineWithoutCopyingIt()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        BlockStaging(managedRoot);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(second.Value!.ReusedExistingBytes);
        Assert.Equal(first.Value!.Token, second.Value.Token);
    }

    [Fact]
    public void TheParsimonySummaryKeptBesideABaselineDoesNotMakeItLookDamaged()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var copy = Assert.Single(Directory.GetFiles(managedRoot, "*.fwdata", SearchOption.AllDirectories));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copy)!, "parsimony-summary.json"), "{}");
        BlockStaging(managedRoot);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.True(second.Value!.ReusedExistingBytes);
    }

    [Fact]
    public void ANewerBaselineLayoutRefusesCleanlyWithoutCallingItDamagedOrChangingAnything()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var copy = Assert.Single(Directory.GetFiles(managedRoot, "*.fwdata", SearchOption.AllDirectories));
        var folder = Path.GetDirectoryName(copy)!;
        var layoutPath = Path.Combine(folder, BaselineCapturePublisher.LayoutFileName);
        var futureFile = Path.Combine(folder, "future-file.json");
        File.WriteAllText(layoutPath, "{\"layoutVersion\":2}");
        File.WriteAllText(futureFile, "{}");

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.False(second.Succeeded);
        Assert.Equal("baseline.newer-layout", second.Refusal!.Code);
        Assert.Contains("made by a newer Motif; use that version or later", second.Refusal.Message);
        Assert.DoesNotContain("damaged", second.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(second.Refusal.Facts.ContainsKey("next"));
        Assert.Equal("{\"layoutVersion\":2}", File.ReadAllText(layoutPath));
        Assert.True(File.Exists(futureFile));
    }

    [Fact]
    public void AnUnexplainedFileAtTheCurrentLayoutVersionStillRefusesWithOwnedRootViolation()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var copy = Assert.Single(Directory.GetFiles(managedRoot, "*.fwdata", SearchOption.AllDirectories));
        var folder = Path.GetDirectoryName(copy)!;
        File.WriteAllText(Path.Combine(folder, "stray.txt"), "stray");

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.False(second.Succeeded);
        Assert.Equal("baseline.owned-root-violation", second.Refusal!.Code);
    }

    [Fact]
    public void TheSameBytesSavedAgainReuseTheBaselineAndRecordTheNewSaveTime()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var savedAgain = File.GetLastWriteTimeUtc(fwDataPath).AddMinutes(-5);
        File.SetLastWriteTimeUtc(fwDataPath, savedAgain);
        BlockStaging(managedRoot);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(savedAgain, second.Value!.SourceLastWriteUtc.UtcDateTime);
        var stored = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(new BaselineRepository(database)
                .GetCurrent(ProjectWorkspaceKey.Compute(project))!.SourceLastWriteUtc.UtcDateTime.ToString("O")));
        Assert.Equal(savedAgain.ToString("O"), stored.Value);
    }

    [Theory]
    [InlineData("writing system")]
    [InlineData("shared settings")]
    [InlineData("removed writing system")]
    public void AChangedCapturedFileBesideTheModelIsCapturedAgain(string changed)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var folder = Path.GetDirectoryName(fwDataPath)!;
        if (changed == "writing system")
        {
            var ldml = Directory.GetFiles(Path.Combine(folder, "WritingSystemStore"), "*.ldml").First();
            var written = File.GetLastWriteTimeUtc(ldml);
            File.AppendAllText(ldml, "<!-- edited -->");
            File.SetLastWriteTimeUtc(ldml, written);
        }
        else if (changed == "removed writing system")
        {
            File.Delete(Directory.GetFiles(Path.Combine(folder, "WritingSystemStore"), "*.ldml").First());
        }
        else
        {
            var settings = Directory.CreateDirectory(Path.Combine(folder, "SharedSettings")).FullName;
            File.WriteAllText(Path.Combine(settings, Environment.UserName + ".ulsx"), "<settings/>");
        }

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.False(second.Value!.ReusedExistingBytes);
        Assert.NotEqual(first.Value!.Token.BundleDigest, second.Value.Token.BundleDigest);
    }

    [Fact]
    public void ADamagedPublicationIsCapturedAgain()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        File.WriteAllText(first.Value!.FwDataPath, "");

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(File.ReadAllBytes(fwDataPath), File.ReadAllBytes(second.Value!.FwDataPath));
    }

    [Fact]
    public void ABaselineAnotherBuildRecordedIsCapturedInFull()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot).Succeeded);
        ExecuteSql(fwDataPath, "UPDATE BaselineSummaries SET SummaryJson = " +
            "json_set(SummaryJson, '$.capturedBy', 'another build');");
        BlockStaging(managedRoot);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.False(outcome.Succeeded);
    }

    [Theory]
    [InlineData("UPDATE BaselineSummaries SET SummaryJson = 'not json';")]
    [InlineData("UPDATE BaselineSummaries SET SummaryJson = json_set(SummaryJson, '$.WordCount', -1);")]
    [InlineData("UPDATE Baselines SET ProjectionVersion = 'an older projection';")]
    public void ARowTheShortcutCannotUseIsRepairedByAFullCapture(string damage)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var summary = ExecuteSql(fwDataPath, "SELECT SummaryJson FROM BaselineSummaries;");
        ExecuteSql(fwDataPath, damage);

        var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(summary, ExecuteSql(fwDataPath, "SELECT SummaryJson FROM BaselineSummaries;"));
        BlockStaging(managedRoot);
        var third = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(third.Succeeded, third.Refusal?.Message);
        Assert.Equal(first.Value!.Token.ProjectionVersion, third.Value!.Token.ProjectionVersion);
    }

    private static string? ExecuteSql(string fwDataPath, string sql) =>
        ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(command.ExecuteScalar() as string ?? "");
        }).Value;

    [Fact]
    public void AnUnchangedRecaptureQueuesTheSourceIndexOnlyWhileItIsMissing()
    {
        var waiting = _pristine.CopyProjectFile();
        var built = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();

        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(waiting), managedRoot).Succeeded);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(waiting), managedRoot).Succeeded);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(built, NoBackground: true), managedRoot)
            .Succeeded);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(built), managedRoot).Succeeded);

        Assert.Equal(["source-index"], ActiveJobs(waiting));
        Assert.Empty(ActiveJobs(built));
    }

    private static void BlockStaging(string managedRoot) =>
        File.WriteAllText(BaselineCapturePublisher.StagingRootIn(Path.Combine(managedRoot, "baselines")), "");

    [Fact]
    public void ReportsFieldWorksHoldsTheProjectWhenALockFileIsPresent()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        using var lockHandle = new FileStream(
            fwDataPath + ".lock", FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.Value!.FieldWorksHeldProject);
    }

    [Fact]
    public void ReportsFieldWorksDoesNotHoldTheProjectWhenNoLockFileExists()
    {
        var fwDataPath = _pristine.CopyProjectFile();

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.Value!.FieldWorksHeldProject);
    }

    [WindowsFileLockFact]
    public void PublishedCaptureSucceedsWhenMachineRegistrationCannotOpen()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();
        using var machineDb = new FileStream(
            Path.Combine(managedRoot, "motif.db"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);

        Assert.True(outcome.Succeeded);
        Assert.NotNull(outcome.Value!.Token);
        Assert.NotNull(outcome.Value.RegistrationFailure);
        Assert.Contains("capture succeeded", outcome.Value.RegistrationFailure!.Message, StringComparison.Ordinal);
        Assert.Contains("motif.db", outcome.Value.RegistrationFailure!.Message, StringComparison.Ordinal);
        var rendered = CommandTextRenderer.Render(outcome, asJson: false);
        Assert.Contains("Warning:", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HumanRenderingNamesTheFreshnessAsOfFieldWorksLastSave()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(outcome.Succeeded);

        var rendered = CommandTextRenderer.Render(outcome, asJson: false);

        Assert.Equal(0, rendered.ExitCode);
        Assert.Contains("as of FieldWorks' last save", rendered.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonRendersAndBindsBackToTheTypedResponse()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var outcome = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(outcome.Succeeded);

        var rendered = CommandTextRenderer.Render(outcome, asJson: true);

        Assert.Equal(0, rendered.ExitCode);
        var bound = ProjectionJson.Deserialize<BaselineCaptureResponse>(rendered.Output);
        Assert.NotNull(bound);
        Assert.Equal(outcome.Value!.Token.BundleDigest, bound!.Token.BundleDigest);
        Assert.Equal(outcome.Value.FwDataPath, bound.FwDataPath);
        Assert.Equal(outcome.Value.ReusedExistingBytes, bound.ReusedExistingBytes);
    }

    // Issue 296: an admitted workflow's gate lock ends when the command returns, so nothing may commit after it.
    [Fact]
    public void ANoBackgroundCaptureLeavesNoJobAfterFreshReuseAndRecapture()
    {
        using var cache = _pristine.NewScratch();
        var fwDataPath = cache.ProjectId.Path;
        var managedRoot = NewManagedRoot();
        var request = new BaselineCaptureRequest(fwDataPath, NoBackground: true);

        var fresh = BaselineCaptureCommand.Capture(request, managedRoot);
        Assert.True(fresh.Succeeded, fresh.Refusal?.Message);
        Assert.False(fresh.Value!.ReusedExistingBytes);
        Assert.Empty(ActiveJobs(fwDataPath));

        var reused = BaselineCaptureCommand.Capture(request, managedRoot);
        Assert.True(reused.Succeeded, reused.Refusal?.Message);
        Assert.True(reused.Value!.ReusedExistingBytes);
        Assert.Empty(ActiveJobs(fwDataPath));

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        new FwDataProjectLoader().SavePrivate(cache);
        var recaptured = BaselineCaptureCommand.Capture(request, managedRoot);
        Assert.True(recaptured.Succeeded, recaptured.Refusal?.Message);
        Assert.False(recaptured.Value!.ReusedExistingBytes);
        Assert.Empty(ActiveJobs(fwDataPath));
        Assert.Equal(recaptured.Value.Token, CurrentBaselineQuery.Query(new CurrentBaselineRequest(fwDataPath)).Value!.Token);
    }

    // The default capture still queues the Source index refresh, so the foreground-only mode is the difference.
    [Fact]
    public void ADefaultCaptureStillQueuesTheSourceIndexRefresh()
    {
        var fwDataPath = _pristine.CopyProjectFile();

        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot()).Succeeded);

        Assert.Contains("source-index", ActiveJobs(fwDataPath));
    }

    [Fact]
    public void CaptureRecordsEntryOwnerMarkerForPublishedBaseline()
    {
        var first = _pristine.CopyProjectFile();
        var second = _pristine.CopyProjectFile();
        var managedRoot = NewManagedRoot();

        var one = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(first, NoBackground: true), managedRoot);
        var two = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(second, NoBackground: true), managedRoot);

        Assert.True(one.Succeeded, one.Refusal?.Message);
        Assert.True(two.Succeeded, two.Refusal?.Message);
        var digest = one.Value!.Token.BundleDigest["sha256:".Length..];
        var marker = Path.Combine(managedRoot, "entry-owners", "baselines", digest);
        Assert.True(File.Exists(marker));
        var owners = File.ReadAllLines(marker);
        Assert.Contains(Path.GetFullPath(Path.ChangeExtension(first, ".motif.db")), owners);
        Assert.Contains(Path.GetFullPath(Path.ChangeExtension(second, ".motif.db")), owners);
    }

    private static string[] ActiveJobs(string fwDataPath) =>
        ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
            SIL.Motif.Contract.Commands.CommandOutcome<string[]>.Success(
                new JobRepository(database).ListActive(ProjectWorkspaceKey.Compute(project))
                    .Select(job => job.Kind).ToArray())).Value!;

    private string NewManagedRoot()
    {
        var root = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
