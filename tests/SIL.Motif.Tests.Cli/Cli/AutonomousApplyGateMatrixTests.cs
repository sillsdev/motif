using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Full 16-case Autonomous Apply gate-refusal matrix exercised against a SQLite-only <see cref="SqliteProjectFixture"/>
/// and <see cref="AutonomousTrialGate.Check"/> directly without booting <c>LcmCache</c> or running a dry-run.
/// Three representative end-to-end <c>.fwdata</c> cases stay in <see cref="ApplyPromotionGatingAndSweepTests"/>.
/// </summary>
public sealed class AutonomousApplyGateMatrixTests
{
    private const string ProductVersion = "1.0";

    [Theory]
    [InlineData("missing-report")]
    [InlineData("undeclared-scope")]
    [InlineData("omitted-required")]
    [InlineData("changed-policy")]
    [InlineData("changed-gold-list")]
    [InlineData("legacy")]
    [InlineData("loss")]
    [InlineData("partial-expected")]
    [InlineData("unmeasured")]
    [InlineData("old-revision")]
    [InlineData("old-baseline")]
    [InlineData("failed-latest")]
    [InlineData("cancelled-latest")]
    [InlineData("parser-changed")]
    [InlineData("parser-missing")]
    [InlineData("pending-latest")]
    public void AutonomousApplyRequiresTheGateTrialsCurrentGreenGate(string scenario)
    {
        using var fixture = new SqliteProjectFixture();
        var fwDataPath = fixture.Project;
        using var parser = StandInParserWhenAbsent(fwDataPath);
        WriteGateConfiguration(fwDataPath);
        var project = new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath));
        var key = ProjectWorkspaceKey.Compute(project);
        var proposalId = SeedProposalAndBaseline(fwDataPath, project, key);

        if (scenario != "missing-report")
        {
            RecordGate(fwDataPath, project, key, proposalId, "green");
            RecordGate(fwDataPath, project, key, proposalId, scenario);
        }

        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposals = new ProposalRepository(database);
        var proposal = proposals.Get(CanonicalId.Parse(proposalId));
        var refusal = AutonomousTrialGate.Check(database, project, proposal, out _);

        Assert.NotNull(refusal);
        Assert.Equal("apply.trial-gate", refusal!.Code);
        Assert.Contains("Trial", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--expect-loss", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", proposals.Get(CanonicalId.Parse(proposalId)).Status);
        if (scenario is "failed-latest" or "cancelled-latest" or "pending-latest")
        {
            var latest = TrialReviewReads.ReadStored(fwDataPath, new ReviewReadRequest("project", proposalId, Latest: true));
            Assert.Equal(refusal.Facts["jobId"], Assert.IsType<TrialJobResult>(latest.Value).JobId);
        }
    }

    [Theory]
    [InlineData("first-inventory", true)]
    [InlineData("inventory-lost", false)]
    [InlineData("inventory-both", false)]
    public void AutonomousApplyMeasuresWordsTheInventoryRejected(string scenario, bool allowed)
    {
        using var fixture = new SqliteProjectFixture();
        var fwDataPath = fixture.Project;
        using var parser = StandInParserWhenAbsent(fwDataPath);
        WriteGateConfiguration(fwDataPath);
        var project = new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath));
        var key = ProjectWorkspaceKey.Compute(project);
        // A green verdict needs the digest a real Trial pins, not this fixture's stand-in.
        var proposalId = SeedProposalAndBaseline(fwDataPath, project, key, realIntent: true);
        RecordGate(fwDataPath, project, key, proposalId, scenario);

        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var refusal = AutonomousTrialGate.Check(database, project, proposal, out _);

        Assert.True((allowed ? null : "apply.trial-gate") == refusal?.Code, refusal?.Message);
    }

    [Theory]
    [InlineData("current", "apply.trial-gate")]
    [InlineData("other-sha", "apply.trial-build-differs")]
    [InlineData("other-pangloss", "apply.trial-build-differs")]
    [InlineData("queued-only", "apply.trial-build-differs")]
    public void AutonomousApplyIsRefusedATrialAnotherBuildMade(string build, string code)
    {
        using var fixture = new SqliteProjectFixture();
        var fwDataPath = fixture.Project;
        using var parser = StandInParserWhenAbsent(fwDataPath);
        WriteGateConfiguration(fwDataPath);
        var project = new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath));
        var key = ProjectWorkspaceKey.Compute(project);
        var proposalId = SeedProposalAndBaseline(fwDataPath, project, key);
        RecordGate(fwDataPath, project, key, proposalId, "green", build);

        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        // The rule autonomous Apply meets in ApplyAdmission, as the CLI and MCP doors run it.
        var refusal = ApplyAdmission.Check(new ApplyAdmissionContext(database, project, proposal.ProposalId, () => [],
            TestActors.Agent, Record: proposal, Attribution: new SIL.Motif.Contract.Requests.ApplyAttribution()),
            ApplyAdmissionPhase.Attributed);

        Assert.Equal(code, refusal?.Code);
        // This fixture's digests are stand-ins, so its own build's Trial is refused by the gate, past the build check.
        if (build == "current") return;
        Assert.Contains("Run the Trial again on this build: motif trial --project", refusal!.Message, StringComparison.Ordinal);
        Assert.Contains(proposalId, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("this build is " + TrialBuildCheck.Running(null).Describe(), refusal.Message, StringComparison.Ordinal);
    }

    private static string SeedProposalAndBaseline(string fwDataPath, ProjectLocator project, string key, bool realIntent = false)
    {
        var proposalId = CanonicalId.Mint();
        // A target-less operation keeps AutonomousTrialGate.ExemptOperations from touching .fwdata.
        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string> { ["lexical"] = ProductVersion },
            proposalId = proposalId.Value,
            operations = new[]
            {
                new
                {
                    operationId = CanonicalId.Mint().Value,
                    kind = "lexical/entry/create",
                    entityId = CanonicalId.Mint().Value,
                    after = new { },
                }
            },
        }, MotifJson.CreateOptions());
        var intentDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(proposalJson)));
        if (realIntent) intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
        var baseline = new BaselineToken(
            "00000000-0000-0000-0000-000000000001",
            "sha256:" + new string('1', 64),
            "1",
            "2026-01-01T00:00:00Z",
            "sha256:" + new string('2', 64));

        using var database = ProjectMotifDatabase.Open(fwDataPath);
        new BaselineRepository(database).Record(
            key,
            new BaselinePublication(Path.GetDirectoryName(fwDataPath)!, fwDataPath, baseline),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            TestTextWords.Empty);
        var proposals = new ProposalRepository(database);
        proposals.CreateDraft("autonomous-gate", proposalId, proposalJson, "person");
        proposals.Finalize("autonomous-gate", intentDigest, proposalJson, "Gate test");
        proposals.SetStatus(proposalId, "proposed", null);
        return proposalId.Value;
    }

    private static void WriteGateConfiguration(string fwDataPath)
    {
        File.WriteAllText(Path.ChangeExtension(fwDataPath, ".motif.toml"),
            "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        var rows = new[] { "alpha", "beta" }.Select(word => JsonSerializer.Serialize(new
        {
            caseId = "case-" + word, word, writingSystemId = "ws", source = new { citation = "Gold list" },
            expectationRefs = Array.Empty<string>(),
        }));
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(fwDataPath)!, "gold.jsonl"),
            new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }.Concat(rows));
    }

    private static void RecordGate(string fwDataPath, ProjectLocator project, string key, string proposalId, string scenario, string build = "current")
    {
        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var proposalJson = scenario == "old-revision"
            ? JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId, operations = Array.Empty<object>() })
            : proposal.ProposalJson!;
        var saved = new BaselineRepository(database).GetCurrent(key)!;
        var baseline = saved.Token;
        if (scenario == "old-baseline")
            baseline = new BaselineToken(baseline.ProjectIdentity,
                "sha256:" + new string('f', 64), baseline.ProjectionVersion, baseline.CapturedUtc, baseline.BundleDigest);
        string[] words = ["alpha", "beta"];
        var configuration = new ProjectConfigurationReader().Read(project);
        var manifest = ReviewWordSetManifestReader.Read(Path.Combine(Path.GetDirectoryName(fwDataPath)!, "gold.jsonl"), "regression");
        var inputs = new FrozenReviewInputs(key, proposalId, "scope", "manifest", null,
            [new ReviewSetBinding("gold", "Gold", "regression", "members", "expectations", manifest.SourceDigest, [])], [],
            words.Select(word => new ReviewPlannedCase("case-" + word, "key-" + word, word, "ws", null,
                [new ReviewMembership("gold", "case-" + word, "regression", 1, null, null, [])], [])).ToArray());
        inputs = inputs with { DeclaredGate = DeclaredTrialGatePolicy.Capture(configuration, inputs) };
        if (scenario == "undeclared-scope") inputs = inputs with { DeclaredGate = null };
        if (scenario == "omitted-required") inputs = inputs with
        {
            Sets = [],
            OmittedSetIds = ["gold"],
            Cases = inputs.Cases.Select(item => item with { Memberships = [] }).ToArray(),
        };
        var reference = ReviewInputArtifacts.Store(database,
            new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
            {
                Baseline = baseline,
                BaselineSidecarDigest = ProgressSourceIdentity.CaptureSidecars(saved.FwDataPath)!.Digest,
            });
        var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
        {
            ExpectedLosses = scenario == "partial-expected" ? ["alpha"] : [],
            Build = TrialBuildCheck.Running(null),
        };
        ParseAnalysis Reading() => new([new ParseMorph("11111111-1111-1111-1111-111111111111",
            "33333333-3333-3333-3333-333333333333", null, null)]);
        ParseWordEvidence Before(string word) => new("pangloss.parse-analysis", 0, word, 0, false, false, false,
            [Reading()], []);
        var loses = scenario is "loss" or "partial-expected";
        var beforeObservations = words.Select(word => new TrialReviewObservation("case-" + word, word, "analysed", Before(word))).ToArray();
        var afterObservations = words.Select(word => new TrialReviewObservation("case-" + word, word,
            scenario == "unmeasured" ? "timed-out" : loses ? "no-analysis" : "analysed",
            scenario == "unmeasured" ? Before(word) with { TimedOut = true, Analyses = [] } :
            loses ? Before(word) with { Analyses = [] } : Before(word))).ToArray();
        TrialReviewObservation[] Refused(TrialReviewObservation[] side) => side.Select(row => row with
        {
            Outcome = "skipped", Morphology = row.Morphology! with { InvalidShape = true, Analyses = [] },
        }).ToArray();
        if (scenario is "first-inventory" or "inventory-both") beforeObservations = Refused(beforeObservations);
        if (scenario is "inventory-lost" or "inventory-both") afterObservations = Refused(afterObservations);
        var beforePartial = TrialReviewEvidence.StoreBefore(database, beforeObservations);
        var afterAssessmentId = "assessment/" + Guid.NewGuid().ToString("N");
        var selection = Selection.Create("scope", words);
        new AssessmentRepository(database).Record(new NewAssessmentRecord(afterAssessmentId, null, null, "pangloss",
            "Coverage", "{}", "scope", new AssessmentSubject.Words(selection, "none", "1"),
            JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
            new AssessmentRecordMaterial.Words(afterObservations.Select(row =>
                new AssessedWord(row.Word, row.Outcome, []) { Morphology = row.Morphology }).ToArray(), null)));
        input = input with { ReviewBeforePartial = beforePartial };
        var jobs = new JobRepository(database);
        var job = jobs.Create("gate-" + Guid.NewGuid().ToString("N"), key, "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        if (scenario == "pending-latest") return;
        var running = jobs.Transition(job.JobId, JobStatus.Running);
        // "queued-only" is what a runner too old to record its build leaves: only the queued input names one.
        var made = build switch
        {
            "queued-only" => null,
            "other-sha" => TrialBuildCheck.Running(null) with { MotifSourceSha = new string('a', 40) },
            "other-pangloss" => TrialBuildCheck.Running(null) with { PanglossVersion = "0.0.1-other" },
            _ => TrialBuildCheck.Running(null),
        };
        var completion = JsonSerializer.Serialize(new
        {
            build = made,
            baselineToken = baseline,
            assessmentIds = Array.Empty<string>(),
            allWords = false,
            droppedGrammar = new DroppedGrammar([], 0),
            reviewAfter = new[] { new ReviewAfterPartition("ws", afterObservations.Select(row => row.CaseKey).ToArray(), [afterAssessmentId]) },
        }, MotifJson.CreateOptions());
        jobs.Transition(running.JobId, scenario switch
        {
            "failed-latest" => JobStatus.Failed,
            "cancelled-latest" => JobStatus.Cancelled,
            _ => JobStatus.Completed,
        }, completion);
        var ledger = new TrialReviewLedger(job.JobId, reference, beforeObservations, afterObservations, []);
        var reportId = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(job.JobId), ledger).GetAwaiter().GetResult();
        if (scenario == "changed-policy")
            File.AppendAllText(Path.ChangeExtension(fwDataPath, ".motif.toml"), "\n[gain-gate]\nmode = \"hold\"\n");
        if (scenario == "changed-gold-list")
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(fwDataPath)!, "gold.jsonl"), "\n");
        PinReportParser(database, reportId, scenario);
    }

    private static void PinReportParser(MotifDatabase database, ReviewReportId reportId, string scenario)
    {
        var report = new ReviewReportRepository(database).ReadManifest(reportId)!.Summary;
        var parser = ParserIdentity.ReadFreshKey(PanGlossExecutable.TryLocate());
        report = report with
        {
            Pins = report.Pins with
            {
                Checkpoints = report.Pins.Checkpoints
                    .Select(pin => pin with
                    {
                        ParserDigest = pin.Side == Side.After ? scenario switch
                        {
                            "parser-changed" => "sha256:" + new string('0', 64),
                            "parser-missing" => null,
                            _ => parser,
                        } : parser
                    }).ToArray()
            }
        };
        if (scenario == "legacy") report = report with { Gate = null, Losses = null, DeclaredGate = null };
        var json = JsonSerializer.Serialize(report, ReviewJson.Options);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$hash WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        command.Parameters.AddWithValue("$id", reportId.Value);
        command.ExecuteNonQuery();
    }

    private static IDisposable StandInParserWhenAbsent(string fwDataPath)
    {
        if (HostPlatform.IsWindows || PanGlossExecutable.TryLocate() is not null) return new NoScope();
        var path = Path.Combine(Path.GetDirectoryName(fwDataPath)!, "pangloss");
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = path });
    }

    private sealed class NoScope : IDisposable
    {
        public void Dispose() { }
    }
}
