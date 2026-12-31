using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.LcmUtils;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Core.Text;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

using SIL.Motif.Contract.Commands;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// A gold word whose parse cannot say what it kept blocks Apply, whether that parse is its own or the lowercase form's
/// that alone read it before the change.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GoldWordStopApplyTests(PristineProjectFixture pristine) : ApplyPromotionGatingFixtureBase(pristine)
{
    [Theory]
    [InlineData("lowercase", "A", false, false)]
    [InlineData("lowercase", "none", false, true)]
    [InlineData("lowercase", "capped", false, true)]
    [InlineData("lowercase", "capped", true, false)]
    [InlineData("lowercase", "memory", false, true)]
    [InlineData("lowercase", "memory", true, false)]
    [InlineData("lowercase", "time", false, true)]
    [InlineData("lowercase", "time", true, true)]
    [InlineData("lowercase", "absent", false, true)]
    [InlineData("lowercase", "absent", true, true)]
    [InlineData("lowercase", "inexact", false, true)]
    [InlineData("lowercase", "inexact", true, true)]
    [InlineData("own", "capped", false, true)]
    [InlineData("own", "capped", true, false)]
    [InlineData("own", "memory", false, true)]
    [InlineData("own", "memory", true, false)]
    [InlineData("own", "time", false, true)]
    [InlineData("own", "time", true, true)]
    [InlineData("own", "absent", false, true)]
    [InlineData("own", "absent", true, true)]
    public void ApplyIsHeldUnlessTheStopIsExpected(string read, string after, bool expectCapped, bool held)
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("gold-stop", "stopped gold word gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var report = RecordStoppedGoldWord(proposalId, read == "lowercase", after);
        if (expectCapped) report = ExpectCapped(proposalId);

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person,
            new ApplyAttribution("Review confirmed"), NoTrial: true));

        var said = report.Gate!.State + " | " + report.Gate.Reason + " | " + applied.Refusal?.Message;
        Assert.True(held == (report.Gate.State != TrialGateState.Green), said);
        Assert.True(held == !applied.Succeeded, said);
        if (held) Assert.Equal("apply.trial-gate", applied.Refusal!.Code);
    }

    private ReportView ExpectCapped(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
        var produced = new TrialReviewCommands(database).ProduceAsync(new ReviewProduceRequest(key, proposalId, null, null,
            null, null, null, ["Alpha"], TestActors.Person.Identity)).GetAwaiter().GetResult();
        Assert.True(produced.Succeeded, produced.Refusal?.Message);
        var report = Assert.IsType<AvailableTrialResult>(produced.Value).Report;
        PinReportParser(database, new ReviewReportId(report.ReportId), "green");
        return report;
    }

    // "after" is the later parse of whichever form read Alpha before.
    private ReportView RecordStoppedGoldWord(string proposalId, bool throughLowercase, string after)
    {
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "gold.jsonl"),
        [
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}",
            "{\"caseId\":\"case-Alpha\",\"word\":\"Alpha\",\"writingSystemId\":\"ws\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}",
        ]);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var key = ProjectWorkspaceKey.Compute(project);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var saved = new BaselineRepository(database).GetCurrent(key)!;
        var baseline = saved.Token;
        var manifest = ReviewWordSetManifestReader.Read(Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "gold.jsonl"), "regression");
        var inputs = new FrozenReviewInputs(key, proposalId, "scope", "manifest", null,
            [new ReviewSetBinding("gold", "Gold", "regression", "members", "expectations", manifest.SourceDigest, [])], [],
            [new ReviewPlannedCase("case-Alpha", "key-Alpha", "Alpha", "ws", null,
                [new ReviewMembership("gold", "case-Alpha", "regression", 1, null, null, [])], [])]);
        inputs = inputs with { DeclaredGate = DeclaredTrialGatePolicy.Capture(new ProjectConfigurationReader().Read(project), inputs) };
        var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline,
            BaselineSidecarDigest = ProgressSourceIdentity.CaptureSidecars(saved.FwDataPath)!.Digest,
            BeforeExpansionForms = throughLowercase ? new Dictionary<string, string> { ["case-Alpha"] = "alpha" } : null,
        });
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposal.ProposalJson!), null, ReviewInputs: reference)
        { Build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()) };

        ParseAnalysis Raw(char form) => new([new ParseMorph(new string(form, 8) + "-1111-1111-1111-111111111111",
            "33333333-3333-3333-3333-333333333333", null, null)]);
        ParseAnalysis Signed(char form) => new ReadingSignatureReader(null).Capture(Raw(form));
        (string Outcome, ParseWordEvidence Evidence)? Parse(string word, string kind)
        {
            var none = new ParseWordEvidence("pangloss.parse-analysis", 0, word, 0, false, false, false, [], []);
            return kind switch
            {
                "A" => ("analysed", none with { Analyses = [Signed('1')] }),
                "B" => ("analysed", none with { Analyses = [Signed('2')] }),
                "inexact" => ("analysed", none with { Analyses = [Raw('1')] }),
                "none" => ("no-analysis", none),
                "rejected" => ("skipped", none with { InvalidShape = true }),
                "capped" => ("capped", none with { Capped = true }),
                "memory" => ("memory-capped", none with { Capped = true }),
                "time" => ("timed-out", none with { TimedOut = true }),
                _ => null,
            };
        }
        TrialReviewObservation Observed((string Outcome, ParseWordEvidence Evidence) parse) =>
            new("case-Alpha", "Alpha", parse.Outcome, parse.Evidence);
        AssessedWord Word((string Outcome, ParseWordEvidence Evidence) parse) =>
            new(parse.Evidence.Word, parse.Outcome, []) { Morphology = parse.Evidence };

        var before = Observed(Parse("Alpha", throughLowercase ? "rejected" : "A")!.Value);
        if (throughLowercase) before = before with { ExpandedForms = [Parse("alpha", "A")!.Value.Evidence] };
        var written = throughLowercase ? Parse("Alpha", "B") : Parse("Alpha", after);
        var words = new List<AssessedWord>();
        if (written is { } own) words.Add(Word(own));
        if (throughLowercase && Parse("alpha", after) is { } lower) words.Add(Word(lower) with { LowercaseOf = "Alpha" });
        // A word the Trial never parsed leaves its row out; another word keeps the Assessment from being empty.
        if (words.Count == 0) words.Add(Word(Parse("unrelated", "none")!.Value));
        var afterAssessmentId = "assessment/" + Guid.NewGuid().ToString("N");
        var selection = Selection.Create("scope", words.Select(word => word.Word).ToArray());
        new AssessmentRepository(database).Record(new NewAssessmentRecord(afterAssessmentId, null, null, "pangloss",
            "Coverage", "{}", "scope", new AssessmentSubject.Words(selection, "none", "1"),
            JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
            new AssessmentRecordMaterial.Words(words.ToArray(), null)));
        input = input with { ReviewBeforePartial = TrialReviewEvidence.StoreBefore(database, [before]) };
        var jobs = new JobRepository(database);
        var job = jobs.Create("gate-" + Guid.NewGuid().ToString("N"), key, "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
        var running = jobs.Transition(job.JobId, JobStatus.Running);
        if (StoredTrialJob.LatestDryRunJson(jobs, key, proposalId) is { } dryRunJson)
            running = jobs.PublishDryRun(running.JobId, dryRunJson, running.Version);
        jobs.Transition(running.JobId, JobStatus.Completed, JsonSerializer.Serialize(new
        {
            baselineToken = baseline, assessmentIds = Array.Empty<string>(), allWords = false,
            droppedGrammar = new DroppedGrammar([], 0), build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
            reviewAfter = new[] { new ReviewAfterPartition("ws", ["case-Alpha"], [afterAssessmentId]) },
        }, MotifJson.CreateOptions()));
        var reportId = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(job.JobId),
            new TrialReviewLedger(job.JobId, reference, [before], written is { } row ? [Observed(row)] : [], []))
            .GetAwaiter().GetResult();
        PinReportParser(database, reportId, "green");
        return new ReviewReportRepository(database).ReadManifest(reportId)!.Summary;
    }
}
