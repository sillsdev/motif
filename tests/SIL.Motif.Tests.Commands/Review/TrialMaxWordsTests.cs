using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialMaxWordsTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        _parser?.Dispose();
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, true); }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { }
        }
    }

    private static TrialAffected LimitedAffected(string limit = "2", long seed = 42, int parsed = 2, int notParsed = 5) =>
        new("affected", TrialUniverse.Affected, parsed, parsed + notParsed, "sha256:" + new string('a', 64),
            null, [], new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("none", 0))
        {
            MaxWords = new MaxWordsReport(limit, seed, parsed, notParsed, parsed + notParsed, 0, Limited: true, Saved: false),
        };

    [Fact]
    public void LimitedTrialIsNeverGreenAndReportsNotParsedInGateAndJson()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = "";
        var saved = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(
                database, located, [TrialReadingDeltaTests.Form("kept", [1], [1])],
                jobId: "job/limited", affected: LimitedAffected());
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);

        var read = TrialReviewReads.ReadJobAfterWait(
            fixture.Project, MotifProductVersion.CurrentText, proposal, "job/limited", TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var available = Assert.IsType<AvailableTrialResult>(read.Value);

        Assert.NotNull(available.Gate);
        Assert.Equal(TrialGateState.Unmeasured, available.Gate!.State);
        Assert.Contains("5 word(s) not parsed due to max-words limit", available.Gate.Reason, StringComparison.Ordinal);
        Assert.Contains("Limited Trial (max-words 2; seed 42)", available.Gate.Reason, StringComparison.Ordinal);
        Assert.True(TrialGateEvaluation.HoldsOnMeasurement(available.Gate.Reason));

        var receipt = Path.Combine(fixture.Root, "receipt.json");
        var check = ProposalTrialReads.Run(
            new ProposalTrialRequest(fixture.Project, proposal, MaxDoubled: 9, WriteReceipt: receipt), TestActors.Person);
        Assert.True(check.Succeeded, check.Refusal?.Message);
        Assert.False(check.Value!.Green, check.Value.Json);
        Assert.False(File.Exists(receipt));
    }

    [Fact]
    public void UnlimitedTrialOmitsMaxWordsFromAffectedJson()
    {
        var affected = new TrialAffected("auto", TrialUniverse.Affected, 3, 5, "sha256:" + new string('b', 64),
            null, [], new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("none", 0));

        var json = JsonSerializer.Serialize(affected, MotifJson.CreateOptions());
        Assert.DoesNotContain("maxWords", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyRefusesLimitedTrialWithApplyTrialLimitedCode()
    {
        using var fixture = new SqliteProjectFixture();
        var proposal = "";
        var saved = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(
                database, located, [TrialReadingDeltaTests.Form("kept", [1], [1])],
                jobId: "job/limited-apply", affected: LimitedAffected(limit: "1", seed: 7, parsed: 1, notParsed: 4));
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);

        var decision = ProjectStoreCommand.Run(fixture.Project, MotifProductVersion.CurrentText, (database, located) =>
        {
            var repo = new ProposalRepository(database);
            var id = CanonicalId.Parse(proposal);
            var (record, _) = repo.GetFinalized(id);
            var content = ProposalJsonParser.Parse(record.ProposalJson!);
            var manifest = new ManifestDocument { ProposalId = id.Value };
            return CommandOutcome<ApplyAuthorizationDecision>.Success(
                ApplyAuthorization.Evaluate(database, located, record, content, manifest, TestActors.Person));
        });
        Assert.True(decision.Succeeded, decision.Refusal?.Message);
        Assert.NotNull(decision.Value!.PendingRefusal);
        Assert.Equal(RefusalCodes.ApplyTrialLimited, decision.Value.PendingRefusal!.Code);
        Assert.False(decision.Value.Authorized(force: false));
    }

    [Fact]
    public void TrialAffectedFreezeHonorsMaxWordsSeedExplicitWordsAndAllOverride()
    {
        var dir = Directory.CreateTempSubdirectory("motif-trial-maxwords-").FullName;
        _dirs.Add(dir);
        var corpusWords = Enumerable.Range(1, 12).Select(i => $"sampleword{i:00}").ToArray();
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, corpusWords);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Path.Combine(dir, "managed");
        var located = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var capture = SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath, NoBackground: true), root);
        Assert.True(capture.Succeeded, capture.Refusal?.Message);

        // Register a proposal and configure [parser] max-words = 3.
        var proposalId = "";
        var setup = ProjectStoreCommand.Run<string>(projectPath, MotifProductVersion.CurrentText, (database, proj) =>
        {
            proposalId = CanonicalId.Mint("proposal/").Value;
            var json = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string>(),
                proposalId,
                operations = Array.Empty<object>(),
            });
            ProposalCompareExports.SaveProposal(database, proposalId, json);
            return CommandOutcome<string>.Success(proposalId);
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);
        File.WriteAllText(ProjectConfigurationReader.PathFor(located), "[parser]\nmax-words = 3\n");

        // Two runs with the same seed select identical words and keep all negative/explicit words even when count > N.
        var negatives = new[] { "sampleword01", "sampleword02", "sampleword03", "sampleword04" };
        var req1 = new EnqueueTrialRequest(projectPath, MotifProductVersion.CurrentText, proposalId, Scope: "all", NegativeWords: negatives)
        {
            MaxWords = "2",
            MaxWordsSeed = 123,
        };
        var first = TrialAffectedFreeze.Freeze(req1, null, null, CancellationToken.None);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var second = TrialAffectedFreeze.Freeze(req1, null, null, CancellationToken.None);
        Assert.True(second.Succeeded, second.Refusal?.Message);

        Assert.Equal(first.Value!.Words, second.Value!.Words);
        Assert.NotNull(first.Value.Affected?.MaxWords);
        Assert.True(first.Value.Affected!.MaxWords!.Limited);
        Assert.Equal(123, first.Value.Affected.MaxWords.Seed);
        foreach (var neg in negatives)
            Assert.Contains(neg, first.Value.Words!);
        Assert.True(first.Value.Words!.Count < first.Value.Affected.UniverseWords);
        Assert.Empty(first.Value.CanaryWords ?? []);

        // --max-words all overrides [parser] max-words = 3.
        var unlimited = TrialAffectedFreeze.Freeze(
            new EnqueueTrialRequest(projectPath, MotifProductVersion.CurrentText, proposalId, Scope: "all") { MaxWords = "all" },
            null, null, CancellationToken.None);
        Assert.True(unlimited.Succeeded, unlimited.Refusal?.Message);
        Assert.Null(unlimited.Value!.Affected?.MaxWords);
        Assert.Equal(unlimited.Value.Affected!.UniverseWords, unlimited.Value.Words!.Count);
    }

    [Fact]
    public void LimitedTrialSkipsBaselineRowRepairOnColdBaselineAndHandlesNfcNfdFrequencies()
    {
        var dir = Directory.CreateTempSubdirectory("motif-trial-maxwords-repair-").FullName;
        _dirs.Add(dir);
        var corpusWords = Enumerable.Range(1, 10).Select(i => $"caf\u00e9word{i:00}").ToArray();
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            var services = cache.ServiceLocator;
            var vernWs = cache.DefaultVernWs;
            var seed = SeededProject.SeedText(cache, pristine.Seed);
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var text = services.GetInstance<SIL.LCModel.ITextRepository>().GetObject(seed.TextId);
                var para = text.ContentsOA.ParagraphsOS.OfType<SIL.LCModel.IStTxtPara>().First();
                var segment = para.SegmentsOS.First();
                // Insert both NFC and NFD spellings of the same word to exercise safe frequency aggregation.
                var nfc = "caf\u00e9";
                var nfd = nfc.Normalize(System.Text.NormalizationForm.FormD);
                var wfFactory = services.GetInstance<SIL.LCModel.IWfiWordformFactory>();
                segment.AnalysesRS.Add(wfFactory.Create(SIL.LCModel.Core.Text.TsStringUtils.MakeString(nfc, vernWs)));
                segment.AnalysesRS.Add(wfFactory.Create(SIL.LCModel.Core.Text.TsStringUtils.MakeString(nfd, vernWs)));
                para.Contents = SIL.LCModel.Core.Text.TsStringUtils.MakeString($"{nfc} {nfd}.", vernWs);
            });
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, corpusWords);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Path.Combine(dir, "managed");
        var located = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath, NoBackground: true), root).Succeeded);

        var proposalId = "";
        Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, MotifProductVersion.CurrentText, "p2-repair", "p2-repair"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
            projectPath, MotifProductVersion.CurrentText, "p2-repair", CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        DraftRationale.Author(projectPath, "p2-repair", "p2-repair", "Why this is right.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, MotifProductVersion.CurrentText, "p2-repair"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        proposalId = finalized.Value!.ProposalId;

        // Seed 1 Baseline row so AffectedRunner runs the screen and puts remaining corpus words into NoRowForms.
        var fakeParserDir = Path.Combine(dir, "fake-parser");
        var fakeParser = FakeParser.Copy(fakeParserDir);
        FakeParser.BehaveBesideExecutable(fakeParser, new { words = new[] { new { word = corpusWords[0], outcome = "complete" } } });
        Assert.True(SIL.Motif.Commands.Assess.AssessCommand.AssessWithLimits(
            new AssessRequest(projectPath, new SelectionRequest(false, [], [corpusWords[0]], false, null), MaxWords: "all"),
            root, fakeParser, null, CancellationToken.None, new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
            reuseBefore: true).Succeeded);

        using var hook = SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => new NoForAllScreen());
        var repairCalled = false;
        var frozen = TrialAffectedFreeze.Freeze(
            new EnqueueTrialRequest(projectPath, MotifProductVersion.CurrentText, proposalId, Scope: "affected") { MaxWords = "2", MaxWordsSeed = 9 },
            null, null, CancellationToken.None,
            repair: (missing, _, _) =>
            {
                repairCalled = true;
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal("unexpected", FailureReason.Refused, "should not run"));
            });

        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
        Assert.False(repairCalled);
        Assert.NotNull(frozen.Value!.Affected);
        Assert.True(frozen.Value.Affected!.NoBaselineRow > 0);
        Assert.Equal(0, frozen.Value.Affected.RepairedBaselineRows);
        Assert.NotNull(frozen.Value.Affected.MaxWords);
        Assert.True(frozen.Value.Affected.MaxWords!.Limited);
        Assert.Equal(2, frozen.Value.Words!.Count);
    }

    private sealed class NoForAllScreen : SIL.Motif.Commands.Affected.IMarkedScreenSource
    {
        public SIL.Motif.Commands.Affected.MarkedScreenRun Screen(
            SIL.Motif.Commands.Affected.MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            new([.. input.Words.Select((w, i) => new SIL.Motif.Commands.Affected.MarkedWord(
                w, i < 5 ? "maybe" : "no", i < 5 ? ["op1"] : [], null))], [], null, "canned", 0);
    }
}
