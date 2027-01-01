using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary><c>motif_proposal_trial</c> takes the declarations of <c>proposal trial --refresh-report</c> under the same rules.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ProposalTrialDeclarationParityTests(PristineProjectFixture pristine)
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private const string Proposal = "AAAAAAAAQACAAAAAAAAAAQ";

    [Fact]
    public async Task ADeclarationOverMcpIsRecordedUnderTheMcpCaller()
    {
        var projectPath = pristine.CopyProjectFile();
        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        var locator = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var key = ProjectWorkspaceKey.Compute(locator);
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(key, projectPath, DateTimeOffset.UtcNow);
        RecordCappedTrial(projectPath, key);
        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var tool = AgentTools.All.Single(item => item.Name == "motif_proposal_trial");
        var file = Path.Combine(Path.GetDirectoryName(projectPath)!, "capped.txt");
        File.WriteAllText(file, "beta\n");
        var arguments = new JsonObject { ["proposal_id"] = Proposal, ["project"] = projectPath, ["refresh_report"] = true, ["expect_capped"] = file };

        var outcome = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);

        Assert.Null(outcome.Refusal);
        using var database = ProjectMotifDatabase.Open(projectPath);
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(key, Proposal));
        var declared = Assert.Single(Assert.IsType<AvailableTrialResult>(read.Value).Report.LaterDeclarations!);
        Assert.Equal(TestActors.Mcp.Identity, declared.DeclaredBy);
        Assert.Equal(["beta"], declared.Lines);
    }

    /// <summary>A finished Trial of one word that stopped at the work limit, with no report yet.</summary>
    private static void RecordCappedTrial(string projectPath, string key, string text = "beta")
    {
        using var database = ProjectMotifDatabase.Open(projectPath);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId,CurrentIntentDigest,Status) VALUES ($id,'intent','proposed');";
            command.Parameters.AddWithValue("$id", Proposal);
            command.ExecuteNonQuery();
        }
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("00000000-0000-0000-0000-000000000001", digest, "1", "2026-01-01T00:00:00Z", digest);
        var inputs = new FrozenReviewInputs(key, Proposal, "scope", "manifest", null, [], [],
            [new ReviewPlannedCase("beta", "beta", text, "ws", null, [], [])]);
        var reference = ReviewInputArtifacts.Store(database,
            new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new
        { contractVersions = new Dictionary<string, string>(), proposalId = Proposal, operations = Array.Empty<object>() });
        var analysis = new ParseAnalysis([new ParseMorph("11111111-1111-1111-1111-111111111111",
            "33333333-3333-3333-3333-333333333333", null, null)]);
        var word = new ParseWordEvidence("pangloss.parse-analysis", 0, text, 0, false, false, false, [analysis], []);
        var after = word with { Capped = true };
        var assessment = "assessment/" + Guid.NewGuid().ToString("N");
        new AssessmentRepository(database).Record(new NewAssessmentRecord(assessment, null, null, "pangloss", "Coverage", "{}",
            "scope", new AssessmentSubject.Words(Selection.Create("scope", [text]), "none", "1"),
            JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
            new AssessmentRecordMaterial.Words([new AssessedWord(text, "capped", []) { Morphology = after }], null)));
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
        {
            Build = TrialBuildCheck.Running(null),
            ReviewBeforePartial = TrialReviewEvidence.StoreBefore(database, [new TrialReviewObservation("beta", text, "analysed", word)]),
        };
        var jobs = new JobRepository(database);
        var job = jobs.Create("declare-" + Guid.NewGuid().ToString("N"), key, "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        jobs.Transition(jobs.Transition(job.JobId, JobStatus.Running).JobId, JobStatus.Completed, JsonSerializer.Serialize(new
        {
            build = input.Build,
            baselineToken = baseline,
            assessmentIds = Array.Empty<string>(),
            allWords = false,
            droppedGrammar = new DroppedGrammar([], 0),
            reviewAfter = new[] { new ReviewAfterPartition("ws", ["beta"], [assessment]) },
        }, MotifJson.CreateOptions()));
    }

    [Fact]
    public async Task ThePageOverMcpWritesItsWordsAsTheyAre()
    {
        var projectPath = pristine.CopyProjectFile();
        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath)));
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(key, projectPath, DateTimeOffset.UtcNow);
        var text = new string('\u0915', 24);
        RecordCappedTrial(projectPath, key, text);
        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);

        var response = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
            "motif_proposal_trial", new Dictionary<string, JsonElement>
            {
                ["proposal_id"] = JsonSerializer.SerializeToElement(Proposal),
                ["project"] = JsonSerializer.SerializeToElement(projectPath),
                ["refresh_report"] = JsonSerializer.SerializeToElement(true),
            }, CancellationToken.None);

        var content = Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(response.Content[0]).Text;
        var envelope = content.Split("\nNext: ")[0];
        Assert.Contains("\"page\"", envelope);
        Assert.Contains(text, envelope);
        var bytes = Encoding.UTF8.GetByteCount(JsonNode.Parse(envelope)!["result"]!.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Assert.True(bytes <= 8192, $"motif_proposal_trial: the summary is {bytes} bytes, over 8192.");
    }

    [Theory]
    [InlineData(false, "expect_capped")]
    [InlineData(true, "expect_capped")]
    [InlineData(true, "expect_gold_doubled")]
    public async Task ARefusedDeclarationReadsAsItDoesInTheSharedCommand(bool refresh, string argument)
    {
        var projectPath = pristine.CopyProjectFile();
        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(ProjectWorkspaceKey.Compute(
                new SIL.Motif.Contract.Projects.ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath))),
                projectPath, DateTimeOffset.UtcNow);
        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var tool = AgentTools.All.Single(item => item.Name == "motif_proposal_trial");
        var missing = Path.Combine(Path.GetDirectoryName(projectPath)!, "absent.txt");
        var arguments = new JsonObject { ["proposal_id"] = Proposal, ["project"] = projectPath, ["refresh_report"] = refresh, [argument] = missing };

        var outcome = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);

        var request = new ProposalTrialRequest(projectPath, Proposal, RefreshReport: refresh,
            ExpectCapped: argument == "expect_capped" ? missing : null,
            ExpectGoldDoubled: argument == "expect_gold_doubled" ? missing : null);
        var shared = ProposalTrialReads.Run(request, TestActors.Mcp);
        Assert.False(shared.Succeeded);
        Assert.Contains(refresh ? "--" + argument.Replace('_', '-') : "--refresh-report", shared.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal((shared.Refusal.Code, shared.Refusal.Message), (outcome.Refusal?.Code, outcome.Refusal?.Message));
    }

    [Fact]
    public async Task ExpectSplitListedWithReasonRecordsUnderMcpAndBlankReasonRefusesEqually()
    {
        var projectPath = pristine.CopyProjectFile();
        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        var locator = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var key = ProjectWorkspaceKey.Compute(locator);
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(key, projectPath, DateTimeOffset.UtcNow);
        RecordCappedTrial(projectPath, key);
        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var tool = AgentTools.All.Single(item => item.Name == "motif_proposal_trial");

        var blankArgs = new JsonObject
        {
            ["proposal_id"] = Proposal, ["project"] = projectPath, ["refresh_report"] = true, ["expect_split_listed"] = "   ",
        };
        var blankOutcome = await tool.Run(context, new ToolArgs(blankArgs, tool.ArgumentNames), CancellationToken.None);
        var sharedBlank = ProposalTrialReads.Run(
            new ProposalTrialRequest(projectPath, Proposal, RefreshReport: true, ExpectSplitListed: "   "), TestActors.Mcp);
        Assert.False(sharedBlank.Succeeded);
        Assert.Equal((sharedBlank.Refusal!.Code, sharedBlank.Refusal.Message), (blankOutcome.Refusal?.Code, blankOutcome.Refusal?.Message));

        var okArgs = new JsonObject
        {
            ["proposal_id"] = Proposal, ["project"] = projectPath, ["refresh_report"] = true,
            ["expect_split_listed"] = "compounds intentionally split",
        };
        var okOutcome = await tool.Run(context, new ToolArgs(okArgs, tool.ArgumentNames), CancellationToken.None);
        Assert.Null(okOutcome.Refusal);
        using var database = ProjectMotifDatabase.Open(projectPath);
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(key, Proposal));
        var declared = Assert.Single(Assert.IsType<AvailableTrialResult>(read.Value).Report.LaterDeclarations!);
        Assert.Equal(TrialDeclarationKinds.ExpectedSplitListed, declared.Kind);
        Assert.Equal(TestActors.Mcp.Identity, declared.DeclaredBy);
        Assert.Equal(["compounds intentionally split"], declared.Lines);
    }

    [Fact]
    public async Task MotifTrialRefusesBlankExpectSplitListedReason()
    {
        var projectPath = pristine.CopyProjectFile();
        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        var locator = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var key = ProjectWorkspaceKey.Compute(locator);
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(key, projectPath, DateTimeOffset.UtcNow);
        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var tool = AgentTools.All.Single(item => item.Name == "motif_trial");
        var arguments = new JsonObject
        {
            ["proposal"] = Proposal, ["project"] = projectPath, ["expect_split_listed"] = "   ",
        };

        var outcome = await tool.Run(context, new ToolArgs(arguments, tool.ArgumentNames), CancellationToken.None);

        Assert.NotNull(outcome.Refusal);
        Assert.Equal("tool.invalid-argument", outcome.Refusal!.Code);
        Assert.Contains("expect_split_listed", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MeaningLossesAppearUnderChangesOverMcpWithinBudgetWithoutHoldingGate()
    {
        string entryId = "", senseId = "", analWs = "", projectPath;
        using (var cache = pristine.NewScratch())
        {
            analWs = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("about, right", cache.DefaultAnalWs));
                var ex = cache.ServiceLocator.GetInstance<ILexExampleSentenceFactory>().Create();
                sense.ExamplesOS.Add(ex);
                ex.Example.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("hakmcp", cache.DefaultVernWs));
                entryId = CanonicalId.FromGuid(entry.Guid).Value;
                senseId = CanonicalId.FromGuid(sense.Guid).Value;
            });
            new FwDataProjectLoader().SavePrivate(cache);
            projectPath = cache.ProjectId.Path;
        }

        using var privateRoot = PrivateManagedRoot.UseTemporary("SIL.Motif.Tests.ReadTools");
        var managedRoot = RunnerOptions.ResolveRoot();
        var locator = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var key = ProjectWorkspaceKey.Compute(locator);
        using (var machine = MachineDatabase.Open(managedRoot))
            new KnownProjectRegistry(machine).Record(key, projectPath, DateTimeOffset.UtcNow);

        using (var database = ProjectMotifDatabase.Open(projectPath))
        {
            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" },
                proposalId = Proposal,
                operations = new[]
                {
                    new
                    {
                        operationId = CanonicalId.Mint("op/").Value,
                        kind = "lexical/lexSense/setGloss",
                        entityId = senseId,
                        target = senseId,
                        after = new { ws = analWs, text = "right" },
                    },
                },
            }, MotifJson.CreateOptions());
            var intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId,CurrentIntentDigest,Status) VALUES ($id,$digest,'proposed');";
                command.Parameters.AddWithValue("$id", Proposal);
                command.Parameters.AddWithValue("$digest", intentDigest);
                command.ExecuteNonQuery();
            }
            var effects = new[]
            {
                new ExpectedEffect(CanonicalId.Parse(senseId), SnapshotFields.LexSenseGloss,
                    new Dictionary<string, string> { [analWs] = "about, right" },
                    new Dictionary<string, string> { [analWs] = "right" }),
            };
            var anchor = new BoundDryRunAnchor(intentDigest, "sha256:fp", "sha256:ef", "1.0", "1.0", "v1", "2026-01-01T00:00:00Z");
            var dryRunJson = PublishedDryRunCodec.WritePublished(new DryRun(intentDigest, "note", effects, "sha256:ef", anchor));
            var digest = "sha256:" + new string('b', 64);
            var baseline = new BaselineToken(locator.FieldWorksProjectIdentity, digest, "1", "2026-01-01T00:00:00Z", digest);
            var inputs = new FrozenReviewInputs(key, Proposal, "scope", "manifest", null, [], [],
                [new ReviewPlannedCase("hakmcp", "hakmcp", "hakmcp", "ws", null, [], [])]);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline, BaselineFile = projectPath });
            var sig = new ReadingSignature([new ReadingMorpheme(entryId, senseId, [], ReadingSenseStatus.Resolved, null, null, null, true, null, [])]);
            var ev = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "hakmcp", 0, false, false, false,
                [new ParseAnalysis([new ParseMorph(null, null, null, null)]) { Signature = sig, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] }], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            var beforeAssessment = "assessment/" + Guid.NewGuid().ToString("N");
            var afterAssessment = "assessment/" + Guid.NewGuid().ToString("N");
            var assessments = new AssessmentRepository(database);
            assessments.Record(new NewAssessmentRecord(beforeAssessment, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(Selection.Create("scope", ["hakmcp"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([new AssessedWord("hakmcp", "analysed", []) { Morphology = ev }], null)));
            assessments.Record(new NewAssessmentRecord(afterAssessment, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(Selection.Create("scope", ["hakmcp"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([new AssessedWord("hakmcp", "analysed", []) { Morphology = ev }], null)));
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                Build = TrialBuildCheck.Running(null),
                ReviewBaselines = [new ReviewBaselinePartition("ws", ["hakmcp"], [beforeAssessment])],
            };
            var jobs = new JobRepository(database);
            var job = jobs.Create("ml-" + Guid.NewGuid().ToString("N"), key, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
            jobs.Transition(jobs.Transition(job.JobId, JobStatus.Running).JobId, JobStatus.Completed, JsonSerializer.Serialize(new
            {
                build = input.Build,
                baselineToken = baseline,
                assessmentIds = new[] { afterAssessment },
                allWords = false,
                droppedGrammar = new DroppedGrammar([], 0),
                reviewAfter = new[] { new ReviewAfterPartition("ws", ["hakmcp"], [afterAssessment]) },
            }, MotifJson.CreateOptions()));
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE JobPayloads SET DryRunJson = $dryrun WHERE JobId = $id; UPDATE Jobs SET DryRunPublished = 1 WHERE JobId = $id;";
                command.Parameters.AddWithValue("$dryrun", dryRunJson);
                command.Parameters.AddWithValue("$id", job.JobId);
                command.ExecuteNonQuery();
            }
            await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(job.JobId), CancellationToken.None);
        }

        var context = new ServerContext(projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)),
            new ActivityLog(), ToolProfile.Builtin, TextWriter.Null).ForActor(TestActors.Mcp);
        var response = await MotifMcpServer.CallAsync(context, MotifMcpServer.Expose(ToolProfile.Load("full")),
            "motif_proposal_trial", new Dictionary<string, JsonElement>
            {
                ["proposal_id"] = JsonSerializer.SerializeToElement(Proposal),
                ["project"] = JsonSerializer.SerializeToElement(projectPath),
            }, CancellationToken.None);

        var content = Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(response.Content[0]).Text;
        var envelope = content.Split("\nNext: ")[0];
        var result = JsonNode.Parse(envelope)!["result"]!;
        Assert.Equal("green", (string)result["gate"]!["state"]!);
        var page = result["page"]!;
        var decisions = string.Join("\n", page["decisions"]!.AsArray().Select(n => n!.ToJsonString()));
        Assert.DoesNotContain("hakmcp", decisions, StringComparison.Ordinal);
        Assert.DoesNotContain("gloss", decisions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("meaning", decisions, StringComparison.OrdinalIgnoreCase);
        var changes = string.Join("\n", page["changes"]!.AsArray().Select(n => (string)n!));
        Assert.Contains("Sense gloss dropped (\"about\")", changes, StringComparison.Ordinal);
        Assert.Contains("hakmcp", changes, StringComparison.Ordinal);
        Assert.Contains("dictionary examples", changes, StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetByteCount(result.ToJsonString());
        Assert.True(bytes <= 8192, $"motif_proposal_trial: the summary is {bytes} bytes, over 8192.");
    }
}
