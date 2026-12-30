using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Approving and clearing Occurrences of a Paratext Source through the pending changes, applied to disposable copies
/// of a project: the choice of analysis, the Opinion it carries, the guess-only path, stale approvals and bulk Approve.
/// </summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class SourceApprovalTests(PristineProjectFixture pristine, SourceApprovalTestBase.WorldTemplate template, ITestOutputHelper output)
    : SourceApprovalTestBase(pristine, template), IClassFixture<SourceApprovalTestBase.WorldTemplate>
{
    [Fact]
    public void APersonsApprovalIsStampedAsPersonAndAnMcpCallerCannotStageOrRemoveIt()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA, bulk: true);
        var pending = PendingChanges.Load(new PendingChangesRequest(world.Path, MotifProductVersion.CurrentText)).Value!;
        var changeIds = pending.Changes.Select(change => change.ChangeId).ToArray();
        Assert.NotEmpty(changeIds);
        using (var database = ProjectMotifDatabase.Open(world.Path))
        {
            var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            var stamps = stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null)
                .ToDictionary(entry => entry!["changeId"]!.GetValue<string>(),
                    entry => entry!["stagedByAgent"]?.GetValue<bool>());
            Assert.All(changeIds, id => Assert.False(stamps[id]));
        }

        var removed = PendingChanges.Remove(new RemovePendingChangeRequest(world.Path, MotifProductVersion.CurrentText,
            pending.Revision, changeIds[0]), TestActors.McpAs("lane/agent/session"));
        Assert.Equal(RefusalCodes.AgentHumanOnly, removed.Refusal?.Code);
        var again = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 2:1#2",
            Analysis: world.LampA.Value), TestActors.McpAs("lane/agent/session"));
        Assert.Equal("compose.approve-person-only", again.Refusal?.Code);
    }

    [Fact]
    public void ASourceHoldingApprovalsIsListedOnceAndASecondSourceCanStillBeAdded()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Stage(world, "MAT 2:1#2", world.LampA);
        Applied(world.Path);
        var added = ProposalCommands.StageSourceAdd(new SourceAddRequest(world.Path, "WEB2", "Second", "English", "MAT", Folder: world.Folder), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Applied(world.Path);

        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            Assert.Equal(2, Assert.Single(ScriptureSourceLookup.FindList(cache)!.PossibilitiesOS, item => ScriptureSourceLookup.IdOf(item) == "WEB")
                .SubPossibilitiesOS.Count);
            var sources = SourceList.Read(cache);
            Assert.Equal(["WEB", "WEB2"], sources.Select(entry => entry.Id));
            Assert.All(sources, entry => Assert.True(entry.IsValid, entry.Error));
            Assert.Equal(ApprovalState.Approved, Assert.Single(Approvals(cache, world.Folder), approval => approval.Anchor == "MAT 1:1#2").State);
        }
        var listed = SourceQuery.List(new SourceListRequest(world.Path, All: true));
        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        Assert.Equal(["WEB", "WEB2"], listed.Value!.Sources.Select(source => source.Id));
    }

    [Fact]
    public void SendReceiveCombinesTwoInstallationsApprovalsAndASettledConflictReopensOnlyForALaterDifferentApproval()
    {
        var world = World_();
        var two = new TwoInstallations(world);
        void AsTheirs(Action action) => two.AsTheirs(action);
        string Side(byte[] start, string name, Action work) => two.Side(start, name, work);
        string Merge(byte[] start, string ours, string theirs) => two.Merge(start, ours, theirs);

        var original = File.ReadAllBytes(world.Path);
        var ours = Side(original, "ours", () => { Stage(world, "MAT 1:1#2", world.LampA); Stage(world, "MAT 2:1#2", world.LampA); });
        var theirs = Side(original, "theirs", () => AsTheirs(() =>
        {
            Stage(world, "MAT 1:1#2", world.LampB);
            Stage(world, "MAT 2:1#2", world.LampA);
        }));
        Merge(original, ours, theirs);

        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            Assert.Equal(4, ApprovalItems(cache).Count());
            var read = SourceApprovals.ReadReporting(cache, "WEB");
            var conflict = Assert.Single(read.Conflicts);
            Assert.Equal("MAT 1:1#2", conflict.Key);
            Assert.Equal(new[] { world.LampA.ToGuid(), world.LampB.ToGuid() }.OrderBy(guid => guid.ToString("D")), conflict.Value);
            Assert.Equal(["MAT 2:1#2"], read.Documents.SelectMany(pair => pair.Value.Approvals.Keys));
            Assert.Empty(read.Unreadable);
        }
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);
        var progress = SourceProgressQuery.Query(world.Path, "WEB");
        Assert.True(progress.Succeeded, progress.Refusal?.Message);
        var reported = Assert.Single(progress.Value!.ConflictedApprovals);
        Assert.Equal(("MAT 1:1#2", 2), (reported.Anchor, reported.Analyses.Count));
        Assert.Equal(1, progress.Value.ApprovedPlaces);
        var passage = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 1", 200));
        Assert.Equal("MAT 1:1#2", Assert.Single(passage.Value!.Places, place => place.State == "conflict").Anchor);

        // Approving again settles it for every reader; meanwhile the other installation approves differently.
        var merged = File.ReadAllBytes(world.Path);
        var settled = Side(merged, "settled", () => Assert.Equal(1, Stage(world, "MAT 1:1#2", world.LampB).Approved));
        var resettled = Approvals(world).Single(approval => approval.Anchor == "MAT 1:1#2");
        Assert.Equal((world.LampB.ToGuid(), ApprovalState.Approved), (resettled.Analysis, resettled.State));
        var later = Side(merged, "later", () => AsTheirs(() => Assert.Equal(1, Stage(world, "MAT 1:1#2", world.LampA).Approved)));
        Merge(merged, settled, later);

        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            Assert.Equal(4, ApprovalItems(cache).Count());
            Assert.Equal("MAT 1:1#2", Assert.Single(SourceApprovals.ReadReporting(cache, "WEB").Conflicts).Key);
        }
    }

    [Fact]
    public void ACopiedProfileOnAnotherComputerApprovesUnderItsOwnIdentityAndSendReceiveKeepsBothComputersApprovals()
    {
        var world = World_();
        var ours = ScriptureLocalStore.ForInstallation().InstallationId();
        // The other computer has a copy of this profile's installation-id without our fingerprint.
        var two = new TwoInstallations(world, copiedId: ours);
        var original = File.ReadAllBytes(world.Path);
        var mine = two.Side(original, "ours", () => Stage(world, "MAT 1:1#2", world.LampA));
        var theirs = two.Side(original, "theirs", () => two.AsTheirs(() =>
        {
            Assert.NotEqual(ours, ScriptureLocalStore.ForInstallation().InstallationId());
            Stage(world, "MAT 1:2#2", world.LampA);
        }));
        two.Merge(original, mine, theirs);

        Assert.Equal(["MAT 1:1#2", "MAT 1:2#2"], Approvals(world).Where(approval => approval.State == ApprovalState.Approved)
            .Select(approval => approval.Anchor));
        two.AsTheirs(() => Assert.Equal(two.TheirsId, ScriptureLocalStore.ForInstallation().InstallationId()));
    }

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public void TenThousandApprovalsInOneApplyDoLinearWork()
    {
        // Chapters of 10 verses of 50 words: one wordform 500 times a chapter, as a frequent word is across a Bible.
        (long Staging, long Applying) Round(int chapters)
        {
            var world = World_(usfm: Repeated("lamp", chapters: chapters, verses: 10, words: 50));
            // The caller's thread allocates the staging and apply work; the count is a floor for any worker threads.
            var (staged, stagingBytes) = WorkBudget.Measure(() => Stage(world, "MAT 1:1#1", world.LampA, bulk: true));
            Assert.Equal(chapters * 500, staged.Approved);
            var applyingBytes = WorkBudget.Measure(() => Applied(world.Path));
            using var cache = new FwDataProjectLoader().LoadCache(world.Path);
            Assert.Equal(chapters, ApprovalItems(cache).Count());
            Assert.Equal(chapters * 500, SourceApprovals.Read(cache, "WEB").Sum(pair => pair.Value.Approvals.Count));
            return (stagingBytes, applyingBytes);
        }
        var small = Round(5);
        var large = Round(20);
        output.WriteLine($"10,000 approvals: staging allocated {large.Staging} bytes, Dry Run and Apply {large.Applying} bytes.");
        // A quadratic list over approvals grows 16 times for 4 times the input; linear allows 6.
        WorkBudget.AssertGrowth(small.Applying, 2_500, large.Applying, 10_000, "Dry Run and Apply");
        WorkBudget.AssertGrowth(small.Staging, 2_500, large.Staging, 10_000, "staging", slack: 1.5);
    }

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public async Task ATrialOfTenThousandApprovalsIsQueuedAndRunWithoutCopyingTheProposal()
    {
        var world = World_(usfm: Repeated("lamp", chapters: 20, verses: 10, words: 50));
        Assert.Equal(10_000, Stage(world, "MAT 1:1#1", world.LampA, bulk: true).Approved);
        var draftId = PendingChanges.Load(new PendingChangesRequest(world.Path, MotifProductVersion.CurrentText))
            .Value!.DraftId!;
        var parser = FakeParser.Copy(Path.Combine(Path.GetDirectoryName(world.Path)!, "fake-parser"));
        FakeParser.WriteGrammarDigest(parser, new string('b', 64));
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(Root(world.Path), parser));

        // Linux restarts the peak working set here, so the figure is the Trial's and not the staging's.
        if (HostPlatform.IsLinux) File.WriteAllText("/proc/self/clear_refs", "5");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var before = GC.GetTotalAllocatedBytes();
        var jobId = await DraftTrials.RunAsync(world.Path, draftId, ["lamp"], runner);
        var allocated = GC.GetTotalAllocatedBytes() - before;
        await runner.WhenIdleAsync();
        var seconds = clock.Elapsed.TotalSeconds;
        var peak = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64;

        using var database = ProjectMotifDatabase.Open(world.Path);
        var input = new JobRepository(database).Get(jobId)!.InputJson;
        var content = TrialJobInput.Parse(input).Load(database).Proposal.ProposalJson;
        var stored = Directory.GetFiles(database.FullPath + ".job-inputs", "*.proposal.json.gz")
            .Sum(file => new FileInfo(file).Length);
        // This process has a Motif command's heap limit once it loads a project, so write no second copy.
        output.WriteLine($"10,000 approvals: Proposal {Encoding.UTF8.GetByteCount(content)} bytes; job input {input.Length}; " +
            $"stored content {stored}; Trial allocated {allocated} bytes, " +
            $"took {seconds:F1} s; peak working set {peak} bytes; heap limit {MemoryBudget.LimitBytes} bytes.");
        Assert.InRange(input.Length, 1, 4_000);
    }

    [Fact]
    public void AQueuedDryRunOrTrialInputHoldsAsMuchForManyApprovalsAsForFew()
    {
        // Verses of 5 and then 50 words: 10 approvals and then 100.
        (int DryRun, int Trial) Queued(int words)
        {
            var world = World_(usfm: Repeated("lamp", chapters: 1, verses: 2, words: words));
            Assert.Equal(2 * words, Stage(world, "MAT 1:1#1", world.LampA, bulk: true).Approved);
            var version = MotifProductVersion.CurrentText;
            var draftId = PendingChanges.Load(new PendingChangesRequest(world.Path, version)).Value!.DraftId!;
            var parser = FakeParser.Copy(Path.Combine(Path.GetDirectoryName(world.Path)!, "fake-parser"));
            FakeParser.WriteGrammarDigest(parser, new string('b', 64));
            var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(world.Path, version, draftId, Words: ["lamp"]),
                Root(world.Path), parser, CancellationToken.None);
            Assert.True(trial.Succeeded, trial.Refusal?.Message);
            var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(world.Path, version, draftId));
            Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);

            using var database = ProjectMotifDatabase.Open(world.Path);
            var jobs = new JobRepository(database);
            int Bytes(string jobId) => Encoding.UTF8.GetByteCount(jobs.Get(jobId)!.InputJson);
            return (Bytes(dryRun.Value!.JobId), Bytes(trial.Value!.Job.JobId));
        }
        var few = Queued(5);
        var many = Queued(50);
        output.WriteLine($"Job input bytes for 10 and 100 approvals: Dry Run {few.DryRun}, {many.DryRun}; " +
            $"Trial {few.Trial}, {many.Trial}.");

        // Only folder names and timestamps may differ; one approval alone is several hundred bytes.
        Assert.InRange(many.DryRun - few.DryRun, -100, 100);
        Assert.InRange(many.Trial - few.Trial, -100, 100);
    }

    [Fact]
    public void EachChapterIsReadAndWrittenOnceAnApplyAlsoWhenItEditsChaptersThatHaveApprovals()
    {
        // A word that is not ASCII, so the stored text is too.
        var world = World_(usfm: Repeated("lámp", chapters: 3, verses: 4, words: 10), form: "lámp");
        Assert.Equal(120, Stage(world, "MAT 1:1#1", world.LampA, bulk: true).Approved);

        var first = ScriptureApprovalCounts.Start();
        Applied(world.Path);
        var (parsed, written) = first();

        // Dry Run and Apply each write a chapter once; new chapters have nothing stored to read.
        Assert.Equal(2 * 3, written);
        Assert.InRange(parsed, 0, 4 * 3);
        // Editing chapters that already have approvals: another analysis at one Occurrence in each.
        Stage(world, "MAT 1:1#1", world.LampB);
        Stage(world, "MAT 2:1#1", world.LampB);
        Stage(world, "MAT 3:4#10", world.LampB);
        var second = ScriptureApprovalCounts.Start();
        Applied(world.Path);
        (parsed, written) = second();
        // Each stored chapter is read a few times, not once per Occurrence it holds.
        Assert.Equal(2 * 3, written);
        Assert.InRange(parsed, 3, 4 * 3);
        var approvals = Approvals(world);
        Assert.Equal(117, approvals.Count(approval => approval.Analysis == world.LampA.ToGuid() && approval.State == ApprovalState.Approved));
        Assert.Equal(3, approvals.Count(approval => approval.Analysis == world.LampB.ToGuid() && approval.State == ApprovalState.Approved));
    }

    [Fact]
    public void ADisapprovedOpinionIsLeftAloneAndTheConflictIsReported()
    {
        var world = World_();
        SetOpinion(world.Path, world.LampA, Opinions.disapproves);

        var staged = Stage(world, "MAT 1:1#2", world.LampA);

        Assert.Equal(["MAT 1:1#2"], staged.Conflicts);
        Assert.DoesNotContain(staged.Operations, operation => operation.Kind == "analysis/wfiAnalysis/addRefEvaluations");
        Applied(world.Path);
        using var after = new FwDataProjectLoader().LoadCache(world.Path);
        Assert.Equal(Opinions.disapproves, Opinion(after, world.LampA));
        Assert.Single(Approvals(after, world.Folder));
    }

    [Fact]
    public void AGuessOnlyWritesBothOrNeitherWhenTheSourceIsGoneBeforeApply()
    {
        var world = World_(analyses: false);
        Assert.True(ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Wordform: world.LampWordform.Value, Reading: Reading(world.Path)), TestActors.Person).Succeeded);
        using (var cacheLease = ProjectApplyLease.TryAcquire(world.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(world.Path, cacheLease))
        {
            UndoableUnitOfWorkHelper.Do("test", "test", cache.ServiceLocator.GetInstance<IActionHandler>(), () =>
                ScriptureSourceLookup.FindList(cache)!.PossibilitiesOS.Remove(ScriptureSourceLookup.FindItem(cache, "WEB")!));
            new FwDataProjectLoader().Save(cache);
        }
        Capture(world.Path);

        var applied = Apply(world.Path);

        Assert.False(applied.Succeeded && applied.Value!.Applied);
        Assert.Equal(0, Analyses(world.Path, world.LampWordform));
    }

    [Fact]
    public void AnApprovalGoesStaleWhenTheVerseTextChangesAndBulkNeverReapprovesIt()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);
        Assert.Equal(ApprovalState.Approved, Assert.Single(Approvals(world)).State);

        var file = Path.Combine(world.Folder, "41MAT.SFM");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\\v 1 The lamp MAT 1 keeps", "\\v 1 The lamp MAT 1 now keeps"));

        var approval = Assert.Single(Approvals(world));
        Assert.Equal((ApprovalState.Stale, "The verse text changed."), (approval.State, approval.Reason));

        var bulk = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:2#2",
            Analysis: world.LampA.Value, Bulk: true), TestActors.Person);
        Assert.True(bulk.Succeeded, bulk.Refusal?.Message);
        Assert.Equal(1, bulk.Value!.Stale);
        Assert.DoesNotContain("MAT 1:1#2", bulk.Value.Operations.Select(operation => operation.Kind));
    }

    [Fact]
    public void UnreadableAndOrphanedApprovalsAreReportedAndNeverCounted()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Stage(world, "MAT 2:1#2", world.LampA);
        Stage(world, "MAT 3:1#2", world.LampA);
        Applied(world.Path);
        var file = Path.Combine(world.Folder, "41MAT.SFM");
        var text = File.ReadAllText(file);
        File.WriteAllText(file, text[..text.IndexOf("\\c 3", StringComparison.Ordinal)]);
        using (var cacheLease = ProjectApplyLease.TryAcquire(world.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(world.Path, cacheLease))
        {
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var flid = metadata.GetFieldIds().Single(id => metadata.GetFieldName(id) == ScriptureApprovalFields.ApprovalsField);
            var item = ApprovalItems(cache).Single(each => ScriptureSourceLookup.IdOf(each) == "MAT 2");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => cache.DomainDataByFlid.SetString(
                item.Hvo, flid, TsStringUtils.MakeString("this is not an approvals document", cache.DefaultAnalWs)));
            new FwDataProjectLoader().Save(cache);
        }
        Capture(world.Path);
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);

        var progress = SourceProgressQuery.Query(world.Path, "WEB");
        Assert.True(progress.Succeeded, progress.Refusal?.Message);
        Assert.Equal("unreadable", progress.Value!.ApprovedState);
        Assert.Equal(["MAT 2"], progress.Value.UnreadableApprovals);
        Assert.Equal(["MAT 3"], progress.Value.OrphanedApprovals);
        Assert.Equal(1, progress.Value.ApprovedPlaces);
        var unreadable = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 2", 200));
        Assert.Equal("unreadable", unreadable.Value!.ApprovedState);
        Assert.DoesNotContain(unreadable.Value.Places, place => place.State == "approved");
        var fine = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 1", 200));
        Assert.Equal("available", fine.Value!.ApprovedState);
        Assert.Single(fine.Value.Places, place => place.State == "approved");
    }

    [Fact]
    public void VerseTextWithNoSegmentIsReportedByBookAndReasonAndItsWordsStayIndexed()
    {
        var world = World_();
        Capture(world.Path);
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);
        var baseline = SourceProgressQuery.Query(world.Path, "WEB");
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var before = baseline.Value!;
        Assert.Empty(before.UnplacedText);
        var file = Path.Combine(world.Folder, "41MAT.SFM");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\\c 2", "\\v 99 beyond the chapter\n\\c 2", StringComparison.Ordinal));
        Capture(world.Path);
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);

        var progress = SourceProgressQuery.Query(world.Path, "WEB");
        Assert.True(progress.Succeeded, progress.Refusal?.Message);
        var group = Assert.Single(progress.Value!.UnplacedText);
        Assert.Equal(("MAT", "verse-not-listed", 1, 18), (group.Book, group.Reason, group.Verses, group.Characters));
        Assert.Equal(["MAT 1:99"], group.First);
        Assert.Equal(before.EligiblePlaces + 3, progress.Value.EligiblePlaces);
    }
}

