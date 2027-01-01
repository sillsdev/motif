using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Jobs;

/// <summary>
/// Verifies #2892: parse-neutral Proposals with an empty Affected Set reuse Baseline gate rows instead of
/// re-parsing gate words, parsing only canary + missing words, while unsafe senses and Strata-matching
/// citation forms still parse gate words.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialParseNeutralReuseTests : IDisposable
{
    private static readonly string[] GateWords = ["gatealpha", "gatebeta", "gategamma"];
    private static readonly string[] CanaryPool = ["canaryone", "canarytwo"];

    private readonly IDisposable? _pinned = FakeParser.WhenNonePinned();
    private readonly string _root = Path.Combine(TestTempDirectory.RunRoot, "pnr-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _managedRoot;
    private readonly string _fwDataPath;
    private readonly string _parser;
    private readonly string _analWs;
    private readonly string _vernWs;
    private readonly Guid _entryId;
    private readonly Guid _senseId;
    private readonly Guid _msaId;

    public TrialParseNeutralReuseTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        _managedRoot = Path.Combine(_root, "managed");
        Directory.CreateDirectory(_managedRoot);
        using (var cache = pristine.NewScratch())
        {
            _analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            _vernWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            _entryId = pristine.Seed.FirstEntryId;
            _senseId = pristine.Seed.FirstSenseId;
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_entryId);
            _msaId = entry.MorphoSyntaxAnalysesOC.First().Guid;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.MorphologicalDataOA.ParserParameters =
                    "<ParserParameters><HC><Strata></Strata></HC></ParserParameters>";
            });
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path,
                [.. GateWords, .. CanaryPool]);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            _fwDataPath = cache.ProjectId.Path;
        }
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "parser"));
        WriteConfig(canary: 1);
        WriteGateWordSet();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), _managedRoot).Succeeded);
        var assess = AssessCommand.Assess(new AssessRequest(_fwDataPath,
            new SelectionRequest(true, [], [], false, null), MaxWords: "all"), _managedRoot, _parser, null,
            CancellationToken.None);
        Assert.True(assess.Succeeded, assess.Refusal?.Message);
    }

    public void Dispose()
    {
        _pinned?.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void WriteConfig(int canary)
    {
        File.WriteAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"),
            $"[trial]\ncanary = {canary}\n[gate]\nword-sets = [\"gate\"]\n" +
            "[[review-word-set]]\nid = \"gate\"\nname = \"Gate\"\nrole = \"regression\"\nmanifest = \"gate.jsonl\"\n");
    }

    private void WriteGateWordSet()
    {
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "gate.jsonl"),
            new[] { """{"schema":"motif.review-word-set","schemaVersion":1}""" }.Concat(GateWords.Select(word =>
                JsonSerializer.Serialize(new
                {
                    caseId = word,
                    word,
                    writingSystemId = _vernWs,
                    source = new { citation = "test" },
                    expectationRefs = Array.Empty<string>(),
                }))));
    }

    private string CreateProposal(string name, params OperationEnvelope[] ops)
    {
        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, version, name, name), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var repo = new ProposalRepository(database);
            var draft = JsonNode.Parse(repo.GetDraft(name).ProposalJson!)!.AsObject();
            draft["contractVersions"]!["lexical"] = "1.0";
            foreach (var op in ops)
            {
                var node = new JsonObject
                {
                    ["operationId"] = op.OperationId.Value,
                    ["kind"] = op.Kind,
                };
                if (op.EntityId is { } entityId) node["entityId"] = entityId.Value;
                if (op.Target is { } target) node["target"] = target.Value;
                if (op.Placement is { } placement)
                    node["placement"] = new JsonObject
                    {
                        ["after"] = placement.After?.Value,
                        ["before"] = placement.Before?.Value,
                    };
                if (op.After is { } after) node["after"] = JsonNode.Parse(after.GetRawText());
                draft["operations"]!.AsArray().Add(node);
            }
            repo.SaveDraft(name, draft.ToJsonString());
        }
        DraftRationale.Author(_fwDataPath, name, name, "Test parse-neutral reuse.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, version, name));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        return finalized.Value!.ProposalId;
    }

    private async Task<(string JobId, string[] LoggedWords, string[] CanaryWords, SideReuseCounts? AfterReuse, ReportView Report)>
        RunTrialAsync(string proposalId, string logName)
    {
        var log = Path.Combine(_managedRoot, logName);
        if (File.Exists(log)) File.Delete(log);
        FakeParser.BehaveBesideExecutable(_parser, new { batchWordsLogPath = log });
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot, _parser));
        var trial = TrialWorkflow.Enqueue(
            new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposalId, NoBackground: true),
            _managedRoot, _parser, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        runner.Start(_fwDataPath);
        var waited = JobCommands.WaitForJob(
            new WaitForJobRequest(_fwDataPath, trial.Value!.Job.JobId, MotifProductVersion.CurrentText, TimeSpan.FromMinutes(5)),
            () => runner.Start(_fwDataPath));
        Assert.True(waited.Value!.Status == JobStatus.Completed,
            $"Expected Completed, got {waited.Value.Status}: {waited.Value.FailureDetail}");
        var logged = File.Exists(log) ? File.ReadAllLines(log).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray() : [];
        string[] canaryWords = [];
        SideReuseCounts? afterReuse = null;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var job = new JobRepository(database).Get(trial.Value.Job.JobId)!;
            var input = TrialJobInput.Parse(job.InputJson);
            if (input.CanaryList is { } list)
                canaryWords = JobWordLists.Read(database, list).ToArray();
            if (job.ResultJson is { } resultJson)
            {
                var node = JsonNode.Parse(resultJson);
                var reuseNode = node?["reviewAfterReuse"] ?? node?["ReviewAfterReuse"];
                if (reuseNode is not null)
                    afterReuse = JsonSerializer.Deserialize<SideReuseCounts>(reuseNode.ToJsonString(), MotifJson.CreateOptions());
            }
        }
        var read = TrialReviewReads.ReadJobAfterWait(_fwDataPath, MotifProductVersion.CurrentText, proposalId,
            trial.Value.Job.JobId, TimeSpan.FromMinutes(1), parserPath: _parser);
        return (trial.Value.Job.JobId, logged, canaryWords, afterReuse, Assert.IsType<AvailableTrialResult>(read.Value).Report);
    }

    [Fact]
    public async Task GlossOnlyWithCanaryParsesOnlyCanaryAndKeepsFreshnessCurrent()
    {
        WriteConfig(canary: 1);
        var proposalId = CreateProposal("gloss-canary",
            new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
                target: CanonicalId.FromGuid(_senseId),
                after: JsonSerializer.SerializeToElement(new { ws = _analWs, text = "updated" })));

        var (_, logged, canaryWords, afterReuse, report) = await RunTrialAsync(proposalId, "gloss-canary.log");

        var expectedReused = GateWords.Except(canaryWords, StringComparer.Ordinal).Count();
        Assert.Single(canaryWords);
        Assert.Equal(canaryWords[0], logged[^1]);
        Assert.NotNull(afterReuse);
        Assert.True(afterReuse!.ParsedWords == 1,
            $"Parsed={afterReuse.ParsedWords}, Reused={afterReuse.ReusedWords}, Canary=[{string.Join(",", canaryWords)}], Logged=[{string.Join(" | ", logged)}]");
        Assert.True(afterReuse.ReusedWords == expectedReused,
            $"Expected Reused={expectedReused}, got {afterReuse.ReusedWords} (Parsed={afterReuse.ParsedWords}, Canary=[{string.Join(",", canaryWords)}], Logged=[{string.Join(" | ", logged)}])");
        Assert.True(report.Freshness.Relation == FreshnessRelation.Current,
            $"Freshness={report.Freshness.Relation}, Reasons=[{string.Join(",", report.Freshness.Reasons)}], Detail={report.Freshness.Detail}");
        if (report.Summary.ParserWork.Ratio is { } ratio)
            Assert.Equal(1.0, ratio, 3);
    }

    [Fact]
    public async Task CitationOnlyWithoutStrataAndZeroCanaryParsesNoWordsAndKeepsFreshnessCurrent()
    {
        WriteConfig(canary: 0);
        var proposalId = CreateProposal("citation-zero",
            new OperationEnvelope(CanonicalId.Mint(), LexEntryCitationFormOperationKinds.SetCitationForm,
                target: CanonicalId.FromGuid(_entryId),
                after: JsonSerializer.SerializeToElement(new { ws = _vernWs, text = "alt" })));

        var (_, _, canaryWords, afterReuse, report) = await RunTrialAsync(proposalId, "citation-zero.log");

        Assert.Empty(canaryWords);
        Assert.NotNull(afterReuse);
        Assert.Equal(0, afterReuse!.ParsedWords);
        Assert.Equal(GateWords.Length, afterReuse.ReusedWords);
        Assert.True(report.Freshness.Relation == FreshnessRelation.Current,
            $"Freshness={report.Freshness.Relation}, Reasons=[{string.Join(",", report.Freshness.Reasons)}], Detail={report.Freshness.Detail}");
    }

    [Fact]
    public async Task SafeAddSenseReusingExistingMsaWithCanaryParsesOnlyCanary()
    {
        WriteConfig(canary: 1);
        var newSense = CanonicalId.Mint();
        var proposalId = CreateProposal("safe-sense",
            new OperationEnvelope(CanonicalId.Mint(), LexEntrySensesOperationKinds.Create,
                entityId: newSense, target: CanonicalId.FromGuid(_entryId),
                after: JsonSerializer.SerializeToElement(new { }),
                placement: new Placement(CanonicalId.FromGuid(_senseId), null)),
            new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
                target: newSense, after: JsonSerializer.SerializeToElement(new { ws = _analWs, text = "extra" })),
            new OperationEnvelope(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis,
                target: newSense, after: JsonSerializer.SerializeToElement(new { @ref = CanonicalId.FromGuid(_msaId).Value })));

        var (_, logged, canaryWords, afterReuse, report) = await RunTrialAsync(proposalId, "safe-sense.log");

        var expectedReused = GateWords.Except(canaryWords, StringComparer.Ordinal).Count();
        Assert.Single(canaryWords);
        Assert.Equal(canaryWords[0], logged[^1]);
        Assert.NotNull(afterReuse);
        Assert.True(afterReuse!.ParsedWords == 1,
            $"Parsed={afterReuse.ParsedWords}, Reused={afterReuse.ReusedWords}, Canary=[{string.Join(",", canaryWords)}], Logged=[{string.Join(" | ", logged)}]");
        Assert.True(afterReuse.ReusedWords == expectedReused,
            $"Expected Reused={expectedReused}, got {afterReuse.ReusedWords} (Parsed={afterReuse.ParsedWords}, Canary=[{string.Join(",", canaryWords)}], Logged=[{string.Join(" | ", logged)}])");
        Assert.True(report.Freshness.Relation == FreshnessRelation.Current,
            $"Freshness={report.Freshness.Relation}, Reasons=[{string.Join(",", report.Freshness.Reasons)}], Detail={report.Freshness.Detail}");
    }

    [Fact]
    public async Task NewSenseWithNewMsaStillParsesGateWords()
    {
        WriteConfig(canary: 0);
        var newMsa = CanonicalId.Mint();
        var newSense = CanonicalId.Mint();
        var proposalId = CreateProposal("unsafe-new-msa",
            new OperationEnvelope(CanonicalId.Mint(), "lexical/lexEntry/createMorphoSyntaxAnalyses",
                entityId: newMsa, target: CanonicalId.FromGuid(_entryId),
                after: JsonSerializer.SerializeToElement(new { @class = "MoStemMsa" })),
            new OperationEnvelope(CanonicalId.Mint(), LexEntrySensesOperationKinds.Create,
                entityId: newSense, target: CanonicalId.FromGuid(_entryId),
                after: JsonSerializer.SerializeToElement(new { }),
                placement: new Placement(CanonicalId.FromGuid(_senseId), null)),
            new OperationEnvelope(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis,
                target: newSense, after: JsonSerializer.SerializeToElement(new { @ref = newMsa.Value })));

        using var hook = AffectedSubject.Source.Set(() => new MarkedAllNoSource());
        var (_, logged, _, afterReuse, _) = await RunTrialAsync(proposalId, "unsafe-new-msa.log");

        Assert.Contains(logged, w => GateWords.Any(g => w.Contains(g, StringComparison.Ordinal)));
        Assert.True(afterReuse is null || afterReuse.ParsedWords > 0);
    }

    private sealed class MarkedAllNoSource : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            new([.. input.Words.Select(word => new MarkedWord(word, "no", [], null))], [], null, MarkedScreenSource.Name, 0.1);
    }
}
