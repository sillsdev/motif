using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Store;
using Xunit;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialReviewCommandsTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-trial-review-");
    private readonly MotifDatabase _database;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");
    private const string Job = "job/review";

    public TrialReviewCommandsTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task InterruptedTrialReturnsIncompleteReport()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;
        Assert.Equal(1, report.Summary.Incomplete.RequiredCases);
        Assert.Equal(1, report.Summary.Incomplete.AffectedWords);
        Assert.NotEmpty(report.Summary.Incomplete.RunInterruptions);
        Assert.DoesNotContain(report.Summary.Flags, flag => flag.Id == ReviewFlagId.NewWordFailures);
        var gains = Assert.IsType<GainSummary>(report.Summary.Gains);
        Assert.Equal(GainOutcome.Incomplete, gains.Gate.Outcome);
        Assert.False(gains.Gate.Hold);
    }

    [Fact]
    public async Task ContextualNegativeRemainsUnknownInPublishedEvidenceAndDetails()
    {
        var assertion = new ReviewAssertion("negative", "", null, ReferenceAuthority.Human,
            "actor", "revision", false, true, false, ["source"]) { Context = "context" };
        var membership = new ReviewMembership("negatives", "member", "negative", 1, null, null, ["negative"]);
        var set = new ReviewSetBinding("negatives", "Negatives", "negative", "members", "expectations", "source", []);
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [set], [],
            [new ReviewPlannedCase("case", "word-key", "word", "ws", null, [membership], [assertion])]);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: reference);
        new JobRepository(_database).RecordInterrupted(Job, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
        var empty = new ParseWordEvidence("pangloss.parse-analysis", 0, "word", 0, false, false, false, [], []);
        var ledger = new TrialReviewLedger(Job, reference,
            [new("case", "word", "no-analysis", empty)], [new("case", "word", "analysed", empty)], []);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var report = repository.ReadManifest(id)!.Summary;
        var flag = Assert.Single(report.FlagEvidence, item => item.Id == ReviewFlagId.KnownNonwordsNowAccepted);
        Assert.Equal(EvidenceState.Partial, flag.State);
        Assert.Contains("negative-context-unavailable", flag.Reasons);
        Assert.Contains(report.Limitations, item => item.Code == "negative-context-unavailable");
        var page = repository.ReadChildren(new ReviewChildPageRequest("project", id, "expectations", "case"));
        var row = Assert.IsType<ExpectationRow>(Assert.Single(page.Items));
        Assert.Equal("actor", row.ActorId);
        Assert.Equal("context", row.Context);
        Assert.Equal(ExpectationOutcome.Unknown, row.After);
    }

    [Fact]
    public async Task IneligibleApprovedReadingIsUnknownInPublishedEvidenceAndDetails()
    {
        var assertion = new ReviewAssertion("approved", "", new ApprovedMorphology([]), ReferenceAuthority.Human,
            "actor", "revision", true, false, false, ["source"]);
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [],
            [new ReviewPlannedCase("case", "word-key", "word", "ws", null, [], [assertion])]);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: reference);
        new JobRepository(_database).RecordInterrupted(Job, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
        var empty = new ParseWordEvidence("pangloss.parse-analysis", 0, "word", 0, false, false, false, [], []);
        var ledger = new TrialReviewLedger(Job, reference,
            [new("case", "word", "no-analysis", empty)], [new("case", "word", "no-analysis", empty)], []);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var report = repository.ReadManifest(id)!.Summary;
        Assert.Null(report.Summary.Approved.Expected);
        var flag = Assert.Single(report.FlagEvidence, item => item.Id == ReviewFlagId.ConfirmedReadingsLost);
        Assert.Equal(EvidenceState.Partial, flag.State);
        Assert.Contains("expectation-identity-unavailable", flag.Reasons);
        var word = repository.ReadWord("project", id, "case", 20);
        Assert.Equal(1, word.Row.Before.ApprovedUnknown);
        Assert.Equal(1, word.Row.After.ApprovedUnknown);
        var page = repository.ReadChildren(new ReviewChildPageRequest("project", id, "expectations", "case"));
        var row = Assert.IsType<ExpectationRow>(Assert.Single(page.Items));
        Assert.Equal("actor", row.ActorId);
        Assert.Equal(ExpectationOutcome.Unknown, row.After);
    }

    [Fact]
    public async Task TypedWordsWithoutAProjectIdentityArePublishedAsMeasured()
    {
        const string form = "11111111-1111-1111-1111-111111111111";
        const string msa = "33333333-3333-3333-3333-333333333333";
        var planned = new[]
        {
            new ReviewPlannedCase("c/project", "k/project", "project", "ws", null, [], []),
            new ReviewPlannedCase("c/kept", "k/kept", "kept", null, null, [], []),
            new ReviewPlannedCase("c/gained", "k/gained", "gained", null, null, [], []),
            new ReviewPlannedCase("c/never", "k/never", "never", null, null, [], []),
        };
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [], planned);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: reference);
        new JobRepository(_database).RecordInterrupted(Job, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
        TrialReviewObservation Observe(string key, string word, bool parses) => new(key, word, "complete",
            new ParseWordEvidence("pangloss.parse-analysis", 0, word, 0, false, false, false,
                parses ? [new ParseAnalysis([new ParseMorph(form, msa, null, null)])] : [], []));
        var ledger = new TrialReviewLedger(Job, reference,
            [Observe("c/project", "project", true), Observe("c/kept", "kept", true),
                Observe("c/gained", "gained", false), Observe("c/never", "never", false)],
            [Observe("c/project", "project", true), Observe("c/kept", "kept", true),
                Observe("c/gained", "gained", true), Observe("c/never", "never", false)], []);

        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var report = repository.ReadManifest(id)!.Summary;

        Assert.Equal(2, report.Summary.Wordforms.Before.Numerator);
        Assert.Equal(3, report.Summary.Wordforms.After.Numerator);
        Assert.Equal(4, report.Summary.Wordforms.After.Denominator);
        Assert.Equal(0, report.Summary.Incomplete.Before.NotMeasured);
        Assert.Equal(0, report.Summary.Incomplete.After.NotMeasured);
        var gains = Assert.IsType<GainSummary>(report.Summary.Gains);
        Assert.Equal(1, gains.AttestedGained + gains.GeneratedGained);
        foreach (var key in new[] { "c/kept", "c/gained", "c/never" })
        {
            var row = repository.ReadWord("project", id, key, 20).Row;
            Assert.Equal(Completion.Complete, row.Before.Completion);
            Assert.Equal(Completion.Complete, row.After.Completion);
        }
    }

    [Fact]
    public void NoTrialPointsToExplicitProduction()
    {
        var result = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value));
        var empty = Assert.IsType<NoTrialResult>(result.Value);
        var target = Assert.Single(empty.Next);
        Assert.Equal("motif_trial", target.Tool);
        Assert.Equal(_proposal.Value, target.Arguments!.Proposal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedReportKeepsReadingsWithUnavailableIdentityInReview(bool signBefore)
    {
        const string form = "11111111-1111-1111-1111-111111111111";
        const string msa = "33333333-3333-3333-3333-333333333333";
        var formId = CanonicalId.FromGuid(Guid.Parse(form)).Value;
        var msaId = CanonicalId.FromGuid(Guid.Parse(msa)).Value;
        var signature = new ReadingSignature([new ReadingMorpheme(formId, null, [], ReadingSenseStatus.Unresolved,
            msaId, formId, null, true, null, [])]);
        var unsigned = new ParseAnalysis([new ParseMorph(form, msa, null, null)]);
        var signed = unsigned with { Signature = signature };
        var keys = new[] { "unavailable", "unchanged", "loss" };
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, [], [],
            keys.Select(key => new ReviewPlannedCase(key, key, key, "ws", null, [], [])).ToArray());
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null, ReviewInputs: reference);
        new JobRepository(_database).RecordInterrupted(Job, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);

        TrialReviewObservation Observe(string key, params ParseAnalysis[] readings) => new(key, key, "complete",
            new ParseWordEvidence("pangloss.parse-analysis", 0, key, 0, false, false, false, readings, []));
        var before = signBefore ? signed : unsigned;
        var ledger = new TrialReviewLedger(Job, reference,
            [Observe("unavailable", before, before), Observe("unchanged", signed), Observe("loss", unsigned)],
            [Observe("unavailable", unsigned, unsigned), Observe("unchanged", signed), Observe("loss")], []);

        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var children = repository.ReadChildren(new ReviewChildPageRequest("project", id, "readings", "unavailable"));
        var rows = children.Items.Cast<ReadingRow>().ToArray();
        Assert.Equal([Side.Before, Side.After], rows.Select(row => row.Side));
        foreach (var row in rows)
        {
            var exact = signBefore && row.Side == Side.Before;
            Assert.Equal(exact ? IdentityState.Exact : IdentityState.Unavailable, row.IdentityState);
            Assert.Equal(exact ? signature.Id : null, row.Signature?.Id);
            Assert.Equal(exact ? signature.Id : null, row.IdentityDigest);
            Assert.True(row.Observed);
            Assert.Equal(form, Assert.Single(row.Morphs).FormId);
        }

        string[] Cases(string filter) => repository.ReadPage(new ReviewPageRequest("project", id, "wordforms", Filter: filter))
            .Items.Cast<ReviewWordRow>().Select(row => row.CaseKey).ToArray();
        Assert.Contains("unavailable", Cases("all"));
        Assert.Equal(["unchanged"], Cases("unchanged"));
        Assert.Empty(Cases("changed"));
        Assert.Equal(["loss", "unavailable"], Cases("review"));
        var report = repository.ReadManifest(id)!.Summary;
        Assert.Contains(report.Limitations, limitation => limitation.Code == "reading-identity-unavailable");
        Assert.Contains("loss", report.Losses!.NewNoParseWords);
    }

    [Fact]
    public async Task RetainedDryRunContributesItsBoundEffectCount()
    {
        var ledger = CreateInterrupted();
        var job = new JobRepository(_database).Get(Job)!;
        var input = TrialJobInput.Parse(job.InputJson);
        var intent = SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(
            input.Load(_database).Proposal.Validate());
        var effect = new SIL.Motif.Model.Effects.ExpectedEffect(
            CanonicalId.Mint("sense/"), "label",
            new Dictionary<string, string> { ["en"] = "before" },
            new Dictionary<string, string> { ["en"] = "after" });
        var anchor = new SIL.Motif.Model.DryRun.BoundDryRunAnchor(
            intent, "sha256:footprint", "sha256:effect", "1.0", "1.0", "v1", "20261229T000000Z");
        var json = SIL.Motif.Model.DryRun.PublishedDryRunCodec.WritePublished(
            new SIL.Motif.Model.DryRun.DryRun(intent, "baseline", [effect], "sha256:effect", anchor));
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE JobPayloads SET DryRunJson=$json WHERE JobId=$job; UPDATE Jobs SET DryRunPublished=1 WHERE JobId=$job;";
            command.Parameters.AddWithValue("$json", json);
            command.Parameters.AddWithValue("$job", Job);
            command.ExecuteNonQuery();
        }
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;
        Assert.Equal(1, report.Summary.Effects.ChangeCount);
        Assert.True(report.Summary.Effects.DryRunAvailable);
        Assert.Equal(new DryRunPin(Job, "sha256:effect", "sha256:footprint"), report.Pins.DryRun);
        Assert.Contains(report.Limitations, item => item.Code == "effects-detail-unavailable");
        Assert.DoesNotContain(report.Limitations, item => item.Code == "dry-run-unreadable");
    }

    [Theory]
    [InlineData("lowercase-anchor")]
    [InlineData("empty-object")]
    [InlineData("array")]
    [InlineData("missing-effects")]
    [InlineData("non-array-effects")]
    public async Task UnreadableDryRunIsReportedAsALimitation(string shape)
    {
        var ledger = CreateInterrupted();
        var job = new JobRepository(_database).Get(Job)!;
        var input = TrialJobInput.Parse(job.InputJson);
        var intent = SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(
            input.Load(_database).Proposal.Validate());
        var json = shape switch
        {
            "lowercase-anchor" => JsonSerializer.Serialize(new
            {
                intentDigest = intent,
                effectDigest = "sha256:effect",
                expectedEffects = Array.Empty<object>(),
                anchor = new { intentDigest = intent, effectDigest = "sha256:effect", footprintDigest = "sha256:footprint" },
            }),
            "empty-object" => "{}",
            "array" => "[]",
            "missing-effects" => JsonSerializer.Serialize(new { intentDigest = intent, effectDigest = "sha256:effect" }),
            "non-array-effects" => JsonSerializer.Serialize(new
            {
                intentDigest = intent,
                baselineNote = "baseline",
                effectDigest = "sha256:effect",
                expectedEffects = new { },
                anchor = new SIL.Motif.Model.DryRun.BoundDryRunAnchor(
                    intent, "sha256:footprint", "sha256:effect", "1.0", "1.0", "v1", "20261229T000000Z"),
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE JobPayloads SET DryRunJson=$json WHERE JobId=$job; UPDATE Jobs SET DryRunPublished=1 WHERE JobId=$job;";
            command.Parameters.AddWithValue("$json", json);
            command.Parameters.AddWithValue("$job", Job);
            command.ExecuteNonQuery();
        }
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;
        Assert.Null(report.Pins.DryRun);
        Assert.Null(report.Summary.WordsInNoText);
        Assert.False(report.Summary.Effects.DryRunAvailable);
        var limitation = Assert.Single(report.Limitations, item => item.Code == "dry-run-unreadable");
        Assert.Equal(["effects"], limitation.SectionIds);
    }

    [Fact]
    public async Task MalformedWordsInNoTextPreviewDoesNotAbortPublishing()
    {
        var ledger = CreateInterrupted();
        var job = new JobRepository(_database).Get(Job)!;
        var input = TrialJobInput.Parse(job.InputJson);
        var intent = SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(
            input.Load(_database).Proposal.Validate());
        var anchor = new SIL.Motif.Model.DryRun.BoundDryRunAnchor(
            intent, "sha256:footprint", "sha256:effect", "1.0", "1.0", "v1", "20261229T000000Z");
        var first = new SIL.Motif.Model.Effects.ExpectedEffect(
            CanonicalId.Mint("sense/"), "label",
            new Dictionary<string, string>(), new Dictionary<string, string>(),
            JsonSerializer.SerializeToElement(new { wordsInNoText = "not-an-array" }));
        var second = new SIL.Motif.Model.Effects.ExpectedEffect(
            CanonicalId.Mint("sense/"), "label",
            new Dictionary<string, string>(), new Dictionary<string, string>(),
            JsonSerializer.SerializeToElement(new { wordsInNoText = new object[] { 123, "ok" } }));
        var json = SIL.Motif.Model.DryRun.PublishedDryRunCodec.WritePublished(
            new SIL.Motif.Model.DryRun.DryRun(intent, "baseline", [first, second], "sha256:effect", anchor));
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE JobPayloads SET DryRunJson=$json WHERE JobId=$job; UPDATE Jobs SET DryRunPublished=1 WHERE JobId=$job;";
            command.Parameters.AddWithValue("$json", json);
            command.Parameters.AddWithValue("$job", Job);
            command.ExecuteNonQuery();
        }
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;
        Assert.Equal(2, report.Summary.Effects.ChangeCount);
        Assert.Contains("1 word stands in no Text any more after this change: ok.", report.Summary.WordsInNoText);
        Assert.DoesNotContain(report.Limitations, item => item.Code == "dry-run-unreadable");
    }

    [Fact]
    public async Task FailuresIncludesIncompleteCasesWithoutCallingThemFailures()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var result = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value,
            ReportId: id.Value, Detail: DetailLevel.Failures));
        var report = Assert.IsType<AvailableTrialResult>(result.Value).Report;
        var section = Assert.Single(report.Sections, item => item.Id == "incomplete");
        Assert.Equal(new[] { "incomplete/time-limit", "incomplete/not-measured" }, section.Groups.Select(group => group.Cause));
        Assert.All(section.Groups, group => Assert.Single(group.Samples));
        Assert.DoesNotContain(report.Summary.Flags, item => item.Id == ReviewFlagId.NewWordFailures);
    }

    [Fact]
    public async Task FailuresSetSelectionFiltersSamplesAndDrillDowns()
    {
        var ledger = CreateInterrupted(configured: true);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var commands = new TrialReviewCommands(_database);
        var request = new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value,
            Detail: DetailLevel.Failures, Section: "incomplete");
        var matching = Assert.IsType<AvailableTrialResult>(commands.Read(request with { Set = "reference-set" }).Value).Report;
        Assert.All(Assert.Single(matching.Sections).Groups, group =>
        {
            Assert.NotEmpty(group.Samples);
            Assert.Equal("motif_proposal_trial", group.Link.Tool);
        });
        Assert.NotEmpty(Assert.Single(matching.Sections).Groups);
        var other = Assert.IsType<AvailableTrialResult>(commands.Read(request with { Set = "other" }).Value).Report;
        Assert.Empty(Assert.Single(other.Sections).Groups);
        var full = Assert.IsType<AvailableTrialResult>(commands.Read(request with
            { Detail = DetailLevel.Full, Set = "other" }).Value).Report;
        Assert.Empty(full.Page!.Items);
        Assert.Equal(JsonSerializer.Serialize(matching.Summary, ReviewJson.Options), JsonSerializer.Serialize(other.Summary, ReviewJson.Options));
    }

    [Theory]
    [InlineData("sampled-tokens")]
    [InlineData("paradigm-cells")]
    [InlineData("effects")]
    [InlineData("evidence")]
    public async Task ExplicitFailuresSectionIncludesEvidenceOrAnUnavailableReason(string section)
    {
        var ledger = CreateInterrupted(configured: true);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var result = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value,
            ReportId: id.Value, Section: section));
        var report = Assert.IsType<AvailableTrialResult>(result.Value).Report;
        var selected = Assert.Single(report.Sections);
        Assert.Equal(section, selected.Id);
        Assert.True(selected.Links.Count > 0 || selected.Limitations.Count > 0);
    }

    private static readonly Guid FormGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid MsaGuid = Guid.Parse("66666666-7777-8888-9999-000000000000");

    [Fact]
    public async Task ASummaryNamesRegressedWordsWithBeforeAndAfterAnalysesAndCountsTheRest()
    {
        var ledger = CreateInterrupted();
        var original = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var summary = repository.ReadManifest(original)!.Summary;
        ReadingRow Reading(Side side, params (string Form, string Gloss)[] morphs) => new(null, side, IdentityState.Unavailable,
            morphs.Select(morph => new Morph(FormGuid.ToString(), MsaGuid.ToString(), [], morph.Form, morph.Gloss)).ToArray(), true, [], []);
        var cases = Enumerable.Range(0, 12).Select(i => new ReviewCaseDelta("case-" + i, "key-" + i, "word-" + i, "ws",
            true, false, false, [], [ReviewFlagId.NewWordFailures], [], [])
        {
            Before = new(Completion.Complete, true, [], [], [], []),
            After = new(Completion.Complete, false, [], [], [], []),
            Readings = [Reading(Side.Before, ("kwish", "go"), ("isha", "CAUS"))],
        }).Append(new ReviewCaseDelta("case-kept", "key-kept", "kept", "ws", false, false, false, [], [], [], [])
        {
            Before = new(Completion.Complete, true, [], [], [], []),
            After = new(Completion.Complete, true, [], [], [], []),
        }).ToArray();
        async IAsyncEnumerable<ReviewCaseDelta> Rows()
        {
            foreach (var item in cases) { yield return item; await Task.Yield(); }
        }
        var id = await repository.PublishAsync(new ReviewReportPublication("project", _proposal.Value, Job,
            "sha256:regressions", summary, [], 5_000_000), Rows());
        var commands = new TrialReviewCommands(_database);
        var report = Assert.IsType<AvailableTrialResult>(commands.Read(new ReviewReadRequest(
            "project", _proposal.Value, ReportId: id.Value)).Value).Report;
        var group = Assert.Single(Assert.IsType<TrialRegressions>(report.Regressions).Groups);
        Assert.Equal("new-word-failures", group.Cause);
        Assert.Equal(12, group.Total);
        Assert.Equal(TrialRegressions.WordsPerGroup, group.Words.Count);
        Assert.Equal(2, group.Remaining);
        Assert.Contains("--out", group.NextStep);
        Assert.DoesNotContain(group.Words, word => word.Word == "kept");
        var first = group.Words[0];
        Assert.Equal(["kwish (go) + isha (CAUS)"], first.Before);
        Assert.Empty(first.After);
        var morph = first.BeforeReadings![0].Morphs[0];
        Assert.Equal(CanonicalId.FromGuid(FormGuid).ToString(), morph.FormId);
        Assert.Equal(CanonicalId.FromGuid(MsaGuid).ToString(), morph.MsaId);
        Assert.Null(morph.EntryId);
        Assert.Equal("motif explain --word 'word-0' --project <fwdata> --at baseline [--json]", first.TraceBaseline);
        Assert.Equal("motif explain --word 'word-0' --project <fwdata> --at " + _proposal.Value + " [--json]", first.TraceTrial);
        Assert.True(first.TouchedBy is null or { Count: 0 });
        if (first.TouchedBy is null)
            Assert.Contains(report.Limitations, limitation => limitation.Code == TrialRegressionReader.OverlapNotComputedCode);
        var failures = Assert.IsType<AvailableTrialResult>(commands.Read(new ReviewReadRequest("project", _proposal.Value,
            ReportId: id.Value, Detail: DetailLevel.Failures)).Value).Report;
        Assert.Null(failures.Regressions);
        var gateRead = Assert.IsType<AvailableTrialResult>(commands.ReadForGate(new ReviewReadRequest(
            "project", _proposal.Value, ReportId: id.Value)).Value);
        Assert.Null(gateRead.Report.Regressions);
        Assert.Equal(report.Gate?.State, gateRead.Gate?.State);
    }

    [Theory]
    [InlineData(typeof(KeyNotFoundException))]
    [InlineData(typeof(InvalidDataException))]
    [InlineData(typeof(IOException))]
    public async Task AnUnreadableRegressionBlockLeavesTheSummaryAndSaysSo(Type failure)
    {
        var ledger = CreateInterrupted();
        var original = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var report = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(_database).Read(new ReviewReadRequest(
            "project", _proposal.Value)).Value).Report;
        var degraded = TrialRegressionReader.Attach(report, () => throw (Exception)Activator.CreateInstance(failure)!);
        Assert.Null(degraded.Regressions);
        Assert.Equal(report.Summary, degraded.Summary);
        Assert.Contains(degraded.Limitations, limitation => limitation.Code == TrialRegressionReader.UnavailableCode);
        Assert.Throws<InvalidOperationException>(() =>
            TrialRegressionReader.Attach(report, () => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task CoverageFailuresSelectAffectedWeightedTokensAndUncoveredCells()
    {
        var ledger = CreateInterrupted();
        var original = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var summary = repository.ReadManifest(original)!.Summary;
        var cases = Enumerable.Range(0, 6).Select(i =>
        {
            var affected = i >= 4;
            var expectation = "expectation-" + i;
            var memberships = Enumerable.Range(0, i == 4 ? 5 : 1).Select(position =>
                new ReviewMembership("sentences", "token-" + i + "-" + position, "sampled-tokens",
                    i == 4 ? 100 : i == 5 ? 450 : 1, null, null, [])
                    { SourceLocator = i == 4 && position == 0 ? new string('\u00e9', 50_000) : "short location" })
                .Append(new ReviewMembership("paradigm", "cell-" + i, "paradigm-cells", 1, "cell-" + i, "variant-" + i, [expectation])).ToArray();
            var before = new ReviewCaseSideFacts(Completion.Complete, true, [], [expectation], [], []);
            var after = affected ? new ReviewCaseSideFacts(Completion.Complete, false, [], [], [expectation], []) : before;
            return new ReviewCaseDelta("case-" + i, "key-" + i, "word-" + i, "ws", affected, false, false, [], [], memberships, [])
                { Before = before, After = after };
        }).ToArray();
        async IAsyncEnumerable<ReviewCaseDelta> Rows()
        {
            foreach (var item in cases) { yield return item; await Task.Yield(); }
        }
        var id = await repository.PublishAsync(new ReviewReportPublication("project", _proposal.Value, Job,
            "sha256:coverage-failures", summary, [], 5_000_000), Rows());
        var commands = new TrialReviewCommands(_database);
        ReportView Read(string section) => Assert.IsType<AvailableTrialResult>(commands.Read(new ReviewReadRequest(
            "project", _proposal.Value, ReportId: id.Value, Section: section)).Value).Report;
        var tokenSection = Assert.Single(Read("sampled-tokens").Sections);
        var tokenGroup = Assert.Single(tokenSection.Groups, group => group.Cause == "new-no-parse");
        Assert.Equal(2, tokenGroup.Count);
        Assert.Equal(6, tokenGroup.SamplePositionsTotal);
        var forms = tokenGroup.Samples.Cast<SIL.Motif.Contract.Review.WordRow>().ToArray();
        Assert.Equal(new[] { "word-4", "word-5" }, forms.Select(form => form.Word));
        Assert.Equal(5, forms[0].SamplePositionsTotal);
        Assert.Equal(3, forms[0].SamplePositions!.Count);
        var excerpt = forms[0].SamplePositions![0].SourceLocator;
        Assert.EndsWith(" [excerpt]", excerpt, StringComparison.Ordinal);
        Assert.True(excerpt.Length <= 1034);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(tokenSection, ReviewJson.Options).Length < 192 * 1024);
        Assert.Contains(forms[0].Links, link => link.Name == "memberships" && link.Uri is not null);
        Assert.Equal(1, forms[1].SamplePositionsTotal);
        Assert.Equal(450, Assert.Single(forms[1].SamplePositions!).Weight);
        Assert.Equal("short location", forms[1].SamplePositions![0].SourceLocator);
        Assert.Equal("motif_proposal_trial", tokenGroup.Link.Tool);
        var cellSection = Assert.Single(Read("paradigm-cells").Sections);
        var lost = Assert.Single(cellSection.Groups, group => group.Cause == "lost");
        Assert.Equal(2, lost.Count);
        var cell = Assert.IsType<CellRow>(lost.Samples.Last());
        Assert.Equal("cell-5", cell.CellId);
        Assert.Equal(CellOutcome.Covered, cell.Before);
        Assert.Equal(CellOutcome.Uncovered, cell.After);
        Assert.DoesNotContain(cellSection.Groups.SelectMany(group => group.Samples).OfType<CellRow>(),
            item => item.CellId == "cell-0");
    }

    [Fact]
    public async Task FailureGroupsShareTheSampleBudget()
    {
        var ledger = CreateInterrupted();
        var repository = new ReviewReportRepository(_database);
        var original = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var summary = repository.ReadManifest(original)!.Summary;
        var cases = Enumerable.Range(0, 30).Select(i =>
        {
            var group = i / 5;
            var stopped = group >= 4;
            var members = group == 2 ? new[] { new ReviewMembership("reference", "r" + i, "reference", 1, null, null, []) } :
                group == 3 ? new[] { new ReviewMembership("negative", "n" + i, "negative", 1, null, null, []) } : [];
            return new ReviewCaseDelta("case" + i, "key" + i, "form" + i, "ws", group == 0, group == 1, group == 3,
                group == 2 ? [new ReviewReadingLoss("reading", false, true, [])] : [], [], members, [])
            { Before = new(Completion.Complete, group != 3, [], [], [], []),
                After = new(stopped ? Completion.Stopped : Completion.Complete, stopped ? null : group != 0,
                    stopped ? [group == 4 ? "work-limit" : "time-limit"] : [], [], [], []) };
        }).ToArray();
        async IAsyncEnumerable<ReviewCaseDelta> Cases()
        {
            foreach (var item in cases) { yield return item; await Task.Yield(); }
        }
        var id = await repository.PublishAsync(new ReviewReportPublication("project", _proposal.Value, Job,
            "sha256:shared-budget", summary, [], 5_000_000), Cases());
        ReportView Read(string? section) => Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(_database).Read(
            new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value, Detail: DetailLevel.Failures, Section: section)).Value).Report;
        var defaults = Read(null);
        Assert.Equal(30, defaults.Sections.Sum(section => section.Groups.Sum(group => group.Samples.Count)));
    }

    [Fact]
    public async Task AllDetailsShareIdenticalSummary()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var commands = new TrialReviewCommands(_database);
        var request = new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value);
        var summary = Assert.IsType<AvailableTrialResult>(commands.Read(request).Value).Report;
        var full = Assert.IsType<AvailableTrialResult>(commands.Read(request with { Detail = DetailLevel.Full }).Value).Report;
        Assert.Equal(JsonSerializer.Serialize(summary.Summary, ReviewJson.Options), JsonSerializer.Serialize(full.Summary, ReviewJson.Options));
    }

    [Fact]
    public async Task ReadingNeverRunsParserOrLiveProject()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        Directory.Delete(_database.FullPath + ".review-inputs", true);
        var result = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value));
        Assert.IsType<AvailableTrialResult>(result.Value);
    }

    [Fact]
    public void UnknownSectionIsRejectedBeforeReadingStoredEvidence()
    {
        var outcome = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value,
            Section: "not-a-section"));
        Assert.False(outcome.Succeeded);
        Assert.Equal(FailureReason.InvalidArgument, outcome.Refusal!.Reason);
    }

    [Fact]
    public async Task LatestActiveTrialDoesNotSilentlyFallBack()
    {
        var ledger = CreateInterrupted();
        await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var jobs = new JobRepository(_database);
        var original = jobs.Get(Job)!;
        jobs.Create("job/new", "project", "trial", original.InputJson, "2026-01-02T00:00:00Z");
        var result = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value));
        Assert.Equal("job/new", Assert.IsType<PendingTrialResult>(result.Value).JobId);
    }

    [Fact]
    public async Task PrerequisiteEditMarksFreshnessWithoutRewritingFacts()
    {
        var prerequisite = CanonicalId.Mint("proposal/");
        var json = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = prerequisite.Value,
            operations = Array.Empty<object>() });
        var frozen = FrozenProposalRevision.Create(json);
        var proposals = new ProposalRepository(_database);
        proposals.SaveRevision(new ProposalRevisionRecord(prerequisite, frozen.IntentDigest, json,
            "proposed", null, null, null), SIL.Motif.Tests.TestFixtures.TestActors.Person.Identity);
        var ledger = CreateInterrupted([frozen]);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var commands = new TrialReviewCommands(_database);
        var request = new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value);
        var before = Assert.IsType<AvailableTrialResult>(commands.Read(request).Value).Report;
        Assert.DoesNotContain("prerequisite-unavailable", before.Freshness.Reasons);
        Assert.DoesNotContain("prerequisite-changed", before.Freshness.Reasons);
        var changed = FrozenProposalRevision.Create(JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" },
            proposalId = prerequisite.Value,
            operations = new[] { new { operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexSense/setGloss",
                target = CanonicalId.FromGuid(Guid.NewGuid()).Value, after = new { ws = "en", text = "changed" } } },
        }));
        proposals.SaveRevision(new ProposalRevisionRecord(prerequisite, changed.IntentDigest, changed.ProposalJson,
            "proposed", null, null, null), SIL.Motif.Tests.TestFixtures.TestActors.Person.Identity);
        var after = Assert.IsType<AvailableTrialResult>(commands.Read(request).Value).Report;
        Assert.Equal(FreshnessRelation.Historical, after.Freshness.Relation);
        Assert.Contains("prerequisite-changed", after.Freshness.Reasons);
        Assert.Equal(JsonSerializer.Serialize(before.Summary, ReviewJson.Options), JsonSerializer.Serialize(after.Summary, ReviewJson.Options));
    }

    [Fact]
    public async Task DraftHasDigestAndNullRevision()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;
        Assert.StartsWith("sha256:", report.Pins.IntentDigest);
        Assert.Null(report.Pins.Revision);
    }

    [Fact]
    public async Task EditingDraftMarksHistoricalWithoutChangingFrozenFacts()
    {
        var ledger = CreateInterrupted();
        var input = TrialJobInput.Parse(new JobRepository(_database).Get(Job)!.InputJson);
        void WriteDraft(string json)
        {
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Proposals SET CurrentIntentDigest=NULL,DraftName='draft',DraftJson=$json WHERE ProposalId=$id;";
            command.Parameters.AddWithValue("$id", _proposal.Value);
            command.Parameters.AddWithValue("$json", json);
            command.ExecuteNonQuery();
        }
        WriteDraft(input.Load(_database).Proposal.ProposalJson);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var commands = new TrialReviewCommands(_database);
        var request = new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value);
        var before = Assert.IsType<AvailableTrialResult>(commands.Read(request).Value).Report;
        Assert.DoesNotContain("proposal-changed", before.Freshness.Reasons);
        var operation = CanonicalId.Mint("operation/").Value;
        var target = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var changed = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" },
            proposalId = _proposal.Value, operations = new[] { new { operationId = operation, kind = "lexical/lexSense/setGloss",
                target, after = new { ws = "en", text = "changed" } } } });
        WriteDraft(changed);
        var after = Assert.IsType<AvailableTrialResult>(commands.Read(request).Value).Report;
        Assert.Contains("proposal-changed", after.Freshness.Reasons);
        Assert.Equal(JsonSerializer.Serialize(before.Summary, ReviewJson.Options), JsonSerializer.Serialize(after.Summary, ReviewJson.Options));
    }

    [Fact]
    public async Task PurgedDetailReturnsItsReasonAndRetainedSummaryTarget()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ReviewReports SET DetailAvailable=0 WHERE ReportId=$id;";
            command.Parameters.AddWithValue("$id", id.Value);
            command.ExecuteNonQuery();
        }
        var commands = new TrialReviewCommands(_database);
        var summary = commands.Read(new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value));
        Assert.True(summary.Succeeded);
        var detail = commands.Read(new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value, Detail: DetailLevel.Full));
        Assert.Equal("review.detail-unavailable", detail.Refusal!.Code);
        Assert.Equal("not-retained", detail.Refusal.Facts["reason"]);
        Assert.Contains(Uri.EscapeDataString(id.Value), detail.Refusal.Facts["summaryUri"]);
    }

    [Fact]
    public async Task PairedWarningsThatAreZeroOnBothSidesPublishIntegerZeros()
    {
        var ledger = CreateInterrupted() with { BeforeWarnings = [], AfterWarnings = [] };
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var warnings = new ReviewReportRepository(_database).ReadManifest(id)!.Summary.Summary.Warnings;
        Assert.Equal(0, warnings.NewCount);
        Assert.Equal(0, warnings.ResolvedCount);
        Assert.Equal(0, warnings.PreExistingCount);
        Assert.Null(warnings.Unavailable);
    }

    [Fact]
    public async Task WarningCountsThatWereNeverPairedSayWhyTheyAreNull()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var warnings = new ReviewReportRepository(_database).ReadManifest(id)!.Summary.Summary.Warnings;
        Assert.Null(warnings.NewCount);
        Assert.Equal("paired-warning-evidence-unavailable", warnings.Unavailable);
    }

    [Fact]
    public async Task PairedWarningsFromTheTrialProduceAFlagEvenWithoutParsimony()
    {
        var ledger = CreateInterrupted();
        var subject = new GrammarWarningPart("subject", GrammarWarningPartRole.Object)
            { SubjectGuid = "11111111-1111-1111-1111-111111111111" };
        var warning = new GrammarWarning(GrammarDiagnosticLevel.Warning, "label", [subject], [], "warning")
            { Code = "new-warning", Origin = GrammarFindingOrigin.Check };
        var id = await new TrialReviewPublisher(_database).PublishAsync(
            new ReviewPublishRequest(Job), ledger with { BeforeWarnings = [], AfterWarnings = [warning] });
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;
        var flag = Assert.Single(report.Summary.Flags, item => item.Id == ReviewFlagId.NewWarningsOrParsimony);
        Assert.Equal(1, Assert.IsType<NewFindingFacts>(flag.Facts).Warnings);
        Assert.DoesNotContain(report.Limitations, item => item.Code == "warnings-unavailable");
        Assert.Equal(report.Limitations.Count, report.Summary.Incomplete.EvidenceGapCount);
        var warningPage = new ReviewReportRepository(_database).ReadPage(new ReviewPageRequest("project", id, "warnings"));
        Assert.Equal(DiagnosticChange.Added, Assert.IsType<DiagnosticRow>(Assert.Single(warningPage.Items)).Change);
        var failures = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(_database).Read(
            new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value, Detail: DetailLevel.Failures, Section: "warnings")).Value).Report;
        var group = Assert.Single(Assert.Single(failures.Sections).Groups);
        Assert.Equal("warning/new-warning", group.Cause);
        Assert.IsType<DiagnosticRow>(Assert.Single(group.Samples));
        Assert.Equal(0, group.Remaining);
        Assert.Equal(EvidenceState.Partial, Assert.Single(report.FlagEvidence,
            item => item.Id == ReviewFlagId.NewWarningsOrParsimony).State);
    }

    [Fact]
    public async Task PromotedWarningAppearsInFlaggedAndFailurePages()
    {
        var ledger = CreateInterrupted();
        var subject = new GrammarWarningPart("subject", GrammarWarningPartRole.Object)
            { SubjectGuid = "11111111-1111-1111-1111-111111111111" };
        var warning = new GrammarWarning(GrammarDiagnosticLevel.Warning, "label", [subject], [], "warning")
            { Code = "promoted", Origin = GrammarFindingOrigin.Check };
        var info = warning with { Severity = GrammarDiagnosticLevel.Information };
        var id = await new TrialReviewPublisher(_database).PublishAsync(
            new ReviewPublishRequest(Job), ledger with { BeforeWarnings = [info], AfterWarnings = [warning] });
        var repository = new ReviewReportRepository(_database);
        var page = repository.ReadPage(new ReviewPageRequest("project", id, "warnings")
            { Flag = ReviewFlagId.NewWarningsOrParsimony });
        var row = Assert.IsType<DiagnosticRow>(Assert.Single(page.Items));
        Assert.Equal(DiagnosticChange.Changed, row.Change);
        Assert.Equal("info", row.BeforeSeverity);
        var failures = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(_database).Read(
            new ReviewReadRequest("project", _proposal.Value, ReportId: id.Value, Detail: DetailLevel.Failures, Section: "warnings")).Value).Report;
        Assert.Single(Assert.Single(failures.Sections).Groups);
    }

    [Fact]
    public async Task ConfiguredSetDescriptorsRemainAddressableFromEvidence()
    {
        var ledger = CreateInterrupted(configured: true);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var page = new ReviewReportRepository(_database).ReadPage(new ReviewPageRequest("project", id, "evidence"));
        var set = Assert.IsType<SetRow>(Assert.Single(page.Items));
        Assert.Equal("reference-set", set.Id);
        Assert.Equal(1, set.Memberships);
        Assert.Equal(1, set.Words);
    }

    [Fact]
    public async Task CapturedReadingsRemainAvailableWithoutProjectAccess()
    {
        var analysis = new ParseAnalysis([new ParseMorph("11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222", null, null)]);
        var ledger = CreateInterrupted(analysis: analysis);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var page = new ReviewReportRepository(_database).ReadChildren(new ReviewChildPageRequest("project", id, "readings", "case"));
        var row = Assert.IsType<ReadingRow>(Assert.Single(page.Items));
        Assert.Equal(Side.Before, row.Side);
        Assert.Equal("11111111-1111-1111-1111-111111111111", Assert.Single(row.Morphs).FormId);
    }

    [Fact]
    public async Task ExactWordSelectionReadsItsRetainedChildren()
    {
        var analysis = new ParseAnalysis([new ParseMorph("11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222", null, null)]);
        var ledger = CreateInterrupted(analysis: analysis);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger, CancellationToken.None);
        var result = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value,
            ReportId: id.Value, Word: "word"));
        var word = Assert.IsType<AvailableTrialResult>(result.Value).Report.Word!;
        Assert.Equal("case", word.Row.CaseKey);
        Assert.Single(word.Readings.Items);
    }

    [Fact]
    public async Task RefreshBindsLaterEvidenceOnlyInNewReport()
    {
        var ledger = CreateInterrupted();
        var publisher = new TrialReviewPublisher(_database);
        var firstId = await publisher.PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var first = repository.ReadManifest(firstId)!.Summary;
        var parsimony = new TrialParsimony(null, [new TrialParsimonyCheck("P-statement-unused", "statements",
            "Static", ParsimonyMeasureStatus.Computed, 0, 1, 3, false, null,
            [new TrialParsimonyFinding("finding/one", "sha256:" + new string('4', 64))], [], [], [])], []);
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Jobs SET ResultJson=$result WHERE JobId=$id;";
            command.Parameters.AddWithValue("$result",
                JsonSerializer.Serialize(new { parsimony }, MotifJson.CreateOptions()));
            command.Parameters.AddWithValue("$id", Job);
            command.ExecuteNonQuery();
        }
        var secondId = await publisher.PublishAsync(new ReviewPublishRequest(Job), ledger);
        Assert.NotEqual(firstId, secondId);
        Assert.Empty(first.Summary.Parsimony);
        var second = repository.ReadManifest(secondId)!.Summary;
        Assert.NotEmpty(second.Summary.Parsimony);
        Assert.Contains(second.Summary.Flags, item => item.Id == ReviewFlagId.NewWarningsOrParsimony);
        var page = repository.ReadPage(new ReviewPageRequest("project", secondId, "parsimony"));
        Assert.NotEmpty(page.Items);
        Assert.All(page.Items, row => Assert.Equal(FindingChange.Added, Assert.IsType<FindingRow>(row).Change));
        var failures = Assert.IsType<AvailableTrialResult>(new TrialReviewCommands(_database).Read(
            new ReviewReadRequest("project", _proposal.Value, ReportId: secondId.Value, Detail: DetailLevel.Failures, Section: "parsimony")).Value).Report;
        Assert.All(Assert.Single(failures.Sections).Groups, group => Assert.StartsWith("parsimony/", group.Cause));
        Assert.Equal(JsonSerializer.Serialize(first, ReviewJson.Options),
            JsonSerializer.Serialize(repository.ReadManifest(firstId)!.Summary, ReviewJson.Options));
    }

    [Fact]
    public async Task TraceWithoutPinnedParserDoesNotUseTheCurrentParserOrChangeTheReport()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        var repository = new ReviewReportRepository(_database);
        var before = JsonSerializer.Serialize(repository.ReadManifest(id)!.Summary, ReviewJson.Options);
        var command = new ReviewTraceCommands(_database);
        var trace = command.Produce(new ReviewTraceRequest("project", id, "case", Side.After));
        Assert.False(trace.Succeeded);
        Assert.Equal(RefusalCodes.TrialTraceUnavailable, trace.Refusal!.Code);
        Assert.Contains("pin", trace.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, JsonSerializer.Serialize(repository.ReadManifest(id)!.Summary, ReviewJson.Options));
    }

    private TrialReviewLedger CreateInterrupted(IReadOnlyList<FrozenProposalRevision>? prerequisites = null, ParseAnalysis? analysis = null,
        bool configured = false, string job = Job)
    {
        ReviewSetBinding[] sets = configured ? [new("reference-set", "Reference", "reference", "members", "expectations", "source", [])] : [];
        ReviewMembership[] memberships = configured ? [new("reference-set", "member", "reference", 1, null, null, [])] : [];
        var inputs = new FrozenReviewInputs("project", _proposal.Value, "scope", "manifest", null, sets, [],
            [new ReviewPlannedCase("case", "word-key", "word", "ws", null, memberships, [])]);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(_database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
        var proposalJson = JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(), proposalId = _proposal.Value, operations = Array.Empty<object>() });
        var input = new TrialJobInput(StoredProposalRevision.Content(_database, proposalJson), null,
            Prerequisites: prerequisites?.Select(item => StoredProposalRevision.Content(_database, item.ProposalJson)).ToArray(),
            ReviewInputs: reference);
        new JobRepository(_database).RecordInterrupted(job, "project", "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
        var row = new ParseWordEvidence("pangloss.parse-analysis", 0, "word", 0, false, true, false, analysis is null ? [] : [analysis], []);
        var ledger = new TrialReviewLedger(job, reference, [new("case", "word", "timed-out", row)], [], []);
        return TrialReviewEvidence.Interrupt(ledger, inputs, "after", "cancelled");
    }

    private void FillStore(long bytes)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS TestFiller (Blob BLOB); INSERT INTO TestFiller VALUES (zeroblob($bytes));";
        command.Parameters.AddWithValue("$bytes", bytes);
        command.ExecuteNonQuery();
    }

    private Refusal ReadFullDetail(ReviewReportId id)
    {
        var detail = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value,
            ReportId: id.Value, Detail: DetailLevel.Full, Section: "wordforms", Flag: ReviewFlagId.NewWordFailures));
        return detail.Refusal ?? throw new Xunit.Sdk.XunitException("Detail was readable.");
    }

    [Fact]
    public async Task DetailIsRetainedRightAfterATrialWhenTheStoreIsLarge()
    {
        var ledger = CreateInterrupted();
        FillStore(150_000_000);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        Assert.True(new ReviewReportRepository(_database).ReadManifest(id)!.DetailAvailable);
        var detail = new TrialReviewCommands(_database).Read(new ReviewReadRequest("project", _proposal.Value,
            ReportId: id.Value, Detail: DetailLevel.Full, Section: "wordforms"));
        Assert.True(detail.Succeeded);
    }

    [Fact]
    public async Task ARepeatTrialKeepsItsDetailAndTheSupersededOneNamesWhatEvictedIt()
    {
        var firstLedger = CreateInterrupted();
        var first = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), firstLedger);
        var secondLedger = CreateInterrupted(job: "job/review-2");
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ReviewReports SET DetailBytes=99999000 WHERE ReportId=$id;";
            command.Parameters.AddWithValue("$id", first.Value);
            command.ExecuteNonQuery();
        }
        var second = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest("job/review-2"), secondLedger);
        var repository = new ReviewReportRepository(_database);
        Assert.NotEqual(first.Value, second.Value);
        Assert.True(repository.ReadManifest(second)!.DetailAvailable);
        Assert.False(repository.ReadManifest(first)!.DetailAvailable);
        var refusal = ReadFullDetail(first);
        Assert.Equal("detail-superseded", refusal.Facts["reason"]);
        Assert.Contains("superseded", refusal.Message);
        Assert.Contains("rerun", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefusalAfterTheProposalIsDecidedSaysSoAndHowToGetItBack()
    {
        var ledger = CreateInterrupted();
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(Job), ledger);
        using (var connection = _database.OpenConnection())
        {
            using var transaction = connection.BeginTransaction();
            ReviewReportRetention.DropDetail(connection, transaction, _proposal.Value, "2026-01-02T00:00:00Z");
            transaction.Commit();
        }
        var refusal = ReadFullDetail(id);
        Assert.Equal("detail-released", refusal.Facts["reason"]);
        Assert.Contains("decision", refusal.Message);
        Assert.Contains("Trial", refusal.Message);
    }

    public void Dispose()
    {
        _database.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