/// <summary>More Source approval tests, split from <see cref="SourceApprovalTests"/> so they run beside it.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SourceApprovalPart2Tests(PristineProjectFixture pristine, SourceApprovalTestBase.WorldTemplate template)
    : SourceApprovalTestBase(pristine, template), IClassFixture<SourceApprovalTestBase.WorldTemplate>
{
    [Fact]
    public void ApprovalsAreOneSubitemPerPassageAndInstallationUnderTheSourceInTheSortedSourcesList()
    {
        var world = World_();
        using (var beforeLease = ProjectApplyLease.TryAcquire(world.Path)!)
        using (var before = new FwDataProjectLoader().LoadCacheForWrite(world.Path, beforeLease))
        {
            Assert.False(HasField(before));
            Assert.True(ScriptureSourceLookup.FindList(before)!.IsSorted);
            // A project whose Sources list was made before it was sorted.
            NonUndoableUnitOfWorkHelper.Do(before.ActionHandlerAccessor, () => ScriptureSourceLookup.FindList(before)!.IsSorted = false);
            new FwDataProjectLoader().Save(before);
        }
        Capture(world.Path);
        Stage(world, "MAT 1:1#2", world.LampA);
        Stage(world, "MAT 1:2#2", world.LampA);
        Applied(world.Path);

        using var cache = new FwDataProjectLoader().LoadCache(world.Path);
        var sources = ScriptureSourceLookup.FindList(cache)!;
        Assert.True(sources.IsSorted);
        Assert.DoesNotContain(cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances(),
            list => list.Name.BestAnalysisAlternative.Text.StartsWith("Motif Approvals", StringComparison.Ordinal));
        var source = Assert.Single(sources.PossibilitiesOS);
        var installation = ScriptureLocalStore.ForInstallation().InstallationId();
        Assert.Equal(installation, ScriptureLocalStore.ForInstallation().InstallationId());
        var item = Assert.Single(source.SubPossibilitiesOS);
        Assert.Equal(ScriptureApprovalFields.ItemGuid(source.Guid, "MAT 1", installation), item.Guid);
        Assert.Equal(("MAT 1", "WEB MAT 1 " + installation.ToString("N")[..8], ScriptureApprovalFields.ItemDescription),
            (ScriptureSourceLookup.IdOf(item), item.Name.BestAnalysisAlternative.Text, item.Description.BestAnalysisAlternative.Text));
        var blob = ScriptureApprovalFields.TryRead(cache, item, FieldId(cache), out _)!;
        Assert.Equal((source.Guid, "MAT 1", installation), (blob.Source, blob.Passage, blob.Installation));
        Assert.Equal(["MAT 1:1#2", "MAT 1:2#2"], blob.Entries.Keys);
        Assert.True(HasField(cache));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIntactProfileCopiedToASameNamedComputerWithAnotherMachineIdApprovesUnderItsOwnIdentityInEitherMergeDirection(
        bool theirsFirst)
    {
        // Changing the machine rewrites installation-id, which other tests share; use a file of our own.
        var privateFolder = TestTempDirectory.Create("source-approval-local-");
        _folders.Add(privateFolder);
        using var privateLocal = MotifSettings.Push((MotifSettings.UserDataHome, privateFolder.FullName));
        var ourMachine = new InstallationMachine("SAME-HOST", "same-user", "machine-ours", "test");
        using var computer = InstallationMachine.Use(ourMachine);
        var world = World_();
        var ours = ScriptureLocalStore.ForInstallation().InstallationId();
        var idFile = Path.Combine(Path.GetDirectoryName(ScriptureLocalStore.ForInstallation().FilePath)!, "installation-id");
        var two = new TwoInstallations(world, copiedIdFile: idFile, theirMachine: ourMachine with { SystemId = "machine-theirs" });
        var original = File.ReadAllBytes(world.Path);
        var mine = two.Side(original, "ours", () => Stage(world, "MAT 1:1#2", world.LampA));
        var theirs = two.Side(original, "theirs", () => two.AsTheirs(() => Stage(world, "MAT 1:2#2", world.LampA)));
        Assert.NotEqual(ours, two.TheirsId);

        // A shared writer would give both items one Guid; Merge asserts that no approval item clashes.
        if (theirsFirst) two.Merge(original, theirs, mine);
        else two.Merge(original, mine, theirs);

        Assert.Equal(["MAT 1:1#2", "MAT 1:2#2"], Approvals(world).Where(approval => approval.State == ApprovalState.Approved)
            .Select(approval => approval.Anchor));
        Assert.Equal(2, ApprovalItemGuids(world.Path).Count);

        // After a reinstall this computer is new, and what it approved before stays readable and counted.
        using (InstallationMachine.Use(ourMachine with { SystemId = "machine-reinstalled" }))
        {
            Assert.NotEqual(ours, ScriptureLocalStore.ForInstallation().InstallationId());
            Stage(world, "MAT 2:1#2", world.LampA);
            Applied(world.Path);
        }
        Assert.Equal(["MAT 1:1#2", "MAT 1:2#2", "MAT 2:1#2"], Approvals(world)
            .Where(approval => approval.State == ApprovalState.Approved).Select(approval => approval.Anchor));
        Assert.Equal(3, ApprovalItemGuids(world.Path).Count);
    }

    [Fact]
    public void ComposedDecomposedAndMixedWordsStayApprovedThroughSaveAndReopenAndBulk()
    {
        const string composed = "caf\u00e9", decomposed = "cafe\u0301", mixed = "re\u0301sum\u00e9";
        var world = World_(usfm: "\\id MAT Invented\n\\h MAT\n\\c 1\n\\p\n" +
            $"\\v 1 The {composed} is open.\n\\v 2 The {decomposed} is open.\n\\v 3 The {mixed} is long.\n" +
            $"\\c 2\n\\p\n\\v 1 The {composed} is open.\n\\v 2 The {decomposed} is open.\n",
            extras: [composed, "r\u00e9sum\u00e9"]);
        var cafe = world.Extras[composed];
        Stage(world, "MAT 1:1#2", cafe);
        Stage(world, "MAT 1:2#2", cafe);
        Stage(world, "MAT 1:3#2", world.Extras["r\u00e9sum\u00e9"]);
        Applied(world.Path);

        var approvals = Approvals(world);
        Assert.All(approvals, approval => Assert.Equal(ApprovalState.Approved, approval.State));
        Assert.Equal(3, approvals.Count);
        var bulk = Stage(world, "MAT 2:1#2", cafe, bulk: true);
        Assert.Equal((2, 2, 0), (bulk.Approved, bulk.AlreadyApproved, bulk.Stale));
        Applied(world.Path);
        Assert.Equal(5, Approvals(world).Count(approval => approval.State == ApprovalState.Approved));
        Assert.Equal(0, Stage(world, "MAT 1:2#2", cafe, bulk: true).Approved);
    }

    [Fact]
    public void ARealDryRunOfApprovalsWithTheirChosenAnalysisNeedsNoAssessment()
    {
        var world = World_(analyses: false);
        var staged = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Wordform: world.LampWordform.Value, Reading: Reading(world.Path)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        string json;
        using (var database = ProjectMotifDatabase.Open(world.Path))
        {
            json = ProposalCommands.BuildProposalJson(JsonSerializer.Deserialize<DraftDocument>(
                new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);
        }
        // The pending changes get their Proposal id only when they are finalized.
        var content = JsonNode.Parse(json)!;
        content["proposalId"] = CanonicalId.Mint("proposal/").Value;
        var proposal = ProposalJsonParser.Parse(content.ToJsonString());
        Assert.Contains(proposal.Operations, operation => operation.Kind == WfiAnalysisOperationKinds.CreateAnalysis);

        using var store = ProjectMotifDatabase.Open(world.Path);
        var digest = IntentDigest.Compute(proposal);
        new ProposalRepository(store).SaveRevision(new ProposalRevisionRecord(proposal.ProposalId, digest,
            content.ToJsonString(), "proposed", null, null, null), TestActors.Person.Identity);
        var run = DryRunJobRunner.Run(world.Path, "1.0.0", proposal.ProposalId.Value, rebaseline: true);
        Assert.True(run.Succeeded, run.Refusal?.Message);
        var locator = new ProjectLocator(world.Path, Path.GetFileNameWithoutExtension(world.Path));
        var effects = ProposalCommands.FindNewestDryRun(store, locator, proposal.ProposalId.Value, digest,
            null, null, out _)!.ExpectedEffects;

        Assert.Equal(OperationParseImpact.SourceApprovalReason, OperationParseImpact.ExemptionReasonFor(proposal, effects));
    }

    [Fact]
    public void AGuessOnlyAddsTheAnalysisAndApprovesItInOneDraftAndRetryingConverges()
    {
        var world = World_(analyses: false);
        var reading = Reading(world.Path);

        var staged = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Wordform: world.LampWordform.Value, Reading: reading), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.Contains(staged.Value!.Operations, operation => operation.Kind == "analysis/wfiWordform/createAnalyses");
        Assert.True(ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Wordform: world.LampWordform.Value, Reading: reading), TestActors.Person).Succeeded);
        Assert.Equal(0, Analyses(world.Path, world.LampWordform));

        Applied(world.Path);

        Assert.Equal(1, Analyses(world.Path, world.LampWordform));
        Assert.Single(Approvals(world));
        var again = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Wordform: world.LampWordform.Value, Reading: reading), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(0, again.Value!.Approved);
                Assert.Equal(1, Analyses(world.Path, world.LampWordform));
    }

    [Fact]
    public void TheNewestApprovalReplacesTheOldOneAndClearReturnsTheOccurrenceToAGuess()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);

        var replaced = Stage(world, "MAT 1:1#2", world.LampB);
        Assert.Equal(1, replaced.Approved);
        Applied(world.Path);
        Assert.Equal(world.LampB.ToGuid(), Assert.Single(Approvals(world)).Analysis);

        var cleared = ProposalCommands.StageSourceClearApproval(new SourceClearApprovalRequest(world.Path, "WEB", "MAT 1:1#2"), TestActors.Person);
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);
        Assert.Equal(1, cleared.Value!.Cleared);
        Applied(world.Path);
        Assert.Empty(Approvals(world));
        Assert.Equal(Opinions.approves, Opinion(world.Path, world.LampB));

        var nothing = ProposalCommands.StageSourceClearApproval(new SourceClearApprovalRequest(world.Path, "WEB", "MAT 1:1#2"), TestActors.Person);
        Assert.True(nothing.Succeeded, nothing.Refusal?.Message);
        Assert.Equal(0, nothing.Value!.Cleared);
    }

    [Fact]
    public void BulkTakesTheSameWordformNotTheSameSurfaceAndTheCountEqualsWhatIsStaged()
    {
        var world = World_();
        var file = Path.Combine(world.Folder, "41MAT.SFM");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\\v 2 The lamp MAT 3", "\\v 2 Lamp MAT 3"));

        var bulk = Stage(world, "MAT 1:1#2", world.LampA, bulk: true);

        // "Lamp" is a different wordform from "lamp" although they differ only in case.
        Assert.Equal(5, bulk.Approved);
        Assert.Equal(bulk.Approved, bulk.Operations.Count(operation => operation.Kind == ScriptureApprovalOperationKinds.Approve));
    }

    [Fact]
    public void ARemovedSourceRefusesApprovalWithItsOwnCodeAndStagesNothing()
    {
        var world = World_();
        ComposedSources.Apply(world.Path, Root(world.Path), ("compose-set-source-status", new { source = "WEB", status = "Removed" }));

        var refused = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2", Analysis: world.LampA.Value), TestActors.Person);

        Assert.Equal(RefusalCodes.SourceIdRemoved, refused.Refusal?.Code);
        Assert.Empty(Pending(world.Path).Changes);
    }
}

