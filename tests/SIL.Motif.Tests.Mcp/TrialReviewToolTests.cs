using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Mcp;
using SIL.Motif.Worker.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class TrialReviewToolTests
{
    [Fact]
    public async Task ResumeRejectsNewScopeInputsBeforeStartingRunner()
    {
        var tool = AgentTools.All.Single(item => item.Name == "motif_trial");
        var args = new ToolArgs(new JsonObject { ["proposal"] = "proposal/one", ["job"] = "job/one",
            ["scope"] = "all" }, tool.ArgumentNames);
        var outcome = await tool.Run(null!, args, CancellationToken.None);
        Assert.Equal("tool.invalid-argument", outcome.Refusal!.Code);
    }

    [Fact]
    public async Task ResumeRejectsNewGainTargetsBeforeStartingRunner()
    {
        var tool = AgentTools.All.Single(item => item.Name == "motif_trial");
        var args = new ToolArgs(new JsonObject { ["proposal"] = "proposal/one", ["job"] = "job/one",
            ["expect_gain"] = new JsonArray("word") }, tool.ArgumentNames);
        var outcome = await tool.Run(null!, args, CancellationToken.None);
        Assert.Equal("tool.invalid-argument", outcome.Refusal!.Code);
    }

    [Fact]
    public void TheTrialAnswerNamesTheChangedWord()
    {
        var root = MachineScope.UniqueScratch("motif-changed-");
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var fixture = new SqliteProjectFixture();
            const string job = "job/changed";
            var proposal = "";
            var key = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
            {
                proposal = ProposalCompareExports.AddTrial(database, located,
                    [new ProposalCompareExports.FormSpec("replaced", [], [])
                        { BeforeSignatures = [Complete(3)], AfterSignatures = [Complete(4)] }], jobId: job);
                ProposalCompareExports.RecordCurrentBaseline(database, located);
                return CommandOutcome<string>.Success(ProjectWorkspaceKey.Compute(located));
            }).Value!;
            var managedRoot = RunnerOptions.ResolveRoot();
            using (var machine = MachineDatabase.Open(managedRoot))
                new KnownProjectRegistry(machine).Record(key, fixture.Project, DateTimeOffset.UtcNow);
            var context = new ServerContext(fixture.Project, MotifProductVersion.CurrentText,
                new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)), new ActivityLog(),
                ToolProfile.Load("full"), TextWriter.Null).ForActor(TestActors.Mcp);

            var answer = TrialReviewTools.ReadJob(context, proposal, job, TimeSpan.FromSeconds(30));

            Assert.Null(answer.Refusal);
            var words = answer.Value!["top"]!["changed"]?["words"]?.AsArray();
            Assert.True(words is [var word] && (string?)word == "replaced", answer.Value!.ToJsonString());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void TheTrialAnswerSaysApplyWillRefuseAWordStoppedOnBothSides()
    {
        var root = MachineScope.UniqueScratch("motif-stopped-");
        Directory.CreateDirectory(root);
        try
        {
            using var managed = PrivateManagedRoot.Use(root);
            using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
                { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
            using var fixture = new SqliteProjectFixture();
            const string job = "job/stopped";
            var proposal = "";
            var key = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
            {
                proposal = ProposalCompareExports.AddTrial(database, located,
                    [new ProposalCompareExports.FormSpec("slow", [], []) { Rows = (Capped("slow"), Capped("slow")) }],
                    jobId: job, forApply: true);
                ProposalCompareExports.RecordCurrentBaseline(database, located);
                // Apply weighs a Trial's words only once a Dry Run is bound to the Proposal.
                var repository = new ProposalRepository(database);
                var (record, _) = repository.GetFinalized(CanonicalId.Parse(proposal));
                var digest = "sha256:" + new string('e', 64);
                repository.SetAnchor(CanonicalId.Parse(proposal), PublishedDryRunCodec.WriteAnchor(
                    new BoundDryRunAnchor(record.IntentDigest!, digest, digest, "1", "1", "1", "2026-01-01T00:00:00Z")));
                return CommandOutcome<string>.Success(ProjectWorkspaceKey.Compute(located));
            }).Value!;
            var managedRoot = RunnerOptions.ResolveRoot();
            using (var machine = MachineDatabase.Open(managedRoot))
                new KnownProjectRegistry(machine).Record(key, fixture.Project, DateTimeOffset.UtcNow);
            var context = new ServerContext(fixture.Project, MotifProductVersion.CurrentText,
                new NoRunnerLauncher(new JobRunnerLaunchOptions(managedRoot, null)), new ActivityLog(),
                ToolProfile.Load("full"), TextWriter.Null).ForActor(TestActors.Mcp);

            var answer = TrialReviewTools.ReadJob(context, proposal, job, TimeSpan.FromSeconds(30));

            Assert.Null(answer.Refusal);
            var line = (string?)answer.Value!["applyWillRefuse"];
            Assert.True(line?.Contains(" " + proposal + " --refresh-report --expect-capped <file>", StringComparison.Ordinal),
                answer.Value!.ToJsonString());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static AssessedWord Capped(string word)
    {
        var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 1, true, false, false, [], []);
        return new AssessedWord(word, "capped", [])
        {
            Morphology = evidence, IsIncomplete = true, Correctness = MorphologyCorrectness.Compare(evidence, []),
        };
    }

    // The numbered Readings of the fixture name no analysis or allomorph, so a Trial cannot compare them.
    private static ReadingSignature Complete(int number)
    {
        string Id(int part) => CanonicalId.FromGuid(new Guid(number, (short)part, 0, new byte[8])).Value;
        return new([new ReadingMorpheme(Id(1), Id(2), [], ReadingSenseStatus.Resolved, Id(3), Id(4), null, true, null, [])]);
    }

    [Fact]
    public void TheTrialToolTakesExpectGainAsTheTrialRequestsExpectedGain()
    {
        var tool = AgentTools.All.Single(item => item.Name == "motif_trial");
        Assert.Contains("expect_gain", tool.ArgumentNames);
        Assert.Equal("expect_gain", tool.FieldNames!["ExpectedGain"]);
        var exposed = MotifMcpServer.Expose(ToolProfile.Builtin).Single(item => item.Tool.Name == "motif_trial");
        var property = exposed.Tool.InputSchema["properties"]!.AsObject()["expect_gain"]!.AsObject();
        Assert.Equal("array", property["type"]!.GetValue<string>());
        Assert.Contains("gainTargets", property["description"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("motif_trial", "matches")]
    [InlineData("motif_dry_run", "matches")]
    [InlineData("motif_trial", "kind")]
    [InlineData("motif_trial", "proposal")]
    [InlineData("motif_trial", "project")]
    [InlineData("motif_dry_run", "kind")]
    [InlineData("motif_dry_run", "proposal")]
    [InlineData("motif_dry_run", "project")]
    public async Task ResumedWaitRefusesMismatchedJobsAndReportsOnlyTheValidatedJobsCancellation(string tool, string mismatch)
    {
        var root = MachineScope.Scratch(nameof(TrialReviewToolTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "project.fwdata");
        try
        {
            File.WriteAllText(path, "");
            var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
            var runner = new CountingRunner(root);
            var context = new ServerContext(path, version, runner, new ActivityLog(), ToolProfile.Builtin,
                TextWriter.Null);
            var proposal = CanonicalId.Mint("proposal/").Value;
            const string jobId = "job/resume";
            var expectedKind = tool == "motif_trial" ? "trial" : "dry-run";
            var kind = mismatch == "kind" ? "baseline-refresh" : expectedKind;
            var ownedProposal = mismatch == "proposal" ? CanonicalId.Mint("proposal/").Value : proposal;
            var proposalJson = JsonSerializer.Serialize(new { proposalId = ownedProposal, contractVersions = new JsonObject(), operations = Array.Empty<object>() });
            Assert.True(ProjectStoreCommand.Run(path, version, (database, project) =>
            {
                var key = mismatch == "project" ? "a-different-project" : ProjectWorkspaceKey.Compute(project);
                var input = kind switch
                {
                    "trial" => JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null), MotifJson.CreateOptions()),
                    "dry-run" => JsonSerializer.Serialize(new DryRunJobInput(DryRunJobInput.CurrentSchemaVersion,
                        ProposalRevisionReference.Of(FrozenProposalRevision.Create(proposalJson)), [], null),
                        MotifJson.CreateOptions()),
                    _ => "{}",
                };
                new JobRepository(database).Create(jobId, key, kind, input, JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
                return CommandOutcome<string>.Success(jobId);
            }).Succeeded);
            var args = new JsonObject { ["proposal"] = proposal, ["job"] = jobId };
            var entry = AgentTools.All.Single(entry => entry.Name == tool);

            var outcome = await entry.Run(context, new ToolArgs(args, entry.ArgumentNames), CancellationToken.None);

            var status = ProjectStoreCommand.ReadExisting(path, CommandOutcome<string>.Success("missing"),
                (database, _) => CommandOutcome<string>.Success(new JobRepository(database).Get(jobId)!.Status.ToString()));
            if (mismatch != "matches")
            {
                Assert.Equal("job.wait-identity-mismatch", outcome.Refusal?.Code);
                Assert.Equal(0, runner.Starts);
                Assert.Equal(JobStatus.Queued.ToString(), status.Value);
                return;
            }

            // An earlier job that has not ended is reported at once: no runner is started and it is left queued.
            Assert.Null(outcome.Refusal);
            Assert.Equal(jobId, outcome.Value!["job"]!.GetValue<string>());
            Assert.Equal("queued", outcome.Value!["status"]!.GetValue<string>());
            Assert.Contains("Call " + tool + " again", outcome.Next);
            Assert.Equal(0, runner.Starts);
            Assert.Equal(JobStatus.Queued.ToString(), status.Value);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AReleasedJobOfAnAppliedProposalIsAnsweredAsApplied()
    {
        var root = MachineScope.Scratch(nameof(TrialReviewToolTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "project.fwdata");
        try
        {
            File.WriteAllText(path, "");
            var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
            var context = new ServerContext(path, version, new CountingRunner(root), new ActivityLog(), ToolProfile.Builtin,
                TextWriter.Null);
            var proposal = CanonicalId.Mint("proposal/").Value;
            Assert.True(ProjectStoreCommand.Run(path, version,
                (_, _) => CommandOutcome<string>.Success(proposal)).Succeeded);
            using (var store = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.ChangeExtension(path, ".motif.db")};Pooling=False"))
            {
                store.Open();
                using var command = store.CreateCommand();
                command.CommandText = "INSERT INTO Proposals (ProposalId, Status) VALUES ($id, 'applied');";
                command.Parameters.AddWithValue("$id", proposal);
                command.ExecuteNonQuery();
            }
            var args = new JsonObject { ["proposal"] = proposal, ["job"] = "job/released" };
            var entry = AgentTools.All.Single(entry => entry.Name == "motif_trial");

            var outcome = await entry.Run(context, new ToolArgs(args, entry.ArgumentNames), CancellationToken.None);

            Assert.Equal("proposal.already-applied", outcome.Refusal?.Code);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class CountingRunner(string root) : IJobRunnerLauncher
    {
        public JobRunnerLaunchOptions Options { get; } = new(root, null);
        public int Starts { get; private set; }
        public void Start(string projectPath, Action<string>? reportWarning = null) => Starts++;
    }

    [Fact]
    public void TrialSchemaDoesNotExposeApply()
    {
        var tool = AgentTools.All.Single(item => item.Name == "motif_trial");
        var schema = tool.InputSchema.ToJsonString();
        Assert.DoesNotContain("apply", schema, StringComparison.OrdinalIgnoreCase);
    }
}
