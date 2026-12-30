using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed partial class TrialJobHandlerTests
{
    private void SeedParserProject()
    {
        var source = Directory.GetFiles(_publishedRoot, "*.fwdata", SearchOption.AllDirectories).Single();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(source);
        ProhibitionParserProject.Seed(cache);
    }

    internal async Task AssertRebuiltCandidatesShareOneGrammarSnapshotAsync()
    {
        SeedParserProject();
        var authored = AuthorCreatingProposal();
        using var invoker = new PanGlossInvoker();

        var first = await ImportRebuiltCandidateAsync(invoker, authored.Json, "first");
        var again = await ImportRebuiltCandidateAsync(invoker, authored.Json, "again");
        var oneRuleChanged = await ImportRebuiltCandidateAsync(invoker, authored.WithOtherRuleOutput, "rule");
        var otherIds = await ImportRebuiltCandidateAsync(invoker, AuthorCreatingProposal().Json, "ids");

        _output.WriteLine("fwdata  {0} / {1}", first.Project, again.Project);
        _output.WriteLine("snapshot {0} / {1} / {2} / {3}", first.Snapshot, again.Snapshot,
            oneRuleChanged.Snapshot, otherIds.Snapshot);
        Assert.Equal(first.Snapshot, again.Snapshot);
        Assert.NotEqual(first.Snapshot, oneRuleChanged.Snapshot);
        Assert.NotEqual(first.Snapshot, otherIds.Snapshot);
    }

    internal async Task AssertKilledTrialReusesCheckpointedAfterWordsAsync()
    {
        SeedParserProject();
        var authored = AuthorCreatingProposal();
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "killed-parser"));
        var release = Path.Combine(_root, "killed-release");
        var wordsLog = Path.Combine(_root, "killed-words.log");
        string[] words = ["bago", "gabo", "pabago"];
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = release,
            batchWordsLogPath = wordsLog,
            words = words.Select((word, index) => new { word, outcome = "no-analysis", elapsedMs = 7, parserWork = 1000L + index * 111L }),
        });
        var workerRoot = Path.Combine(_root, "killed-worker");
        var paths = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(workerRoot), _database.FullPath);
        using var clock = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var grammarParser = new PanGlossInvoker();
        // Only the word parser's checkpoints run on the test's clock, so the test says when one is due.
        using var wordParser = new PanGlossInvoker(parser,
            new MachinePanGlossQueue(UniqueParserSlotNames("killed-after"))
            {
                JobFactory = () =>
                {
                    var job = PanGlossContainment.CreateJob();
                    job.Lane = clock;
                    return job;
                },
            });
        using var lanes = new ProjectLaneRegistry(_ => _token);
        // The real parser imports each rebuilt candidate, so the key is the one a real Trial would look up.
        var handler = BuildHandler(lanes, new PanGlossAssessor(paths, wordParser, retainArtifacts: false),
            grammarHealth: (path, name, wait, token) => TrialGrammarCheck.RunAsync(grammarParser, "killed Trial",
                StoredAnalysisComparison.Budget, path, name, token, wait),
            grammarHealthWithSnapshot: (path, name, snapshot, wait, token) => TrialGrammarCheck.RunAsync(
                grammarParser, "killed Trial", StoredAnalysisComparison.Budget, path, name, token, wait, snapshot),
            workerRoot: workerRoot);
        SaveCommittedProposal(ProposalJsonParser.Parse(authored.Json).ProposalId, authored.Json);

        var killed = CreateTrialJob(authored.Json, words);
        using var kill = new CancellationTokenSource();
        var running = Task.Run(() => handler.RunAsync(new ClaimedJob(_jobs, killed), _project, kill.Token));
        File.WriteAllText(release + ".0", string.Empty);
        File.WriteAllText(release + ".1", string.Empty);
        Wait.Until(() => running.IsCompleted || _jobs.Get(killed.JobId)!.ProgressJson is { } progress &&
            JsonSerializer.Deserialize<TrialWordProgress>(progress)?.Completed == 2, "two words to be parsed",
            TimeSpan.FromSeconds(60), detail: () => _jobs.Get(killed.JobId)!.Status + " " + _jobs.Get(killed.JobId)!.ProgressJson);
        Assert.False(running.IsCompleted);
        clock.Clock.Advance(BatchResumeCheckpointer.DefaultInterval + BatchResumeCheckpointer.DefaultCheckEvery);
        var checkpoint = Assert.Single(Directory.GetFiles(paths.ParseResumeDirectory!));
        var onDiskWhenKilled = File.ReadAllBytes(checkpoint);
        kill.Cancel();
        var stopped = await running;
        Assert.NotNull(stopped);
        Assert.NotEqual(JobStatus.Completed, stopped.Status);
        // A killed process runs no stop handler, so only what the checkpoint had written is left.
        File.WriteAllBytes(checkpoint, onDiskWhenKilled);
        new ClaimedJob(_jobs, _jobs.Get(killed.JobId)!).Transition(stopped.Status, stopped.Category, stopped.ResultJson);

        File.WriteAllText(release + ".2", string.Empty);
        var again = RunAndFinish(handler, CreateTrialJob(authored.Json, words));

        Assert.True(again.Status == JobStatus.Completed, again.Status + ": " + again.ResultJson);
        var sent = File.ReadAllLines(wordsLog);
        _output.WriteLine("words sent: {0}", string.Join(" | ", sent));
        Assert.Equal(["bago,gabo,pabago", "pabago"], sent);
        Assert.False(ParseResumeStore.HasFiles(paths.ParseResumeDirectory));
        var completion = TrialJobHandler.TryParseCompletionReview(again.ResultJson!);
        Assert.NotNull(completion);
        Assert.Equal(2, completion.ReviewAfterReuse?.ReusedWords);
        Assert.Equal(1, completion.ReviewAfterReuse?.ParsedWords);
        var saved = new AssessmentRepository(_database).ReadWords(completion.AssessmentIds[0], words.ToHashSet(StringComparer.Ordinal))
            .ToDictionary(row => row.Word, row => row.ParserWork, StringComparer.Ordinal);
        Assert.Equal(1000L, saved["bago"]);
        Assert.Equal(1111L, saved["gabo"]);
        Assert.Equal(1222L, saved["pabago"]);
        var before = words.Select(word => (word,
            (ParserWorkSum.Side?)new ParserWorkSum.Side(1000L, Stopped: false),
            (ParserWorkSum.Side?)new ParserWorkSum.Side(saved[word], Stopped: false)));
        var workChange = ParserWorkSum.Of(before);
        Assert.Equal(0, workChange.LeftOut.NoCount);
        Assert.Equal(words.Length, workChange.WordsCompared);
    }

    private sealed record AuthoredProposal(string Json, string WithOtherRuleOutput);

    // Changes a gloss and creates the kinds of object LibLCM gives children of their own.
    private AuthoredProposal AuthorCreatingProposal()
    {
        var source = Directory.GetFiles(_publishedRoot, "*.fwdata", SearchOption.AllDirectories).Single();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(source);
        var noun = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS
            .Single(category => category.Name.AnalysisDefaultWritingSystem.Text == "Noun");
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var phonemes = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.ToDictionary(
            phoneme => phoneme.Name.VernacularDefaultWritingSystem.Text,
            phoneme => new PhonologicalRuleItem(Phoneme: CanonicalId.FromGuid(phoneme.Guid)));
        var entry = AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("gabo", vernacular,
            CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem), "second stem", analysis,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, CanonicalId.FromGuid(noun.Guid))));
        var rule = AuthorPhonologicalRuleComposer.Build(cache, new("b to p between a and a",
            PhonologicalRuleDirection.LeftToRightIterative, [phonemes["b"]], [phonemes["p"]],
            [new(phonemes["a"].Phoneme)], [new(phonemes["a"].Phoneme)]));
        var category = CanonicalId.FromGuid(noun.Guid);
        var process = AuthorAffixProcessComposer.Build(cache, new AuthorAffixProcessIntent(
            CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix), "again", analysis,
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, category), [new("rest", Remaining: true)],
            [new(Insert: [phonemes["g"].Phoneme!.Value, phonemes["o"].Phoneme!.Value]), new(Copy: "rest")]));
        var compound = AuthorCompoundRuleComposer.Build(cache,
            new(CompoundRulePayload.Endocentric, "noun noun", category, category, true, null));
        var naturalClass = AuthorNaturalClassComposer.Build(cache,
            new("vowels", "V", [phonemes["a"].Phoneme!.Value, phonemes["o"].Phoneme!.Value]));
        var environment = AuthorEnvironmentComposer.Build(cache,
            new("after a", [new(phonemes["a"].Phoneme)], []));
        var template = AuthorAffixTemplateComposer.Build(cache, new(category, "T2", analysis,
            [CanonicalId.FromGuid(((IPartOfSpeech)noun).AffixSlotsOC.Single().Guid)], [], false));
        var sense = cache.ServiceLocator.GetInstance<ILexSenseRepository>().AllInstances()
            .Single(item => item.Gloss.AnalysisDefaultWritingSystem.Text == "stem");
        var gloss = new OperationEnvelope(CanonicalId.Mint(), "lexical/lexSense/setGloss",
            target: CanonicalId.FromGuid(sense.Guid),
            after: JsonSerializer.SerializeToElement(new { ws = analysis, text = "changed gloss" }));
        var proposalId = CanonicalId.Mint("proposal/");
        var json = WriteProposal(proposalId,
            [gloss, .. entry, .. process, .. compound, .. naturalClass, .. environment, .. template, .. rule]);
        var changed = json.Replace(phonemes["p"].Phoneme!.Value.Value, phonemes["g"].Phoneme!.Value.Value,
            StringComparison.Ordinal);
        Assert.NotEqual(json, changed);
        return new AuthoredProposal(json, changed);
    }

    private static string WriteProposal(CanonicalId proposalId, IReadOnlyList<OperationEnvelope> operations)
    {
        var written = new JsonArray();
        foreach (var operation in operations)
        {
            var node = new JsonObject
            {
                ["operationId"] = operation.OperationId.Value,
                ["kind"] = operation.Kind,
            };
            if (operation.EntityId is { } entity) node["entityId"] = entity.Value;
            if (operation.Target is { } target) node["target"] = target.Value;
            if (operation.After is { } after) node["after"] = JsonNode.Parse(after.GetRawText());
            if (operation.Placement is { } placement)
            {
                var placed = new JsonObject();
                if (placement.Before is { } before) placed["before"] = before.Value;
                if (placement.After is { } following) placed["after"] = following.Value;
                node["placement"] = placed;
            }
            if (operation.DependsOn.Count > 0)
                node["dependsOn"] = new JsonArray(operation.DependsOn
                    .Select(dependency => (JsonNode)dependency.OperationId.Value).ToArray());
            written.Add(node);
        }
        return new JsonObject
        {
            ["contractVersions"] = new JsonObject { ["lexical"] = "1.0", ["grammar"] = "1.0" },
            ["proposalId"] = proposalId.Value,
            ["operations"] = written,
        }.ToJsonString();
    }

    // The steps a Trial takes to make its After project and have the parser read it.
    private async Task<(string Project, string Snapshot)> ImportRebuiltCandidateAsync(
        IPanGlossInvoker invoker, string proposalJson, string attempt)
    {
        var source = Directory.GetFiles(_publishedRoot, "*.fwdata", SearchOption.AllDirectories).Single();
        var scratchRoot = Path.Combine(_root, "rebuilt-" + attempt);
        var loader = new FwDataProjectLoader();
        string candidate;
        using (var scratch = DryRunScratch.Adopt(
            new ScratchCacheFactory(loader).CreateFromFileCopy(source, scratchRoot), "rebuilt candidate"))
        {
            var cache = scratch.PeekCache();
            var applied = ProjectAppliedLog.ReadAll(cache).Select(entry => entry.ProposalId).ToArray();
            ProposalDryRunner.Run(scratch, PrerequisiteExecutionPlan.Create(
                ProposalJsonParser.Parse(proposalJson), [], applied));
            loader.Save(cache);
            candidate = cache.ProjectId.Path;
        }
        var snapshot = Path.Combine(scratchRoot, "grammar-snapshot.json");
        Assert.NotNull(await TrialGrammarCheck.RunAsync(invoker, "rebuilt candidate",
            StoredAnalysisComparison.Budget, candidate, "rebuilt", CancellationToken.None, snapshotPath: snapshot));
        return (BatchInvocationEvidence.DigestFile(candidate), BatchInvocationEvidence.DigestFile(snapshot));
    }
}
