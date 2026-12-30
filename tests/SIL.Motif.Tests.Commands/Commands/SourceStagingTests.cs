using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Source edits staged in the pending changes show as rows, are fit-checked, and reach the project only when the
/// pending changes are applied: the round trip of the Motif Sources list on a scratch project.
/// </summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class SourceStagingTests(PristineProjectFixture pristine)
{
    [Fact]
    public void AStagedAddIsARowThatAppliesAndReadsBackAndASecondApplyHasNothingLeft()
    {
        var path = Project();

        var folder = Directory.CreateTempSubdirectory("source-staging-").FullName;
        var added = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "World English Bible", "English", "MAT-JHN; PSA 1-50", Folder: folder), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.Equal(folder, added.Value!.Folder);
        Assert.Empty(Read(path));

        var row = Assert.Single(Pending(path).Changes);
        Assert.Equal("source-add", row.Kind);
        Assert.Equal("WEB", row.Word);
        Assert.Equal("Add Source WEB", row.DisplayReading);

        var applied = Apply(path);
        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied, applied.Value.Summary);
        Assert.Contains("Source", applied.Value.Summary);

        var entry = Assert.Single(Read(path));
        Assert.Equal(("WEB", "World English Bible", "English", "MAT-JHN; PSA 1-50", SourceStatus.Active),
            (entry.Id, entry.Name, entry.VersificationName, entry.ContextText, entry.Status));
        Assert.Empty(Pending(path).Changes);
        Assert.False(Apply(path).Value?.Applied ?? false);
    }

    private static string Bundle(string corpusId)
    {
        var folder = Directory.CreateTempSubdirectory("source-bundle-").FullName;
        File.WriteAllText(Path.Combine(folder, "doc.txt"), "kaon bahaan");
        var bundle = Path.Combine(folder, "bundle.json");
        File.WriteAllText(bundle,
            "{\"corpusId\":\"" + corpusId + "\",\"origin\":{\"description\":\"Dump\",\"retrievedUtc\":\"2026-10-01T00:00:00Z\",\"licence\":\"CC0\"}," +
            "\"tokenisation\":{\"method\":\"whitespace-and-punctuation\",\"version\":\"1\"}," +
            "\"documents\":[{\"documentId\":\"d1\",\"title\":\"One\",\"source\":\"doc.txt\",\"licence\":\"CC0\"}]}");
        return bundle;
    }

    [Fact]
    public void ABundleForAnotherCorpusIdIsRefusedAndNothingIsStaged()
    {
        var path = Project();

        var refused = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "STORIES", "Stories", Kind: "corpus", Path: "doc.txt", Bundle: Bundle("other")), TestActors.Person);

        Assert.Equal("corpus.bundle-invalid", refused.Refusal!.Code);
        Assert.Equal("other", refused.Refusal.Facts!["corpusId"]);
        Assert.Empty(Pending(path).Changes);
    }

    [Fact]
    public void ABundleOnACorpusTheStoreAlreadyHoldsIsRefusedNotIgnored()
    {
        var path = Project();
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "STORIES", "Stories", Kind: "corpus", Path: "doc.txt"), TestActors.Person).Succeeded);

        var refused = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "STORIES", "Stories", Kind: "corpus", Path: "doc.txt", Bundle: Bundle("STORIES")), TestActors.Person);

        Assert.Equal(RefusalCodes.SourceBundleOnExisting, refused.Refusal!.Code);
        Assert.Contains("new id", refused.Refusal.Message);
        Assert.Single(Pending(path).Changes);
    }

    [Fact]
    public void AnEditComposedAfterAnAddInTheSameDraftSeesTheStagedSourceAndEditsApplyInOrder()
    {
        var path = Project();

        ComposedSources.Apply(path, Root(path),
            ("compose-add-source", new { id = "WEB", name = "Bible", versification = "English", context = "MAT" }),
            ("compose-set-source-name", new { source = "web", name = "World English Bible" }),
            ("compose-set-source-context", new { source = "WEB", context = "MAT-MRK" }),
            ("compose-set-source-versification", new { source = "WEB", versification = "Original" }),
            ("compose-set-source-name", new { source = "WEB", name = "WEB final" }));

        var entry = Assert.Single(Read(path));
        Assert.Equal(("WEB final", "MAT-MRK", "Original"), (entry.Name, entry.ContextText, entry.VersificationName));
    }

    [Fact]
    public void RemoveKeepsTheItemAndItsIdAndRestoreBringsItBack()
    {
        var path = Project();
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Bible", "English", "MAT"), TestActors.Person).Succeeded);
        Assert.True(Apply(path).Value!.Applied);

        ComposedSources.Apply(path, Root(path), ("compose-set-source-status", new { source = "WEB", status = "Removed" }));
        Assert.Equal(SourceStatus.Removed, Assert.Single(Read(path)).Status);
        Assert.Equal(RefusalCodes.SourceIdRemoved,
            ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Again", "English", "MAT"), TestActors.Person).Refusal!.Code);

        ComposedSources.Apply(path, Root(path), ("compose-set-source-status", new { source = "WEB", status = "Active" }));
        Assert.Equal(SourceStatus.Active, Assert.Single(Read(path)).Status);
    }

    [Fact]
    public void SetSourceStatusNormalizesLowercaseChoiceSpellingAndPassesDryRun()
    {
        var path = Project();
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Bible", "English", "MAT"), TestActors.Person).Succeeded);
        Assert.True(Apply(path).Value!.Applied);

        var (finalized, _) = ComposedSources.Finalize(path, ("compose-set-source-status", new { source = "WEB", status = "removed" }));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var shown = ProposalCommands.Show(new ShowProposalRequest(path, MotifProductVersion.CurrentText, finalized.Value!.ProposalId), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var afterJson = shown.Value!.Operations.Single().AfterJson!;
        Assert.Equal("Removed", JsonDocument.Parse(afterJson).RootElement.GetProperty("status").GetString());
        ComposedSources.Apply(path, Root(path), ("compose-set-source-status", new { source = "WEB", status = "removed" }));
        Assert.Equal(SourceStatus.Removed, Assert.Single(Read(path)).Status);
    }

    [Fact]
    public void SourceIndexingDoesNotCopyTheRunnersLockedArtifacts()
    {
        var path = Project();
        using var artifact = new FileStream(Path.Combine(Root(path), "active-worker.lock"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var database = ProjectMotifDatabase.Open(path);

        var refreshed = SourceIndexRefresh.Run(database);

        Assert.True(refreshed.Status == JobStatus.Completed, refreshed.ResultJson);
    }

    [Fact]
    public void ARefusedSourceComposeKeepsItsOwnCode()
    {
        var path = Project();
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Bible", "English", "MAT"), TestActors.Person).Succeeded);
        Assert.True(Apply(path).Value!.Applied);

        Assert.Equal(RefusalCodes.SourceNotFound,
            ComposedSources.Refusal(path, "compose-set-source-name", new { source = "NOPE", name = "x" }));
        Assert.Equal(RefusalCodes.SourceVersificationUnknown,
            ComposedSources.Refusal(path, "compose-set-source-versification", new { source = "WEB", versification = "No such" }));
        Assert.Equal(RefusalCodes.SourceContextInvalid,
            ComposedSources.Refusal(path, "compose-set-source-context", new { source = "WEB", context = "ZZZ 99" }));
    }

    [Fact]
    public void ARefusedStagingLeavesTheDraftAlone()
    {
        var path = Project();
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Bible", "English", "MAT"), TestActors.Person).Succeeded);

        Assert.Equal(RefusalCodes.SourceIdInUse,
            ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Again", "English", "MAT"), TestActors.Person).Refusal!.Code);
        Assert.Equal(RefusalCodes.SourceFolderMissing,
            ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "CEB", "Cebuano", "English", "NT", Folder: path + ".absent"), TestActors.Person).Refusal!.Code);

        Assert.Equal("source-add", Assert.Single(Pending(path).Changes).Kind);
    }

    [Fact]
    public void AStagedAddNoLongerFitsOnceTheIdIsTakenInTheProjectAndApplyWritesNothing()
    {
        var path = Project();
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "WEB", "Bible", "English", "MAT"), TestActors.Person).Succeeded);
        using (var cacheLease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, cacheLease))
        {
            UndoableUnitOfWorkHelper.Do("test", "test", cache.ServiceLocator.GetInstance<IActionHandler>(), () =>
                OperationHandlerRegistry.Resolve(ScriptureSourceOperationKinds.Create, "test").ApplyAndCaptureEffect(
                    cache, new OperationEnvelope(CanonicalId.Mint(), ScriptureSourceOperationKinds.Create,
                        entityId: CanonicalId.Mint(), target: CanonicalId.FromGuid(cache.LangProject.Guid),
                        after: JsonSerializer.SerializeToElement(new
                        {
                            id = "Web", name = "By hand", versification = "English", context = "GEN", kind = "paratext", listEntity = CanonicalId.Mint().Value,
                        })), []));
            new FwDataProjectLoader().Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);

        var applied = Apply(path);

        Assert.Equal(RefusalCodes.ApplyChangeNoLongerFits, applied.Refusal?.Code);
        Assert.Equal("By hand", Assert.Single(Read(path)).Name);
    }

    [Fact]
    public void AStoredCorpusWithNoSourceReadsAsNoSourceAndAStagedAddOfItsIdAdoptsIt()
    {
        var path = Project();
        var stored = CorpusCommands.AddCorpus(new SIL.Motif.Commands.Requests.AddCorpusRequest(path, MotifProductVersion.CurrentText, "OLD",
            "made before Sources", null, null, SIL.Motif.Host.Corpus.LicenceCapabilities.Unknown(), "motif-basic", "1", null));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);

        var read = SIL.Motif.Commands.Queries.ProjectSources.Resolve(null, path);
        Assert.Equal(RefusalCodes.CorpusNoSource, read.Refusal?.Code);

        var added = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "OLD", "Old corpus", "", "", Kind: "corpus", Path: "old"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Code + ": " + added.Refusal?.Message);
        Assert.Single(Pending(path).Changes);
    }

    [Fact]
    public void AFilterIsRefusedAtStagingAndLeavesTheDraftAlone()
    {
        var path = Project();

        var refused = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "CRP", "Corpus", "", "", Kind: "corpus", Path: "c", Filter: "form ~ \"a.*\""), TestActors.Person);

        Assert.Equal(RefusalCodes.SourceFilterNotApplied, refused.Refusal?.Code);
        Assert.Empty(Pending(path).Changes);
    }

    [Fact]
    public void AnAbsolutePathIsStagedWithAMachineLocalDiagnosticAndARelativeOneWithNone()
    {
        var path = Project();
        var absolute = MachineScope.Scratch("elsewhere", "words.txt");

        var local = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LOC", "Local", "", "", Kind: "word-list", Path: absolute), TestActors.Person);
        var relative = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "REL", "Relative", "", "", Kind: "word-list", Path: "words.txt"), TestActors.Person);

        var note = Assert.Single(local.Value!.Diagnostics!);
        Assert.Equal("source.machine-local-path", note.Code);
        Assert.Equal(absolute, note.Path);
        Assert.Contains("machine-local", note.Message);
        Assert.Contains("corpora", note.Message);
        Assert.Null(relative.Value!.Diagnostics);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMissingSourceFileIsRefusedWithItsIdItsPathAndWhetherItIsMachineLocal(bool absolute)
    {
        var path = Project();
        var given = absolute ? MachineScope.Scratch("elsewhere-" + Guid.NewGuid().ToString("N"), "words.txt") : "words.txt";
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LST", "List", "", "", Kind: "word-list", Path: given), TestActors.Person).Succeeded);
        Assert.True(Apply(path).Value!.Applied);

        var read = SIL.Motif.Commands.Queries.ProjectSources.Resolve(null, path);

        var refusal = read.Refusal!;
        Assert.Equal(RefusalCodes.SourceFileMissing, refusal.Code);
        Assert.Equal("LST", refusal.Facts["sourceId"]);
        Assert.Equal(absolute ? given : Path.Combine(Path.GetDirectoryName(path)!, "corpora", given), refusal.Facts["path"]);
        Assert.Equal(absolute ? "true" : "false", refusal.Facts["machineLocal"]);
        Assert.Contains("corpora", refusal.Message);
        Assert.NotNull(RefusalCatalog.Specs[RefusalCodes.SourceFileMissing].Next);
    }

    private string Project()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);
        return path;
    }

    private static PendingChangesSnapshot Pending(string path)
    {
        var loaded = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    private static IReadOnlyList<SourceListEntry> Read(string path)
    {
        using var cache = new FwDataProjectLoader().LoadCache(path);
        return SourceList.Read(cache);
    }

    private static CommandOutcome<ApplyPendingResult> Apply(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(Root(path)));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);
            if (applied.Succeeded && applied.Value!.Applied)
            {
                var drained = runner.WhenIdleAsync();
                Wait.Until(() => drained.IsCompleted, "The Source staging runner finishes its queued work");
                drained.GetAwaiter().GetResult();
                var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path));
                Assert.True(captured.Succeeded, captured.Refusal?.Code + ": " + captured.Refusal?.Message +
                    " " + JsonSerializer.Serialize(captured.Refusal?.Facts));
            }
            return applied;
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string Root(string projectPath)
    {
        // A FieldWorks copy must not include its runner's changing artifacts.
        var root = Path.Combine(Directory.GetParent(Path.GetDirectoryName(projectPath)!)!.FullName,
            "source-staging-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
