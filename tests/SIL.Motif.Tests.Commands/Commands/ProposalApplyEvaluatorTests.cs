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
using SIL.Motif.Host.Assess;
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

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

/// <summary>Real-project tests pinning single-load / single-parse budgets and shared <see cref="SavedProjectRead"/>.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ProposalApplyEvaluatorSavedReadTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("proposal-apply-evaluator-saved-");

    private (TrialsTests.ProjectFixture Fixture, Guid EntryGuid, Guid SenseGuid) CreateRealProjectFixture()
    {
        Directory.CreateDirectory(_root);
        var fixture = new TrialsTests.ProjectFixture(_root);
        var entryGuid = Guid.Empty;
        var senseGuid = Guid.Empty;
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                entryGuid = entry.Guid;
                senseGuid = sense.Guid;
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
        return (fixture, entryGuid, senseGuid);
    }

    private static (TrialsTests.SavedProposal Proposal, Proposal Content) SaveFinalizedGlossProposal(
        TrialsTests.ProjectFixture fixture, Guid senseGuid)
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var opId = CanonicalId.Mint("operation/");
        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" },
            proposalId = proposalId.Value,
            operations = new[]
            {
                new
                {
                    operationId = opId.Value,
                    kind = "lexical/lexSense/setGloss",
                    target = CanonicalId.FromGuid(senseGuid).Value,
                    after = new { ws = "en", text = "updated" },
                },
            },
        });
        var content = ProposalJsonParser.Parse(proposalJson);
        var digest = IntentDigest.Compute(content);
        new ProposalRepository(fixture.Database).SaveRevision(
            new ProposalRevisionRecord(proposalId, digest, proposalJson, "proposed", null, null, null),
            TestActors.Person.Identity);
        return (new TrialsTests.SavedProposal(proposalId, proposalJson, digest), content);
    }

    [Fact]
    public void PendingApplyOfFinalizedProposalLoadsProposalOnceAndParsesDryRunOnce()
    {
        var (fixture, _, senseGuid) = CreateRealProjectFixture();
        using var fixtureScope = fixture;
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        var (proposal, _) = SaveFinalizedGlossProposal(fixture, senseGuid);
        var before = fixture.RecordPinnedAssessmentPair(proposal, "after", AssessmentKinds.Correctness);
        WriteValidScopeJson(fixture, "after", before);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"], baselineAssessmentIds: [before]);

        RepositoryReadCount reads;
        CommandOutcome<ApplyPendingResult> outcome;
        using (var scope = RepositoryReadCounters.BeginScope())
        {
            outcome = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
                fixture.Project.FullFwDataPath, proposal.Id.Value, null, TestActors.Person,
                new ApplyAttribution("Apply"), Force: false), parserPath: FakeParser.ExecutablePath);
            reads = scope.Snapshot();
        }

        // Proves the real project opened and BindTrialDryRun -> EvaluateLiveCommit -> Commit ran.
        Assert.NotEqual("project.writing-systems-unavailable", outcome.Refusal?.Code);
        Assert.NotEqual("apply.change-no-longer-fits", outcome.Refusal?.Code);
        Assert.Equal(1, reads.FinalizedProposals);
        Assert.Equal(1, reads.DryRunsParsed);
        Assert.True(reads.SavedProjectReads <= 1, $"Expected <= 1 SavedProjectRead open, saw {reads.SavedProjectReads}.");
    }

    [Fact]
    public void VerdictOnCopyLoadsFinalizedProposalOnceAndParsesDryRunOnce()
    {
        var (fixture, _, senseGuid) = CreateRealProjectFixture();
        using var fixtureScope = fixture;
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        var (proposal, _) = SaveFinalizedGlossProposal(fixture, senseGuid);
        var before = fixture.RecordPinnedAssessmentPair(proposal, "after", AssessmentKinds.Correctness);
        WriteValidScopeJson(fixture, "after", before);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"], baselineAssessmentIds: [before]);

        RepositoryReadCount reads;
        ApplyVerdict.Answer verdict;
        using (var scope = RepositoryReadCounters.BeginScope())
        {
            verdict = ApplyVerdict.Read(fixture.Project.FullFwDataPath, proposal.Id.Value, TestActors.Person,
                FakeParser.ExecutablePath);
            reads = scope.Snapshot();
        }

        Assert.Null(verdict.Unknown);
        Assert.Equal(1, reads.FinalizedProposals);
        Assert.Equal(1, reads.DryRunsParsed);
        Assert.Equal(1, reads.SavedProjectReads);
    }

    private static void WriteValidScopeJson(TrialsTests.ProjectFixture fixture, params string[] assessmentIds)
    {
        var scopeJson = ScopeCodec.Write(new StoredScope.Trial(
            "cat", ["cat"], [AssessmentKind.Correctness], null, ParserWorkLimit.Default));
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        foreach (var id in assessmentIds)
        {
            command.CommandText = "UPDATE Assessments SET ScopeJson = $scope WHERE AssessmentId = $id;";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$scope", scopeJson);
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
    }

    [Fact]
    public void MixedGuideAndGuardedSenseEvaluationSharesOneSavedProjectRead()
    {
        var (fixture, entryGuid, _) = CreateRealProjectFixture();
        using var fixtureScope = fixture;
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