/// <summary>More Source approval tests, split from <see cref="SourceApprovalTests"/> so they run beside it.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class SourceApprovalPart3Tests(PristineProjectFixture pristine, SourceApprovalTestBase.WorldTemplate template)
    : SourceApprovalTestBase(pristine, template), IClassFixture<SourceApprovalTestBase.WorldTemplate>
{
    [Fact]
    public void ASourceHoldingApprovalsKeepsThemThroughRenameRemoveAndRestoreAndEveryPublicReadAgrees()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Stage(world, "MAT 2:1#2", world.LampA);
        Applied(world.Path);
        var items = ApprovalItemGuids(world.Path);
        Assert.Equal(2, items.Count);
        Assert.Equal(((int?)2, "available"), Progress(world));

        void Step(string verb, object intent, string status, string name)
        {
            ComposedSources.Apply(world.Path, Root(world.Path), (verb, intent));
            // Applied saved the project; every read below opens it again.
            Assert.Equal(items, ApprovalItemGuids(world.Path));
            Assert.Equal(["MAT 1:1#2", "MAT 2:1#2"], Approvals(world).Where(approval => approval.State == ApprovalState.Approved)
                .Select(approval => approval.Anchor));
            var listed = SourceQuery.List(new SourceListRequest(world.Path, All: true));
            Assert.True(listed.Succeeded, listed.Refusal?.Message);
            var only = Assert.Single(listed.Value!.Sources);
            Assert.Equal(("WEB", name, status), (only.Id, only.Name, only.Status));
            var shown = SourceQuery.Show(new SourceShowRequest(world.Path, "WEB"));
            Assert.True(shown.Succeeded, shown.Refusal?.Message);
            Assert.Equal(status, shown.Value!.Source.Status);
        }

        Step("compose-set-source-name", new { source = "WEB", name = "Renamed" }, "Active", "Renamed");
        Assert.Equal(((int?)2, "available"), Progress(world));

        Step("compose-set-source-status", new { source = "WEB", status = "Removed" }, "Removed", "Renamed");
        Assert.Equal(RefusalCodes.SourceIndexStale, ProgressRefusal(world));
        var refused = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 3:1#2", Analysis: world.LampA.Value), TestActors.Person);
        Assert.Equal(RefusalCodes.SourceIdRemoved, refused.Refusal?.Code);

        Step("compose-set-source-status", new { source = "WEB", status = "Active" }, "Active", "Renamed");
        Assert.Equal(((int?)2, "available"), Progress(world));
        Assert.Equal(1, Stage(world, "MAT 3:1#2", world.LampA).Approved);
    }

    [Fact]
    public void RepairingThisInstallationsUnreadableSubitemKeepsEveryApprovalOfTheBatchInIt()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);
        Corrupt(world.Path, "MAT 1", ScriptureLocalStore.ForInstallation().InstallationId());
        Capture(world.Path);

        var bulk = Stage(world, "MAT 1:1#2", world.LampA, bulk: true);
        Assert.Equal(6, bulk.Approved);
        Applied(world.Path);

        var approvals = Approvals(world);
        Assert.Equal(["MAT 1:1#2", "MAT 1:2#2", "MAT 2:1#2", "MAT 2:2#2", "MAT 3:1#2", "MAT 3:2#2"],
            approvals.Where(approval => approval.State == ApprovalState.Approved).Select(approval => approval.Anchor));
        using var cache = new FwDataProjectLoader().LoadCache(world.Path);
        Assert.Empty(SourceApprovals.ReadReporting(cache, "WEB").Unreadable);
        Assert.Equal(3, ApprovalItems(cache).Count());
    }

    [Fact]
    public void AnEntryThatArrivesAfterTheClearThatOverruledItStaysOverruledAndApprovingAgainStillHolds()
    {
        var world = World_();
        var two = new TwoInstallations(world);
        var original = File.ReadAllBytes(world.Path);
        var ours = two.Side(original, "ours", () => Stage(world, "MAT 1:1#2", world.LampA));
        var theirs = two.Side(original, "theirs", () => two.AsTheirs(() => Stage(world, "MAT 1:1#2", world.LampB)));
        var merged = File.ReadAllBytes(two.Merge(original, ours, theirs));
        var settled = two.Side(merged, "settled", () => Stage(world, "MAT 1:1#2", world.LampA));

        // A copy that has the settling entry but not yet the entry it overrules.
        Guid source;
        using (var cache = new FwDataProjectLoader().LoadCache(settled)) source = ScriptureSourceLookup.FindItem(cache, "WEB")!.Guid;
        File.WriteAllBytes(world.Path, File.ReadAllBytes(settled));
        WithoutObject(world.Path, ScriptureApprovalFields.ItemGuid(source, "MAT 1", two.TheirsId));
        var partial = File.ReadAllBytes(world.Path);
        var cleared = two.Side(partial, "cleared", () => Assert.Equal(1, ProposalCommands.StageSourceClearApproval(
            new SourceClearApprovalRequest(world.Path, "WEB", "MAT 1:1#2"), TestActors.Person).Value!.Cleared));
        two.Merge(partial, cleared, settled);

        Assert.Empty(Approvals(world));
        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            var read = SourceApprovals.ReadReporting(cache, "WEB");
            Assert.Empty(read.Conflicts);
            Assert.Equal(2, ApprovalItems(cache).Count());
        }
        Stage(world, "MAT 1:1#2", world.LampA);
        Applied(world.Path);
        var again = Assert.Single(Approvals(world));
        Assert.Equal((world.LampA.ToGuid(), ApprovalState.Approved), (again.Analysis, again.State));
    }

    [Fact]
    public void AGuessedAnalysisThatWasAppliedThenDeletedIsNotGivenItsIdentityAgain()
    {
        var world = World_(analyses: false);
        var reading = Reading(world.Path);
        string Staged()
        {
            var staged = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
                Wordform: world.LampWordform.Value, Reading: reading), TestActors.Person);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            return staged.Value!.Operations.Single(operation => operation.Kind == "analysis/wfiWordform/createAnalyses").EntityId!;
        }
        var created = Staged();
        Applied(world.Path);
        using (var cacheLease = ProjectApplyLease.TryAcquire(world.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(world.Path, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(CanonicalId.Parse(created).ToGuid()).Delete());
            new FwDataProjectLoader().Save(cache);
            Capture(world.Path);
        }

        Assert.NotEqual(created, Staged());
    }

    [Fact]
    public void AnApprovalIsStoredAtTheWordNumberTheSourceIndexGivesThatWord()
    {
        var world = World_();
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);
        var indexed = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 1", 200));
        Assert.True(indexed.Succeeded, indexed.Refusal?.Message);
        // A number stands before "keeps", so another tokeniser would number it differently.
        var keeps = indexed.Value!.Places.First(place => place.Anchor.StartsWith("MAT 1:1#", StringComparison.Ordinal) && place.Surface == "keeps");

        Assert.Equal(1, Stage(world, keeps.Anchor, world.Keeps).Approved);
        Applied(world.Path);
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);

        var read = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 1", 200));
        var approved = Assert.Single(read.Value!.Places, place => place.State == "approved");
        Assert.Equal((keeps.Anchor, "keeps"), (approved.Anchor, approved.Surface));
    }

    [Fact]
    public void OnlyTheConfirmationOfTheFirstApplyThatNeedsTheFieldSaysItAddsTheField()
    {
        var world = World_();

        var first = Stage(world, "MAT 1:1#2", world.LampA);
        Assert.True(first.AddsApprovalsField);
        Applied(world.Path);

        var second = Stage(world, "MAT 2:1#2", world.LampA);
        Assert.False(second.AddsApprovalsField);
    }

    [Fact]
    public void BadRequestsAreRefusedWithTheirOwnCodesAndStageNothing()
    {
        var world = World_();
        string? Code(SourceApproveRequest request) => ProposalCommands.StageSourceApprove(request, TestActors.Person).Refusal?.Code;

        Assert.Equal(RefusalCodes.SourceRefInvalid, Code(new(world.Path, "WEB", "MAT 1:1", Analysis: world.LampA.Value)));
        Assert.Equal(RefusalCodes.SourceOccurrenceNotFound, Code(new(world.Path, "WEB", "MAT 1:1#99", Analysis: world.LampA.Value)));
        Assert.Equal(RefusalCodes.SourceChapterNotInSource, Code(new(world.Path, "WEB", "MAT 9:1#1", Analysis: world.LampA.Value)));
        Assert.Equal(RefusalCodes.SourceAnalysisMismatch, Code(new(world.Path, "WEB", "MAT 1:1#2", Analysis: world.Keeps.Value)));
        Assert.Equal(RefusalCodes.SourceAnalysisNeeded, Code(new(world.Path, "WEB", "MAT 1:1#2")));
        Assert.Equal(RefusalCodes.SourceAnalysisNeeded, Code(new(world.Path, "WEB", "MAT 1:1#2", Analysis: CanonicalId.Mint().Value)));
        Assert.Equal(RefusalCodes.SourceNotFound, Code(new(world.Path, "NOPE", "MAT 1:1#2", Analysis: world.LampA.Value)));
        // Digits are words only once the writing system declares them; "1" in "MAT 1" is then word 4 and has no letter.
        Assert.True(ProjectWordFormingCommand.Add(new ProjectWordFormingRequest(world.Path, "0123456789")).Succeeded);
        Assert.Equal(RefusalCodes.SourceOccurrenceNotEligible, Code(new(world.Path, "WEB", "MAT 1:1#4", Analysis: world.LampA.Value)));
        Assert.Empty(Pending(world.Path).Changes);
    }
}

