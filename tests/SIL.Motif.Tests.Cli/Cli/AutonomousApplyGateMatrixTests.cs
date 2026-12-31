using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
public sealed partial class AutonomousApplyGateMatrixTests
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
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
    [InlineData("unknown-hold-kind")]
    public void AutonomousApplyRequiresTheGateTrialsCurrentGreenGate(string scenario)
    {
        using var fixture = new SqliteProjectFixture();
        var fwDataPath = fixture.Project;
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
        // A Trial still queued is waited for, so nothing about its losses is offered yet.
        Assert.Contains(scenario == "pending-latest" ? "motif jobs wait " : "--expect-loss", refusal.Message,
            StringComparison.Ordinal);
        Assert.Equal("proposed", proposals.Get(CanonicalId.Parse(proposalId)).Status);
        if (scenario == "unknown-hold-kind")
            Assert.Contains("could not be read", refusal.Message, StringComparison.Ordinal);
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

    // Before and After kinds: p parsed, n none, r rejected, t timed out, - no row.
    private sealed record GateWord(string Text, string Kinds, string? Twin = null, bool Negative = false, bool AlsoGold = false, bool AlsoApproved = false);

    [Theory]
    [InlineData("capitals-first-inventory", true)]
    [InlineData("twin-lost", false)]
    [InlineData("twin-missing-before", false)]
    [InlineData("twin-missing-after", false)]
    [InlineData("negative-quiet", true)]
    [InlineData("negative-accepted", false)]
    [InlineData("negative-first-inventory", false)]
    [InlineData("negative-twin-accepted", false)]
    [InlineData("negative-undeclared", true)]
    [InlineData("negative-rejected", true)]
    [InlineData("negative-inventory-rejected-after", true)]
    [InlineData("negative-twin-rejected", true)]
    [InlineData("negative-twin-inventory-rejected-after", true)]
    [InlineData("negative-and-gold-lost", false)]
    [InlineData("negative-approved-twin-lost", false)]
    [InlineData("negative-already", true)]
    [InlineData("negative-unmeasured", false)]
    [InlineData("twin-lost-word-declared", true)]
    [InlineData("twin-lost-lowercase-declared", true)]
    [InlineData("twin-missing-declared", false)]
    [InlineData("twin-unplanned", false)]
    [InlineData("uncased-rejected", false)]
    [InlineData("uncased-rejected-declared-open", true)]
    [InlineData("negative-written-before", true)]
    [InlineData("negative-twin-before", true)]
    [InlineData("negative-rejected-twin-before", true)]
    [InlineData("proves-nothing", false)]
    public async System.Threading.Tasks.Task AutonomousApplyJudgesTwinsAndNegativeSets(string scenario, bool allowed)
    {
        GateWord[] shape = scenario switch
        {
            "capitals-first-inventory" => [new("Alpha", "rr", "rp"), new("Beta", "rr", "rp")],
            "twin-lost" => [new("Alpha", "rr", "pn"), new("beta", "pp")],
            "twin-missing-before" => [new("Alpha", "rr", "-p"), new("beta", "pp")],
            "twin-missing-after" => [new("Alpha", "rr", "r-"), new("beta", "pp")],
            "negative-quiet" => [new("beta", "pp"), new("zzz", "nn", Negative: true)],
            "negative-first-inventory" => [new("beta", "rp"), new("zzz", "rp", Negative: true)],
            "negative-twin-accepted" => [new("beta", "pp"), new("Zzz", "rr", "rp", Negative: true)],
            "negative-rejected" => [new("beta", "pp"), new("zzz", "pn", Negative: true)],
            "negative-inventory-rejected-after" => [new("beta", "pp"), new("zzz", "pr", Negative: true)],
            "negative-twin-rejected" => [new("beta", "pp"), new("Zzz", "rr", "pn", Negative: true)],
            "negative-twin-inventory-rejected-after" => [new("beta", "pp"), new("Zzz", "rr", "pr", Negative: true)],
            "negative-and-gold-lost" => [new("beta", "pp"), new("zzz", "pn", Negative: true, AlsoGold: true)],
            "negative-approved-twin-lost" => [new("beta", "pp"), new("Zzz", "rr", "pn", Negative: true, AlsoApproved: true)],
            "negative-already" => [new("beta", "pp"), new("zzz", "pp", Negative: true)],
            "negative-unmeasured" => [new("beta", "pp"), new("zzz", "nt", Negative: true)],
            "twin-lost-word-declared" or "twin-lost-lowercase-declared" => [new("Alpha", "rr", "pn"), new("beta", "pp")],
            "twin-missing-declared" => [new("Alpha", "rr", "r-"), new("beta", "pp")],
            "twin-unplanned" => [new("Alpha", "rr"), new("beta", "pp")],
            "uncased-rejected" or "uncased-rejected-declared-open" => [new("\u0ba4\u0bae\u0bbf\u0bb4\u0bcd", "rr"), new("42", "rr"), new("beta", "pp")],
            "negative-written-before" => [new("beta", "pp"), new("Zzz", "pp", "np", Negative: true)],
            "negative-twin-before" => [new("beta", "pp"), new("Zzz", "np", "pp", Negative: true)],
            "negative-rejected-twin-before" => [new("beta", "pp"), new("Zzz", "rr", "pp", Negative: true)],
            "proves-nothing" => [new("alpha", "rr"), new("beta", "rr")],
            _ => [new("beta", "pp"), new("zzz", "np", Negative: true)],
        };
        using var fixture = new SqliteProjectFixture();
        var fwDataPath = fixture.Project;
        WriteGateConfiguration(fwDataPath, shape, declareNegative: scenario != "negative-undeclared");
        var project = new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath));
        var key = ProjectWorkspaceKey.Compute(project);
        var proposalId = SeedProposalAndBaseline(fwDataPath, project, key, realIntent: true);
        string[] declared = scenario switch
        {
            "twin-lost-word-declared" or "twin-missing-declared" => ["Alpha"],
            "twin-lost-lowercase-declared" => ["alpha"],
            _ => [],
        };
        // A gold word the inventory cannot segment has no reading, so it passes only when declared open.
        RecordGate(fwDataPath, project, key, proposalId, "green", shape: shape, declared: declared,
            open: scenario == "uncased-rejected-declared-open"
                ? shape.Where(word => word.Kinds == "rr").Select(word => word.Text + "\tnot yet analysed").ToArray() : null);

        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var refusal = AutonomousTrialGate.Check(database, project, proposal, out var waived);

        Assert.True((allowed ? null : "apply.trial-gate") == refusal?.Code, refusal?.Message);
        // A lost lowercase form is a named loss, so a declaration of either spelling is recorded as a waiver.
        if (declared.Length > 0 && allowed) Assert.Equal(declared, waived!.Losses.Select(loss => loss.Word));
        if (scenario.StartsWith("twin-missing", StringComparison.Ordinal) || scenario == "twin-unplanned")
        {
            Assert.Contains("lowercase form", refusal!.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("--expect-loss", refusal.Message, StringComparison.Ordinal);
        }
        if (scenario == "uncased-rejected")
            Assert.Contains("2 approved or gold word(s) have no reading", refusal!.Message, StringComparison.Ordinal);
        if (scenario == "twin-lost")
        {
            var lost = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(database).Read(new ReviewReadRequest(key,
                proposalId, Trials.SelectGateJob(database, key, proposalId)!.JobId)).Value).Gate!;
            Assert.Equal(TrialGateState.Loss, lost.State);
            Assert.Equal(["alpha"], lost.UnexpectedLosses);
        }
        if (scenario.StartsWith("negative", StringComparison.Ordinal))
        {
            var report = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(database).Read(new ReviewReadRequest(key,
                proposalId, Trials.SelectGateJob(database, key, proposalId)!.JobId)).Value).Report;
            var accepted = scenario is "negative-accepted" or "negative-first-inventory" or "negative-twin-accepted" or "negative-undeclared"
                ? 1 : 0;
            Assert.Equal(accepted, report.Summary.Negatives.NewlyAcceptedWords);
            Assert.Equal(accepted, report.Summary.Flags.Count(flag => flag.Id == ReviewFlagId.KnownNonwordsNowAccepted));
            Assert.Equal(scenario is "negative-already" or "negative-written-before" or "negative-twin-before" or
                "negative-rejected-twin-before" ? 1 : 0, report.Summary.Negatives.AlreadyAcceptedWords);
            Assert.Equal(scenario is "negative-rejected" or "negative-inventory-rejected-after" or
                "negative-twin-rejected" or "negative-twin-inventory-rejected-after" ? 1 : 0, report.Summary.Negatives.NewlyRejectedWords);
            Assert.Equal(scenario switch
            {
                "negative-rejected" or "negative-inventory-rejected-after" => ["zzz"],
                "negative-twin-rejected" or "negative-twin-inventory-rejected-after" => ["Zzz"],
                _ => null,
            }, report.Summary.Negatives.NewlyRejected);
            Assert.Equal(scenario switch
            {
                "negative-already" => ["zzz"],
                "negative-written-before" or "negative-twin-before" or "negative-rejected-twin-before" => ["Zzz"],
                _ => null,
            }, report.Summary.Negatives.AlreadyAccepted);
            Assert.Equal(scenario == "negative-unmeasured" ? 1 : 0, report.Summary.Negatives.UnknownWords);
            if (scenario is "negative-rejected" or "negative-inventory-rejected-after" or "negative-twin-inventory-rejected-after")
            {
                var gate = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(database).Read(new ReviewReadRequest(key,
                    proposalId, Trials.SelectGateJob(database, key, proposalId)!.JobId)).Value).Gate!;
                Assert.Equal(TrialGateState.Green, gate.State);
                Assert.Empty(gate.UnexpectedLosses);
                Assert.Empty(report.Losses!.NewNoParseWords);
            }
            if (scenario == "negative-and-gold-lost")
            {
                var conflict = Assert.Single(report.Limitations, item => item.Code == "negative-positive-conflict");
                Assert.Equal(["zzz"], conflict.EvidenceRefs);
            }
            if (scenario == "negative-approved-twin-lost")
            {
                var conflict = Assert.Single(report.Limitations, item => item.Code == "negative-positive-conflict");
                Assert.Equal(["Zzz"], conflict.EvidenceRefs);
            }
            // A rejected side leaves the report's evidence partial, as any unfinished case does.
            if (!shape.Any(word => word.Kinds.Contains('r') || word.Twin?.Contains('r') == true))
                Assert.Equal(scenario == "negative-unmeasured", report.FlagEvidence.Single(flag =>
                    flag.Id == ReviewFlagId.KnownNonwordsNowAccepted).State != EvidenceState.Complete);
        }
        if (refusal is null) return;
        if (scenario is "negative-and-gold-lost" or "negative-approved-twin-lost")
        {
            var lost = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(database).Read(new ReviewReadRequest(key,
                proposalId, Trials.SelectGateJob(database, key, proposalId)!.JobId)).Value).Gate!;
            Assert.Equal(TrialGateState.Loss, lost.State);
            Assert.Equal(["zzz"], lost.UnexpectedLosses);
        }
        else if (scenario == "negative-unmeasured")
        {
            Assert.Contains("not fully measured", refusal.Message, StringComparison.Ordinal);
        }
        else if (scenario.StartsWith("negative", StringComparison.Ordinal))
        {
            Assert.Contains("never (1 word(s): " + shape[1].Text + ")", refusal.Message, StringComparison.Ordinal);
            Assert.Contains("out of the negative set", refusal.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("--expect-loss", refusal.Message, StringComparison.Ordinal);
            // No declared loss excuses a newly accepted word.
            var job = Trials.SelectGateJob(database, key, proposalId)!;
            var refreshed = await new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(key, proposalId, job.JobId,
                null, [shape[1].Text], null, DeclaredBy: "cli:test"));
            Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
            var gate = Assert.IsType<AvailableTrialResult>(refreshed.Value).Gate!;
            Assert.Equal(TrialGateState.Unmeasured, gate.State);
            Assert.Contains("out of the negative set", gate.Reason, StringComparison.Ordinal);
        }
        else if (scenario == "proves-nothing")
        {
            Assert.Contains("add a word the new phoneme inventory can segment", refusal.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("out of [gate]", refusal.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("--expect-loss", refusal.Message, StringComparison.Ordinal);
        }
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

    private static void WriteGateConfiguration(string fwDataPath, GateWord[]? shape = null, bool declareNegative = false)
    {
        var negative = shape?.Where(word => word.Negative).ToArray() ?? [];
        var toml = "[gate]\nword-sets = [\"gold\"" + (negative.Length > 0 && declareNegative ? ", \"never\"" : "") +
            "]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n";
        if (negative.Length > 0)
            toml += "[[review-word-set]]\nid = \"never\"\nname = \"Never\"\nrole = \"negative\"\nmanifest = \"never.jsonl\"\n";
        File.WriteAllText(Path.ChangeExtension(fwDataPath, ".motif.toml"), toml);
        WriteManifest("gold.jsonl", shape?.Where(word => !word.Negative).Select(word => word.Text).ToArray() ?? ["alpha", "beta"]);
        if (negative.Length > 0) WriteManifest("never.jsonl", negative.Select(word => word.Text).ToArray());

        void WriteManifest(string name, string[] words)
        {
            var rows = words.Select(word => JsonSerializer.Serialize(new
            {
                caseId = "case-" + word, word, writingSystemId = "ws", source = new { citation = "Word list" },
                expectationRefs = Array.Empty<string>(),
            }));
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(fwDataPath)!, name),
                new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }.Concat(rows));
        }
    }

    private static void RecordGate(string fwDataPath, ProjectLocator project, string key, string proposalId, string scenario, string build = "current",
        GateWord[]? shape = null, string[]? declared = null, string[]? open = null)
    {
        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var proposalJson = scenario.Split('+').Contains("old-revision")
            ? JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId, operations = Array.Empty<object>() })
            : proposal.ProposalJson!;
        var saved = new BaselineRepository(database).GetCurrent(key)!;
        var baseline = saved.Token;
        if (scenario.Split('+').Contains("old-baseline"))
            baseline = new BaselineToken(baseline.ProjectIdentity,
                "sha256:" + new string('f', 64), baseline.ProjectionVersion, baseline.CapturedUtc, baseline.BundleDigest);
        string[] words = shape?.Select(word => word.Text).ToArray() ?? ["alpha", "beta"];
        var configuration = new ProjectConfigurationReader().Read(project);
        ReviewSetBinding Binding(string id, string name, string role) => new(id, name, role, "members", "expectations",
            ReviewWordSetManifestReader.Read(Path.Combine(Path.GetDirectoryName(fwDataPath)!, id + ".jsonl"), role).SourceDigest, []);
        var negatives = shape?.Where(word => word.Negative).Select(word => word.Text).ToHashSet(StringComparer.Ordinal) ?? [];
        var alsoGold = shape?.Where(word => word.AlsoGold).Select(word => word.Text).ToHashSet(StringComparer.Ordinal) ?? [];
        var alsoApproved = shape?.Where(word => word.AlsoApproved).Select(word => word.Text).ToHashSet(StringComparer.Ordinal) ?? [];
        ReviewSetBinding[] sets = negatives.Count > 0
            ? [Binding("gold", "Gold", "regression"), Binding("never", "Never", "negative")]
            : [Binding("gold", "Gold", "regression")];
        var approvedAssertion = new ReviewAssertion("approved-1", "reading-1", null, ReferenceAuthority.Human,
            "actor", "revision", Approved: true, WholeWordNegative: false, Eligible: true, []);
        var inputs = new FrozenReviewInputs(key, proposalId, "scope", "manifest", null, sets, [],
            words.Select(word => new ReviewPlannedCase("case-" + word, "key-" + word, word, "ws", null,
                alsoGold.Contains(word)
                    ? [new ReviewMembership("gold", "case-" + word, "regression", 1, null, null, []),
                        new ReviewMembership("never", "case-" + word, "negative", 1, null, null, [])]
                    : [negatives.Contains(word) ? new ReviewMembership("never", "case-" + word, "negative", 1, null, null, [])
                        : new ReviewMembership("gold", "case-" + word, "regression", 1, null, null, [])],
                alsoApproved.Contains(word) ? [approvedAssertion] : [])).ToArray());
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
                BeforeExpansionForms = shape?.Where(word => word.Twin is not null)
                    .ToDictionary(word => "case-" + word.Text, word => word.Text.ToLowerInvariant(), StringComparer.Ordinal),
            });
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
        {
            ExpectedLosses = scenario == "partial-expected" ? ["alpha"] : declared ?? [],
            Build = TrialBuildCheck.Running(null),
            ExpectedOpen = open,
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
        ParseWordEvidence? Side(string word, char kind) => kind switch
        {
            'p' => Before(word),
            'n' => Before(word) with { Analyses = [] },
            'r' => Before(word) with { InvalidShape = true, Analyses = [] },
            't' => Before(word) with { TimedOut = true, Analyses = [] },
            _ => null,
        };
        TrialReviewObservation Row(string word, char kind) => new("case-" + word, word,
            kind switch { 'p' => "analysed", 'n' => "no-analysis", 't' => "timed-out", _ => "skipped" }, Side(word, kind));
        var twins = new List<AssessedWord>();
        if (shape is not null)
        {
            beforeObservations = shape.Select(word => Row(word.Text, word.Kinds[0]) with
            {
                ExpandedForms = word.Twin is { } twin && Side(word.Text.ToLowerInvariant(), twin[0]) is { } lower ? [lower] : null,
            }).ToArray();
            afterObservations = shape.Select(word => Row(word.Text, word.Kinds[1])).ToArray();
            foreach (var word in shape)
                if (word.Twin is { } twin && Row(word.Text.ToLowerInvariant(), twin[1]) is { Morphology: { } lower } row)
                    twins.Add(new AssessedWord(row.Word, row.Outcome, []) { Morphology = lower, LowercaseOf = word.Text });
        }
        // Only a signed Reading can be held as a second reading.
        ParseAnalysis Signed(string form) => new ReadingSignatureReader(null).Capture(
            new ParseAnalysis([new ParseMorph(form, "33333333-3333-3333-3333-333333333333", null, null)]));
        var changes = scenario.Split('+');
        if (changes.Any(change => change is "doubled" or "capped" or "lost"))
        {
            // alpha gains a second reading, beta stops on the work limit, and gamma (else beta) loses its analysis.
            var first = Signed("11111111-1111-1111-1111-111111111111");
            var second = Signed("22222222-2222-2222-2222-222222222222");
            var lost = words.Contains("gamma") ? "gamma" : "beta";
            bool Changeable(TrialReviewObservation row) => row.Word is "alpha" or "beta" or "gamma";
            beforeObservations = beforeObservations.Select(row => Changeable(row)
                ? row with
                {
                    Outcome = "analysed",
                    Morphology = Before(row.Word) with
                    {
                        Analyses = changes.Contains("two-readings") && row.Word == lost ? [first, second] : [first],
                    },
                }
                : row).ToArray();
            afterObservations = afterObservations.Select(row =>
            {
                if (!Changeable(row)) return row;
                var (outcome, morphology) =
                    row.Word == "alpha" && changes.Contains("doubled") ? ("analysed", Before(row.Word) with { Analyses = [first, second] })
                    : row.Word == "beta" && changes.Contains("capped") ? ("capped", Before(row.Word) with { Capped = true, Analyses = [first] })
                    : row.Word == lost && changes.Contains("lost") ? ("no-analysis", Before(row.Word) with { Analyses = [] })
                    : ("analysed", Before(row.Word) with { Analyses = [first] });
                return row with { Outcome = outcome, Morphology = morphology };
            }).ToArray();
        }
        var beforePartial = TrialReviewEvidence.StoreBefore(database, beforeObservations);
        var afterAssessmentId = "assessment/" + Guid.NewGuid().ToString("N");
        var selection = Selection.Create("scope", [.. words, .. twins.Select(word => word.Word)]);
        new AssessmentRepository(database).Record(new NewAssessmentRecord(afterAssessmentId, null, null, "pangloss",
            "Coverage", "{}", "scope", new AssessmentSubject.Words(selection, "none", "1"),
            JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
            new AssessmentRecordMaterial.Words(afterObservations.Select(row =>
                new AssessedWord(row.Word, row.Outcome, [])
                {
                    Morphology = row.Morphology, ParserWork = scenario.Split('+').Contains("work") ? 400 : null,
                }).Concat(twins).ToArray(), null)));
        input = input with { ReviewBeforePartial = beforePartial };
        // "work": the change quadruples the parser work of every word and changes no reading.
        var measuresWork = changes.Contains("work");
        if (measuresWork)
        {
            var beforeWorkId = "assessment/" + Guid.NewGuid().ToString("N");
            new AssessmentRepository(database).Record(new NewAssessmentRecord(beforeWorkId, null, null, "pangloss",
                "Coverage", "{}", "scope", new AssessmentSubject.Words(selection, "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words(beforeObservations.Select(row =>
                    new AssessedWord(row.Word, row.Outcome, []) { Morphology = row.Morphology, ParserWork = 100 }).ToArray(), null)));
            input = input with { BaselineAssessmentIds = [beforeWorkId] };
        }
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
        if (scenario == "unknown-hold-kind")
        {
            // A green report whose only fault is a hold this build has no name for.
            var saved = JsonAssert.Parse(json);
            var holds = saved["gate"]!["holds"]!.AsArray();
            Assert.Empty(holds);
            holds.Add(new JsonObject
            {
                ["kind"] = "some-later-kind", ["count"] = 1, ["words"] = new JsonArray(), ["remedy"] = "x", ["waiver"] = null,
            });
            json = saved.ToJsonString();
        }
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$hash WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        command.Parameters.AddWithValue("$id", reportId.Value);
        command.ExecuteNonQuery();
    }
}
