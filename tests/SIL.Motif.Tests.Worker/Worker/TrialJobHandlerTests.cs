using SIL.Motif.Host.Timing;
using SIL.Motif.Host;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Preferences;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Proves a Trial's job-handler contract: it opens the published Baseline exactly once, does not move the
/// Proposal it measures, and a Draft with no committed revision still produces citable Assessments.
/// </summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed partial class TrialJobHandlerTests : IDisposable
{
    private readonly string _root =
        MachineScope.Scratch("SIL.Motif.TrialJobHandlerTests", Guid.NewGuid().ToString("N"));
    private readonly string _publishedRoot;
    private readonly CountingFwDataProjectLoader _loader = new();
    private readonly ProjectLocator _project;
    private readonly MotifDatabase _database;
    private readonly JobRepository _jobs;
    private readonly BaselineRepository _baselines;
    private readonly ProposalRepository _proposals;
    private readonly AssessmentRepository _assessments;
    private readonly List<string> _trialScratchPaths = [];
    private readonly BaselineToken _token;
    private readonly SeededProject _seed;
    private readonly Guid _opinionAnalysisId;
    private readonly Guid _phonologicalDataId;
    private readonly ITestOutputHelper _output;

    public TrialJobHandlerTests(PristineProjectFixture pristine, ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);

        _seed = pristine.Seed;
        var template = PublishedBaselineTemplate<TrialTemplateIds>.Get("trial-wordforms", pristine, master =>
            new TrialTemplateIds(SeedWordformsForSelectionTests(master), master.LangProject.PhonologicalDataOA.Guid));
        _opinionAnalysisId = template.Metadata.OpinionAnalysisId;
        _phonologicalDataId = template.Metadata.PhonologicalDataId;

        _publishedRoot = Path.Combine(_root, "published");
        var fwDataPath = template.CopyTo(_publishedRoot);
        _project = new ProjectLocator(Path.Combine(_root, "live", NewLangProjFixture.ProjectName + ".fwdata"),
            "live-project-identity");

        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "motif.db"), _project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        _jobs = new JobRepository(_database);
        _baselines = new BaselineRepository(_database);
        _proposals = new ProposalRepository(_database);
        _assessments = new AssessmentRepository(_database);

        _token = new BaselineToken("live-project-identity", "sha256:" + new string('a', 64), "1",
            "2026-08-29T00:00:00Z", "sha256:" + new string('b', 64));
        _baselines.Record(ProjectWorkspaceKey.Compute(_project),
            new BaselinePublication(_publishedRoot, fwDataPath, _token),
            DateTimeOffset.Parse("2026-08-29T00:00:00Z"), DateTimeOffset.Parse("2026-08-29T00:00:00Z"),
            template.Projection);
    }

    public void Dispose()
    {
        foreach (var path in _trialScratchPaths)
        {
            try { Directory.Delete(path, recursive: true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    internal async Task AssertProhibitionTrialParityAsync()
    {
        var (proposalId, json, targets) = PrepareDisabledProhibitions();
        _proposals.CreateDraft("working", proposalId, json, TestActors.Person.Identity);
        var source = Directory.GetFiles(_publishedRoot, "*.fwdata", SearchOption.AllDirectories).Single();
        using var invoker = new PanGlossInvoker();
        var baseline = Assert.IsType<PanGlossOutcome.Completed>(await invoker.RunAsync(
            new PanGlossRequest.Batch(source, ["pabago", "bago"], null) { CollectAnalyses = true },
            "prohibition baseline", CancellationToken.None));
        Assert.All(ParseMorphEvidence.Read(baseline.MorphologyOutput!, ["pabago", "bago"]),
            word => Assert.Single(word.Analyses));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(new TrialParserPaths(_root), invoker);
        var handler = BuildHandler(lanes, assessor, grammarHealth: (path, name, wait, token) =>
            TrialGrammarCheck.RunAsync(invoker, "prohibition Trial", StoredAnalysisComparison.Budget,
                path, name, token, wait));

        var job = RunAndFinish(handler, CreateTrialJob(json, ["pabago", "bago"]));

        Assert.True(job.Status == JobStatus.Completed, job.Status + ": " + job.ResultJson);
        var record = _assessments.Get(_assessments.ListByProposal(proposalId).First().AssessmentId);
        var invocation = Assert.IsType<BatchInvocationEvidence>(record.Invocation);
        using (var candidate = new FwDataProjectLoader().LoadScratchCopy(invocation.SourcePath!))
            foreach (var target in targets)
                Assert.False(candidate.ServiceLocator.GetInstance<IMoAdhocProhibRepository>().GetObject(target).Disabled);
        var candidateWords = record.Words!.ToDictionary(word => word.Word,
            word => Assert.IsType<ParseWordEvidence>(word.Morphology));
        Assert.Empty(candidateWords["pabago"].Analyses);
        Assert.Single(candidateWords["bago"].Analyses);
        Assert.Equal("draft", _proposals.Get(proposalId).Status);
        using (var applied = new FwDataProjectLoader().LoadScratchCopy(source))
        {
            var proposal = ProposalJsonParser.Parse(json);
            var dryRun = ScratchDryRun.Of(applied, proposal);
            SIL.Motif.Runner.Apply.ProposalApplier.Apply(applied, proposal, dryRun.Anchor, "motif-tests", "", ApplyModes.Person);
            new FwDataProjectLoader().SavePrivate(applied);
            foreach (var target in targets)
                Assert.False(applied.ServiceLocator.GetInstance<IMoAdhocProhibRepository>().GetObject(target).Disabled);
        }
        var afterApply = Assert.IsType<PanGlossOutcome.Completed>(await invoker.RunAsync(
            new PanGlossRequest.Batch(source, ["pabago", "bago"], null) { CollectAnalyses = true },
            "applied prohibitions", CancellationToken.None));
        foreach (var word in ParseMorphEvidence.Read(afterApply.MorphologyOutput!, ["pabago", "bago"]))
            AssertSameAnalyses(candidateWords[word.Word].Analyses, word.Analyses);
    }

    /// <summary>Compares whole analyses; Signature and acceptance count wherever both sides carry them.</summary>
    private static void AssertSameAnalyses(IReadOnlyList<ParseAnalysis> expected, IReadOnlyList<ParseAnalysis> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            var (left, right) = (expected[index], actual[index]);
            var signed = left.Signature is not null && right.Signature is not null;
            var accepted = left.MorphemeAcceptance is not null && right.MorphemeAcceptance is not null;
            ParseAnalysis Comparable(ParseAnalysis item) => item with
            {
                Signature = signed ? item.Signature : null,
                MorphemeAcceptance = accepted ? item.MorphemeAcceptance : null,
            };
            Assert.Equal(JsonSerializer.Serialize(Comparable(left)), JsonSerializer.Serialize(Comparable(right)));
        }
    }

    [Fact]
    public void AnalysisComparisonCatchesASignatureMismatch()
    {
        var morph = new ParseMorph(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), null, null);
        ReadingMorpheme Of(string id) => new(id, null, [], ReadingSenseStatus.Unresolved, id, id, null, true, null, []);
        var first = new ParseAnalysis([morph]) { Signature = new([Of(CanonicalId.FromGuid(Guid.NewGuid()).Value)]) };
        var second = new ParseAnalysis([morph]) { Signature = new([Of(CanonicalId.FromGuid(Guid.NewGuid()).Value)]) };
        AssertSameAnalyses([first], [first with { }]);
        AssertSameAnalyses([first], [new ParseAnalysis([morph])]);
        Assert.ThrowsAny<Exception>(() => AssertSameAnalyses([first], [second]));
        Assert.ThrowsAny<Exception>(() => AssertSameAnalyses([first], [new ParseAnalysis([morph with { Form = null }])]));
    }

    private (CanonicalId ProposalId, string Json, Guid[] Targets) PrepareDisabledProhibitions()
    {
        var source = Directory.GetFiles(_publishedRoot, "*.fwdata", SearchOption.AllDirectories).Single();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(source);
        var (prefix, stem) = ProhibitionParserProject.Seed(cache);
        var allomorph = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
        var morpheme = cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var rules = cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC;
            rules.Add(allomorph);
            allomorph.FirstAllomorphRA = prefix.LexemeFormOA;
            allomorph.RestOfAllosRS.Add(stem.LexemeFormOA);
            allomorph.Adjacency = 0;
            allomorph.Disabled = true;
            rules.Add(morpheme);
            morpheme.FirstMorphemeRA = prefix.MorphoSyntaxAnalysesOC.Single();
            morpheme.RestOfMorphsRS.Add(stem.MorphoSyntaxAnalysesOC.Single());
            morpheme.Adjacency = 0;
            morpheme.Disabled = true;
        });
        var operations = new IMoAdhocProhib[] { allomorph, morpheme }.SelectMany(rule =>
            SIL.Motif.Runner.Composers.EditAdhocProhibitionComposer.Build(cache,
                new(CanonicalId.FromGuid(rule.Guid), true, false))).ToArray();
        var proposalId = CanonicalId.Mint();
        var json = JsonSerializer.Serialize(new
        {
            contractVersions = new { grammar = "1.0" }, proposalId = proposalId.Value,
            operations = operations.Select(operation => new
            {
                operationId = operation.OperationId.Value, kind = operation.Kind,
                target = operation.Target!.Value.Value, after = operation.After,
            }).ToArray(),
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (proposalId, json, [allomorph.Guid, morpheme.Guid]);
    }

    private sealed class TrialParserPaths(string root) : IAssessorCachePathResolver
    {
        public string DirectoryFor(string id)
        {
            var parent = Path.Combine(root, "parser-assessments");
            Directory.CreateDirectory(parent);
            return Path.Combine(parent, id);
        }
    }

    [Fact]
    public void AFailedCandidateWriteKeepsTheDryRunAndPublishesNoAssessment()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var (proposalId, json, targets) = PrepareDisabledProhibitions();
        SaveCommittedProposal(proposalId, json);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            prepareForAssessment: (cache, token) =>
            {
                foreach (var target in targets)
                    Assert.False(cache!.ServiceLocator.GetInstance<IMoAdhocProhibRepository>().GetObject(target).Disabled);
                var backup = Path.ChangeExtension(cache!.ProjectId.Path, "bak");
                if (File.Exists(backup)) File.Delete(backup);
                Directory.CreateDirectory(backup);
                return DefaultPrepareForAssessment(cache, token);
            });

        var job = RunAndFinish(handler, CreateTrialJob(json));

        Assert.True(job.DryRunPublished);
        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, job.Status);
        Assert.Empty(_assessments.ListByProposal(proposalId));
    }

    [Fact]
    public void BudgetStopIsTerminalAndDoesNotPublishCandidateAssessments()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "trial text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        TrialJobHandler.BudgetStopForTests.Value = stop.Token;
        try
        {
            var finished = RunAndFinish(handler, job);
            Assert.Equal(JobStatus.StoppedByBudget, finished.Status);
            Assert.Contains("parsing had not started", finished.ResultJson);
            Assert.DoesNotContain("words done", finished.ResultJson);
            Assert.Empty(_assessments.ListByProposal(proposalId));
        }
        finally { TrialJobHandler.BudgetStopForTests.Value = null; }
    }

    [Fact]
    public async Task BudgetClockIncludesTimeSinceClaim()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "claim clock");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "clock-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromMinutes(5))!;
        Assert.Equal(job.JobId, claimed.JobId);
        TrialJobHandler.BudgetDurationForTests.Value = TimeSpan.FromMilliseconds(50);
        try
        {
            lane.Advance(TimeSpan.FromMilliseconds(100));
            var claim = new ClaimedJob(_jobs, claimed);
            var outcome = await handler.RunAsync(claim, _project, CancellationToken.None);
            Assert.Equal(JobStatus.StoppedByBudget, outcome!.Status);
            Assert.True(new JobClaims(_database).Finish(job.JobId, claimed.ClaimToken!, outcome.Status, outcome.Category, outcome.ResultJson));
            Assert.Equal(JobStatus.StoppedByBudget, _jobs.Get(job.JobId)!.Status);
            Assert.Empty(_assessments.ListByProposal(proposalId));
        }
        finally { TrialJobHandler.BudgetDurationForTests.Value = null; }
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("success")]
    public void AKilledParserFailsTheTrialEvenWhenItWroteACompleteBatch(string mode)
    {
        var parserPath = FakeParser.Copy(Path.Combine(_root, "killed-parser"));
        FakeParser.BehaveBesideExecutable(parserPath, new { mode = mode == "fail" ? "killed" : mode, killOnExit = mode == "success" });
        using var invoker = new PanGlossInvoker(parserPath,
            new MachinePanGlossQueue(["Local\\MotifTrialKilled-" + Guid.NewGuid().ToString("N")]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker"))), invoker);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "killed trial");
        SaveCommittedProposal(proposalId, proposalJson);

        var finished = RunAndFinish(BuildHandler(lanes, assessor), CreateTrialJob(proposalJson, ["motifa"]));

        _output.WriteLine($"Parser termination: {finished.Status}, {finished.FailureCategory}, {finished.ResultJson}");
        Assert.Equal(JobStatus.Failed, finished.Status);
        Assert.Equal("parser-killed", JobFailureCategoryJson.ToWire(finished.FailureCategory));
        Assert.True(finished.DryRunPublished);
    }

    [Fact]
    public void AWordPastTheWordLimitFailsTheTrialAndStoresNoMeasurement()
    {
        var parserPath = FakeParser.CopyReportingVersion(Path.Combine(_root, "not-parsed-trial"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parserPath, new
        {
            words = new[] { new { word = "motifa", outcome = "not-parsed" } },
        });
        using var invoker = new PanGlossInvoker(parserPath,
            new MachinePanGlossQueue(["Local\\MotifTrialNotParsed-" + Guid.NewGuid().ToString("N")]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker"))), invoker);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "not parsed trial");
        SaveCommittedProposal(proposalId, proposalJson);

        var finished = RunAndFinish(BuildHandler(lanes, assessor), CreateTrialJob(proposalJson, ["motifa"]));

        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, finished.Status);
        Assert.Contains("1 word", finished.ResultJson);
        Assert.Contains("--max-words all", finished.ResultJson);
        Assert.Contains("0.50.0", finished.ResultJson);
        Assert.Empty(_assessments.ListByProposal(proposalId));
    }

    [Theory]
    [InlineData("describe", false)]
    [InlineData("version", false)]
    [InlineData("describe", true)]
    [InlineData("version", true)]
    public void ATerminatedParserProbeFailsTheTrialAndRetainsItsDryRun(string probe, bool memory)
    {
        var parser = FakeParser.CopyWithSentinel(Path.Combine(_root, "probe-parser"),
            "_fake-pangloss-record-invocations");
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "Out of memory.\n" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, probe, failure);
        using var invoker = new PanGlossInvoker(parser);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(new TrialParserPaths(_root), invoker);
        var handler = BuildHandler(lanes, assessor, grammarHealth: (path, name, wait, token) =>
            TrialGrammarCheck.RunAsync(invoker, "terminated parser probe", StoredAnalysisComparison.Off,
                path, name, token, wait));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "probe termination");
        SaveCommittedProposal(proposalId, proposalJson);

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson, ["motifa"]));

        Assert.Equal(JobStatus.Failed, finished.Status);
        Assert.Equal(memory ? JobFailureCategory.OutOfMemory : JobFailureCategory.ParserKilled, finished.FailureCategory);
        using var detail = JsonDocument.Parse(finished.ResultJson!);
        Assert.Equal(memory ? "assess.out-of-memory" : "assess.parser-killed",
            detail.RootElement.GetProperty("code").GetString());
        Assert.True(finished.DryRunPublished);
        Assert.NotNull(finished.DryRunJson);
        Assert.Empty(_assessments.ListByProposal(proposalId));
        if (probe == "version") Assert.Contains("batch", FakeParser.Invocations(parser));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ATerminatedGrammarCheckFailsTheTrialAndRetainsItsDryRun(bool baseline, bool memory)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "grammar-killed-parser"));
        var failure = memory
            ? (object)new { mode = "fail", exitCode = 1, standardError = "memory allocation of 4096 bytes failed" }
            : new { mode = "killed" };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "grammar-health",
            baseline ? new { mode = "success" } : failure, failure);
        using var invoker = new PanGlossInvoker(parser);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(new TrialParserPaths(_root), invoker);
        var handler = BuildHandler(lanes, assessor, grammarHealth: (path, name, wait, token) =>
            TrialGrammarCheck.RunAsync(invoker, "terminated grammar check", StoredAnalysisComparison.Off,
                path, name, token, wait));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "grammar termination");
        SaveCommittedProposal(proposalId, proposalJson);

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson, ["motifa"]));

        Assert.Equal(JobStatus.Failed, finished.Status);
        Assert.Equal(memory ? JobFailureCategory.OutOfMemory : JobFailureCategory.ParserKilled, finished.FailureCategory);
        using var detail = JsonDocument.Parse(finished.ResultJson!);
        Assert.Equal(memory ? "assess.out-of-memory" : "assess.parser-killed",
            detail.RootElement.GetProperty("code").GetString());
        Assert.True(finished.DryRunPublished);
        Assert.NotNull(finished.DryRunJson);
        Assert.Empty(_assessments.ListByProposal(proposalId));
    }

    [Fact]
    public void ATrialOfACapitalisedWordRecordsItsLowercaseWordformAsARowOfItsOwn()
    {
        var parserPath = FakeParser.Copy(Path.Combine(_root, "lowercase-parser"));
        FakeParser.BehaveBesideExecutable(parserPath, new
        {
            words = new[] { new { word = "zzmotiftrialanalysed", outcome = "complete" } },
        });
        using var invoker = new PanGlossInvoker(parserPath,
            new MachinePanGlossQueue(["Local\\MotifTrialLowercase-" + Guid.NewGuid().ToString("N")]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker"))), invoker);
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "lowercase trial");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, ["Zzmotiftrialanalysed"]);

        var finished = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, finished.Status);
        var recorded = _assessments.ListByProposal(proposalId).Select(item => _assessments.Get(item.AssessmentId))
            .First(item => item.Words is { Count: > 0 });
        Assert.Equal(["Zzmotiftrialanalysed"], recorded.Selection.Words);
        Assert.Equal(["Zzmotiftrialanalysed", "zzmotiftrialanalysed"], recorded.Words!.Select(row => row.Word));
        Assert.Equal("analysed", recorded.Words![1].Outcome);
    }

    [Fact]
    public async Task BudgetTimerStopsTheWorkerParserProcess()
    {
        var parserPath = FakeParser.Copy(Path.Combine(_root, "budget-parser"));
        var heartbeat = Path.Combine(_root, "budget-heartbeat");
        var processIdPath = Path.Combine(_root, "budget-parser-id");
        FakeParser.BehaveBesideExecutable(parserPath, new { heartbeatPath = heartbeat, processIdPath });
        using var invoker = new PanGlossInvoker(parserPath);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker"))), invoker);
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "budget test");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false);
        using var lane = new SteppedLane(DateTimeOffset.UtcNow);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "budget-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromMinutes(5))!;
        Assert.Equal(job.JobId, claimed.JobId);
        TrialJobHandler.BudgetDurationForTests.Value = TimeSpan.FromSeconds(12);
        using var installed = TimingLanes.Use(lane);
        try
        {
            var pending = handler.RunAsync(new ClaimedJob(_jobs, claimed), _project, CancellationToken.None);
            await Wait.ForAsync(() => (File.Exists(heartbeat) && File.Exists(processIdPath)) || pending.IsCompleted,
                TimeSpan.FromSeconds(20));
            Assert.True(File.Exists(heartbeat) && File.Exists(processIdPath), "The held fake parser did not start.");
            var processId = int.Parse(File.ReadAllText(processIdPath), System.Globalization.CultureInfo.InvariantCulture);
            Assert.False(pending.IsCompleted);
            lane.Advance(TimeSpan.FromSeconds(12));
            var outcome = await Wait.Bound(pending, "the queued run settled");
            Assert.Equal(JobStatus.StoppedByBudget, outcome!.Status);
            Assert.Contains("1 not done", outcome.ResultJson);
            try
            {
                using var parser = Process.GetProcessById(processId);
                await Wait.Bound(parser.WaitForExitAsync(), "the parser process exited");
                Assert.True(parser.HasExited);
            }
            catch (ArgumentException) { }
            Assert.Empty(_assessments.ListByProposal(proposalId));
        }
        finally { TrialJobHandler.BudgetDurationForTests.Value = null; }
    }

    [Fact]
    public async Task ABudgetStopCountsCaseVariantRowsOnBothSidesAndSizesTheNextLimit()
    {
        var parserPath = FakeParser.Copy(Path.Combine(_root, "counted-parser"));
        var release = Path.Combine(_root, "counted-release");
        FakeParser.BehaveBesideExecutable(parserPath, new { streamProgress = true, holdEachWordUntil = release });
        File.WriteAllText(release + ".0", "");
        File.WriteAllText(release + ".1", "");
        using var invoker = new PanGlossInvoker(parserPath, new MachinePanGlossQueue(UniqueParserSlotNames("count")));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker"))), invoker);
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "counted rows");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, ["Zzmotiffirst", "Zzmotifsecond"], startRunning: false);
        using var lane = new SteppedLane(DateTimeOffset.UtcNow);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "count-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromMinutes(5))!;
        Assert.Equal(job.JobId, claimed.JobId);
        TrialJobHandler.BudgetDurationForTests.Value = TimeSpan.FromSeconds(240);
        using var installed = TimingLanes.Use(lane);
        try
        {
            var pending = handler.RunAsync(new ClaimedJob(_jobs, claimed), _project, CancellationToken.None);
            await Wait.ForAsync(() => pending.IsCompleted || CompletedRows(job.JobId) == 2, TimeSpan.FromSeconds(30));
            Assert.False(pending.IsCompleted);
            lane.Advance(TimeSpan.FromSeconds(240));
            var outcome = await Wait.Bound(pending, "the queued run settled");

            using var result = JsonDocument.Parse(outcome!.ResultJson!);
            Assert.Equal(2, result.RootElement.GetProperty("wordsDone").GetInt32());
            Assert.Equal(2, result.RootElement.GetProperty("wordsNotDone").GetInt32());
            Assert.Equal("Parsing stopped at the time limit of 240 seconds: 2 words done, 2 not done. " +
                "No Assessment was saved. Run it again with `motif trial --max-seconds 600`. That is an estimate: " +
                "the whole run at the measured rate, times 1.25, rounded up to 5 minutes.",
                result.RootElement.GetProperty("message").GetString());
        }
        finally { TrialJobHandler.BudgetDurationForTests.Value = null; }
    }

    // The job's progress is either a stage or a word count; only a word count has rows.
    private int CompletedRows(string jobId) => _jobs.Get(jobId)?.ProgressJson is { } json
        ? JsonSerializer.Deserialize<TrialWordProgress>(json)?.Completed ?? 0
        : 0;

    [Theory]
    [InlineData(null, 3599, JobStatus.Completed)]
    [InlineData(null, 3600, JobStatus.StoppedByBudget)]
    [InlineData(7200, 3600, JobStatus.Completed)]
    [InlineData(600, 600, JobStatus.StoppedByBudget)]
    public async Task TheQueuedTimeLimitArmsTheTrialAndTheDefaultIsUnchanged(int? budgetSeconds, int elapsed,
        JobStatus expected)
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "queued limit");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false, budgetSeconds: budgetSeconds);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "limit-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromHours(3))!;
        Assert.Equal(job.JobId, claimed.JobId);

        lane.Advance(TimeSpan.FromSeconds(elapsed));
        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, claimed), _project, CancellationToken.None);

        // A completed Trial records its own end and returns no outcome.
        Assert.Equal(expected, outcome?.Status ?? _jobs.Get(job.JobId)!.Status);
    }

    [Fact]
    public async Task SlotWaitExceedsBudgetWithoutStoppingTheTrial()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new SlotWaitingAssessor(async (_, onAdmissionWait, token) =>
        {
            lane.Advance(TimeSpan.FromSeconds(20));
            onAdmissionWait?.Invoke(true);
            lane.Advance(TimeSpan.FromMinutes(45));
            onAdmissionWait?.Invoke(false);
            lane.Advance(TimeSpan.FromSeconds(30));
            token.ThrowIfCancellationRequested();
            await Task.CompletedTask;
        });
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "slot wait excluded");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false, budgetSeconds: 60);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "wait-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromHours(3))!;

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, claimed), _project, CancellationToken.None);

        Assert.Equal(JobStatus.Completed, outcome?.Status ?? _jobs.Get(job.JobId)!.Status);
    }

    [Fact]
    public async Task ActiveWorkExceedingBudgetAfterSlotWaitStopsTheTrial()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new SlotWaitingAssessor(async (_, onAdmissionWait, token) =>
        {
            lane.Advance(TimeSpan.FromSeconds(30));
            onAdmissionWait?.Invoke(true);
            lane.Advance(TimeSpan.FromMinutes(45));
            onAdmissionWait?.Invoke(false);
            lane.Advance(TimeSpan.FromSeconds(30));
            token.ThrowIfCancellationRequested();
            await Task.CompletedTask;
        });
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "active budget enforced");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false, budgetSeconds: 60);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "active-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromHours(3))!;

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, claimed), _project, CancellationToken.None);

        Assert.Equal(JobStatus.StoppedByBudget, outcome?.Status ?? _jobs.Get(job.JobId)!.Status);
        Assert.Empty(_assessments.ListByProposal(proposalId));
    }

    [Fact]
    public async Task ExternalCancellationDuringSlotWaitCancelsPromptly()
    {
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        using var external = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assessor = new SlotWaitingAssessor(async (_, onAdmissionWait, token) =>
        {
            onAdmissionWait?.Invoke(true);
            try
            {
                waiting.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                onAdmissionWait?.Invoke(false);
            }
        });
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "cancel during wait");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false, budgetSeconds: 60);
        var claimed = new JobClaims(_database, lane.Clock).Claim(ProjectWorkspaceKey.Compute(_project), "cancel-worker",
            JobTimestamp.FormatUtc(lane.Clock.GetUtcNow()), TimeSpan.FromHours(3))!;

        var pending = handler.RunAsync(new ClaimedJob(_jobs, claimed), _project, external.Token);
        await Wait.Bound(waiting.Task, "the Trial paused in slot wait");
        lane.Advance(TimeSpan.FromMinutes(45));
        external.Cancel();
        var outcome = await Wait.Bound(pending, "the cancelled Trial settled");

        Assert.Equal(JobStatus.Cancelled, outcome!.Status);
    }

    [Fact]
    public async Task ACommandWaitingBehindATrialsAfterMeasurementIsToldItsProjectAndAfterGetsItsOwnWholeWait()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        string? told = null;
        PanGlossSlotWait.Scope? during = null;
        var assessor = new SlotWaitingAssessor(async (_, _, token) =>
        {
            during = PanGlossSlotWait.Current;
            told = await SlotHolderProbe.WaiterMessageAsync(token);
        });
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "after holder");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform]);
        using var before = PanGlossSlotWait.Begin("trial before-assess", _project.FullFwDataPath, TimeSpan.FromHours(1));
        var allowance = PanGlossSlotWait.Current!.Allowance;

        await BuildHandler(lanes, assessor).RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Contains($", trial after-assess, project {_project.FullFwDataPath}, motif ", told, StringComparison.Ordinal);
        Assert.NotSame(allowance, during!.Allowance);
        Assert.Equal(TimeSpan.FromHours(1), during.Allowance!.Left);
        Assert.Equal(TimeSpan.FromHours(1), during.Timeout);
    }

    [Fact]
    public async Task ACommandWaitingBehindAnyJobsParserRunIsToldItsProject()
    {
        string? told = null;
        var handler = ProjectJobHandlers.NamingProject(_project.FullFwDataPath, async (_, token) =>
        {
            told = await SlotHolderProbe.WaiterMessageAsync(token);
            return null;
        });

        await handler(null!, CancellationToken.None);

        Assert.Contains($", assess:batch, project {_project.FullFwDataPath}, motif ", told, StringComparison.Ordinal);
    }

    private sealed class SlotWaitingAssessor(
        Func<AssessmentScope.Words, Action<bool>?, CancellationToken, Task> run) : IAssessor
    {
        private readonly FakeAssessor _inner = new("pangloss", [AssessmentKind.Correctness]);

        public string Name => _inner.Name;
        public IReadOnlyList<AssessmentKind> SupportedKinds => _inner.SupportedKinds;

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
            AssessmentScope scope, string exportedCandidate, CancellationToken cancellationToken) =>
            ProduceAsync(scope, exportedCandidate, null, null, cancellationToken);

        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
            AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress>? onProgress,
            CancellationToken cancellationToken) =>
            ProduceAsync(scope, exportedCandidate, onProgress, null, cancellationToken);

        public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
            AssessmentScope scope, string exportedCandidate, Action<TrialWordProgress>? onProgress,
            Action<bool>? onAdmissionWait, CancellationToken cancellationToken)
        {
            await run((AssessmentScope.Words)scope, onAdmissionWait, cancellationToken);
            return await _inner.ProduceAsync(scope, exportedCandidate, cancellationToken);
        }
    }

    [Fact]
    public void TimeAParseStoodAsideIsItsOwnPhaseAndNotPartOfTheParse()
    {
        var aside = TimeSpan.FromMilliseconds(500);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new SlotWaitingAssessor((_, _, _) =>
        {
            var told = PanGlossSlotWait.GiveWayObserver()!;
            told(true);
            var clock = Stopwatch.StartNew();
            SpinWait.SpinUntil(() => clock.Elapsed >= aside);
            told(false);
            return Task.CompletedTask;
        }));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "stood aside");
        SaveCommittedProposal(proposalId, proposalJson);

        var completed = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.Equal(JobStatus.Completed, completed.Status);
        using var result = JsonDocument.Parse(completed.ResultJson!);
        var phases = result.RootElement.GetProperty("phases").EnumerateArray().ToDictionary(
            phase => phase.GetProperty("name").GetString()!, phase => phase.GetProperty("seconds").GetDouble());
        Assert.True(phases[TrialPhaseNames.ParserStoodAside] >= aside.TotalSeconds);
        Assert.True(phases[TrialPhaseNames.ParseAfter] < aside.TotalSeconds);
    }

    [Fact]
    public void ATrialJobOpensThePublishedBaselineExactlyOnce()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "trial text");
        SaveCommittedProposal(proposalId, proposalJson);

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.True(completed.DryRunPublished);
        Assert.Equal(1, _loader.LoadScratchCacheCount);
        // The job queued no build, so the one in its result is the runner's own.
        Assert.Equal(TrialBuildIdentity.Running(ParserPath), TrialBuildIdentity.MadeBy(completed.ResultJson));
    }

    [Fact]
    public void TrialRetainsItsStagedSourceWithoutPublishingASecondCopy()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "assessment-runs"));
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "retained source");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);

        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        var header = Assert.Single(_assessments.ListByProposal(proposalId));
        var assessment = _assessments.Get(header.AssessmentId);
        var invocation = Assert.IsType<BatchInvocationEvidence>(assessment.Invocation);
        var sourcePath = Path.GetFullPath(invocation.SourcePath!);
        var sharedSources = Path.Combine(_root, "assessment-sources");
        var sourceCopies = Directory.GetFiles(assessor.RunRoot, "source.fwdata", SearchOption.AllDirectories)
            .Concat(Directory.Exists(sharedSources)
                ? Directory.GetFiles(sharedSources, "*.fwdata", SearchOption.TopDirectoryOnly)
                : [])
            .Where(path => BatchInvocationEvidence.DigestFile(path) == invocation.SourceBytesSha256)
            .ToArray();
        var sourceBytes = new FileInfo(sourcePath).Length;
        _output.WriteLine($"Trial source fixture copies={sourceCopies.Length}; bytes={sourceCopies.Sum(path => new FileInfo(path).Length)}; single-copy-bytes={sourceBytes}.");

        var relativeSourcePath = Path.GetRelativePath(Path.GetFullPath(assessor.RunRoot), sourcePath);
        Assert.False(Path.IsPathRooted(relativeSourcePath));
        Assert.DoesNotContain("..", relativeSourcePath.Split(Path.DirectorySeparatorChar));
        Assert.Equal(invocation.InvocationId, Path.GetFileName(Path.GetDirectoryName(sourcePath)));
        Assert.Equal(assessor.SourceBytes, File.ReadAllBytes(sourcePath));
        Assert.Equal(invocation.SourceBytesSha256, BatchInvocationEvidence.DigestFile(sourcePath));
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
        Assert.False(Directory.Exists(sharedSources));
        Assert.Single(sourceCopies);
        Assert.Equal(sourceBytes, sourceCopies.Sum(path => new FileInfo(path).Length));
    }

    [Fact]
    public async Task TrialDisposesItsStagedSourceWhenCancellationPreventsAssessmentCommit()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        using var cancellation = new CancellationTokenSource();
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "assessment-runs"), cancellation.Cancel);
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "cancel retained source");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var claim = new ClaimedJob(_jobs, job);

        var outcome = await handler.RunAsync(claim, _project, cancellation.Token);

        Assert.Equal(JobStatus.Cancelled, outcome!.Status);
        claim.Transition(outcome.Status, outcome.Category, outcome.ResultJson);
        Assert.NotNull(assessor.InvocationDirectory);
        Assert.False(Directory.Exists(assessor.InvocationDirectory));
        Assert.Empty(_assessments.ListByProposal(proposalId));
        Assert.False(Directory.Exists(Path.Combine(_root, "assessment-sources")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATrialThatLeavesDuringItsGrammarCheckReleasesItsSnapshotFolder(bool cancel)
    {
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        using var cancellation = new CancellationTokenSource();
        var lent = false;
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, _, _) =>
            {
                lent = Directory.Exists(memory);
                if (!cancel)
                    throw new AssessorUnavailableException("pangloss", "out of memory")
                        { MemoryKill = new PanGlossMemoryKill(1, 2) };
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "left early");
        SaveCommittedProposal(proposalId, proposalJson);
        var claim = new ClaimedJob(_jobs, CreateTrialJob(proposalJson));

        JobOutcome? outcome = null;
        await Record.ExceptionAsync(async () => outcome = await handler.RunAsync(claim, _project, cancellation.Token));

        Assert.True(lent);
        Assert.NotEqual(JobStatus.Completed, outcome?.Status);
        Assert.False(Directory.Exists(memory));
    }

    [Fact]
    public async Task ATrialKeepsItsGrammarSnapshotAndItsDiscardedBatchInMemory()
    {
        var memory = Path.Combine(_root, "memory-" + Guid.NewGuid().ToString("N"));
        using var ram = RamScratch.Use(memory);
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "memory-parser"));
        using var parsing = new PanGlossInvoker(parserPath);
        var invoker = new RecordingBatches(parsing);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var loop = ProjectJobHandlers.CreateLoop(_database, _baselines, ProjectWorkspaceKey.Compute(_project), _project,
            new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath },
            invoker, "trial-memory", lanes, new FileDefaultProposalChecksStore(
                Path.Combine(_root, "preferences", "default-proposal-checks.json")));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "in memory");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, words: ["motifa"], startRunning: false);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        Assert.Equal(JobStatus.Completed, _jobs.Get(job.JobId)!.Status);
        // The Trial's batch is the one that is given the grammar check's snapshot.
        var (snapshot, output) = Assert.Single(invoker.Discarded);
        Assert.StartsWith(memory, snapshot, StringComparison.Ordinal);
        Assert.StartsWith(memory, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheQueuedSummaryJobKeepsTheSummaryWritesNoBundleAndWaitsBehindATrial()
    {
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "summary-parser"));
        using var invoker = new PanGlossInvoker(parserPath);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var workspaceKey = ProjectWorkspaceKey.Compute(_project);
        var loop = ProjectJobHandlers.CreateLoop(_database, _baselines, workspaceKey, _project,
            new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath },
            invoker, "summary", lanes, new FileDefaultProposalChecksStore(
                Path.Combine(_root, "preferences", "default-proposal-checks.json")));
        var baseline = _baselines.GetCurrentPublished(workspaceKey)!;
        var summary = BaselineSummaryJob.Enqueue(_database, workspaceKey, baseline.Token, parserPath)!;
        await loop.RunUntilIdleAsync(CancellationToken.None);

        Assert.Equal(JobStatus.Completed, _jobs.Get(summary)!.Status);
        Assert.NotNull(BaselineParsimonyFile.Read(baseline.FwDataPath, baseline.Token, parserPath));
        using var connection = _database.OpenConnection();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = 'parsimony-report';";
        Assert.Equal(0L, count.ExecuteScalar());

        var later = new BaselineToken(baseline.Token.ProjectIdentity, "sha256:" + new string('3', 64),
            baseline.Token.ProjectionVersion, baseline.Token.CapturedUtc, "sha256:" + new string('4', 64));
        Assert.NotNull(BaselineSummaryJob.Enqueue(_database, workspaceKey, later, parserPath));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "summary");
        SaveCommittedProposal(proposalId, proposalJson);
        var trial = CreateTrialJob(proposalJson, words: [], startRunning: false);
        Assert.Equal(trial.JobId, new JobClaims(_database, parserKey: ParserIdentity.KeyOf(parserPath))
            .PeekHead(workspaceKey, DateTimeOffset.UtcNow.ToString("O"))!.Value.JobId);
    }

    private sealed class RecordingBatches(IPanGlossInvoker inner) : IPanGlossInvoker
    {
        public List<(string? Snapshot, string? Output)> Discarded { get; } = [];

        public async Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var outcome = await inner.RunAsync(request, label, cancellationToken, wallClockCap);
            if (request is PanGlossRequest.Batch { Discarded: true } batch)
                Discarded.Add((batch.ImportedSnapshot?.Path,
                    (outcome as PanGlossOutcome.Completed)?.BatchEvidence?.TsvPath));
            return outcome;
        }
    }

    [Fact]
    public void AReversedTrialOperationArrayPreparesItsScratchInDeclaredRuleOrder()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposal = BuildOrderedRuleCreateProposalJson(proposalId, _phonologicalDataId);
        var authoredRuleOrder = ProposalJsonParser.Parse(proposal.Json).Operations
            .Select(operation => operation.EntityId!.Value).ToArray();
        Assert.Equal(proposal.RuleIds.Reverse().ToArray(), authoredRuleOrder);
        SaveCommittedProposal(proposalId, proposal.Json);
        var job = CreateTrialJob(proposal.Json);
        IReadOnlyList<Guid>? preparedRuleOrder = null;
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            prepareForAssessment: (cache, ct) =>
            {
                preparedRuleOrder = cache!.LangProject.PhonologicalDataOA.PhonRulesOS
                    .Select(rule => rule.Guid).ToArray();
                return DefaultPrepareForAssessment(cache, ct);
            });

        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.NotNull(preparedRuleOrder);
        Assert.Equal(proposal.RuleIds.Select(id => id.ToGuid()), preparedRuleOrder);
    }

    [Fact]
    public void ATrialStoresAGrammarCheckOfTheScratchUnderItsProposalId()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        string? checkedPath = null;
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (path, _, _, _) =>
            {
                checkedPath = path;
                return Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse([], HasBaseline: true));
            });
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "grammar checked");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);

        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.NotNull(checkedPath);
        Assert.True(File.Exists(checkedPath));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, IntentDigest, SelectionSha256, ResponseGzip FROM GrammarChecks WHERE BaselineToken = $token;";
        command.Parameters.AddWithValue("$token", JsonSerializer.Serialize(_token,
            SIL.Motif.Contract.MotifJson.CreateOptions()));
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(proposalId.Value, reader.GetString(0));
        Assert.Equal(IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson)), reader.GetString(1));
        Assert.False(string.IsNullOrWhiteSpace(reader.GetString(2)));
        using var response = JsonDocument.Parse(GrammarCheckStorage.Decompress(reader.GetFieldValue<byte[]>(3)));
        Assert.True(response.RootElement.GetProperty("HasBaseline").GetBoolean());
        var provenance = response.RootElement.GetProperty("Provenance");
        Assert.Equal(DateTimeOffset.Parse("2026-08-29T00:00:00Z"),
            provenance.GetProperty("SourceLastWriteUtc").GetDateTimeOffset());
        Assert.Equal(proposalId.Value, provenance.GetProperty("Trial").GetProperty("ProposalId").GetString());
    }

    [Fact]
    public async Task AProposalTrialUsesTheSavedDefaultProposalChecksChoice()
    {
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "recording-parser"));
        var defaultChecks = new FileDefaultProposalChecksStore(
            Path.Combine(_root, "preferences", "default-proposal-checks.json"));
        defaultChecks.SetStoredAnalyses(StoredAnalysisComparison.Off);
        using var invoker = new PanGlossInvoker(parserPath);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var workspaceKey = ProjectWorkspaceKey.Compute(_project);
        var loop = ProjectJobHandlers.CreateLoop(_database, _baselines, workspaceKey, _project,
            new RunnerOptions { Root = Path.Combine(_root, "worker"), ParserPath = parserPath },
            invoker, "trial-default-checks", lanes, defaultChecks);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "saved checks");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, words: [], startRunning: false);

        await loop.RunUntilIdleAsync(CancellationToken.None);

        Assert.Equal(JobStatus.Completed, _jobs.Get(job.JobId)!.Status);
        // Candidate fuses light facts into its grammar check; baseline check and facts run separately.
        Assert.Equal(["off", "off", "off"], FakeParser.StoredAnalysesRequested(parserPath));
        Assert.Contains("grammar-health", FakeParser.Invocations(parserPath));
    }

    [Fact]
    public void GrammarCheckFailureIsRecordedAsATrialWarning()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, _, _) => throw new IOException("grammar-health unavailable"));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "grammar warning");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);

        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.Contains("grammar-health unavailable", completed.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialWhoseGrammarCheckFindsNothingIsCleanOfDroppedGrammar()
    {
        var dropped = RunTrialWithGrammarHealth((_, _) =>
            Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse([], HasBaseline: true)));

        Assert.True(dropped.IsClean);
    }

    [Fact]
    public void ATrialNamesGrammarTheCandidateDroppedAndTheBaselineDidNot()
    {
        var subject = Guid.NewGuid();
        var dropped = RunTrialWithGrammarHealth((call, _) => Task.FromResult<GrammarCheckResponse?>(
            new GrammarCheckResponse(call == 1 ? [DroppedEnvironment(subject)] : [], HasBaseline: true)));

        var finding = Assert.Single(dropped.Introduced);
        Assert.Equal("grammar.environment.invalid", finding.Code);
        Assert.Equal(CanonicalId.FromGuid(subject).Value, finding.Objects[0].MotifId);
        Assert.False(dropped.IsClean);
    }

    [Fact]
    public void AReportWithAWholeToolPlaceLeavesTheDroppedGrammarCheckedAndApplyNotRefused()
    {
        var dropped = RunTrialWithGrammarHealth((_, _) => Task.FromResult<GrammarCheckResponse?>(
            GrammarHealthReportReader.ReadResponse(ReportWithAWholeToolPlace)));

        Assert.True(dropped.Checked);
        Assert.True(dropped.IsClean);
        Assert.Null(dropped.NotCheckedReason);
    }

    [Fact]
    public void AReportWithABlankToolPlaceStillFailsClosedAsNotChecked()
    {
        var dropped = RunTrialWithGrammarHealth((_, _) => Task.FromResult<GrammarCheckResponse?>(
            GrammarHealthReportReader.ReadResponse(ReportWithAWholeToolPlace.Replace("AdhocCoprohibEdit", " "))));

        Assert.False(dropped.Checked);
        Assert.Contains("place is incomplete", dropped.NotCheckedReason);
    }

    private const string ReportWithAWholeToolPlace = """
        {
          "schema": "pangloss.grammar-health",
          "schemaVersion": 6,
          "fst_checked": false, "fst_check_error": null,
          "fieldworks_project": { "name": null, "source": null },
          "summary": [
            { "code": "grammar.cooccurrence.target-unreachable", "group_name": "Unused ad hoc rule omitted", "blocks_fst": false, "fst_reason": null, "level": "info", "count": 1 }
          ],
          "diagnostics": [
            {
              "blocks_fst": false, "fst_reason": null, "level": "info",
              "code": "grammar.cooccurrence.target-unreachable",
              "group_name": "Unused ad hoc rule omitted",
              "origin": "check",
              "description": "Ad hoc rule for 'li' is never used.",
              "guidance": null,
              "subjects": [],
              "title": "Unused ad hoc rule omitted",
              "explanation": "Ad hoc rule for 'li' is never used.",
              "help_path": null,
              "help_body": null,
              "fieldworks_places": [ { "tool": "AdhocCoprohibEdit", "field": "" } ],
              "scope": "project_settings"
            }
          ],
          "locale": "en"
        }
        """;

    [Fact]
    public void ATrialWhoseGrammarCheckFailedReportsDroppedGrammarAsNotChecked()
    {
        var dropped = RunTrialWithGrammarHealth((_, _) => throw new IOException("grammar-health unavailable"));

        Assert.False(dropped.Checked);
        Assert.Contains("grammar-health unavailable", dropped.NotCheckedReason);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("returns-nothing")]
    [InlineData("times-out")]
    public void ATrialWhoseBaselineGrammarCheckIsUnavailableReportsDroppedGrammarAsNotChecked(string how)
    {
        var dropped = RunTrialWithGrammarHealth(async (call, token) =>
        {
            if (call == 1) return new GrammarCheckResponse([DroppedEnvironment(Guid.NewGuid())], HasBaseline: true);
            if (how == "throws") throw new IOException(new string('x', 3000));
            if (how == "times-out") throw new TimeoutException("the parser run did not finish.");
            return null;
        });

        Assert.False(dropped.Checked);
        Assert.False(dropped.IsClean);
        Assert.Empty(dropped.Introduced);
        Assert.StartsWith("The Baseline's grammar check was not available", dropped.NotCheckedReason);
        Assert.True(dropped.NotCheckedReason!.Length < 600);
    }

    [Fact]
    public void ATrialWithNoGrammarCheckConfiguredReportsDroppedGrammarAsNotChecked()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "no grammar check");
        SaveCommittedProposal(proposalId, proposalJson);

        var completed = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.False(ReadDroppedGrammar(completed).Checked);
    }

    [Fact]
    public void ARepeatTrialReusesTheBaselineGrammarCheckOnlyForTheSameParserAndSettings()
    {
        string? identity = "parser-a";
        string? offReason = null;
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var calls = new List<string>();
        var runCalls = 0;
        var subject = Guid.NewGuid();
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, _, _) =>
            {
                // The candidate is always checked first within a Trial.
                calls.Add(runCalls++ == 0 ? "candidate" : "baseline");
                return Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse(
                    calls[^1] == "candidate" ? [DroppedEnvironment(subject)] : [], HasBaseline: true));
            }, baselineCheckIdentity: () => new(identity, offReason));
        JobRecord Run()
        {
            runCalls = 0;
            var proposalId = CanonicalId.Mint("proposal/");
            var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "dropped grammar");
            SaveCommittedProposal(proposalId, proposalJson);
            return RunAndFinish(handler, CreateTrialJob(proposalJson));
        }

        var cold = Run();
        var coldCalls = calls.ToArray();
        calls.Clear();
        var warm = Run();
        var warmCalls = calls.ToArray();
        calls.Clear();
        identity = "parser-b";
        Run();

        Assert.Equal(["candidate", "baseline"], coldCalls);
        Assert.Equal(["candidate"], warmCalls);
        Assert.Equal(2, calls.Count);
        identity = null;
        offReason = "the --version probe of slow-parser did not finish within 30 s, so its version is unknown; baseline-check reuse is off for this run";
        calls.Clear();
        var unidentified = Run();
        Assert.Equal(2, calls.Count);
        Assert.Contains("baseline-check reuse is off for this run", unidentified.ResultJson);
        Assert.Contains("slow-parser", unidentified.ResultJson);
        Assert.DoesNotContain("baseline-check reuse is off", warm.ResultJson);
        Assert.Equal(JsonSerializer.Serialize(ReadDroppedGrammar(cold)), JsonSerializer.Serialize(ReadDroppedGrammar(warm)));
        JsonAssert.HasObjectWith(warm.ResultJson!, new System.Text.Json.Nodes.JsonObject { ["name"] = "grammar-health-baseline", ["seconds"] = 0, ["note"] = "reused" });
    }

    [Fact]
    public void AParserReplacedInPlaceWithTheSamePathSizeAndTimeGetsANewBaselineCheckIdentity()
    {
        Directory.CreateDirectory(_root);
        var parser = Path.Combine(_root, "identity-parser");
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.WriteAllText(parser, "parser-bytes-one");
        File.SetLastWriteTimeUtc(parser, stamp);
        var mode = SIL.Motif.Contract.Requests.StoredAnalysisComparison.Budget;
        var first = ProjectJobHandlers.BaselineCheckIdentity(parser, mode, _ => new("pangloss 1.0"));
        File.WriteAllText(parser, "parser-bytes-two");
        File.SetLastWriteTimeUtc(parser, stamp);
        var replaced = ProjectJobHandlers.BaselineCheckIdentity(parser, mode, _ => new("pangloss 1.0"));

        Assert.NotNull(first.Identity);
        Assert.NotEqual(first.Identity, replaced.Identity);
        Assert.NotEqual(replaced.Identity, ProjectJobHandlers.BaselineCheckIdentity(parser, mode, _ => new("pangloss 2.0")).Identity);
        var missing = ProjectJobHandlers.BaselineCheckIdentity(Path.Combine(_root, "missing"), mode, _ => new("pangloss 1.0"));
        Assert.Null(missing.Identity);
        Assert.Contains("baseline-check reuse is off", missing.ReuseOffReason);
    }

    [Fact]
    public void AnUnavailableParserVersionTurnsBaselineCheckReuseOffAndSaysWhy()
    {
        Directory.CreateDirectory(_root);
        var parser = Path.Combine(_root, "slow-parser");
        File.WriteAllText(parser, "parser-bytes");
        var mode = SIL.Motif.Contract.Requests.StoredAnalysisComparison.Budget;
        var timeout = SIL.Motif.Host.PanGloss.ParserExecutableIdentity.ProbeTimeoutReason("slow-parser", TimeSpan.FromSeconds(30));

        var result = ProjectJobHandlers.BaselineCheckIdentity(parser, mode, _ => new("unavailable", null, timeout));

        Assert.Null(result.Identity);
        Assert.Contains("slow-parser", result.ReuseOffReason);
        Assert.Contains("30 s", result.ReuseOffReason);
        Assert.Contains("baseline-check reuse is off", result.ReuseOffReason);
    }

    [Fact]
    public void ABaselineGrammarCheckIsKeyedByTheBaselineAndTheParserIdentity()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "keyed.fwdata"), "keyed");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "keyed.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new TrialGrammarCheckRepository(database);
        var token = new BaselineToken("keyed", "sha256:" + new string('a', 64), "1", "2026-08-29T00:00:00Z", "sha256:" + new string('b', 64));
        var other = new BaselineToken("keyed", "sha256:" + new string('c', 64), "1", "2026-08-29T00:00:00Z", "sha256:" + new string('b', 64));
        repository.SaveBaselineCheck(token, new GrammarCheckResponse([], true) { Locale = "x" }, "parser-a");

        Assert.Equal("x", repository.ReadBaselineCheck(token, "parser-a")!.Locale);
        Assert.Null(repository.ReadBaselineCheck(token, "parser-b"));
        Assert.Null(repository.ReadBaselineCheck(other, "parser-a"));
    }

    [Fact]
    public void ATrialShowsTheWaitForAParserSlotForEachGrammarCheck()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        string? jobId = null;
        var progressWhileWaiting = new List<string?>();
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, onWait, _) =>
            {
                onWait!(true);
                progressWhileWaiting.Add(_jobs.Get(jobId!)!.ProgressJson);
                onWait(false);
                return Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse([], HasBaseline: true));
            });
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "waiting checks");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        jobId = job.JobId;

        RunAndFinish(handler, job);

        Assert.Equal(2, progressWhileWaiting.Count);
        Assert.All(progressWhileWaiting, progress => Assert.Contains("waiting-for-parser-slot", progress));
    }

    // The first call checks the candidate grammar and the second checks the Baseline's.
    private DroppedGrammar RunTrialWithGrammarHealth(
        Func<int, CancellationToken, Task<GrammarCheckResponse?>> check)
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var calls = 0;
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, _, token) => check(Interlocked.Increment(ref calls), token));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "dropped grammar");
        SaveCommittedProposal(proposalId, proposalJson);

        var completed = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.Equal(JobStatus.Completed, completed.Status);
        return ReadDroppedGrammar(completed);
    }

    private static DroppedGrammar ReadDroppedGrammar(JobRecord completed)
    {
        using var result = JsonDocument.Parse(completed.ResultJson!);
        return result.RootElement.GetProperty("droppedGrammar")
            .Deserialize<DroppedGrammar>(SIL.Motif.Contract.MotifJson.CreateOptions())!;
    }

    private static GrammarWarning DroppedEnvironment(Guid subject) =>
        new(GrammarDiagnosticLevel.Warning, "grammar.environment.invalid",
            [new GrammarWarningPart("subject", GrammarWarningPartRole.Object, subject.ToString())
            {
                SubjectGuid = subject.ToString(),
                SourceClass = "PhEnvironment",
                Title = "environment",
            }], [], "text")
        {
            Code = "grammar.environment.invalid",
            Description = "dropped",
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATrialCanMeasureOnlyTheWordsTouchedByAChange(bool externalList)
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "one word");
        SaveCommittedProposal(proposalId, proposalJson);

        var list = externalList ? JobWordLists.Store(_database, [UnanalysedWordform]) : null;
        var job = CreateTrialJob(proposalJson, externalList ? null : [UnanalysedWordform], wordList: list);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        var assessmentId = JsonDocument.Parse(completed.ResultJson!).RootElement
            .GetProperty("assessmentIds")[0].GetString()!;
        Assert.Equal([UnanalysedWordform], _assessments.Get(assessmentId).Selection.Words);
    }

    [Fact]
    public void ATrialRecordsProjectStandingAfterTheProposalOpinionIsApplied()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildApproveAnalysisProposalJson(proposalId, _opinionAnalysisId);
        SaveCommittedProposal(proposalId, proposalJson);
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness],
            rawFor: _ => new AssessmentRaw.WordMeasurements(
                [new AssessedWord(OpinionWordform, "analysed", [])]));
        var handler = BuildHandler(lanes, assessor);
        var job = CreateTrialJob(proposalJson, [OpinionWordform]);

        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        var assessmentId = JsonDocument.Parse(completed.ResultJson!).RootElement
            .GetProperty("assessmentIds")[0].GetString()!;
        Assert.Equal(ProjectStanding.Approved, Assert.Single(_assessments.Get(assessmentId).Words!).ProjectStanding);
    }

    [Fact]
    public void ATrialPublishesItsCurrentWordWhileTheAssessorRuns()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "progress text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform]);
        TrialWordProgress? whileRunning = null;
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness])
        {
            EmitProgress = publish =>
            {
                publish(new TrialWordProgress(0, 1, UnanalysedWordform));
                whileRunning = JsonSerializer.Deserialize<TrialWordProgress>(_jobs.Get(job.JobId)!.ProgressJson!);
                publish(new TrialWordProgress(1, 1, null));
            },
        };
        var handler = BuildHandler(lanes, assessor);

        var completed = RunAndFinish(handler, job);

        Assert.Equal(UnanalysedWordform, whileRunning?.CurrentWord);
        Assert.Equal(0, whileRunning?.Completed);
        Assert.Equal(1, JsonSerializer.Deserialize<TrialWordProgress>(completed.ProgressJson!)?.Completed);
    }

    [Fact]
    public async Task ATrialKilledAfterParsingResumesWithZeroPanGlossBatchCallsAndResetsProgress()
    {
        var workerRoot = Path.Combine(_root, "resume-after-parse-worker");
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "resume-after-parse-parser"));
        FakeParser.BehaveBesideExecutable(parserPath, new
        {
            words = new object[]
            {
                new { word = UnanalysedWordform, outcome = "no-analysis", elapsedMs = 7 },
            },
        });
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(workerRoot), _database.FullPath);
        using var invoker = new PanGlossInvoker(parserPath,
            new MachinePanGlossQueue(UniqueParserSlotNames("resume-after-parse")));
        var assessor = new PanGlossAssessor(paths, invoker, retainArtifacts: false);
        var (proxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        barrier.PauseAfterReturn = true;
        barrier.Release.Set();
        barrier.RecordBatchFailure = new InvalidOperationException("simulated crash before commit");

        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "resume after parse");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false);
        var handler = BuildHandler(lanes, assessor, assessments: proxy, workerRoot: workerRoot);
        var claims = new JobClaims(_database);
        var projectKey = ProjectWorkspaceKey.Compute(_project);

        // Attempt 1 parses all words, publishes progress, and crashes before Assessment commit.
        var firstClaim = claims.Claim(projectKey, "worker-1", JobTimestamp.FormatUtc(DateTimeOffset.UtcNow),
            TimeSpan.FromSeconds(1))!;
        var firstOutcome = await handler.RunAsync(new ClaimedJob(_jobs, firstClaim), _project, CancellationToken.None);
        Assert.NotNull(firstOutcome);
        Assert.NotEqual(JobStatus.Completed, firstOutcome!.Status);
        Assert.Single(FakeParser.Invocations(parserPath), command => command == "batch");
        Assert.True(ParseResumeStore.HasFiles(paths.ParseResumeDirectory));
        Assert.NotNull(_jobs.Get(job.JobId)!.ProgressJson);

        // Reclaim as Attempt 2 after lease expiry: progress must reset cleanly.
        var secondClaim = claims.Claim(projectKey, "worker-2",
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow.AddMinutes(10)), TimeSpan.FromMinutes(5))!;
        Assert.Equal(2, secondClaim.Attempt);
        Assert.Null(secondClaim.ProgressJson);

        // Attempt 2 must commit a valid Trial Assessment with 0 fresh PanGloss batch calls.
        barrier.RecordBatchFailure = null;
        var secondOutcome = await handler.RunAsync(new ClaimedJob(_jobs, secondClaim), _project, CancellationToken.None);
        Assert.Null(secondOutcome);
        Assert.Equal(JobStatus.Completed, _jobs.Get(job.JobId)!.Status);
        Assert.Single(FakeParser.Invocations(parserPath), command => command == "batch");
        Assert.False(ParseResumeStore.HasFiles(paths.ParseResumeDirectory));
    }

    [Fact]
    public async Task AReclaimedTrialFailsClosedWhenItsPublishedDryRunNoLongerMatches()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "stale dry run");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false);
        var assessorCalled = false;
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Coverage])
        {
            EmitProgress = _ => assessorCalled = true,
        };
        var handler = BuildHandler(lanes, assessor);
        var claims = new JobClaims(_database);
        var projectKey = ProjectWorkspaceKey.Compute(_project);

        var firstClaim = claims.Claim(projectKey, "worker-1", JobTimestamp.FormatUtc(DateTimeOffset.UtcNow),
            TimeSpan.FromSeconds(1))!;
        var staleDryRun = SIL.Motif.Model.DryRun.PublishedDryRunCodec.WritePublished(
            new SIL.Motif.Model.DryRun.DryRun(
                "sha256:" + new string('1', 64), "stale", [], "sha256:" + new string('2', 64),
                new SIL.Motif.Model.DryRun.BoundDryRunAnchor(
                    "sha256:" + new string('1', 64), "sha256:" + new string('3', 64),
                    "sha256:" + new string('2', 64), "0", "0", "0", "2026-08-29T00:00:00Z")));
        _jobs.PublishDryRun(firstClaim.JobId, staleDryRun, firstClaim.Version);

        var secondClaim = claims.Claim(projectKey, "worker-2",
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow.AddMinutes(10)), TimeSpan.FromMinutes(5))!;
        Assert.Equal(2, secondClaim.Attempt);

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, secondClaim), _project, CancellationToken.None);

        Assert.NotNull(outcome);
        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, outcome!.Status);
        Assert.Contains("did not reproduce the published Dry Run", outcome.ResultJson);
        Assert.False(assessorCalled);
        Assert.Empty(_assessments.ListByKind(AssessmentKinds.Coverage));
    }

    [Fact]
    public void ReviewCasesWithDifferentWritingSystemInputsRunSeparateAssessments()
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(_baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath);
        var writingSystem = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "review partitions");
        SaveCommittedProposal(proposalId, proposalJson);
        ReviewPlannedCase[] cases =
        [
            new("case-a", "word-a", UnanalysedWordform, null, null, [], []),
            new("case-b", "word-b", UnanalysedWordform, writingSystem, null, [], []),
        ];
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence", null, [], [], cases);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var calls = new List<string[]>();
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (scope, _, _) =>
        {
            calls.Add(scope.WordForms.ToArray());
            return new AssessmentRaw.WordMeasurements([]);
        });

        var finished = RunAndFinish(BuildHandler(lanes, assessor),
            CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference));

        Assert.Equal(JobStatus.Completed, finished.Status);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, words => Assert.Equal([UnanalysedWordform], words));
        var result = JsonDocument.Parse(finished.ResultJson!).RootElement;
        Assert.Equal(PanGlossInterfaceVersions.StatsCounterSemanticsVersion, result.GetProperty("reviewCounterSemantics").GetInt32());
        var after = result.GetProperty("reviewAfter");
        Assert.Equal(2, after.GetArrayLength());
        Assert.Equal(2, after.EnumerateArray().Select(row => row.GetProperty("AssessmentIds")[0].GetString()).Distinct().Count());
    }

    [Fact]
    public void ReviewRetainsGrammarChecksRunOnBothSidesOfTheSameTrial()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "paired grammar checks");
        SaveCommittedProposal(proposalId, proposalJson);
        var inputs = new FrozenReviewInputs("project", proposalId.Value, "scope", "evidence", null, [], [],
            [new ReviewPlannedCase("case", "word", UnanalysedWordform, null, null, [], [])]);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference);
        var calls = 0;
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, _, _) =>
            {
                var findings = Interlocked.Increment(ref calls) == 1
                    ? new[] { new GrammarWarning(GrammarDiagnosticLevel.Warning, "label", [], [], "warning") { Code = "warning" } }
                    : Array.Empty<GrammarWarning>();
                return Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse(findings, true));
            });
        var finished = RunAndFinish(handler, job);
        Assert.Equal(JobStatus.Completed, finished.Status);
        var ledger = TrialReviewEvidence.BuildFromStore(_database, job.JobId)!;
        Assert.Empty(ledger.BeforeWarnings!);
        Assert.Single(ledger.AfterWarnings!);
    }

    [Fact]
    public async Task AReusedBaselineCheckWithNoParserIdentityStillPairsTheWarningsAndPublishesIntegerCounts()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "reused baseline check");
        SaveCommittedProposal(proposalId, proposalJson);
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence", null, [], [],
            [new ReviewPlannedCase("case", "word", UnanalysedWordform, null, null, [], [])]);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference);
        new TrialGrammarCheckRepository(_database).SaveBaselineCheck(_token, new GrammarCheckResponse([], true), "stored-identity");
        var calls = 0;
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            grammarHealth: (_, _, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse(
                    [new GrammarWarning(GrammarDiagnosticLevel.Warning, "label", [], [], "warning") { Code = "warning" }], true));
            });

        var finished = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, finished.Status);
        Assert.Equal(1, calls);
        JsonAssert.HasObjectWith(finished.ResultJson!, new System.Text.Json.Nodes.JsonObject { ["name"] = "grammar-health-baseline", ["seconds"] = 0, ["note"] = "reused" });
        var ledger = TrialReviewEvidence.BuildFromStore(_database, job.JobId)!;
        Assert.Empty(ledger.BeforeWarnings!);
        Assert.Single(ledger.AfterWarnings!);
        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(job.JobId));
        var warnings = new ReviewReportRepository(_database).ReadManifest(id)!.Summary.Summary.Warnings;
        Assert.Equal(1, warnings.NewCount);
        Assert.Equal(0, warnings.ResolvedCount);
        Assert.Null(warnings.Unavailable);
    }

    [Fact]
    public async Task PublishedTrialReportNamesItsDryRunAndEffectCount()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "dry run pin proof");
        SaveCommittedProposal(proposalId, proposalJson);
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence", null, [], [],
            [new ReviewPlannedCase("case", "word", UnanalysedWordform, null, null, [], [])]);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));

        var finished = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, finished.Status);
        Assert.True(finished.DryRunPublished);
        Assert.NotNull(finished.DryRunJson);
        using var dryRun = JsonDocument.Parse(finished.DryRunJson!);
        var root = dryRun.RootElement;
        var expectedEffectDigest = root.GetProperty("effectDigest").GetString()!;
        var expectedFootprintDigest = root.GetProperty("anchor").GetProperty("FootprintDigest").GetString()!;
        var expectedCount = root.GetProperty("expectedEffects").GetArrayLength();
        Assert.True(expectedCount > 0);

        var id = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(job.JobId));
        var report = new ReviewReportRepository(_database).ReadManifest(id)!.Summary;

        Assert.Equal(new DryRunPin(job.JobId, expectedEffectDigest, expectedFootprintDigest), report.Pins.DryRun);
        Assert.Equal(new EffectsSummary(expectedCount, true), report.Summary.Effects);
        Assert.Contains(report.Limitations, item => item.Code == "effects-detail-unavailable");
        Assert.DoesNotContain(report.Limitations, item => item.Code == "dry-run-unreadable");

        using var jobResult = JsonDocument.Parse(finished.ResultJson!);
        var reportPublish = jobResult.RootElement.GetProperty("phases").EnumerateArray()
            .Single(phase => phase.GetProperty("name").GetString() == TrialPhaseNames.ReportPublish);
        Assert.True(reportPublish.TryGetProperty("stages", out var stages));
        Assert.True(stages.TryGetProperty(TrialPhaseNames.Load, out _));
        Assert.True(stages.TryGetProperty(TrialPhaseNames.Classify, out _));
        Assert.True(stages.TryGetProperty(TrialPhaseNames.Digest, out _));
        Assert.True(stages.TryGetProperty(TrialPhaseNames.Store, out _));
        Assert.True(reportPublish.TryGetProperty("counts", out var counts));
        Assert.True(counts.GetProperty("rows").GetInt64() > 0);
        Assert.True(counts.GetProperty("statements").GetInt64() > 0);
        Assert.True(counts.TryGetProperty("casesRead", out _));
        Assert.True(counts.TryGetProperty("readingsBuilt", out _));
    }

    [Fact]
    public async Task ReviewKeepsAnEarlierPartitionWhenTheNextBatchRunsOutOfMemory()
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(_baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath);
        var writingSystem = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "interrupted review");
        SaveCommittedProposal(proposalId, proposalJson);
        ReviewPlannedCase[] cases =
        [
            new("case-a", "word-a", UnanalysedWordform, null, null, [], []),
            new("case-b", "word-b", UnanalysedWordform, writingSystem, null, [], []),
        ];
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence", null, [], [], cases);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var calls = 0;
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (_, _, _) =>
        {
            if (++calls == 2)
                throw new AssessorUnavailableException("pangloss", "memory") { MemoryKill = new PanGlossMemoryKill(1024, null) };
            var morphology = new ParseWordEvidence("pangloss.parse-analysis", 0, UnanalysedWordform, 1, false, false, false, [], []);
            return new AssessmentRaw.WordMeasurements([new AssessedWord(UnanalysedWordform, "no-analysis", []) { Morphology = morphology }]);
        });
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference);
        TrialReviewLedger? ledger = null;
        var handler = BuildHandler(lanes, assessor);
        handler.AfterInterrupted = item => ledger = item;

        var finished = RunAndFinish(handler, job);
        await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(job.JobId), ledger);

        Assert.Equal(JobStatus.Failed, finished.Status);
        Assert.Equal(JobFailureCategory.OutOfMemory, finished.FailureCategory);
        Assert.False(Directory.Exists(MotifDataPaths.ReviewEvidence(_database.FullPath)));
        Assert.NotNull(ledger);
        Assert.Equal("case-a", Assert.Single(ledger!.After).CaseKey);
        var interruption = Assert.Single(ledger.Interruptions);
        Assert.Equal("assess.out-of-memory", interruption.Code);
        Assert.Equal("case-b", Assert.Single(interruption.PendingCaseKeys));
        var reports = new ReviewReportRepository(_database);
        var latest = reports.ReadLatestForTrial(job.JobId);
        Assert.NotNull(latest);
        var manifest = reports.ReadManifest(new ReviewReportId(latest!.Value.ReportId))!;
        Assert.Equal(2, manifest.Provenance!.TotalSubmitted);
        Assert.Equal(2, manifest.Provenance.ExpandedCount);
        Assert.Equal(1, manifest.Provenance.FinishedCount);
        Assert.Equal(1, manifest.Provenance.AfterDispatchedCount);
        Assert.Equal(1, manifest.Provenance.AfterFinishedCount);
        Assert.False(manifest.Provenance.ComparisonComplete);
        var runCause = Assert.Single(manifest.Summary.Summary.Incomplete.RunInterruptions);
        Assert.Equal(Side.After, runCause.Side);
        Assert.Equal("assess.out-of-memory", runCause.Code);
        var pendingWord = reports.ReadWord(ProjectWorkspaceKey.Compute(_project), new ReviewReportId(latest.Value.ReportId), "case-b").Row;
        Assert.Equal(Completion.NotMeasured, pendingWord.After.Completion);
    }

    [Fact]
    public void ReviewCancelledBeforeTheFirstWordKeepsThePlannedCases()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "cancelled review");
        SaveCommittedProposal(proposalId, proposalJson);
        ReviewPlannedCase[] cases =
        [
            new("case-a", "word-a", UnanalysedWordform, null, null, [], []),
            new("case-b", "word-b", "another", null, null, [], []),
        ];
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence", null, [], [], cases);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        using var lanes = new ProjectLaneRegistry(_ => _token);
        using var budget = new CancellationTokenSource();
        budget.Cancel();
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform, "another"], reviewInputs: reference);
        TrialReviewLedger? ledger = null;
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        handler.AfterInterrupted = item => ledger = item;
        TrialJobHandler.BudgetStopForTests.Value = budget.Token;
        try
        {
            var finished = RunAndFinish(handler, job);
            Assert.Equal(JobStatus.StoppedByBudget, finished.Status);
            Assert.False(Directory.Exists(MotifDataPaths.ReviewEvidence(_database.FullPath)));
            var interruption = Assert.Single(ledger!.Interruptions);
            Assert.Equal(2, interruption.PendingCaseKeys.Count);
        }
        finally { TrialJobHandler.BudgetStopForTests.Value = null; }
    }

    [Fact]
    public void NormalCompletedTrialWritesZeroBytesToReviewEvidenceAndPublishesReportInMemory()
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(_baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath);
        var writingSystem = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "zero-byte review");
        SaveCommittedProposal(proposalId, proposalJson);
        ReviewPlannedCase[] cases =
        [
            new("case-a", "word-a", UnanalysedWordform, null, null, [], []),
            new("case-b", "word-b", UnanalysedWordform, writingSystem, null, [], []),
        ];
        var workspace = ProjectWorkspaceKey.Compute(_project);
        var inputs = new FrozenReviewInputs(workspace, proposalId.Value, "scope", "evidence", null, [], [], cases);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var beforePartial = TrialReviewEvidence.StoreBefore(_database,
            [new("case-a", UnanalysedWordform, "no-analysis", new("pangloss.parse-analysis", 0, UnanalysedWordform, 1, false, false, false, [], []))]);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference, beforePartial: beforePartial);
        var evidenceDir = MotifDataPaths.ReviewEvidence(_database.FullPath);

        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (_, _, _) =>
            new AssessmentRaw.WordMeasurements([new AssessedWord(UnanalysedWordform, "no-analysis", [])
                { Morphology = new("pangloss.parse-analysis", 0, UnanalysedWordform, 1, false, false, false, [], []) }]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var grammarCalls = 0;
        var handler = BuildHandler(lanes, assessor,
            grammarHealth: (_, _, _, _) =>
            {
                var findings = Interlocked.Increment(ref grammarCalls) == 1
                    ? new[] { new GrammarWarning(GrammarDiagnosticLevel.Warning, "after", [], [], "after") { Code = "after" } }
                    : Array.Empty<GrammarWarning>();
                return Task.FromResult<GrammarCheckResponse?>(new GrammarCheckResponse(findings, true));
            });

        var finished = RunAndFinish(handler, job);
        Assert.Equal(JobStatus.Completed, finished.Status);
        Assert.False(Directory.Exists(evidenceDir));
        var repository = new ReviewReportRepository(_database);
        Assert.True(repository.HasReportForJob(job.JobId));
        var (reportId, _) = repository.FindTrialReportBinding(job.JobId, workspace, proposalId.Value);
        var manifest = repository.ReadManifest(new ReviewReportId(reportId!))!;
        Assert.Equal(1, manifest.Summary.Summary.Warnings.NewCount);
        var ledger = TrialReviewEvidence.BuildFromStore(_database, job.JobId)!;
        Assert.Single(ledger.Before);
        Assert.Equal(2, ledger.After.Count);
        Assert.Empty(ledger.BeforeWarnings!);
        Assert.Single(ledger.AfterWarnings!);
        Assert.NotNull(ledger.CandidateFileDigest);
    }

    [Fact]
    public async Task InterruptedAndCancelledTrialsWriteZeroBytesToReviewEvidenceAndPublishInMemory()
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(_baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath);
        var writingSystem = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var workspace = ProjectWorkspaceKey.Compute(_project);
        var evidenceDir = MotifDataPaths.ReviewEvidence(_database.FullPath);

        // Mid-batch OOM interruption keeps partial rows in memory with 0 disk writes.
        var oomProposalId = CanonicalId.Mint("proposal/");
        var oomProposalJson = BuildSetGlossProposalJson(oomProposalId, _seed.FirstSenseId, "oom zero-byte");
        SaveCommittedProposal(oomProposalId, oomProposalJson);
        ReviewPlannedCase[] cases =
        [
            new("case-a", "word-a", UnanalysedWordform, null, null, [], []),
            new("case-b", "word-b", UnanalysedWordform, writingSystem, null, [], []),
        ];
        var oomInputs = new FrozenReviewInputs(workspace, oomProposalId.Value, "scope", "evidence", null, [], [], cases);
        var oomRef = ReviewInputArtifacts.Store(_database, new(oomInputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var oomCalls = 0;
        var oomAssessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (_, _, _) =>
        {
            if (Interlocked.Increment(ref oomCalls) == 2)
                throw new AssessorUnavailableException("pangloss", "memory") { MemoryKill = new PanGlossMemoryKill(1024, null) };
            return new AssessmentRaw.WordMeasurements([new AssessedWord(UnanalysedWordform, "no-analysis", [])
                { Morphology = new("pangloss.parse-analysis", 0, UnanalysedWordform, 1, false, false, false, [], []) }]);
        });
        var oomJob = CreateTrialJob(oomProposalJson, [UnanalysedWordform], reviewInputs: oomRef);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        TrialReviewLedger? oomLedger = null;
        var oomHandler = BuildHandler(lanes, oomAssessor);
        oomHandler.AfterInterrupted = item => oomLedger = item;
        var finished = RunAndFinish(oomHandler, oomJob);
        Assert.Equal(JobStatus.Failed, finished.Status);
        Assert.Equal(JobFailureCategory.OutOfMemory, finished.FailureCategory);
        Assert.False(Directory.Exists(evidenceDir));
        Assert.NotNull(oomLedger);
        Assert.Equal("case-a", Assert.Single(oomLedger!.After).CaseKey);
        var interruption = Assert.Single(oomLedger.Interruptions);
        Assert.Equal("assess.out-of-memory", interruption.Code);
        Assert.Equal("case-b", Assert.Single(interruption.PendingCaseKeys));
        var oomReportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(oomJob.JobId), oomLedger);
        Assert.NotNull(new ReviewReportRepository(_database).ReadManifest(oomReportId));
        Assert.False(Directory.Exists(evidenceDir));

        // Mid-batch cancellation keeps partial rows in memory with 0 disk writes.
        var cancelProposalId = CanonicalId.Mint("proposal/");
        var cancelProposalJson = BuildSetGlossProposalJson(cancelProposalId, _seed.SecondSenseId, "cancel zero-byte");
        SaveCommittedProposal(cancelProposalId, cancelProposalJson);
        var cancelInputs = new FrozenReviewInputs(workspace, cancelProposalId.Value, "scope", "evidence", null, [], [], cases);
        var cancelRef = ReviewInputArtifacts.Store(_database, new(cancelInputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        using var budget = new CancellationTokenSource();
        var cancelCalls = 0;
        var cancelAssessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (_, _, _) =>
        {
            if (Interlocked.Increment(ref cancelCalls) == 2)
            {
                budget.Cancel();
                budget.Token.ThrowIfCancellationRequested();
            }
            return new AssessmentRaw.WordMeasurements([new AssessedWord(UnanalysedWordform, "no-analysis", [])
                { Morphology = new("pangloss.parse-analysis", 0, UnanalysedWordform, 1, false, false, false, [], []) }]);
        });
        var cancelJob = CreateTrialJob(cancelProposalJson, [UnanalysedWordform], reviewInputs: cancelRef,
            createdUtc: "2026-08-29T00:00:01Z");
        TrialReviewLedger? cancelLedger = null;
        var cancelHandler = BuildHandler(lanes, cancelAssessor);
        cancelHandler.AfterInterrupted = item => cancelLedger = item;
        TrialJobHandler.BudgetStopForTests.Value = budget.Token;
        try
        {
            var cancelFinished = RunAndFinish(cancelHandler, cancelJob);
            Assert.Equal(JobStatus.StoppedByBudget, cancelFinished.Status);
            Assert.False(Directory.Exists(evidenceDir));
            Assert.NotNull(cancelLedger);
            Assert.Equal("case-a", Assert.Single(cancelLedger!.After).CaseKey);
            var cancelInterruption = Assert.Single(cancelLedger.Interruptions);
            Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, cancelInterruption.Code);
            Assert.Equal("case-b", Assert.Single(cancelInterruption.PendingCaseKeys));
            var reportId = await new TrialReviewPublisher(_database).PublishAsync(new ReviewPublishRequest(cancelJob.JobId), cancelLedger);
            Assert.NotNull(new ReviewReportRepository(_database).ReadManifest(reportId));
            Assert.False(Directory.Exists(evidenceDir));
        }
        finally
        {
            TrialJobHandler.BudgetStopForTests.Value = null;
        }
    }

    [Fact]
    public void TrialSweepsOrphanedSourcesEvenWhenNoSupersededTrialsWereReleased()
    {
        var workerRoot = Path.Combine(_root, "worker-root");
        var sourcesDir = Path.Combine(workerRoot, "assessment-sources");
        Directory.CreateDirectory(sourcesDir);
        var orphan = Path.Combine(sourcesDir, new string('e', 64) + ".json");
        File.WriteAllText(orphan, "orphan source snapshot");
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-2));

        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]), workerRoot: workerRoot);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "sweep on first trial");
        SaveCommittedProposal(proposalId, proposalJson);

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.Equal(JobStatus.Completed, finished.Status);
        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public void PostExportPublicationFailureRecordsRunInterruptionOnInMemoryLedger()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "post-export interruption");
        SaveCommittedProposal(proposalId, proposalJson);
        var workspace = ProjectWorkspaceKey.Compute(_project);
        var inputs = new FrozenReviewInputs(workspace, proposalId.Value, "scope", "evidence", null, [], [],
            [new("case-a", "word-a", UnanalysedWordform, null, null, [], [])]);
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], reviewInputs: reference);

        var (proxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        barrier.RecordBatchFailure = new TrialPublicationOutcomeUnknownException(job.JobId,
            new InvalidOperationException("commit"), [], new InvalidOperationException("readback"));
        barrier.Release.Set();
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (_, _, _) =>
            new AssessmentRaw.WordMeasurements([new AssessedWord(UnanalysedWordform, "no-analysis", [])
                { Morphology = new("pangloss.parse-analysis", 0, UnanalysedWordform, 1, false, false, false, [], []) }]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, assessor, assessments: proxy);
        TrialReviewLedger? interrupted = null;
        handler.AfterInterrupted = ledger => interrupted = ledger;

        var finished = RunAndFinish(handler, job);
        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, finished.Status);
        Assert.NotNull(interrupted);
        var interruption = Assert.Single(interrupted!.Interruptions);
        Assert.Equal("after", interruption.Side);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.AssessUnavailable, interruption.Code);
        Assert.Single(interrupted.After);
    }

    [Fact]
    public void ATrialOfAComposedWordAsksTheParserAboutAndRecordsTheSameSelectionAnAssessOfItWould()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        const string decomposed = "\u0BAA\u0BC6\u0BBE\u0BA9\u0BCD";
        using var lanes = new ProjectLaneRegistry(_ => _token);
        IReadOnlyList<string>? asked = null;
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness],
            rawForScope: (scope, _, _) =>
            {
                asked = scope.WordForms;
                return new AssessmentRaw.WordMeasurements([]);
            });
        var handler = BuildHandler(lanes, assessor);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "composed word");
        SaveCommittedProposal(proposalId, proposalJson);

        var completed = RunAndFinish(handler, CreateTrialJob(proposalJson, [composed, decomposed]));

        Assert.Equal(JobStatus.Completed, completed.Status);
        var assessmentId = JsonDocument.Parse(completed.ResultJson!).RootElement
            .GetProperty("assessmentIds")[0].GetString()!;
        var selection = _assessments.Get(assessmentId).Selection;
        Assert.Equal([decomposed], asked);
        Assert.Equal([decomposed], selection.Words);
        Assert.Equal(Selection.Create("assess", [decomposed]).Sha256, selection.Sha256);
    }

    [Fact]
    public async Task TrialWaitingForParserCapacityPublishesStageBeforeAnyWordStarts()
    {
        var parserPath = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "trial-parser-wait"));
        var slotNames = UniqueParserSlotNames("trial-wait");
        // A grammar read waits only behind the small lane.
        using var smallSlot = new WorkerMutexOwner(
            SIL.Motif.Host.MachineScope.PanGlossSmallLane(slotNames), machineWide: true);
        Assert.True(smallSlot.TryAcquire());

        using var cancellation = new CancellationTokenSource();
        using var queue = new MachinePanGlossQueue(slotNames);
        var waitStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.SlotWaitStarted = label =>
        {
            if (label == "trial-grammar-slot-wait") waitStarted.TrySetResult(label);
        };
        using var invoker = new PanGlossInvoker(parserPath, queue);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var grammarHealthStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wordsStarted = 0;
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness])
        {
            EmitProgress = _ => Interlocked.Exchange(ref wordsStarted, 1),
        };
        var handler = BuildHandler(lanes, assessor, grammarHealth: async
            (grammarPath, projectName, onAdmissionWait, token) =>
        {
            grammarHealthStarted.TrySetResult();
            try
            {
                return await TrialGrammarCheck.RunAsync(invoker, "trial-grammar-slot-wait",
                    StoredAnalysisComparison.Budget, grammarPath, projectName, token, onAdmissionWait);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
        });
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "trial waiting");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], startRunning: false);
        var claimed = new JobClaims(_database).Claim(ProjectWorkspaceKey.Compute(_project), "trial-wait-worker",
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow), TimeSpan.FromMinutes(5));
        Assert.NotNull(claimed);
        Assert.Equal(job.JobId, claimed!.JobId);
        Assert.False(string.IsNullOrWhiteSpace(claimed.ClaimToken));
        var claim = new ClaimedJob(_jobs, claimed);

        Task<JobOutcome?>? pending = null;
        try
        {
            pending = handler.RunAsync(claim, _project, cancellation.Token);
            await Wait.Bound(grammarHealthStarted.Task, "the grammar health check started");
            Assert.Equal("trial-grammar-slot-wait",
                await Wait.Bound(waitStarted.Task, "the queued job began waiting for a slot"));

            var waiting = await WaitForStageProgressAsync(job.JobId, "waiting-for-parser-slot");

            Assert.True(waiting is not null,
                "SlotWaitStarted confirmed a failed parser-slot acquisition, but the Trial row did not publish a durable waiting stage.");
            Assert.Equal("waiting-for-parser-slot", waiting!.Stage);
            Assert.Contains("grammar-health", waiting.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, Volatile.Read(ref wordsStarted));
            Assert.Empty(FakeParser.Invocations(parserPath));
        }
        finally
        {
            cancellation.Cancel();
            smallSlot.Release();
            if (pending is not null)
            {
                try { await Wait.Bound(pending, "the queued run settled"); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATrialWhoseProposalContentIsGoneOrDamagedFailsForGoodWithQueueItAgain(bool damaged)
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "lost content");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform]);
        var content = Assert.Single(Directory.GetFiles(_database.FullPath + ".job-inputs", "*.proposal.json.gz"));
        if (damaged) File.WriteAllText(content, "not gzip");
        else File.Delete(content);

        var outcome = await BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]))
            .RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Equal(JobStatus.Failed, outcome!.Status);
        Assert.Equal(JobFailureCategory.Semantic, outcome.Category);
        Assert.Contains("job.proposal-content-unavailable", outcome.ResultJson, StringComparison.Ordinal);
        Assert.Contains("Queue it again", outcome.ResultJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunnerOfAnotherBuildFailsATrialInsteadOfMakingItUnderTheQueuingBuildsName()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "other build");
        SaveCommittedProposal(proposalId, proposalJson);
        var queued = new TrialBuild(new string('a', 40), "0.0.1", "0.0.1");
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform], build: queued);
        var assessorCalled = false;
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness])
        {
            EmitProgress = _ => assessorCalled = true,
        };

        var outcome = await BuildHandler(lanes, assessor).RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Equal(JobStatus.Failed, outcome!.Status);
        Assert.Contains("motif worker stop", outcome.ResultJson, StringComparison.Ordinal);
        Assert.False(assessorCalled);
    }

    [Fact]
    public async Task ATrialDoesNotInvokeItsAssessorWhenAnotherOwnerHoldsTheProjectLease()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "lease text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, [UnanalysedWordform]);
        var assessorCalled = false;
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness])
        {
            EmitProgress = _ => assessorCalled = true,
        };
        var handler = BuildHandler(lanes, assessor);
        using var lease = ProjectParseLease.TryAcquire(_database);
        Assert.NotNull(lease);
        var claim = new ClaimedJob(_jobs, job);

        var outcome = await handler.RunAsync(claim, _project, CancellationToken.None);

        Assert.Equal(JobStatus.Failed, outcome!.Status);
        Assert.Contains("already running", outcome.ResultJson, StringComparison.OrdinalIgnoreCase);
        Assert.False(assessorCalled);
        claim.Transition(outcome.Status, outcome.Category, outcome.ResultJson);
        Assert.Equal(JobStatus.Failed, _jobs.Get(job.JobId)!.Status);
    }

    [Fact]
    public void TrialDoesNotChangeTheProposalsStatus()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "status text");
        SaveCommittedProposal(proposalId, proposalJson);

        var statusBefore = _proposals.Get(proposalId).Status;

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        var statusAfter = _proposals.Get(proposalId).Status;
        Assert.Equal(statusBefore, statusAfter);
        Assert.Equal("proposed", statusAfter);
    }

    [Fact]
    public void ATrialOfAnUncommittedDraftSucceedsAndCitesTheDraftsIntentDigestWithNoRevision()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var draftJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "draft text");
        _proposals.CreateDraft("working", proposalId, draftJson, TestActors.Person.Identity);
        var expectedDigest = IntentDigest.Compute(ProposalJsonParser.Parse(draftJson));

        var job = CreateTrialJob(draftJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);

        var draftAfter = _proposals.Get(proposalId);
        Assert.Equal("draft", draftAfter.Status);
        Assert.Null(draftAfter.IntentDigest);

        var recorded = _assessments.ListByProposal(proposalId);
        Assert.NotEmpty(recorded);
        foreach (var assessment in recorded)
        {
            Assert.Equal(expectedDigest, assessment.ProposalIntentDigest);
            Assert.Equal(proposalId, assessment.ProposalId);
        }
    }

    [Fact]
    public void ASecondSenseOnTheOnlyMsaKeepsTheReadingMeasuredWithAStableAmbiguousIdentity()
    {
        var source = _baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath;
        using var project = BaselineReadCache.Open(source);
        var cache = project.Cache;
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        var sense = services.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId);
        var stem = Assert.IsAssignableFrom<IMoStemMsa>(sense.MorphoSyntaxAnalysisRA);
        var reading = new ParseAnalysis([new(_seed.FirstLexemeFormId.ToString("D"), stem.Guid.ToString("D"), null, null)]);
        var baseSide = new ReadingSignatureReader(cache).Capture(reading);
        Assert.Equal(ReadingAcceptance.LexiconBacked, Assert.Single(baseSide.MorphemeAcceptance!));

        ILexSense added = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            added = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(added);
            added.MorphoSyntaxAnalysisRA = stem;
        });
        var draft = new ReadingSignatureReader(cache).Capture(reading);
        var again = new ReadingSignatureReader(cache).Capture(reading);
        Assert.Equal(ReadingAcceptance.LexiconBacked, Assert.Single(draft.MorphemeAcceptance!));
        Assert.True(ReadingManifestFormat.IsComplete(draft.Signature!));
        var morph = Assert.Single(draft.Signature!.Morphemes);
        Assert.Equal(ReadingSenseStatus.Ambiguous, morph.SenseStatus);
        Assert.Null(morph.SenseId);
        Assert.Equal(new[] { CanonicalId.FromGuid(sense.Guid).Value, CanonicalId.FromGuid(added.Guid).Value }
            .Order(StringComparer.Ordinal), morph.SenseCandidates);
        Assert.Equal(draft.Signature, again.Signature);
        Assert.Equal(draft.Signature.Id, again.Signature!.Id);
        Assert.Equal(CanonicalId.FromGuid(entry.Guid).Value, morph.EntryId);
        Assert.Equal(baseSide.Signature!.Morphemes[0].MsaId, morph.MsaId);
        Assert.Equal(baseSide.Signature.Morphemes[0].AllomorphId, morph.AllomorphId);
    }

    [Fact]
    public void AMorphemeWhoseMsaIsNotInTheLexiconStaysUnresolvedAndIsNotMeasured()
    {
        var source = _baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath;
        using var project = BaselineReadCache.Open(source);
        var reading = new ParseAnalysis([new(_seed.FirstLexemeFormId.ToString("D"), Guid.NewGuid().ToString("D"), null, null)]);
        var captured = new ReadingSignatureReader(project.Cache).Capture(reading);
        Assert.Equal(ReadingAcceptance.Unresolved, Assert.Single(captured.MorphemeAcceptance!));
        Assert.Equal(ReadingSenseStatus.Unresolved, Assert.Single(captured.Signature!.Morphemes).SenseStatus);
        Assert.False(ReadingManifestFormat.IsComplete(captured.Signature));
    }

    [Fact]
    public void ReadingIdentityPreservesAuthoredFeatureNestingAndDerivationalDirection()
    {
        var source = _baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath;
        using var project = BaselineReadCache.Open(source);
        var cache = project.Cache;
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        var sense = services.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId);
        var stem = Assert.IsAssignableFrom<IMoStemMsa>(sense.MorphoSyntaxAnalysisRA);
        var stemReading = new ParseAnalysis([new(_seed.FirstLexemeFormId.ToString("D"), stem.Guid.ToString("D"), null, null)]);
        ReadingSignature Capture(ParseAnalysis reading) => new ReadingSignatureReader(cache).Read(reading);
        string Id(ICmObject value) => CanonicalId.FromGuid(value.Guid).Value;
        void Edit(Action action) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, action);
        IFsFeatStruc Structure() => services.GetInstance<IFsFeatStrucFactory>().Create();
        IFsClosedFeature feature = null!;
        IFsSymFeatVal value = null!;
        IFsComplexFeature outer = null!;
        IFsComplexFeature inner = null!;
        void SetValue(IFsFeatStruc structure)
        {
            var spec = services.GetInstance<IFsClosedValueFactory>().Create();
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feature;
            spec.ValueRA = value;
        }
        IFsFeatStruc Nest(IFsFeatStruc structure, IFsComplexFeature component)
        {
            var spec = services.GetInstance<IFsComplexValueFactory>().Create();
            structure.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = component;
            var nestedStructure = Structure();
            spec.ValueOA = nestedStructure;
            return nestedStructure;
        }
        Edit(() =>
        {
            feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            value = services.GetInstance<IFsSymFeatValFactory>().Create();
            outer = services.GetInstance<IFsComplexFeatureFactory>().Create();
            inner = services.GetInstance<IFsComplexFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(outer);
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(inner);
            feature.ValuesOC.Add(value);
            SetValue(stem.MsFeaturesOA = Structure());
        });
        var flat = Capture(stemReading);
        Edit(() => SetValue(Nest(Nest(stem.MsFeaturesOA = Structure(), outer), inner)));
        var nested = Capture(stemReading);
        Assert.NotEqual(flat.Id, nested.Id);
        Assert.Equal(new[] { Id(outer), Id(inner), Id(feature) }, Assert.Single(nested.FeatureValues).FeaturePath);

        ILexSense shared = null!;
        Edit(() =>
        {
            shared = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(shared);
            shared.MorphoSyntaxAnalysisRA = stem;
        });
        Assert.Null(Capture(stemReading).SenseId);
        Assert.Equal(new[] { Id(sense), Id(shared) }.Order(StringComparer.Ordinal),
            Assert.Single(Capture(stemReading).Morphemes).SenseCandidates);

        ILexEntry affix = null!;
        IMoDerivAffMsa derivation = null!;
        IPartOfSpeech to = null!;
        var from = services.GetInstance<IPartOfSpeechRepository>().GetObject(_seed.PartOfSpeechId);
        Edit(() =>
        {
            var prefix = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphPrefix);
            affix = services.GetInstance<ILexEntryFactory>().Create(prefix,
                TsStringUtils.MakeString("rer", cache.DefaultVernWs), "derivation",
                new SandboxGenericMSA { MsaType = MsaType.kDeriv });
            derivation = Assert.IsAssignableFrom<IMoDerivAffMsa>(Assert.Single(affix.MorphoSyntaxAnalysesOC));
            to = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(to);
            derivation.FromPartOfSpeechRA = from;
            derivation.ToPartOfSpeechRA = to;
            SetValue(derivation.FromMsFeaturesOA = Structure());
        });
        var affixReading = new ParseAnalysis([new(affix.LexemeFormOA!.Guid.ToString("D"), derivation.Guid.ToString("D"), null, null)]);
        var forward = Capture(affixReading);
        Assert.Equal(new ReadingDerivation(Id(from), Id(to)), Assert.Single(forward.Morphemes).Derivation);
        Assert.Equal(ReadingFeatureRole.DerivationInput, Assert.Single(forward.FeatureValues).Role);
        Edit(() =>
        {
            derivation.FromPartOfSpeechRA = to;
            derivation.ToPartOfSpeechRA = from;
        });
        var reverse = Capture(affixReading);
        Assert.Equal(new ReadingDerivation(Id(to), Id(from)), Assert.Single(reverse.Morphemes).Derivation);
        Assert.NotEqual(forward.Id, reverse.Id);
        Edit(() =>
        {
            derivation.FromMsFeaturesOA = null;
            SetValue(derivation.ToMsFeaturesOA = Structure());
        });
        var output = Capture(affixReading);
        Assert.Equal(ReadingFeatureRole.DerivationOutput, Assert.Single(output.FeatureValues).Role);
        Assert.NotEqual(reverse.Id, output.Id);

        var withStem = Capture(new ParseAnalysis([.. affixReading.Morphs, .. stemReading.Morphs]));
        Assert.Equal(Id(entry), withStem.EntryId);
        Assert.Equal(Id(stem), withStem.MsaId);
        Assert.Equal(ReadingSenseStatus.Ambiguous, withStem.SenseStatus);
        Assert.Equal(withStem.Morphemes[1].SenseCandidates, withStem.SenseCandidates);
        Assert.Equal(withStem.Morphemes[1].FeatureValues, withStem.FeatureValues);
        Assert.Equal(ReadingFeatureRole.DerivationOutput, Assert.Single(withStem.Morphemes[0].FeatureValues).Role);
        var identityJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var wire = JsonSerializer.SerializeToNode(withStem, identityJson)!.AsObject();
        Assert.Equal("morphemes", Assert.Single(wire).Key);
        var decoded = wire.Deserialize<ReadingSignature>(identityJson);
        Assert.NotNull(decoded);
        Assert.Equal(withStem.EntryId, decoded.EntryId);
        Assert.Equal(withStem, decoded);
        var compounds = Capture(new ParseAnalysis([.. stemReading.Morphs, .. stemReading.Morphs]));
        Assert.Null(compounds.EntryId);
        Assert.Null(compounds.MsaId);
        Assert.Empty(compounds.FeatureValues);
    }

    [Fact]
    public void TrialKeepsFiveThousandCasesAndTheSecondReadingAfterPruning()
    {
        string source = _baselines.GetCurrent(ProjectWorkspaceKey.Compute(_project))!.FwDataPath;
        string msa;
        string secondMsa;
        ReadingFeatureValue featureValue = null!;
        using (var baseline = new FwDataProjectLoader().LoadScratchCopy(source))
        {
            var services = baseline.ServiceLocator;
            var senses = services.GetInstance<ILexSenseRepository>();
            var stem = Assert.IsAssignableFrom<IMoStemMsa>(senses.GetObject(_seed.FirstSenseId).MorphoSyntaxAnalysisRA);
            msa = stem.Guid.ToString("D");
            secondMsa = senses.GetObject(_seed.SecondSenseId).MorphoSyntaxAnalysisRA!.Guid.ToString("D");
            NonUndoableUnitOfWorkHelper.Do(baseline.ActionHandlerAccessor, () =>
            {
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                baseline.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                stem.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                stem.MsFeaturesOA.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = feature;
                spec.ValueRA = value;
                featureValue = new(ReadingFeatureRole.Stem, [CanonicalId.FromGuid(feature.Guid).Value],
                    [CanonicalId.FromGuid(value.Guid).Value]);
            });
            new FwDataProjectLoader().SavePrivate(baseline);
        }
        var kept = new ParseAnalysis([new(_seed.FirstLexemeFormId.ToString("D"), msa, null, null)]);
        var removed = new ParseAnalysis([new(_seed.SecondLexemeFormId.ToString("D"), secondMsa, null, null)]);
        var unverifiable = new ParseAnalysis([new(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), null, null)]);
        const string submitted = "Motifa";
        const string duplicate = "probe0000";
        const string rejected = "probe0001";
        var words = Enumerable.Range(0, 5000).Select(i => $"probe{i:D4}").Append(submitted).ToArray();
        using var fixtureStream = typeof(TrialJobHandlerTests).Assembly.GetManifestResourceStream(
            "TrialExport.ReadingSignatureVectors.json")!;
        using var fixture = JsonDocument.Parse(fixtureStream);
        static string? SourceGuid(string? id) => id is null ? null : CanonicalId.Parse(id).ToGuid().ToString("D");
        static ParseAnalysis WithSignature(ReadingSignature signature) => new(signature.Morphemes.Select(morpheme =>
            new ParseMorph(SourceGuid(morpheme.AllomorphId), SourceGuid(morpheme.MsaId),
                SourceGuid(morpheme.InflectionTypeId), null)).ToArray())
        {
            Signature = signature,
            MorphemeAcceptance = signature.Morphemes.Select(morpheme => morpheme.SenseStatus == ReadingSenseStatus.Resolved
                ? ReadingAcceptance.LexiconBacked : ReadingAcceptance.Unresolved).ToArray(),
        };
        var vectors = fixture.RootElement.EnumerateArray().Select((vector, index) =>
        {
            var explicitSense = vector.GetProperty("name").GetString() == "explicit";
            return (Word: words[index + 2], Expected: vector,
                Before: WithSignature(new(ReadingSignatureFixture.NativeFacts(explicitSense))),
                After: WithSignature(new(ReadingSignatureFixture.ParserFacts(explicitSense))));
        }).ToDictionary(vector => vector.Word, StringComparer.Ordinal);
        Assert.Equal(2, vectors.Count);
        ParseWordEvidence Word(string form, IReadOnlyList<ParseAnalysis> analyses) =>
            new("pangloss.parse-analysis", 0, form, 1, false, false, false, analyses, []);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.SecondSenseId, "an unrelated edit");
        SaveCommittedProposal(proposalId, proposalJson);
        var workspace = ProjectWorkspaceKey.Compute(_project);
        var inputs = new FrozenReviewInputs(workspace, proposalId.Value, "scope", "evidence", null, [], [],
            words.Select(word => new ReviewPlannedCase(word, word, word, null, null,
                word == rejected ? [new("controls", "control-case", "regression", 1, null, null, [])] : [], [])).ToArray())
        {
            DeclaredGate = new("gate-policy", "gate-scope", [new("controls", "source", "membership", "expectation")])
            { DeclaredSets = DeclaredWordSets.Of([DeclaredWordSet.Of("controls", "control", [rejected])]) },
        };
        var sourceSha256 = BatchInvocationEvidence.DigestFile(source);
        var sidecarDigest = ProgressSourceIdentity.CaptureSidecars(source)!.Digest;
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>())
        {
            Baseline = _token, BaselineFile = source, BaselineFileDigest = sourceSha256, BaselineSidecarDigest = sidecarDigest,
        });
        var partial = TrialReviewEvidence.StoreBefore(_database,
        [
            new(submitted, submitted, "analysed", Word(submitted, [kept, removed])),
            new(duplicate, duplicate, "analysed", Word(duplicate, [kept, kept])),
            new(rejected, rejected, "analysed", Word(rejected, [kept])),
            .. vectors.Values.Select(vector => new TrialReviewObservation(vector.Word, vector.Word,
                "analysed", Word(vector.Word, [vector.Before]))),
        ]);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (scope, _, _) =>
            new AssessmentRaw.WordMeasurements(scope.ParsedWords.Select(word =>
            {
                IReadOnlyList<ParseAnalysis> readings = vectors.TryGetValue(word, out var vector) ? [vector.After]
                    : word is submitted ? [kept] : word == duplicate ? [kept, unverifiable] : [];
                return new AssessedWord(word, readings.Count > 0 ? "analysed" : word == rejected ? "skipped" : "no-analysis", [])
                {
                    Morphology = Word(word, readings) with { InvalidShape = word == rejected },
                    LowercaseOf = word == "motifa" ? submitted : null,
                };
            }).ToArray()));
        var handler = BuildHandler(lanes, assessor);

        var first = RunAndFinish(handler, CreateTrialJob(proposalJson, words, reviewInputs: reference, beforePartial: partial));
        Assert.Equal(JobStatus.Completed, first.Status);
        AssertReviewReadingsFrozenOnBothSides(first.JobId, unverifiable);
        var firstAssessment = Assert.Single(_assessments.ListByProposal(proposalId)).AssessmentId;
        var frozenReading = Assert.Single(_assessments.Get(firstAssessment).Words!, item => item.Word == submitted)
            .Morphology!.Analyses.Single().Signature;
        Assert.NotNull(frozenReading);
        var frozenFeature = Assert.Single(frozenReading.FeatureValues);
        Assert.Equal(featureValue.Role, frozenFeature.Role);
        Assert.Equal((IEnumerable<string>)featureValue.FeaturePath, frozenFeature.FeaturePath);
        Assert.Equal((IEnumerable<string>)featureValue.ValueIds, frozenFeature.ValueIds);

        var reports = new ReviewReportRepository(_database);
        var firstReportInfo = reports.ReadLatestForTrial(first.JobId);
        Assert.NotNull(firstReportInfo);
        var firstReportId = new ReviewReportId(firstReportInfo!.Value.ReportId);
        var firstManifest = reports.ReadManifest(firstReportId)!;
        var prov = firstManifest.Provenance!;
        Assert.Equal(5001, prov.TotalSubmitted);
        Assert.Equal(5002, prov.ExpandedCount);
        Assert.Equal(5002, prov.FinishedCount);
        Assert.Equal(5002, prov.AfterDispatchedCount);
        Assert.Equal(5002, prov.AfterFinishedCount);
        Assert.Equal(proposalId.Value, firstManifest.Summary.Pins.ProposalId);
        var storedArtifact = ReviewInputArtifacts.Read(_database, reference);
        Assert.Equal("gate-scope", storedArtifact.Inputs.DeclaredGate!.ScopeDigest);
        Assert.Equal(sourceSha256, storedArtifact.BaselineFileDigest);
        Assert.Equal(sidecarDigest, storedArtifact.BaselineSidecarDigest);

        var firstAssessmentObj = _assessments.Get(Assert.Single(prov.AfterAssessmentIds));
        Assert.Equal(5002, firstAssessmentObj.Words!.Count);
        var motifaLower = Assert.Single(firstAssessmentObj.Words, w => w.Word == "motifa");
        Assert.Equal(submitted, motifaLower.LowercaseOf);

        var submittedReadings = reports.ReadChildren(new ReviewChildPageRequest(workspace, firstReportId, "readings", submitted, Limit: 20));
        Assert.Equal(ListAvailability.Complete, submittedReadings.ListAvailability);
        var readingItems = submittedReadings.Items.Cast<SIL.Motif.Contract.Review.ReadingRow>().ToArray();
        var beforeReadingsList = readingItems.Where(r => r.Side == Side.Before).ToArray();
        var afterReadingItem = Assert.Single(readingItems, r => r.Side == Side.After);
        Assert.Equal(2, beforeReadingsList.Length);
        Assert.Equal(frozenReading.Id, afterReadingItem.IdentityDigest);

        var submittedLedger = TrialReviewEvidence.BuildFromStore(_database, first.JobId)!;
        var afterEvidence = submittedLedger.After.Single(item => item.CaseKey == submitted).Morphology!;
        var afterAnalysis = Assert.Single(afterEvidence.Analyses);
        var readSignature = afterAnalysis.Signature!;
        Assert.Equal(frozenReading, readSignature);
        Assert.Equal(CanonicalJson.CanonicalizeToUtf8(JsonSerializer.Serialize(readSignature, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
            readSignature.GetCanonicalBytes());
        Assert.Equal([ReadingAcceptance.LexiconBacked], afterAnalysis.MorphemeAcceptance);

        var repeatedRow = reports.ReadWord(workspace, firstReportId, duplicate).Row;
        Assert.Equal(1, repeatedRow.Before.ObservedReadingCount);
        Assert.Equal(2, repeatedRow.After.ObservedReadingCount);
        var repeatedReadings = reports.ReadChildren(new ReviewChildPageRequest(workspace, firstReportId, "readings", duplicate, Limit: 20))
            .Items.Cast<SIL.Motif.Contract.Review.ReadingRow>().ToArray();
        Assert.Equal([frozenReading.Id], repeatedReadings.Where(r => r.Side == Side.Before).Select(r => r.IdentityDigest));
        Assert.Equal([frozenReading.Id, null], repeatedReadings.Where(r => r.Side == Side.After).Select(r => r.IdentityDigest));
        var controlRow = reports.ReadWord(workspace, firstReportId, rejected).Row;
        Assert.Equal(Completion.Complete, controlRow.Before.Completion);
        Assert.Equal(Completion.Stopped, controlRow.After.Completion);
        Assert.Equal(["invalid-evidence"], controlRow.After.StopReasons);
        Assert.Single(submittedLedger.Before.Single(item => item.CaseKey == rejected).Morphology!.Analyses);
        Assert.True(submittedLedger.After.Single(item => item.CaseKey == rejected).Morphology!.InvalidShape);

        foreach (var vector in vectors.Values)
        {
            var obsAfter = submittedLedger.After.Single(item => item.CaseKey == vector.Word).Morphology!;
            var vecSig = Assert.Single(obsAfter.Analyses).Signature!;
            Assert.Equal(vector.Expected.GetProperty("id").GetString(), vecSig.Id);
            Assert.True(JsonElement.DeepEquals(vector.Expected.GetProperty("signature"),
                JsonSerializer.SerializeToElement(vecSig, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        }

        var second = RunAndFinish(handler, CreateTrialJob(proposalJson, words, reviewInputs: reference, beforePartial: partial,
            createdUtc: "2026-08-29T00:00:02Z"));
        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Throws<KeyNotFoundException>(() => _assessments.Get(firstAssessment));

        var applied = ProposalJsonParser.Parse(proposalJson);
        var liveRoot = Path.Combine(_root, "applied");
        var loader = new FwDataProjectLoader();
        SIL.Motif.Host.Texts.TextWordsProjection projection;
        string appliedSource;
        using (var live = new ScratchCacheFactory(loader).CreateFromFileCopy(source, liveRoot))
        {
            var dryRun = ScratchDryRun.Of(live, applied);
            SIL.Motif.Runner.Apply.ProposalApplier.Apply(live, applied, dryRun.Anchor, "export-reading-identity", "", ApplyModes.Person);
            loader.Save(live);
            appliedSource = live.ProjectId.Path;
            projection = TextWordsProjectionBuilder.Build(live, CancellationToken.None);
        }
        var newToken = new BaselineToken(_token.ProjectIdentity, "sha256:" + new string('f', 64),
            _token.ProjectionVersion, "2026-08-29T00:00:03Z", BatchInvocationEvidence.DigestFile(appliedSource));
        _baselines.Record(workspace, new BaselinePublication(liveRoot, appliedSource, newToken),
            DateTimeOffset.Parse("2026-08-29T00:00:03Z"), DateTimeOffset.Parse("2026-08-29T00:00:03Z"), projection);
        var laterId = CanonicalId.Mint("proposal/");
        var laterJson = BuildSetGlossProposalJson(laterId, _seed.SecondSenseId, "another unrelated edit");
        SaveCommittedProposal(laterId, laterJson);
        var laterInputs = inputs with { ProposalId = laterId.Value, Cases = [new(submitted, submitted, submitted, null, null, [], [])] };
        var laterReference = ReviewInputArtifacts.Store(_database, new(laterInputs, new Dictionary<string, byte[]>())
            { Baseline = newToken, BaselineFile = appliedSource });
        var laterBefore = TrialReviewEvidence.StoreBefore(_database, [new(submitted, submitted, "analysed", Word(submitted, [kept]))]);
        var later = RunAndFinish(handler, CreateTrialJob(laterJson, [submitted], reviewInputs: laterReference,
            beforePartial: laterBefore, createdUtc: "2026-08-29T00:00:04Z"));
        Assert.Equal(JobStatus.Completed, later.Status);
        var laterInfo = reports.ReadLatestForTrial(later.JobId);
        Assert.NotNull(laterInfo);
        var laterReadings = reports.ReadChildren(new ReviewChildPageRequest(workspace, new ReviewReportId(laterInfo!.Value.ReportId), "readings", submitted, Limit: 20));
        var laterRows = laterReadings.Items.Cast<SIL.Motif.Contract.Review.ReadingRow>().ToArray();
        Assert.Equal(frozenReading.Id, Assert.Single(laterRows, r => r.Side == Side.Before).IdentityDigest);
        Assert.Equal(frozenReading.Id, Assert.Single(laterRows, r => r.Side == Side.After).IdentityDigest);
    }

    [Fact]
    public void ASecondTrialOfTheSameProposalReplacesTheFirstTrialsAssessments()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "repeat text");
        SaveCommittedProposal(proposalId, proposalJson);

        var firstJob = CreateTrialJob(proposalJson);
        RunAndFinish(handler, firstJob);
        var afterFirst = _assessments.ListByProposal(proposalId);
        Assert.Single(afterFirst);
        var firstAssessmentId = afterFirst[0].AssessmentId;

        var secondJob = CreateTrialJob(proposalJson, createdUtc: "2026-08-29T00:00:01Z");
        RunAndFinish(handler, secondJob);
        var afterSecond = _assessments.ListByProposal(proposalId);

        // The newer Trial supersedes the first, so only the latest Trial's Assessments stay (ADR 0023).
        var kept = Assert.Single(afterSecond);
        Assert.NotEqual(firstAssessmentId, kept.AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => _assessments.Get(firstAssessmentId));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(firstJob.JobId)));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(secondJob.JobId)));
    }

    [Fact]
    public void OnlyTheThreeNewestTrialCopiesAcrossTheProjectAreKept()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var ids = new[] { CanonicalId.Mint("proposal/"), CanonicalId.Mint("proposal/") };
        var proposals = ids.Select(id => BuildSetGlossProposalJson(id, _seed.FirstSenseId, "retention")).ToArray();
        for (var i = 0; i < ids.Length; i++) SaveCommittedProposal(ids[i], proposals[i]);
        var paths = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var job = CreateTrialJob(proposals[i % 2], createdUtc: $"2026-08-29T00:00:0{i}Z");
            Assert.Equal(JobStatus.Completed, RunAndFinish(handler, job).Status);
            paths.Add(TrialScratchPath.ForJob(job.JobId));
        }

        Assert.False(Directory.Exists(paths[0]));
        Assert.All(paths.Skip(1), path => Assert.True(Directory.Exists(path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApplyingOrDiscardingAProposalDeletesItsTrialCopy(bool apply)
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var id = CanonicalId.Mint("proposal/");
        var json = BuildSetGlossProposalJson(id, _seed.FirstSenseId, "remove copy");
        var digest = IntentDigest.Compute(ProposalJsonParser.Parse(json));
        SaveCommittedProposal(id, json);
        if (!apply) _proposals.ReopenAsDraft(id, "discarded", json);
        var job = CreateTrialJob(json);
        Assert.Equal(JobStatus.Completed, RunAndFinish(handler, job).Status);
        var path = TrialScratchPath.ForJob(job.JobId);
        Assert.True(Directory.Exists(path));

        if (apply)
        {
            var receipt = new Receipt(id, digest, false, "baseline", "applied", Array.Empty<ExpectedEffect>(),
                "sha256:effect", new AppliedLogEntry(id.ToGuid(), 1, "2026-09-25T00:00:00Z", "tester", digest[7..], "test",
                    SIL.Motif.Contract.Requests.ApplyModes.Unknown));
            _proposals.RecordAppliedReceipt(receipt);
        }
        else _proposals.DiscardDraft("discarded");

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void DiscardMarksALeasedCopyAndPruningDeletesItAfterRelease()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var id = CanonicalId.Mint("proposal/");
        var json = BuildSetGlossProposalJson(id, _seed.FirstSenseId, "held copy");
        SaveCommittedProposal(id, json);
        _proposals.ReopenAsDraft(id, "held", json);
        var job = CreateTrialJob(json);
        Assert.Equal(JobStatus.Completed, RunAndFinish(handler, job).Status);
        var path = TrialScratchPath.ForJob(job.JobId);
        Assert.Equal(ProjectWorkspaceKey.Compute(_project), TrialScratchPath.OwnerOf(path));
        using (var lease = TrialScratchRetention.Lock(path))
        {
            Assert.True(lease.TryAcquire());
            _proposals.DiscardDraft("held");
            Assert.True(Directory.Exists(path));
            Assert.True(TrialScratchRetention.IsMarkedForDeletion(path));
            TrialScratchRetention.Sweep([(_database, ProjectWorkspaceKey.Compute(_project))]);
            Assert.True(Directory.Exists(path));
        }

        TrialScratchRetention.PruneProject(_database, ProjectWorkspaceKey.Compute(_project), job.JobId);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void DiscardingANeverFinalizedDraftDeletesItsTrialCopy()
    {
        var id = CanonicalId.Mint("proposal/");
        var json = BuildSetGlossProposalJson(id, _seed.FirstSenseId, "discard draft");
        _proposals.CreateDraft("new-draft", id, json, TestActors.Person.Identity);
        var job = CreateTrialJob(json, startRunning: false);
        var path = TrialScratchPath.ForJob(job.JobId);
        Directory.CreateDirectory(path);
        TrialScratchPath.Claim(path, ProjectWorkspaceKey.Compute(_project));

        _proposals.DiscardDraft("new-draft");

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void StartupSweepKeepsRecentTrialsAndRemovesExpiredOrphans()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "scratch retention");
        SaveCommittedProposal(proposalId, proposalJson);
        var firstJob = CreateTrialJob(proposalJson, createdUtc: "2026-08-29T11:00:00Z");
        RunAndFinish(handler, firstJob);
        var latestJob = CreateTrialJob(proposalJson, createdUtc: "2026-08-29T12:00:00Z");
        RunAndFinish(handler, latestJob);

        var scratchRoot = Path.Combine(_root, "startup-trial-scratch");
        var olderPath = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob(firstJob.JobId))!);
        var latestPath = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob(latestJob.JobId))!);
        var orphanPath = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob("orphan-job"))!);
        Directory.CreateDirectory(olderPath);
        Directory.CreateDirectory(latestPath);
        Directory.CreateDirectory(orphanPath);
        foreach (var path in new[] { olderPath, latestPath, orphanPath })
            Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));

        TrialScratchRetention.Sweep([(_database, ProjectWorkspaceKey.Compute(_project))], scratchRoot);

        Assert.True(Directory.Exists(olderPath));
        Assert.True(Directory.Exists(latestPath));
        Assert.False(Directory.Exists(orphanPath));
    }

    [Fact]
    public void TrialScratchRootIsThisProcessesPrivateTestRoot()
    {
        Assert.StartsWith(ProcessRunnerEnvironmentInitializer.Root, TrialScratchPath.Root, StringComparison.Ordinal);
        Assert.StartsWith(TrialScratchPath.Root, TrialScratchPath.ForJob("any-job"), StringComparison.Ordinal);
    }

    [Fact]
    public void TrialScratchPathForJobIgnoresTempDirectoryWhenUnsetAndHonorsOverride()
    {
        var workerRoot = Path.GetFullPath(Path.Combine(_root, "shared-worker"));
        var tempA = Path.GetFullPath(Path.Combine(_root, "tmp-a"));
        var tempB = Path.GetFullPath(Path.Combine(_root, "tmp-b"));
        var overrideRoot = Path.GetFullPath(Path.Combine(_root, "explicit-trial-scratch"));
        var expectedRoot = Path.Combine(workerRoot, MotifDataPaths.TrialScratchFolder);

        string fromA;
        using (AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.WorkerRoot] = workerRoot,
            [MotifSettings.TrialScratchRoot] = null,
            [MotifSettings.TempRoot] = tempA,
            ["TMPDIR"] = tempA,
            ["TEMP"] = tempA,
        }))
            fromA = TrialScratchPath.ForJob("shared-job-id");

        string fromB;
        using (AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.WorkerRoot] = workerRoot,
            [MotifSettings.TrialScratchRoot] = null,
            [MotifSettings.TempRoot] = tempB,
            ["TMPDIR"] = tempB,
            ["TEMP"] = tempB,
        }))
            fromB = TrialScratchPath.ForJob("shared-job-id");

        Assert.StartsWith(expectedRoot + Path.DirectorySeparatorChar, fromA, StringComparison.Ordinal);
        Assert.Equal(fromA, fromB);

        using (AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.WorkerRoot] = workerRoot,
            [MotifSettings.TrialScratchRoot] = overrideRoot,
        }))
            Assert.StartsWith(overrideRoot + Path.DirectorySeparatorChar, TrialScratchPath.ForJob("shared-job-id"), StringComparison.Ordinal);
    }

    [Fact]
    public void StartupSweepKeepsActiveScratchAndFreshOrphans()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "active scratch retention");
        SaveCommittedProposal(proposalId, proposalJson);
        var completedJob = CreateTrialJob(proposalJson, createdUtc: "2026-08-29T11:00:00Z");
        RunAndFinish(handler, completedJob);
        var activeJob = CreateTrialJob(proposalJson, createdUtc: "2026-08-29T12:00:00Z", startRunning: false);

        var scratchRoot = Path.Combine(_root, "active-trial-scratch");
        var completedPath = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob(completedJob.JobId))!);
        var activePath = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob(activeJob.JobId))!);
        var orphanPath = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob("orphan-job"))!);
        Directory.CreateDirectory(completedPath);
        Directory.CreateDirectory(activePath);
        Directory.CreateDirectory(orphanPath);
        Directory.SetLastWriteTimeUtc(completedPath, DateTime.UtcNow.AddDays(-2));
        Directory.SetLastWriteTimeUtc(activePath, DateTime.UtcNow.AddDays(-2));

        TrialScratchRetention.Sweep([(_database, ProjectWorkspaceKey.Compute(_project))], scratchRoot);

        Assert.True(Directory.Exists(completedPath));
        Assert.True(Directory.Exists(activePath));
        Assert.True(Directory.Exists(orphanPath));
    }

    [Fact]
    public void StartupSweepPreservesAnExpiredCopyHeldByAnotherTrial()
    {
        var scratchRoot = Path.Combine(_root, "leased-trial-scratch");
        var path = Path.Combine(scratchRoot, Path.GetFileName(TrialScratchPath.ForJob("foreign")));
        Directory.CreateDirectory(path);
        Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        using var lease = TrialScratchRetention.Lock(path);
        Assert.True(lease.TryAcquire());

        TrialScratchRetention.Sweep([], scratchRoot);

        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void ADefaultTrialMeasuresUnanalysedWordsToo()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "selection text");
        SaveCommittedProposal(proposalId, proposalJson);

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        var recorded = Assert.Single(_assessments.ListByProposal(proposalId));
        Assert.Contains(AnalysedWordform, recorded.Selection.Words);
        Assert.Contains(UnanalysedWordform, recorded.Selection.Words);

        // The words are what this run resolved to; the query is what the scope was told, and both are kept.
        JsonAssert.HasKey(recorded.ScopeJson, "query");
        Assert.Contains(AssessmentScopeConfiguration.DefaultQueryText, recorded.ScopeJson, StringComparison.Ordinal);
    }

    [Fact]
    public void AllWordsOverridesAConfiguredManualAnalysisQuery()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var configuration = new ProjectConfiguration(
            [new AssessmentScopeConfiguration(AssessmentScopeConfiguration.DefaultName,
                WordQueryResolver.ManualAnalysisQueryText, "pangloss", [], TimeSpan.FromSeconds(1))],
            gateOnRegression: true);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            configuration: new FixedConfigurationReader(configuration));
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "all words");
        SaveCommittedProposal(proposalId, proposalJson);

        var job = CreateTrialJob(proposalJson, allWords: true);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        using var result = JsonDocument.Parse(completed.ResultJson!);
        Assert.True(result.RootElement.GetProperty("allWords").GetBoolean());
        var assessment = Assert.Single(_assessments.ListByProposal(proposalId));
        Assert.Contains(AnalysedWordform, assessment.Selection.Words);
        Assert.Contains(UnanalysedWordform, assessment.Selection.Words);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforePublicationCannotPublishAssessmentsOrRetainArtifacts(bool recover)
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "stale trial text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, startRunning: false);
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-29T01:00:00Z"));
        var jobs = new JobRepository(_database, clock);
        var claims = new JobClaims(_database, clock);
        var held = claims.Claim(ProjectWorkspaceKey.Compute(_project), "runner-old", clock.GetUtcNow().ToString("O"),
            TimeSpan.FromSeconds(2))!;
        var claim = new ClaimedJob(jobs, held);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "stale-trial-artifacts"));
        var (assessmentProxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        var handler = BuildHandler(lanes, assessor, assessments: assessmentProxy);
        var running = Task.Run(() => handler.RunAsync(claim, _project, CancellationToken.None));

        Wait.Bound(barrier.Entered, "the Trial did not reach the Assessment publication boundary.");
        AssessmentPublicationSnapshot before;
        AssessmentPublicationSnapshot afterRecovery;
        JobRecord cancelled;
        string? dryRunBeforeRecovery;
        try
        {
            Assert.True(Directory.Exists(assessor.InvocationDirectory));
            dryRunBeforeRecovery = jobs.Get(job.JobId)!.DryRunJson;
            before = ReadAssessmentPublicationSnapshot();
            jobs.CancelActive(job.JobId);
            if (recover)
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                new WorkerRecovery(jobs, clock, ownerId: "runner-new").RecoverInterruptedJobs(clock.GetUtcNow());
            }
            cancelled = jobs.Get(job.JobId)!;
            afterRecovery = ReadAssessmentPublicationSnapshot();
        }
        finally
        {
            barrier.Release.Set();
        }

        var outcome = await Wait.Bound(running, "the running Trial settled");
        var afterStaleTrial = ReadAssessmentPublicationSnapshot();
        _output.WriteLine("Publication snapshots before recovery: {0}; after recovery: {1}; after stale Trial: {2}; " +
            "outcome: {3}; artifact directory exists: {4}.", before, afterRecovery, afterStaleTrial,
            outcome?.Status, assessor.InvocationDirectory is { } directory && Directory.Exists(directory));

        if (!recover)
        {
            Assert.Equal(JobStatus.Running, cancelled.Status);
            Assert.True(cancelled.CancellationRequested);
            Assert.True(new JobClaims(_database).Finish(job.JobId, held.ClaimToken!,
                JobStatus.Cancelled, JobFailureCategory.Cancellation, null));
            cancelled = jobs.Get(job.JobId)!;
        }
        Assert.Equal(JobStatus.Cancelled, cancelled.Status);
        Assert.Equal("{\"assessmentDisposition\":\"cancelled\"}", cancelled.ResultJson);
        Assert.True(cancelled.DryRunPublished);
        Assert.NotNull(dryRunBeforeRecovery);
        Assert.Equal(dryRunBeforeRecovery, cancelled.DryRunJson);
        Assert.Equal(1, cancelled.Attempt);
        Assert.Equal(before, afterRecovery);
        Assert.True(afterRecovery == afterStaleTrial,
            $"stale Trial publication changed the database; before {afterRecovery}, after {afterStaleTrial}.");
        Assert.Equal(JobStatus.Cancelled, outcome?.Status);
        Assert.False(Directory.Exists(assessor.InvocationDirectory));
    }

    // The cleanup phase is appended after the commit, so the committed result is compared without the phase list.
    private static string? WithoutPhases(string? resultJson) => resultJson is null ? null
        : System.Text.Json.Nodes.JsonNode.Parse(resultJson) is System.Text.Json.Nodes.JsonObject node
            ? WithoutPhaseNode(node) : resultJson;

    private static string WithoutPhaseNode(System.Text.Json.Nodes.JsonObject node)
    {
        node.Remove("phases");
        return node.ToJsonString();
    }

    [Fact]
    public async Task ACommittedTrialSurvivesLateCancellationRecoveryAndStaleOwnerActions()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        using var cancellation = new CancellationTokenSource();
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "commit first text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, startRunning: false);
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-29T01:00:00Z"));
        var jobs = new JobRepository(_database, clock);
        var claims = new JobClaims(_database, clock);
        var held = claims.Claim(ProjectWorkspaceKey.Compute(_project), "runner-commit-first",
            clock.GetUtcNow().ToString("O"), TimeSpan.FromSeconds(2))!;
        var claim = new ClaimedJob(jobs, held);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "commit-first-artifacts"));
        var (assessmentProxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        barrier.PauseAfterReturn = true;
        var handler = BuildHandler(lanes, assessor, assessments: assessmentProxy);
        var running = Task.Run(() => handler.RunAsync(claim, _project, cancellation.Token));

        Wait.Bound(barrier.Entered, "the Trial did not return from its publication transaction.");
        var savedAtBoundary = jobs.Get(job.JobId)!;
        var dryRunJson = savedAtBoundary.DryRunJson;
        var resultJson = savedAtBoundary.ResultJson;
        var beforeLateCancellation = ReadAssessmentPublicationSnapshot();
        try
        {
            jobs.CancelActive(job.JobId);
            clock.Advance(TimeSpan.FromSeconds(3));
            new WorkerRecovery(jobs, clock, ownerId: "runner-after-commit").RecoverInterruptedJobs(clock.GetUtcNow());
            cancellation.Cancel();
            Assert.False(claims.Renew(job.JobId, held.ClaimToken!, clock.GetUtcNow().ToString("O"), TimeSpan.FromMinutes(1)));
            Assert.False(claims.Finish(job.JobId, held.ClaimToken!, JobStatus.Completed,
                JobFailureCategory.None, resultJson));
        }
        finally
        {
            barrier.Release.Set();
        }

        var outcome = await Wait.Bound(running, "the running Trial settled");
        var final = jobs.Get(job.JobId)!;
        var afterLateCancellation = ReadAssessmentPublicationSnapshot();
        _output.WriteLine("Publication row at boundary: {0}/{1}; final: {2}/{3}; outcome null: {4}.",
            savedAtBoundary.Status, resultJson, final.Status, final.ResultJson, outcome is null);

        Assert.Equal(JobStatus.Completed, savedAtBoundary.Status);
        Assert.NotNull(resultJson);
        using var completion = JsonDocument.Parse(resultJson);
        var assessmentIds = completion.RootElement.GetProperty("assessmentIds").EnumerateArray()
            .Select(item => item.GetString()!).ToArray();
        Assert.Single(assessmentIds);
        Assert.All(assessmentIds, id => Assert.Equal(proposalId, _assessments.Get(id).ProposalId));
        Assert.Equal(JobStatus.Completed, final.Status);
        Assert.Equal(WithoutPhases(resultJson), WithoutPhases(final.ResultJson));
        Assert.Equal(dryRunJson, final.DryRunJson);
        Assert.Equal(1, final.Attempt);
        Assert.Null(outcome);
        Assert.Equal(beforeLateCancellation, afterLateCancellation);
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
        Assert.Single(jobs.ListAttempts(job.JobId));
    }

    [Fact]
    public async Task AssessmentCollisionRollsBackCompletionAndDisposesArtifacts()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "rollback collision text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, startRunning: false);
        var held = new JobClaims(_database).Claim(ProjectWorkspaceKey.Compute(_project), "runner-collision",
            DateTimeOffset.Parse("2026-08-29T01:00:00Z").ToString("O"), TimeSpan.FromMinutes(2))!;
        var claim = new ClaimedJob(_jobs, held);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "collision-artifacts"),
            kinds: [AssessmentKind.Coverage]);
        var (assessmentProxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        barrier.DuplicateSecondAssessmentId = true;
        barrier.Release.Set();
        var handler = BuildHandler(lanes, assessor, assessments: assessmentProxy);
        var before = ReadAssessmentPublicationSnapshot();

        var outcome = await handler.RunAsync(claim, _project, CancellationToken.None);

        var after = ReadAssessmentPublicationSnapshot();
        var unchanged = _jobs.Get(job.JobId)!;
        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, outcome?.Status);
        Assert.Equal(JobStatus.Running, unchanged.Status);
        Assert.Null(unchanged.ResultJson);
        Assert.Equal(before, after);
        Assert.Empty(_assessments.ListByProposal(proposalId));
        Assert.NotNull(assessor.InvocationDirectory);
        Assert.False(Directory.Exists(assessor.InvocationDirectory));
    }

    [Fact]
    public async Task EarlierScratchCleanupFailureDoesNotUndoCommittedResultOrRetainedArtifacts()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "cleanup warning text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "cleanup-warning-artifacts"));
        var (assessmentProxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        barrier.AfterInnerPublication = _database.Dispose;
        barrier.Release.Set();
        var handler = BuildHandler(lanes, assessor, assessments: assessmentProxy);
        var databasePath = _database.FullPath;

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Null(outcome);
        using var reopened = MotifDatabase.OpenOwned(databasePath, _project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var savedJob = new JobRepository(reopened).Get(job.JobId)!;
        var savedAssessment = Assert.Single(new AssessmentRepository(reopened).ListByProposal(proposalId));
        Assert.Equal(JobStatus.Completed, savedJob.Status);
        Assert.NotNull(savedJob.ResultJson);
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
        Assert.NotNull(new AssessmentRepository(reopened).Get(savedAssessment.AssessmentId).Invocation);
    }

    [Fact]
    public async Task AmbiguousCommitReadsBackAfterTransactionAndConnectionCleanupFailures()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "ambiguous commit cleanup text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "ambiguous-cleanup-artifacts"));
        var storage = new FaultingTrialPublicationStorageBoundary
        {
            CommitOperation = transaction =>
            {
                transaction.Commit();
                throw new IOException("injected post-commit exception");
            },
            TransactionDisposeException = new IOException("injected transaction-dispose exception"),
            ConnectionCloseException = new IOException("injected connection-close exception"),
            ConnectionDisposeException = new IOException("injected connection-dispose exception"),
        };
        var handler = BuildHandler(lanes, assessor,
            assessments: new AssessmentRepository(_database, storage));

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        _output.WriteLine("Outcome null: {0}; read-backs: {1}; cleanup path: {2}; artifacts exist: {3}.",
            outcome is null, storage.ReadBackCount, string.Join(",", storage.Events),
            assessor.InvocationDirectory is { } directory && Directory.Exists(directory));
        Assert.Equal(1, storage.ReadBackCount);
        Assert.Null(outcome);
        Assert.Equal(["commit", "transaction-dispose", "connection-close", "connection-dispose", "read-back"],
            storage.Events);
        var savedJob = _jobs.Get(job.JobId)!;
        Assert.Equal(JobStatus.Completed, savedJob.Status);
        Assert.NotNull(savedJob.ResultJson);
        var savedAssessment = Assert.Single(_assessments.ListByProposal(proposalId));
        Assert.NotNull(_assessments.Get(savedAssessment.AssessmentId).Invocation);
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
    }

    [Fact]
    public async Task UnreadableCommitOutcomeRetainsArtifactsAndReportsAllStorageFailures()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "unreadable cleanup text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "unreadable-cleanup-artifacts"));
        var storage = new FaultingTrialPublicationStorageBoundary
        {
            CommitOperation = transaction =>
            {
                transaction.Commit();
                throw new IOException("injected ambiguous commit failure");
            },
            TransactionDisposeException = new IOException("injected disposal failure"),
            ConnectionCloseException = new IOException("injected close failure"),
            ReadBackException = new IOException("injected read-back failure"),
        };
        var handler = BuildHandler(lanes, assessor,
            assessments: new AssessmentRepository(_database, storage));

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, outcome?.Status);
        Assert.Contains("injected ambiguous commit failure", outcome!.ResultJson, StringComparison.Ordinal);
        Assert.Contains("injected disposal failure", outcome.ResultJson, StringComparison.Ordinal);
        Assert.Contains("injected close failure", outcome.ResultJson, StringComparison.Ordinal);
        Assert.Contains("injected read-back failure", outcome.ResultJson, StringComparison.Ordinal);
        Assert.Equal(["commit", "transaction-dispose", "connection-close", "connection-dispose", "read-back"],
            storage.Events);
        Assert.Equal(JobStatus.Completed, _jobs.Get(job.JobId)!.Status);
        Assert.Single(_assessments.ListByProposal(proposalId));
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
    }

    [Fact]
    public async Task ProvenPreCommitFailureKeepsOriginalErrorAndDisposesUnpublishedArtifacts()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "pre-commit cleanup text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "pre-commit-cleanup-artifacts"));
        var storage = new FaultingTrialPublicationStorageBoundary
        {
            CommitOperation = _ => throw new IOException("injected pre-commit failure"),
            TransactionDisposeException = new IOException("injected disposal failure"),
            ConnectionCloseException = new IOException("injected close failure"),
        };
        var handler = BuildHandler(lanes, assessor,
            assessments: new AssessmentRepository(_database, storage));

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, outcome?.Status);
        Assert.Contains("injected pre-commit failure", outcome!.ResultJson, StringComparison.Ordinal);
        Assert.DoesNotContain("injected disposal failure", outcome.ResultJson, StringComparison.Ordinal);
        Assert.Equal(["commit", "transaction-dispose", "connection-close", "connection-dispose", "read-back"],
            storage.Events);
        var unchanged = _jobs.Get(job.JobId)!;
        Assert.Equal(JobStatus.Running, unchanged.Status);
        Assert.Null(unchanged.ResultJson);
        Assert.Empty(_assessments.ListByProposal(proposalId));
        Assert.False(Directory.Exists(assessor.InvocationDirectory));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
    }

    [Fact]
    public async Task ImplicitPostCommitCleanupFailuresDoNotReplaceSavedSuccess()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "implicit cleanup text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "implicit-cleanup-artifacts"));
        var storage = new FaultingTrialPublicationStorageBoundary
        {
            TransactionDisposeException = new IOException("injected implicit-dispose failure"),
            ConnectionCloseException = new IOException("injected implicit-close failure"),
            ConnectionDisposeException = new IOException("injected implicit-connection-dispose failure"),
        };
        var handler = BuildHandler(lanes, assessor,
            assessments: new AssessmentRepository(_database, storage));

        var outcome = await handler.RunAsync(new ClaimedJob(_jobs, job), _project, CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal(["commit", "transaction-dispose", "connection-close", "connection-dispose"], storage.Events);
        Assert.Equal(0, storage.ReadBackCount);
        var savedJob = _jobs.Get(job.JobId)!;
        Assert.Equal(JobStatus.Completed, savedJob.Status);
        Assert.NotNull(savedJob.ResultJson);
        Assert.Single(_assessments.ListByProposal(proposalId));
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
    }

    [Fact]
    public async Task CurrentClaimCanPublishAssessmentsAndRetainArtifacts()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "current trial text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson, startRunning: false);
        var clock = new SteppedClock(DateTimeOffset.Parse("2026-08-29T01:00:00Z"));
        var jobs = new JobRepository(_database, clock);
        var claims = new JobClaims(_database, clock);
        var held = claims.Claim(ProjectWorkspaceKey.Compute(_project), "runner-live", clock.GetUtcNow().ToString("O"),
            TimeSpan.FromMinutes(2))!;
        var claim = new ClaimedJob(jobs, held);
        var assessor = new TrialArtifactAssessor(Path.Combine(_root, "current-trial-artifacts"));
        var (assessmentProxy, barrier) = AssessmentRepositoryBarrier.Create(_assessments);
        var handler = BuildHandler(lanes, assessor, assessments: assessmentProxy);
        var before = ReadAssessmentPublicationSnapshot();
        var running = Task.Run(() => handler.RunAsync(claim, _project, CancellationToken.None));

        Wait.Bound(barrier.Entered, "the Trial did not reach the Assessment publication boundary.");
        barrier.Release.Set();
        var outcome = await Wait.Bound(running, "the running Trial settled");
        var after = ReadAssessmentPublicationSnapshot();

        Assert.Null(outcome);
        Assert.Equal(JobStatus.Completed, jobs.Get(job.JobId)!.Status);
        Assert.False(claims.Finish(held.JobId, held.ClaimToken!, JobStatus.Completed,
            JobFailureCategory.None, jobs.Get(job.JobId)!.ResultJson));
        Assert.Equal(before.AssessmentCount + 1, after.AssessmentCount);
        Assert.Equal(before.InvocationCount + 1, after.InvocationCount);
        Assert.Equal(before.CurrentAssessmentId, after.CurrentAssessmentId);
        Assert.True(Directory.Exists(assessor.InvocationDirectory));
    }

    [Fact]
    public void DryRunIsPublishedDurablyBeforeTheCandidateIsPreparedForAssessment()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "publish-order text");
        SaveCommittedProposal(proposalId, proposalJson);
        var job = CreateTrialJob(proposalJson);
        var publishedBeforePrepare = false;

        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            prepareForAssessment: (cache, ct) =>
            {
                publishedBeforePrepare = _jobs.Get(job.JobId)!.DryRunPublished;
                return DefaultPrepareForAssessment(cache, ct);
            });

        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.True(publishedBeforePrepare, "the Dry Run must already be published while the candidate is prepared for Assessment.");
    }

    [Fact]
    public void PrepareForAssessmentFailureAfterPublicationYieldsCompletedWithAssessmentFailure()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "prepare-failure text");
        SaveCommittedProposal(proposalId, proposalJson);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            prepareForAssessment: (_, _) => throw new IOException("disk full"));

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, completed.Status);
        Assert.True(completed.DryRunPublished);
        using var result = System.Text.Json.JsonDocument.Parse(completed.ResultJson!);
        Assert.Equal("disk full", result.RootElement.GetProperty("detail").GetString());
        Assert.Equal("System.IO.IOException", result.RootElement.GetProperty("exceptionType").GetString());
        var full = result.RootElement.GetProperty("exception").GetString()!;
        Assert.Contains("System.IO.IOException", full, StringComparison.Ordinal);
        Assert.Contains("disk full", full, StringComparison.Ordinal);
    }

    [Fact]
    public void AssessorFailureYieldsCompletedWithAssessmentFailureWithTheDryRunRetained()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "assessor-failure text");
        SaveCommittedProposal(proposalId, proposalJson);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness],
            _ => throw new IOException("pangloss assess exited 1")));

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, completed.Status);
        Assert.True(completed.DryRunPublished);
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
    }

    [Fact]
    public void CancellationDuringAssessmentRetainsThePublishedDryRunAndCancelsTheJob()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "cancel-assessment text");
        SaveCommittedProposal(proposalId, proposalJson);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness],
            _ => throw new OperationCanceledException()));

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Cancelled, completed.Status);
        Assert.True(completed.DryRunPublished);
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(job.JobId)));
    }

    [Fact]
    public void ASuccessfulTrialLeavesThePublishedBaselineUnchangedAndRetainsItsScratch()
    {
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "no-ephemera text");
        SaveCommittedProposal(proposalId, proposalJson);
        var fwDataPath = Path.Combine(_publishedRoot, NewLangProjFixture.ProjectName + ".fwdata");
        var digestBefore = Sha256Of(fwDataPath);
        string? preparedDirectory = null;

        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]),
            prepareForAssessment: async (cache, ct) =>
            {
                var directory = await DefaultPrepareForAssessment(cache, ct);
                preparedDirectory = directory;
                return directory;
            });

        var job = CreateTrialJob(proposalJson);
        var completed = RunAndFinish(handler, job);

        Assert.Equal(JobStatus.Completed, completed.Status);
        Assert.Equal(digestBefore, Sha256Of(fwDataPath));
        Assert.NotNull(preparedDirectory);
        Assert.True(Directory.Exists(preparedDirectory));
    }

    // One wordform carries a human-approved analysis; the other has none, and a resolved Selection excludes it.
    private const string AnalysedWordform = "zzmotiftrialanalysed";
    private const string UnanalysedWordform = "zzmotiftrialunanalysed";
    private const string OpinionWordform = "zzmotiftrialopinion";

    private sealed record TrialTemplateIds(Guid OpinionAnalysisId, Guid PhonologicalDataId);

    private static Guid SeedWordformsForSelectionTests(LcmCache cache)
    {
        IWfiAnalysis opinionAnalysis = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var analysed = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(AnalysedWordform, cache.DefaultVernWs));
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            analysed.AnalysesOC.Add(analysis);
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);

            cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(UnanalysedWordform, cache.DefaultVernWs));

            var opinionWord = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(OpinionWordform, cache.DefaultVernWs));
            opinionAnalysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            opinionWord.AnalysesOC.Add(opinionAnalysis);
        });
        return opinionAnalysis.Guid;
    }

    private void SaveCommittedProposal(CanonicalId proposalId, string proposalJson)
    {
        var digest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
        _proposals.SaveRevision(new ProposalRevisionRecord(proposalId, digest, proposalJson, "proposed",
            null, null, null), TestActors.Person.Identity);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void AWiderEarlierMeasurementIsTheBaseOnlyUnderAnAffectedSet(bool earlierIsWider, bool narrowed, bool keptAsDelta)
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "earlier measurement");
        SaveCommittedProposal(proposalId, proposalJson);
        string[] words = [UnanalysedWordform, "motifa"];
        var earlier = RecordBeforeSide("before", earlierIsWider ? [.. words, "motifb"] : words);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness],
            rawForScope: (scope, _, _) => new AssessmentRaw.WordMeasurements(
                scope.WordForms.Select(word => new AssessedWord(word, "no-analysis", [])).ToArray())));

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson, words, baselineAssessmentIds: [earlier],
            affected: narrowed ? new TrialAffected("affected", TrialUniverse.Affected, words.Length, words.Length + 1,
                "sha256:affected", null, [], new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("screen", 0)) : null));

        Assert.Equal(JobStatus.Completed, finished.Status);
        var after = _assessments.Get(Assert.Single(_assessments.ListByProposal(proposalId)).AssessmentId);
        Assert.Equal(keptAsDelta ? earlier : null, after.BaseAssessmentId);
        if (narrowed) return;
        Assert.Equal(words.Order(StringComparer.Ordinal), after.Words!.Select(word => word.Word).Order(StringComparer.Ordinal));
        Assert.Empty(_assessments.ReadOwnDeltaWords(after.AssessmentId).RemovedWords);
    }

    [Fact]
    public void ABeforeSideFromTwoRunsStoresTheNewWordsOverTheRecordHoldingMostWords()
    {
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "two earlier measurements");
        SaveCommittedProposal(proposalId, proposalJson);
        string[] words = ["motifa", "motifb", "motifc"];
        var most = RecordBeforeSide("before-most", ["motifa", "motifc"], ProjectStanding.NotPresent);
        var rest = RecordBeforeSide("before-rest", ["motifb"], ProjectStanding.NotPresent);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness],
            rawForScope: (scope, _, _) => new AssessmentRaw.WordMeasurements(
                scope.WordForms.Select(word => new AssessedWord(word, "no-analysis", [])).ToArray())));

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson, words, baselineAssessmentIds: [most, rest]));

        Assert.Equal(JobStatus.Completed, finished.Status);
        var after = _assessments.Get(Assert.Single(_assessments.ListByProposal(proposalId)).AssessmentId);
        Assert.Equal(most, after.BaseAssessmentId);
        Assert.Equal(["motifa", "motifc", "motifb"], after.Words!.Select(word => word.Word));
        Assert.Equal(["motifb"], _assessments.ReadOwnDeltaWords(after.AssessmentId).ChangedWords);
    }

    private string RecordBeforeSide(string assessmentId, string[] words, string? projectStanding = null,
        Func<string, string>? outcome = null)
    {
        var scope = ScopeCodec.Write(new StoredScope.Trial(
            "assess", words, [AssessmentKind.Correctness], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
        var invocation = new BatchInvocationEvidence("inv/" + assessmentId, "source.fwdata", "sha256:source", "sha256:parser",
            "words.txt", "sha256:words", "rows.tsv", "sha256:rows", "stderr.txt", "sha256:stderr", 500, 5000, 1);
        _assessments.Record(ProposalCompareExports.NewTestAssessment(assessmentId, null,
            JsonSerializer.Serialize(_token, SIL.Motif.Contract.MotifJson.CreateOptions()), scope,
            SIL.Motif.Host.Corpus.Selection.Create("all", words), invocation,
            words.Select(word => new AssessedWord(word, outcome?.Invoke(word) ?? "no-analysis", [])
                { ProjectStanding = projectStanding }).ToArray(),
            kind: AssessmentKind.Correctness.ToStoredKind()));
        return assessmentId;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATrialWhoseParserSlotsStayBusyFailsAsSlotsBusy(bool atTheGrammarCheck)
    {
        const string busy = "The parser slots stayed busy.";
        var busyInvoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Unavailable(busy) { SlotsBusy = true },
        };
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "busy slots");
        SaveCommittedProposal(proposalId, proposalJson);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = atTheGrammarCheck
            ? new FakeAssessor("pangloss", [AssessmentKind.Correctness])
            : new FakeAssessor("pangloss", [AssessmentKind.Correctness], rawForScope: (_, _, _) =>
                throw new AssessorUnavailableException("pangloss", busy) { SlotsBusyDetail = busy });
        var handler = BuildHandler(lanes, assessor, grammarHealth: atTheGrammarCheck
            ? (path, name, _, token) => TrialGrammarCheck.RunAsync(busyInvoker, "trial-grammar:test",
                StoredAnalysisComparison.Off, path, name, token)
            : null);

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson, ["motifa"]));

        Assert.Equal(JobStatus.Failed, finished.Status);
        Assert.Contains("\"pangloss.slots-busy\"", finished.ResultJson);
        Assert.Contains("motif jobs requeue", finished.ResultJson);
        Assert.Contains("A Trial reuses words it finished parsing", finished.ResultJson);
    }

    private JobRecord CreateTrialJob(string proposalJson, IReadOnlyList<string>? words = null, bool allWords = false,
        string? createdUtc = null, bool startRunning = true, JobWordList? wordList = null,
        ReviewInputReference? reviewInputs = null, string? beforePartial = null, string? exportRevision = null, TrialBuild? build = null, int? budgetSeconds = null,
        IReadOnlyList<string>? baselineAssessmentIds = null, TrialAffected? affected = null)
    {
        var inputJson = JsonSerializer.Serialize(new
            { proposal = StoredProposalRevision.Content(_database, proposalJson), scope = (string?)null, words, allWords, wordList, reviewInputs, reviewBeforePartial = beforePartial, exportRevision, build, budgetSeconds, baselineAssessmentIds, affected },
            SIL.Motif.Contract.MotifJson.CreateOptions());
        var job = _jobs.Create(Guid.NewGuid().ToString("N"), ProjectWorkspaceKey.Compute(_project),
            TrialJobHandler.TrialKind, inputJson, createdUtc ?? "2026-08-29T00:00:00Z");
        if (startRunning)
        {
            var claimTime = DateTimeOffset.Parse(job.CreatedUtc).AddSeconds(1).ToString("O");
            var claimed = new JobClaims(_database).Claim(ProjectWorkspaceKey.Compute(_project), "trial-test-runner",
                claimTime, TimeSpan.FromHours(1));
            if (claimed is null || claimed.JobId != job.JobId)
                throw new InvalidOperationException("The queue returned another Trial job.");
            job = claimed;
        }
        _trialScratchPaths.Add(TrialScratchPath.ForJob(job.JobId));
        return job;
    }

    private async Task<JobStageProgress?> WaitForStageProgressAsync(string jobId, string expectedStage)
    {
        JobStageProgress? found = null;
        await Wait.ForAsync(() =>
        {
            var progressJson = _jobs.Get(jobId)?.ProgressJson;
            if (string.IsNullOrWhiteSpace(progressJson)) return false;
            try
            {
                var progress = JsonSerializer.Deserialize<JobStageProgress>(progressJson,
                    SIL.Motif.Contract.MotifJson.CreateOptions());
                if (progress?.Stage == expectedStage) found = progress;
            }
            catch (JsonException) { }
            return found is not null;
        }, TimeSpan.FromSeconds(10));
        return found;
    }

    private static string[] UniqueParserSlotNames(string purpose)
    {
        var processNamespace = MachineScope.Name ?? "unscoped";
        var unique = Guid.NewGuid().ToString("N");
        var prefix = $"Global\\MotifPanGlossSlot-{processNamespace}-{purpose}-{unique}";
        return [$"{prefix}-0", $"{prefix}-1"];
    }

    private JobRecord[] CandidateJobs() => _jobs.ListByProjectAndKind(ProjectWorkspaceKey.Compute(_project),
        ParsimonyCandidateEvidenceBuilder.JobKind).ToArray();

    private (TrialJobHandler Handler, CanonicalId ProposalId, string ProposalJson, ProjectLaneRegistry Lanes,
        PanGlossInvoker Invoker) ParsimonyHandler(string parserPath)
    {
        var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new FakeAssessor("pangloss", [AssessmentKind.Correctness]));
        var invoker = new PanGlossInvoker(parserPath);
        handler.Parsimony = new TrialParsimonyRun(invoker, parserPath);
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "trial parsimony text");
        SaveCommittedProposal(proposalId, proposalJson);
        return (handler, proposalId, proposalJson, lanes, invoker);
    }

    private static TrialParsimony? StoredParsimony(JobRecord trial)
    {
        using var result = JsonDocument.Parse(trial.ResultJson!);
        return result.RootElement.TryGetProperty("parsimony", out var block)
            ? block.Deserialize<TrialParsimony>(SIL.Motif.Contract.MotifJson.CreateOptions()) : null;
    }

    [Fact]
    public void ATrialStoresItsParsimonyComparisonAndQueuesNoParsimonyJob()
    {
        var (handler, _, proposalJson, lanes, invoker) = ParsimonyHandler(FakeParser.ExecutablePath);
        using var keepLanes = lanes;
        using var keepInvoker = invoker;

        var trial = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.Equal(JobStatus.Completed, trial.Status);
        Assert.Empty(CandidateJobs());
        var compared = StoredParsimony(trial)!;
        Assert.Null(compared.NotAvailableReason);
        Assert.Equal(ParsimonyWarningLimits.Defaults.Keys, compared.Checks.Select(check => check.MeasureId));
        var baseline = _baselines.GetCurrentPublished(ProjectWorkspaceKey.Compute(_project))!;
        Assert.NotNull(BaselineParsimonyFile.Read(baseline.FwDataPath, baseline.Token, FakeParser.ExecutablePath));
        using var connection = _database.OpenConnection();
        using var read = connection.BeginTransaction();
        Assert.Equal(trial.JobId, QuerySnapshotStore.ReadIdentity(connection, read)?.TrialId);
    }

    [Fact]
    public void ATrialWithPanGlossAssessorFusesCandidateGrammarHealthAndFactsIntoOneCall()
    {
        var parserPath = FakeParser.ExecutablePath;
        using var inner = new PanGlossInvoker(parserPath);
        var healthCalls = new List<PanGlossRequest.GrammarHealth>();
        var recording = new RecordingGrammarInvoker(inner, healthCalls);
        var workerRoot = Path.Combine(_root, "fused-worker");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(workerRoot), _database.FullPath);
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var handler = BuildHandler(lanes, new PanGlossAssessor(paths, inner, retainArtifacts: false),
            grammarHealth: (path, name, wait, token) => TrialGrammarCheck.RunAsync(recording, "fused-baseline",
                StoredAnalysisComparison.Off, path, name, token, wait),
            grammarHealthWithSnapshot: (path, name, snapshot, wait, token) => TrialGrammarCheck.RunAsync(recording,
                "fused-candidate", StoredAnalysisComparison.Off, path, name, token, wait, snapshot),
            workerRoot: workerRoot);
        var summaryCache = new ParsimonySummaryCache(Path.Combine(workerRoot, "parsimony-summary-cache"));
        handler.Parsimony = new TrialParsimonyRun(recording, parserPath, summaryCache);
        handler.GrammarHealthWithSnapshotAndFacts = (path, name, snapshot, contextJson, wait, token) =>
            TrialGrammarCheck.RunWithFactsAsync(recording, "fused-candidate", StoredAnalysisComparison.Off,
                path, name, snapshot, contextJson, token, wait);

        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "fused parsimony text");
        SaveCommittedProposal(proposalId, proposalJson);

        var trial = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.Equal(JobStatus.Completed, trial.Status);
        var compared = StoredParsimony(trial)!;
        Assert.Null(compared.NotAvailableReason);
        Assert.Equal(ParsimonyWarningLimits.Defaults.Keys, compared.Checks.Select(check => check.MeasureId));
        // Exactly one candidate grammar-health invocation ran, carrying both snapshot and light facts.
        var fused = Assert.Single(healthCalls, call => call.SnapshotPath is not null);
        Assert.NotNull(fused.FactsContextJson);
        Assert.True(fused.FactsLight);
        // No separate candidate-only facts invocation ran.
        Assert.DoesNotContain(healthCalls, call => call.SnapshotPath is null && call.FactsContextJson is not null &&
            call.GrammarPath != _baselines.GetCurrentPublished(ProjectWorkspaceKey.Compute(_project))!.FwDataPath);
        using var connection = _database.OpenConnection();
        using var read = connection.BeginTransaction();
        Assert.Equal(trial.JobId, QuerySnapshotStore.ReadIdentity(connection, read)?.TrialId);
    }

    private sealed class RecordingGrammarInvoker(IPanGlossInvoker inner,
        List<PanGlossRequest.GrammarHealth> healthCalls) : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is PanGlossRequest.GrammarHealth health)
                lock (healthCalls) healthCalls.Add(health);
            return inner.RunAsync(request, label, cancellationToken, wallClockCap);
        }
    }

    [Fact]
    public void AParsimonyRunThatFailsIsNotAvailableAndTheTrialCompletes()
    {
        var (handler, proposalId, proposalJson, lanes, invoker) =
            ParsimonyHandler(Path.Combine(TestTempDirectory.RunRoot, "no-parser"));
        using var keepLanes = lanes;
        using var keepInvoker = invoker;

        var trial = RunAndFinish(handler, CreateTrialJob(proposalJson));

        Assert.Equal(JobStatus.Completed, trial.Status);
        Assert.NotEmpty(_assessments.ListByProposal(proposalId));
        var compared = StoredParsimony(trial)!;
        Assert.NotNull(compared.NotAvailableReason);
        Assert.Empty(compared.Checks);
        Assert.Contains("not available", Assert.Single(compared.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void AParseQueuedLaterIsClaimedBeforeAQueuedParsimonyJob()
    {
        var project = ProjectWorkspaceKey.Compute(_project);
        var parsimony = _jobs.Create(Guid.NewGuid().ToString("N"), project, ParsimonyCandidateEvidenceBuilder.JobKind,
            "{}", "2026-08-29T00:00:00Z");
        var later = _jobs.Create(Guid.NewGuid().ToString("N"), project, "parsimony-report",
            "{\"measureId\":\"all\",\"scopeBinding\":null}", "2099-01-01T00:00:00Z");

        var claims = new JobClaims(_database);
        var now = DateTimeOffset.UtcNow.ToString("O");
        Assert.Equal(later.JobId, claims.PeekHead(project, now)!.Value.JobId);
        Assert.Equal(later.JobId, claims.Claim(project, "runner", now, TimeSpan.FromMinutes(1))!.JobId);
        Assert.Equal(parsimony.JobId, claims.Claim(project, "runner", now, TimeSpan.FromMinutes(1))!.JobId);
    }

    private JobRecord RunAndFinish(TrialJobHandler handler, JobRecord job)
    {
        var claim = new ClaimedJob(_jobs, job);
        var outcome = handler.RunAsync(claim, _project, CancellationToken.None).GetAwaiter().GetResult();
        if (outcome is not null) claim.Transition(outcome.Status, outcome.Category, outcome.ResultJson);
        return _jobs.Get(job.JobId)!;
    }

    private static string ParserPath => PanGlossExecutable.TryLocate() ?? FakeParser.ExecutablePath;

    private TrialJobHandler BuildHandler(ProjectLaneRegistry lanes, IAssessor assessor,
        Func<LcmCache?, CancellationToken, Task<string>>? prepareForAssessment = null,
        IProjectConfigurationReader? configuration = null,
        Func<string, string, Action<bool>?, CancellationToken, Task<GrammarCheckResponse?>>? grammarHealth = null,
        IAssessmentRepository? assessments = null,
        Func<BaselineCheckIdentityResult>? baselineCheckIdentity = null,
        string? workerRoot = null,
        Func<string, string, string, Action<bool>?, CancellationToken, Task<GrammarCheckResponse?>>?
            grammarHealthWithSnapshot = null,
        Action<LcmCache>? seedScratch = null)
    {
        var catalog = new AssessorCatalog(new[] { assessor });
        var factory = new ScratchCacheFactory(_loader);
        return new TrialJobHandler(_baselines, _proposals, lanes,
            configuration ?? new ProjectConfigurationReader(), catalog, assessments ?? _assessments,
            (fwDataPath, scratchRoot, _) =>
            {
                var cache = factory.CreateFromFileCopy(fwDataPath, scratchRoot);
                seedScratch?.Invoke(cache);
                var scratch = DryRunScratch.Adopt(cache, $"test file copy under {scratchRoot}");
                var appliedProposalIds = ProjectAppliedLog.ReadAll(scratch.PeekCache())
                    .Select(entry => entry.ProposalId).ToArray();
                return Task.FromResult<(IReadOnlyCollection<Guid>, DryRunScratch?)>((appliedProposalIds, scratch));
            },
            (scratch, plan, _) => Task.FromResult(ProposalDryRunner.Run(scratch!, plan)),
            prepareForAssessment ?? DefaultPrepareForAssessment, workerRoot ?? _root,
            ParserPath, grammarHealth,
            grammarHealthWithSnapshot: grammarHealthWithSnapshot, baselineCheckIdentity: baselineCheckIdentity);
    }

    private sealed class TrialArtifactAssessor : IAssessor
    {
        private readonly FakeAssessor _assessor;
        private readonly Action? _afterProduction;
        private string? _projectPath;

        public TrialArtifactAssessor(string runRoot, Action? afterProduction = null,
            IReadOnlyList<AssessmentKind>? kinds = null)
        {
            RunRoot = runRoot;
            _afterProduction = afterProduction;
            _assessor = new FakeAssessor("pangloss", kinds ?? [AssessmentKind.Coverage],
                rawForScope: (scope, _, kind) => new AssessmentRaw.Batch(new BatchAnalysis(scope.WordForms.Select((word, index) =>
                        new WordAnalysis(index, word, 1, WordOutcome.NoAnalysis, "none")).ToArray(),
                        1000, _projectPath!, []) { PerWordParserWorkLimit = scope.PerWordParserWorkLimit }))
            {
                CaptureEvidence = Capture,
            };
        }

        public string RunRoot { get; }
        public string? InvocationDirectory { get; private set; }
        public BatchInvocationEvidence? Invocation { get; private set; }
        public byte[] SourceBytes { get; private set; } = [];
        public string Name => _assessor.Name;
        public IReadOnlyList<AssessmentKind> SupportedKinds => _assessor.SupportedKinds;

        public async Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
            AssessmentScope scope, string exportedCandidate, CancellationToken cancellationToken)
        {
            var produced = await _assessor.ProduceAsync(scope, exportedCandidate, cancellationToken)
                .ConfigureAwait(false);
            var lease = new AssessmentArtifactLease(InvocationDirectory!);
            var withLease = produced.Select(item => item with { ArtifactLease = lease }).ToArray();
            _afterProduction?.Invoke();
            return withLease;
        }

        private BatchInvocationEvidence Capture(AssessmentScope scope, string candidate)
        {
            var evidence = FakeAssessmentEvidence.Capture(RunRoot, scope, candidate);
            Invocation = evidence;
            InvocationDirectory = Path.GetDirectoryName(evidence.SourcePath)!;
            _projectPath = Directory.GetFiles(candidate, "*.fwdata", SearchOption.AllDirectories).Single();
            SourceBytes = File.ReadAllBytes(evidence.SourcePath!);
            return evidence;
        }
    }

    private AssessmentPublicationSnapshot ReadAssessmentPublicationSnapshot()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM Assessments), " +
            "(SELECT COUNT(*) FROM AssessmentInvocations), " +
            "(SELECT CurrentAssessmentId FROM MotifMetadata WHERE Id = 1);";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return new AssessmentPublicationSnapshot(reader.GetInt64(0), reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private sealed record AssessmentPublicationSnapshot(long AssessmentCount, long InvocationCount,
        string? CurrentAssessmentId);

    public class AssessmentRepositoryBarrier : DispatchProxy
    {
        private IAssessmentRepository _inner = null!;

        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public bool PauseAfterReturn { get; set; }
        public bool DuplicateSecondAssessmentId { get; set; }
        public Action? AfterInnerPublication { get; set; }
        public Exception? RecordBatchFailure { get; set; }

        public static (IAssessmentRepository Proxy, AssessmentRepositoryBarrier Barrier) Create(
            IAssessmentRepository inner)
        {
            var proxy = DispatchProxy.Create<IAssessmentRepository, AssessmentRepositoryBarrier>();
            var barrier = (AssessmentRepositoryBarrier)proxy;
            barrier._inner = inner;
            return (proxy, barrier);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            var publication = targetMethod.Name is "RecordBatch" or "RecordBatchForClaim";
            if (publication && !PauseAfterReturn) Pause();

            if (targetMethod.Name == "RecordBatchForClaim" && RecordBatchFailure is { } failure)
                throw failure;

            if (targetMethod.Name == "RecordBatchForClaim" && DuplicateSecondAssessmentId && args is not null)
            {
                var records = (IReadOnlyList<NewAssessmentRecord>)args[0]!;
                Assert.True(records.Count > 1);
                args[0] = records.Select((record, index) => index == 1
                    ? record with { AssessmentId = records[0].AssessmentId }
                    : record).ToArray();
            }

            object? result;
            try
            {
                result = targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }

            if (targetMethod.Name == "RecordBatchForClaim") AfterInnerPublication?.Invoke();
            if (publication && PauseAfterReturn) Pause();
            return result;
        }

        private void Pause()
        {
            Entered.Set();
            Wait.Bound(Release, "The Assessment publication barrier was not released.");
        }
    }

    private sealed class FaultingTrialPublicationStorageBoundary : ITrialPublicationStorageBoundary
    {
        public Action<SqliteTransaction>? CommitOperation { get; init; }
        public Exception? TransactionDisposeException { get; init; }
        public Exception? ConnectionCloseException { get; init; }
        public Exception? ConnectionDisposeException { get; init; }
        public Exception? ReadBackException { get; init; }
        public int ReadBackCount { get; private set; }
        public List<string> Events { get; } = [];

        public void Commit(SqliteTransaction transaction)
        {
            Events.Add("commit");
            if (CommitOperation is { } operation) operation(transaction);
            else transaction.Commit();
        }

        public void DisposeTransaction(SqliteTransaction transaction)
        {
            Events.Add("transaction-dispose");
            transaction.Dispose();
            if (TransactionDisposeException is { } exception) throw exception;
        }

        public void CloseConnection(SqliteConnection connection)
        {
            Events.Add("connection-close");
            connection.Close();
            if (ConnectionCloseException is { } exception) throw exception;
        }

        public void DisposeConnection(SqliteConnection connection)
        {
            Events.Add("connection-dispose");
            connection.Dispose();
            if (ConnectionDisposeException is { } exception) throw exception;
        }

        public JobRecord? ReadBack(Func<JobRecord?> readBack)
        {
            Events.Add("read-back");
            ReadBackCount++;
            if (ReadBackException is { } exception) throw exception;
            return readBack();
        }
    }

    private Task<string> DefaultPrepareForAssessment(LcmCache? cache, CancellationToken _)
    {
        _loader.Save(cache!);
        var directory = Path.GetDirectoryName(Path.GetFullPath(cache!.ProjectId.Path))!;
        return Task.FromResult(directory);
    }

    private static string BuildSetGlossProposalJson(CanonicalId proposalId, Guid targetId, string text)
    {
        var afterJson = JsonSerializer.Serialize(new { ws = "en", text });
        var operationId = CanonicalId.Mint().Value;
        var target = CanonicalId.FromGuid(targetId).Value;
        return $$"""
            {
              "contractVersions": {"lexical": "1.0"},
              "proposalId": "{{proposalId.Value}}",
              "operations": [
                {
                  "operationId": "{{operationId}}",
                  "kind": "lexical/lexSense/setGloss",
                  "target": "{{target}}",
                  "after": {{afterJson}}
                }
              ]
            }
            """;
    }

    private static string BuildApproveAnalysisProposalJson(CanonicalId proposalId, Guid analysisId)
    {
        var operationId = CanonicalId.Mint("operation/").Value;
        var target = CanonicalId.FromGuid(analysisId).Value;
        return $$"""
            {
              "contractVersions": {"analysis": "1.0"},
              "proposalId": "{{proposalId.Value}}",
              "operations": [
                {
                  "operationId": "{{operationId}}",
                  "kind": "analysis/wfiAnalysis/addRefEvaluations",
                  "target": "{{target}}",
                  "after": {"member": "defaultUserApproves"}
                }
              ]
            }
            """;
    }

    private static (string Json, CanonicalId[] RuleIds) BuildOrderedRuleCreateProposalJson(
        CanonicalId proposalId, Guid phonologicalDataId)
    {
        var operationIds = Enumerable.Range(0, 6).Select(_ => CanonicalId.Mint("operation/")).ToArray();
        var ruleIds = Enumerable.Range(0, 6).Select(_ => CanonicalId.Mint("entity/")).ToArray();
        var target = CanonicalId.FromGuid(phonologicalDataId).Value;
        var operations = Enumerable.Range(0, ruleIds.Length).Select(index =>
        {
            var placementAndDependency = index == 0 ? string.Empty :
                $",\"placement\":{{\"after\":{JsonSerializer.Serialize(ruleIds[index - 1].Value)}}}," +
                $"\"dependsOn\":[{JsonSerializer.Serialize(operationIds[index - 1].Value)}]";
            return $$"""{"operationId":{{JsonSerializer.Serialize(operationIds[index].Value)}},"kind":"grammar/phPhonData/createPhonRules","entityId":{{JsonSerializer.Serialize(ruleIds[index].Value)}},"target":{{JsonSerializer.Serialize(target)}},"after":{"class":"PhRegularRule"}{{placementAndDependency}}}""";
        }).Reverse();
        var json = $$"""{"contractVersions":{"grammar":"1.0"},"proposalId":{{JsonSerializer.Serialize(proposalId.Value)}},"operations":[{{string.Join(",", operations)}}]}""";
        return (json, ruleIds);
    }

    private static string Sha256Of(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private sealed class FixedConfigurationReader(ProjectConfiguration configuration) : IProjectConfigurationReader
    {
        public ProjectConfiguration Read(ProjectLocator _) => configuration;
    }

    // Counts real saves and scratch opens so a test can prove how many of each a run actually did.
    private sealed class CountingFwDataProjectLoader : FwDataProjectLoader
    {
        public int SaveCount { get; private set; }
        public int LoadScratchCacheCount { get; private set; }

        public override void Save(LcmCache cache)
        {
            SaveCount++;
            base.Save(cache);
        }

        public override LcmCache LoadScratchCache(PrivateProjectCopy copy, string? templatesFolder = null)
        {
            LoadScratchCacheCount++;
            return base.LoadScratchCache(copy, templatesFolder);
        }
    }

    private void AssertReviewReadingsFrozenOnBothSides(string jobId, ParseAnalysis unverifiable)
    {
        var ledger = TrialReviewEvidence.BuildFromStore(_database, jobId)!;
        var reports = new ReviewReportRepository(_database);
        var reportInfo = reports.ReadLatestForTrial(jobId);
        Assert.NotNull(reportInfo);
        var ledgerBeforeReadings = ledger.Before.SelectMany(row => row.Morphology?.Analyses ?? []).ToArray();
        Assert.NotEmpty(ledgerBeforeReadings);
        Assert.All(ledgerBeforeReadings, reading =>
        {
            Assert.NotNull(reading.Signature);
            Assert.NotNull(reading.MorphemeAcceptance);
        });
        var afterReadings = ledger.After.SelectMany(row => row.Morphology?.Analyses ?? []).ToArray();
        Assert.NotEmpty(afterReadings);
        // A Reading that cannot be verified keeps no Signature, so review reports it Unavailable.
        bool IsUnverifiable(ParseAnalysis reading) => reading.Morphs[0].Form == unverifiable.Morphs[0].Form;
        Assert.All(afterReadings.Where(reading => !IsUnverifiable(reading)), reading => Assert.NotNull(reading.Signature));
        var unsigned = Assert.Single(afterReadings, IsUnverifiable);
        Assert.Null(unsigned.Signature);
        Assert.NotNull(unsigned.MorphemeAcceptance);
    }
}