/// <summary>More Source approval tests, split from <see cref="SourceApprovalTests"/> so they run beside it.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class SourceApprovalPart4Tests(PristineProjectFixture pristine, SourceApprovalTestBase.WorldTemplate template)
    : SourceApprovalTestBase(pristine, template), IClassFixture<SourceApprovalTestBase.WorldTemplate>
{
    [Fact]
    public void ApprovingChoosesTheAnalysisAndApprovesItsUnknownOpinionAndASecondApplyHasNothingLeft()
    {
        var world = World_();
        Assert.Equal(Opinions.noopinion, Opinion(world.Path, world.LampA));

        var staged = Stage(world, "MAT 1:1#2", world.LampA);

        Assert.Equal((1, 0, 1), (staged.Approved, staged.Cleared, staged.Chapters));
        Assert.Contains(staged.Operations, operation => operation.Kind == "analysis/wfiAnalysis/addRefEvaluations");
        Assert.Contains(staged.Operations, operation => operation.Kind == ScriptureApprovalOperationKinds.Approve);
        Assert.NotEmpty(Pending(world.Path).Changes);
        Assert.Empty(Approvals(world));

        Applied(world.Path);

        using (var after = new FwDataProjectLoader().LoadCache(world.Path))
        {
            Assert.Equal(Opinions.approves, Opinion(after, world.LampA));
            var approval = Assert.Single(Approvals(after, world.Folder));
            Assert.Equal(("MAT 1:1#2", world.LampA.ToGuid(), ApprovalState.Approved), (approval.Anchor, approval.Analysis, approval.State));
        }
        Assert.False(Apply(world.Path).Value?.Applied ?? false);
        Assert.Equal(0, Stage(world, "MAT 1:1#2", world.LampA).Approved);
    }

    [Fact]
    public void DeletingASourceItemDeletesItsApprovalsWithItAndNothingReadsThemAfterwards()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Stage(world, "MAT 2:1#2", world.LampA);
        Applied(world.Path);
        Assert.Equal(2, ApprovalItemGuids(world.Path).Count);

        using (var cacheLease = ProjectApplyLease.TryAcquire(world.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(world.Path, cacheLease))
        {
            UndoableUnitOfWorkHelper.Do("test", "test", cache.ServiceLocator.GetInstance<IActionHandler>(), () =>
                ScriptureSourceLookup.FindList(cache)!.PossibilitiesOS.Remove(ScriptureSourceLookup.FindItem(cache, "WEB")!));
            new FwDataProjectLoader().Save(cache);
        }
        Capture(world.Path);

        Assert.Empty(ApprovalItemGuids(world.Path));
        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            Assert.Empty(ScriptureSourceLookup.FindList(cache)!.PossibilitiesOS);
            Assert.Empty(SourceApprovals.ReadReporting(cache, "WEB").Documents);
        }
        var listed = SourceQuery.List(new SourceListRequest(world.Path, All: true));
        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        Assert.Empty(listed.Value!.Sources);
    }

    [Fact]
    public void AnUnreadableSubitemMakesOnlyItsPassageUncertainSoAnApprovalItOverruledIsNotCounted()
    {
        var world = World_();
        var two = new TwoInstallations(world);
        var original = File.ReadAllBytes(world.Path);
        var ours = two.Side(original, "ours", () => { Stage(world, "MAT 1:1#2", world.LampA); Stage(world, "MAT 2:1#2", world.LampA); });
        var theirs = two.Side(original, "theirs", () => two.AsTheirs(() => Stage(world, "MAT 1:1#2", world.LampB)));
        var merged = File.ReadAllBytes(two.Merge(original, ours, theirs));
        // Approving again settles the conflict: this installation's entry overrules the other's.
        two.Side(merged, "settled", () => Stage(world, "MAT 1:1#2", world.LampA));
        var settled = File.ReadAllBytes(world.Path);
        Assert.Equal(["MAT 1:1#2", "MAT 2:1#2"], Approvals(world).Select(approval => approval.Anchor));

        Corrupt(world.Path, "MAT 1", ScriptureLocalStore.ForInstallation().InstallationId());
        Capture(world.Path);
        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            var read = SourceApprovals.ReadReporting(cache, "WEB");
            Assert.Equal(["MAT 1"], read.Unreadable);
            Assert.Equal(["MAT 2"], read.Documents.Keys);
            Assert.Empty(read.Conflicts);
            Assert.Equal(["MAT 2:1#2"], Approvals(cache, world.Folder).Select(approval => approval.Anchor));
        }
        Assert.Equal(((int?)1, "unreadable"), Progress(world));

        // The sub-items arrive without the field's definition, as from a copy that never had it.
        File.WriteAllBytes(world.Path, settled);
        WithoutApprovalsField(world.Path);
        Capture(world.Path);
        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
        {
            var read = SourceApprovals.ReadReporting(cache, "WEB");
            Assert.Equal(["MAT 1", "MAT 2"], read.Unreadable);
            Assert.Empty(read.Documents);
        }
        Assert.Equal(((int?)0, "unreadable"), Progress(world));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoInstallationsApprovingOneAnalysisCountAsApprovedWhenEitherApprovalStillHolds(bool oursIsStale)
    {
        var world = World_();
        var two = new TwoInstallations(world);
        var file = Path.Combine(world.Folder, "41MAT.SFM");
        var text = File.ReadAllText(file);
        void Approve(bool stale)
        {
            // An approval made against an older text of the verse, which is then put back.
            if (stale) File.WriteAllText(file, text.Replace("\\v 1 The lamp MAT 1 keeps", "\\v 1 The lamp MAT 1 once kept"));
            try { Stage(world, "MAT 1:1#2", world.LampA); }
            finally { File.WriteAllText(file, text); }
        }
        var original = File.ReadAllBytes(world.Path);
        var ours = two.Side(original, "ours", () => Approve(oursIsStale));
        var theirs = two.Side(original, "theirs", () => two.AsTheirs(() => Approve(!oursIsStale)));
        two.Merge(original, ours, theirs);

        using (var cache = new FwDataProjectLoader().LoadCache(world.Path))
            Assert.Equal(2, SourceApprovals.Read(cache, "WEB")["MAT 1"].Evidence["MAT 1:1#2"].Count);
        var approval = Assert.Single(Approvals(world));
        Assert.Equal((world.LampA.ToGuid(), ApprovalState.Approved), (approval.Analysis, approval.State));
    }

    [Fact]
    public void BulkApprovesTheSameWordformAcrossChaptersSkipsWhatIsApprovedOtherwiseAndCountsBeforeApply()
    {
        var world = World_();
        Stage(world, "MAT 2:1#2", world.LampB);
        Applied(world.Path);
        // Both analyses approved, so either is a guess FieldWorks may offer at the other Occurrences.
        SetOpinion(world.Path, world.LampA, Opinions.approves);

        var bulk = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Analysis: world.LampA.Value, Bulk: true), TestActors.Person);

        Assert.True(bulk.Succeeded, bulk.Refusal?.Message);
        Assert.Equal(1, bulk.Value!.ApprovedOtherwise);
        Assert.Equal((5, 3), (bulk.Value.Approved, bulk.Value.Chapters));
        Assert.DoesNotContain(Approvals(world), approval => approval.Analysis == world.LampA.ToGuid());
        Applied(world.Path);
        var after = Approvals(world);
        Assert.Equal(6, after.Count);
        Assert.Equal(world.LampB.ToGuid(), after.Single(approval => approval.Anchor == "MAT 2:1#2").Analysis);
        Assert.Equal(5, after.Count(approval => approval.Analysis == world.LampA.ToGuid()));

        var again = ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB", "MAT 1:1#2",
            Analysis: world.LampA.Value, Bulk: true), TestActors.Person);
        Assert.Equal((0, 5, 1), (again.Value!.Approved, again.Value.AlreadyApproved, again.Value.ApprovedOtherwise));
    }

    [Fact]
    public void ThePassageAndProgressReadsShowApprovedAndStaleOccurrencesAndCountOnlyTheApprovedOnes()
    {
        var world = World_();
        Stage(world, "MAT 1:1#2", world.LampA);
        Stage(world, "MAT 2:1#2", world.LampA);
        Applied(world.Path);
        var file = Path.Combine(world.Folder, "41MAT.SFM");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\\v 1 The lamp MAT 2", "\\v 1 A lamp MAT 2"));
        Capture(world.Path);
        using (var database = ProjectMotifDatabase.Open(world.Path)) SIL.Motif.Worker.Sources.SourceIndexRefresh.Run(database);

        var first = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 1", 200));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var approved = Assert.Single(first.Value!.Places, place => place.State == "approved");
        Assert.Equal(("MAT 1:1#2", world.LampA.ToGuid().ToString("D")), (approved.Anchor, approved.ReadingKey));
        var stale = SourcePassageQuery.Query(new SourcePassageRequest(world.Path, "WEB", "MAT 2", 200));
        Assert.Equal("MAT 2:1#2", Assert.Single(stale.Value!.Places, place => place.State == "stale").Anchor);

        var progress = SourceProgressQuery.Query(world.Path, "WEB", "passages", 10);
        Assert.True(progress.Succeeded, progress.Refusal?.Message);
        Assert.Equal(1, progress.Value!.ApprovedPlaces);
        Assert.Equal([1, 0, 0], progress.Value.Passages.Select(passage => passage.ApprovedPlaces));
    }

    [Fact]
    public void BulkLeavesOutOccurrencesWhoseGuessIsAnotherAnalysisOfTheWordform()
    {
        var world = World_();
        SetOpinion(world.Path, world.LampB, Opinions.approves);

        var bulk = Stage(world, "MAT 1:1#2", world.LampA, bulk: true);

        // Somebody approved the other analysis, so that is what FieldWorks guesses at the other Occurrences.
        Assert.Equal(1, bulk.Approved);
        Assert.Equal(1, bulk.Operations.Count(operation => operation.Kind == ScriptureApprovalOperationKinds.Approve));
        var both = Stage(world, "MAT 1:1#2", world.LampB, bulk: true);
        Assert.Equal(6, both.Approved);
    }

    [Fact]
    public void BulkByReadingLeavesOutOccurrencesWhoseGuessIsAnotherApprovedAnalysis()
    {
        var world = World_();
        SetOpinion(world.Path, world.LampB, Opinions.approves);
        var reading = Reading(world.Path);
        SourceApprovalStageResponse Bulk() => ProposalCommands.StageSourceApprove(new SourceApproveRequest(world.Path, "WEB",
            "MAT 1:1#2", Wordform: world.LampWordform.Value, Reading: reading, Bulk: true), TestActors.Person).Value!;

        // The reading is analysis A; FieldWorks guesses the approved B at the other Occurrences.
        Assert.Equal(1, Bulk().Approved);

        SetOpinion(world.Path, world.LampA, Opinions.approves);
        Assert.Equal(6, Bulk().Approved);
    }

    [Trait("Quarantine", "#514")]
    [Fact]
    public void AnApprovalWhoseWordChangedUnderTheSameVerseTextIsStaleBecauseTheTokenizerChanged()
    {
        var world = World_();
        var passage = ParatextPassages.Read(world.Folder).Single(each => each.Locator == "MAT 1");
        var verse = SourceApprovals.VerseFingerprints(passage)["MAT 1:1"];
        var document = new ScriptureApprovalDocument();
        // As an older tokenizer numbered the words: the verse is byte for byte the same, #2 was another word.
        document.Set("MAT 1:1#2", new(world.LampA.ToGuid(), verse, "The", "unused"));

        // Scratch and disposed, so no shared writing systems or open cache are left to load.
        using var cache = new FwDataProjectLoader().LoadPrivateCache(world.Path);
        var evaluated = Assert.Single(SourceApprovals.Evaluate(cache, document, passage));

        Assert.Equal((ApprovalState.Stale, "The word at this number changed."), (evaluated.State, evaluated.Reason));
    }
}
