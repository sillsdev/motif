using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Pins the unified <see cref="ProposalApplyEvaluator"/> seam, single-load/single-parse budgets,
/// and shared <see cref="SavedProjectRead"/> behavior.
/// </summary>
public sealed class ProposalApplyEvaluatorTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("proposal-apply-evaluator-");

    public ProposalApplyEvaluatorTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void RequestSpecGatesPersonOnlyWhenDryRunSourceIsNotFresh()
    {
        Assert.False(new ApplyRequestSpec("p.fwdata", "id", TestActors.Person, ApplyDryRunSource.Fresh).GatesPerson);
        Assert.True(new ApplyRequestSpec("p.fwdata", "id", TestActors.Person, ApplyDryRunSource.Trial).GatesPerson);
        Assert.True(new ApplyRequestSpec("p.fwdata", "id", TestActors.Person, ApplyDryRunSource.Bound).GatesPerson);
    }

    [Fact]
    public void ApplyLoadMemoDropsRawJsonBuffersWhilePreservingContentDigest()
    {
        const string json = "{\"proposalId\":\"p1\",\"operations\":[]}";
        var bytes = Encoding.UTF8.GetBytes(json);
        var record = new ProposalRecord(CanonicalId.Mint("proposal/"), "sha256:abc", json, "proposed", null, null, null,
            ProposalJsonBytes: bytes);

        var digest = ApplyLoadMemo.ContentDigestOf(record);
        var trimmed = ApplyLoadMemo.WithoutProposalJson(record);

        Assert.NotNull(digest);
        Assert.Null(trimmed.ProposalJson);
        Assert.Null(trimmed.ProposalJsonBytes);
        Assert.Equal(record.ProposalId, trimmed.ProposalId);
        Assert.Equal(record.IntentDigest, trimmed.IntentDigest);
    }

    [Fact]
    public void PendingApplyOfFinalizedProposalLoadsProposalOnceAndParsesDryRunAtMostOnce()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "after", AssessmentKinds.Correctness);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"], baselineAssessmentIds: [before]);

        RepositoryReadCount reads;
        using (var scope = RepositoryReadCounters.BeginScope())
        {
            _ = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
                fixture.Project.FullFwDataPath, proposal.Id.Value, null, TestActors.Person,
                new ApplyAttribution("Apply"), Force: false), parserPath: FakeParser.ExecutablePath);
            reads = scope.Snapshot();
        }

        Assert.Equal(1, reads.FinalizedProposals);
        Assert.True(reads.DryRunsParsed <= 1, $"Expected <= 1 DryRun parse, saw {reads.DryRunsParsed}.");
    }

    [Fact]
    public void VerdictOnCopyLoadsFinalizedProposalOnceAndParsesDryRunAtMostOnce()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "after", AssessmentKinds.Correctness);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"], baselineAssessmentIds: [before]);

        RepositoryReadCount reads;
        using (var scope = RepositoryReadCounters.BeginScope())
        {
            _ = ApplyVerdict.Read(fixture.Project.FullFwDataPath, proposal.Id.Value, TestActors.Person,
                FakeParser.ExecutablePath);
            reads = scope.Snapshot();
        }

        Assert.Equal(1, reads.FinalizedProposals);
        Assert.True(reads.DryRunsParsed <= 1, $"Expected <= 1 DryRun parse, saw {reads.DryRunsParsed}.");
        Assert.True(reads.SavedProjectReads <= 1, $"Expected <= 1 SavedProjectRead open, saw {reads.SavedProjectReads}.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

/// <summary>Real-project test proving mixed Guide + guarded sense evaluation shares one <see cref="SavedProjectRead"/>.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ProposalApplyEvaluatorSavedReadTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("proposal-apply-evaluator-saved-");

    [Fact]
    public void MixedGuideAndGuardedSenseEvaluationSharesOneSavedProjectRead()
    {
        Directory.CreateDirectory(_root);
        using var fixture = new TrialsTests.ProjectFixture(_root);
        Guid entryGuid = Guid.Empty;
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                entryGuid = entry.Guid;
            });
            new FwDataProjectLoader().Save(cache, cache.ProjectId.Path);
            var sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
            var targetDir = Path.GetDirectoryName(fixture.Project.FullFwDataPath)!;
            File.Copy(cache.ProjectId.Path, fixture.Project.FullFwDataPath, overwrite: true);
            var sourceWs = Path.Combine(sourceDir, "WritingSystemStore");
            if (Directory.Exists(sourceWs))
            {
                var targetWs = Path.Combine(targetDir, "WritingSystemStore");
                Directory.CreateDirectory(targetWs);
                foreach (var file in Directory.EnumerateFiles(sourceWs))
                    File.Copy(file, Path.Combine(targetWs, Path.GetFileName(file)), overwrite: true);
            }
        }
        var realLocator = fixture.Project;
        var realProjectPath = fixture.Project.FullFwDataPath;

        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });

        var proposalId = CanonicalId.Mint("proposal/");
        var guideTarget = CanonicalId.Mint();
        var entryTarget = CanonicalId.FromGuid(entryGuid);
        var setNameOp = CanonicalId.Mint();
        var createSenseOp = CanonicalId.Mint();
        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string>
            {
                [CmPossibilityNameOperationKinds.SetName.Split('/')[0]] = "1.0",
                [LexEntrySensesOperationKinds.Create.Split('/')[0]] = "1.0",
            },
            proposalId = proposalId.Value,
            operations = new object[]
            {
                new
                {
                    operationId = setNameOp.Value,
                    kind = CmPossibilityNameOperationKinds.SetName,
                    target = guideTarget.Value,
                    after = new { ws = "en", text = "Guide title" },
                },
                new
                {
                    operationId = createSenseOp.Value,
                    kind = LexEntrySensesOperationKinds.Create,
                    target = entryTarget.Value,
                    after = new { senses = new[] { new { gloss = new { en = "test" } } } },
                },
            },
        });
        var content = ProposalJsonParser.Parse(proposalJson);
        var digest = IntentDigest.Compute(content);
        var proposals = new ProposalRepository(fixture.Database);
        proposals.SaveRevision(new ProposalRevisionRecord(proposalId, digest, proposalJson, "proposed", null, null, null),
            TestActors.Person.Identity);
        var saved = new TrialsTests.SavedProposal(proposalId, proposalJson, digest);
        var before = fixture.RecordPinnedAssessmentPair(saved, "after", AssessmentKinds.Coverage);
        var effects = new[]
        {
            new ExpectedEffect(guideTarget, SnapshotFields.CmPossibilityName,
                new Dictionary<string, string>(), new Dictionary<string, string> { ["en"] = "Guide title" }),
            new ExpectedEffect(entryTarget, SnapshotFields.LexEntrySenses,
                new Dictionary<string, string>(), new Dictionary<string, string> { ["en"] = "test" }),
        };
        var jobId = fixture.CreateJob(proposalJson, "2026-09-24T11:00:00Z", "trial", ["after"],
            effects: effects, baselineAssessmentIds: [before]);
        var published = PublishedDryRunCodec.ReadPublished(new JobRepository(fixture.Database).Get(jobId)!.DryRunJson!);
        proposals.SetAnchor(proposalId, PublishedDryRunCodec.WriteAnchor(published.Anchor));

        var record = proposals.Get(proposalId);
        var manifest = ProposalRecordMapping.ToManifest(record);
        var config = new ProjectConfiguration(
            [new AssessmentScopeConfiguration("default", "all wordforms", "pangloss", [], TimeSpan.FromSeconds(1))], false,
            reviewWordSets: [new("gold", "Gold", "regression", null, "gold.jsonl")], gateWordSets: ["gold"]);

        RepositoryReadCount reads;
        using (var scope = RepositoryReadCounters.BeginScope())
        {
            _ = ProposalApplyEvaluator.Evaluate(
                fixture.Database,
                realLocator,
                new ApplyRequestSpec(realProjectPath, proposalId.Value, TestActors.Agent,
                    ApplyDryRunSource.Trial, ParserPath: FakeParser.ExecutablePath),
                ApplyInspectionDepth.ReadinessOnly,
                preloaded: new ApplyPreloaded(Record: record, Envelope: content, Manifest: manifest,
                    Configuration: config));
            reads = scope.Snapshot();
        }

        Assert.Equal(1, reads.SavedProjectReads);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
