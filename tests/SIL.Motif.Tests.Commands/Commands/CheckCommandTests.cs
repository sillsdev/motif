using System.Diagnostics;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The refusals of <c>check</c>, a failed parser among them.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class CheckCommandTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.CheckTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AParserThatFailsLeavesNothingBehind()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "check-failing", "Nothing"), TestActors.Person).Succeeded);
        var project = Snapshot(Path.GetDirectoryName(path)!);
        var memory = Path.Combine(_root, "memory");
        using var ram = RamScratch.Use(memory);
        var invoker = new FakeInvoker { Respond = _ => new PanGlossOutcome.Refused(1, "broken", "", "it broke") };

        var outcome = CheckCommand.Run(new CheckRequest(path, "check-failing", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.CheckParserRefused, outcome.Refusal!.Code);
        Assert.NotEmpty(invoker.Requests);
        Assert.Equal(project, Snapshot(Path.GetDirectoryName(path)!));
        Assert.Empty(Left(memory));
    }

    [Fact]
    public void AScreenedWordInCheckCompletesWithZeroWorkAndNoUnknown()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "check-screened", "Nothing"), TestActors.Person).Succeeded);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "screened-check"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new object[]
            {
                new { word = "sag", outcome = "screened" },
            },
        });
        using var queue = new MachinePanGlossQueue(["MotifCheckScreenedTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "check-screened", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, outcome.Value!.Unknown.Total);
        Assert.Equal(TrialGateState.Green, outcome.Value.Verdict);
        Assert.Equal(["sag"], outcome.Value.NoReading.Rows);
        Assert.Equal(0L, outcome.Value.ParserWork.Before);
        Assert.Equal(0L, outcome.Value.ParserWork.After);
        Assert.Equal((0, 1), (outcome.Value.ParserWork.Words, outcome.Value.ParserWork.LeftOut.Screened));
        Assert.Equal("1 of 1 word you gave has no reading before or after.", outcome.Value.Summary);
    }

    [Fact]
    public void AWordPastTheWordLimitFailsCheckAndLeavesNothingBehind()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "check-not-parsed", "Nothing"), TestActors.Person).Succeeded);
        var project = Snapshot(Path.GetDirectoryName(path)!);
        var memory = Path.Combine(_root, "memory-not-parsed");
        using var ram = RamScratch.Use(memory);
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "not-parsed-check"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new
        {
            words = new[] { new { word = "sag", outcome = "not-parsed" } },
        });
        using var queue = new MachinePanGlossQueue(["MotifCheckNotParsedTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "check-not-parsed", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.CheckParserRefused, outcome.Refusal!.Code);
        Assert.Contains("1 word", outcome.Refusal.Message);
        Assert.Contains("--max-words all", outcome.Refusal.Message);
        Assert.Contains("0.50.0", outcome.Refusal.Message);
        Assert.Equal(project, Snapshot(Path.GetDirectoryName(path)!));
        Assert.Empty(Left(memory));
    }

    [Fact]
    public void ASmallChecksParseRunsBesideAWholeCorpusJobWhileAnotherWaits()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "check-beside", "Nothing"), TestActors.Person).Succeeded);
        using var queue = new MachinePanGlossQueue(["MotifCheckLaneTest-" + Guid.NewGuid().ToString("N")]);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = queue.RunAsync("corpus-running", (_, _) => release.Task, CancellationToken.None);
        var waiting = queue.RunAsync("corpus-waiting", (_, _) => release.Task, CancellationToken.None);
        using var hang = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var invoker = new FakeInvoker
        {
            Respond = request => queue.RunAsync("check", (_, _) => Task.FromResult<PanGlossOutcome>(
                    new PanGlossOutcome.Refused(1, "broken", "", "it was admitted")), hang.Token,
                jobClass: PanGlossInvoker.JobClassFor(request)).GetAwaiter().GetResult(),
        };

        var outcome = CheckCommand.Run(new CheckRequest(path, "check-beside", ["sag"]), "pangloss", hang.Token, invoker);

        Assert.Equal(RefusalCodes.CheckParserRefused, outcome.Refusal!.Code);
        Assert.False(running.IsCompleted);
        Assert.False(waiting.IsCompleted);
        release.SetResult(0);
    }

    [Theory]
    [InlineData(501)]
    [InlineData(1000)]
    public void EveryCheckIsSmallWhateverOneBatchOfItNames(int count)
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "check-size", "Nothing"), TestActors.Person).Succeeded);
        var lanes = new List<bool>();
        var invoker = new FakeInvoker
        {
            Respond = _ =>
            {
                // A later batch of a few words, as a second pass is, takes the lane the command's own list allows.
                lanes.Add(PanGlossInvoker.JobClassFor(new PanGlossRequest.Batch(path, ["sag"], TimeSpan.FromSeconds(1)))
                    == PanGlossJobClass.Small);
                return new PanGlossOutcome.Refused(1, "broken", "", "seen");
            },
        };

        CheckCommand.Run(new CheckRequest(path, "check-size", [.. Enumerable.Range(0, count).Select(i => "w" + i)]),
            "pangloss", CancellationToken.None, invoker);

        Assert.Equal([true], lanes);
    }

    [Fact]
    public void AProjectSavedAfterItsBaselineIsRefusedAsADryRunRefusesIt()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        Assert.True(ProposalCommands.New(new(path, Version, "stale", "Nothing"), TestActors.Person).Succeeded);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var invoker = new FakeInvoker();

        var outcome = CheckCommand.Run(new CheckRequest(path, "stale", ["sag"]), "pangloss", CancellationToken.None,
            invoker);

        Assert.Equal(RefusalCodes.ChangeRefreshRequired, outcome.Refusal!.Code);
        Assert.Empty(invoker.Requests);
    }

    [Fact]
    public void AHalfSavedProjectIsRefusedRatherThanParsed()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "half", "Nothing"), TestActors.Person).Succeeded);
        var whole = File.ReadAllBytes(path);
        File.WriteAllBytes(path, whole[..(whole.Length / 2)]);
        var invoker = new FakeInvoker();

        var outcome = CheckCommand.Run(new CheckRequest(path, "half", ["sag"]), "pangloss", CancellationToken.None,
            invoker);

        Assert.Equal(RefusalCodes.ProjectSaving, outcome.Refusal!.Code);
        Assert.Empty(invoker.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(CheckCommand.MaxWords + 1)]
    public void CheckRefusesNoWordsAndTooMany(int count)
    {
        var words = Enumerable.Range(0, count).Select(i => "w" + i).ToArray();

        var outcome = CheckCommand.Run(new CheckRequest("unused.fwdata", "draft", words));

        Assert.Equal(RefusalCodes.CheckWordsInvalid, outcome.Refusal!.Code);
    }

    [Fact]
    public void AReadingTheLowercaseFormKeepsIsNotLostWhenTheWordGainsOneAsWritten()
    {
        CheckCommand.Answer verb = new([new CheckCommand.Reading("v", "walk:walk", "verb")], null, null);
        var before = new Dictionary<string, CheckCommand.Answer> { ["Walked"] = new([], null, null), ["walked"] = verb };
        var after = new Dictionary<string, CheckCommand.Answer>
        {
            ["Walked"] = new([new CheckCommand.Reading("n", "Walked:name", "name")], null, null), ["walked"] = verb,
        };

        var response = CheckCommand.Compare(["Walked"], [], LowercasePass.ForTag("en"), before, after);

        Assert.Empty(response.Lost.Rows);
        Assert.Empty(response.SameReading.Rows);
        Assert.Equal(["Walked:name"], Assert.Single(response.Gained.Rows).Readings);
    }

    [Fact]
    public void EveryRowIsAnsweredPastTheCountTheTextShows()
    {
        var words = Enumerable.Range(0, 150).Select(i => "w" + i).ToArray();
        var before = words.ToDictionary(word => word, _ => new CheckCommand.Answer([], null, null));
        var after = words.ToDictionary(word => word,
            _ => new CheckCommand.Answer([new("k1", "a:one"), new("k2", "a:two")], null, null));
        var response = CheckCommand.Compare(words, [], LowercasePass.None, before, after);

        Assert.Equal(150, response.Gained.Rows.Count);
    }

    [Fact]
    public void AWordNotSegmentableBeforeIsJudgedOnItsAfterSide()
    {
        string[] words = ["now-read", "still-empty", "both-unseg", "capped-before"];
        var before = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["now-read"] = new([], "not-segmentable", null),
            ["still-empty"] = new([], "not-segmentable", null),
            ["both-unseg"] = new([], "not-segmentable", null),
            ["capped-before"] = new([], "capped", null),
        };
        var after = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["now-read"] = new([new("k1", "a:one")], null, null),
            ["still-empty"] = new([], null, null),
            ["both-unseg"] = new([], "not-segmentable", null),
            ["capped-before"] = new([new("k2", "b:two")], null, null),
        };

        var response = CheckCommand.Compare(words, [], LowercasePass.None, before, after);

        var gained = Assert.Single(response.Gained.Rows);
        Assert.Equal("now-read", gained.Word);
        Assert.Equal(0, gained.Before);
        Assert.Equal(1, gained.After);
        Assert.Equal(["a:one"], gained.Readings);
        Assert.Equal("before: could not be read", gained.Note);
        Assert.Equal(["still-empty"], response.NoReading.Rows);
        Assert.Equal(["both-unseg", "capped-before"], response.Unknown.Rows.Select(row => row.Word));
        Assert.Equal(TrialGateState.Unmeasured, response.Verdict);
    }

    [Fact]
    public void OnlyNotSegmentableBeforeWordsBecomeGreenWhenAfterFinishesCleanly()
    {
        string[] words = ["now-read", "still-empty"];
        var before = words.ToDictionary(w => w, _ => new CheckCommand.Answer([], "not-segmentable", null));
        var after = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["now-read"] = new([new("k1", "a:one")], null, null),
            ["still-empty"] = new([], null, null),
        };

        var response = CheckCommand.Compare(words, [], LowercasePass.None, before, after);

        Assert.Equal(0, response.Unknown.Total);
        Assert.Equal(TrialGateState.Green, response.Verdict);
    }

    [Fact]
    public void ACapitalizedNotSegmentableWordReportsRefusedListedStemGuessesFromItsLowercaseForm()
    {
        var refused = new[]
        {
            new RefusedListedStemGuess("kkk", new MatchedListedStem("grammar", "e1") { AllomorphId = "a1" }, 0,
                "matches_listed_stem"),
        };
        var lowerEvidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "xkkk", 0, false, false, false, [], [])
        {
            RefusedListedStemGuesses = refused,
        };
        var before = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["Xkkk"] = new([], "not-segmentable", null),
            ["xkkk"] = new([], null, null),
        };
        var after = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["Xkkk"] = new([], "not-segmentable", null),
            ["xkkk"] = new([], null, null) { Evidence = lowerEvidence },
        };

        var response = CheckCommand.Compare(["Xkkk"], [], LowercasePass.ForTag("en"), before, after);

        Assert.NotNull(response.RefusedListedStemGuesses);
        var row = Assert.Single(response.RefusedListedStemGuesses!.Rows);
        Assert.Equal("Xkkk", row.Word);
        Assert.Equal(["kkk"], row.Stems);
        Assert.True(row.NoReading);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void AGoldWordWithCopiesOfItsReadingOnOneSideIsNeitherHeldNorGained(int before, int after)
    {
        var reading = new ReadingSignatureReader(null).Capture(new ParseAnalysis([new ParseMorph(
                "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, null)]))
            with { MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] };
        Dictionary<string, CheckCommand.Answer> Side(int copies)
        {
            var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "sag", 0, false, false, false,
                [.. Enumerable.Repeat(reading, copies)], []) { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            // The answer's readings are read from the evidence, as CheckCommand reads them.
            return new(StringComparer.Ordinal)
            {
                ["sag"] = new([.. evidence.Analyses.Select(_ => new CheckCommand.Reading("k1", "a:one"))], null, null)
                { Evidence = evidence },
            };
        }
        var planned = new ReviewPlannedCase("case-sag", "sag", "sag", "ws", null,
            [new ReviewMembership("gold", "case-sag", "regression", 1, null, null, [])], []);

        var response = CheckCommand.Compare(["sag"], [], LowercasePass.None, Side(before), Side(after), [planned],
            new HashSet<string> { "gold" });

        Assert.Equal(TrialGateState.Green, response.Verdict);
        Assert.Equal((0, 0), (response.Doubled.Total, response.Gained.Total));
    }

    [Fact]
    public void AReadingIsPrintedWithItsRepeatedEndingEveryTime()
    {
        var root = new ParseMorph("root", "m1", null, null);
        var ending = new ParseMorph("ending", "m2", null, null);
        var analysis = new ParseAnalysis([root, ending]) { Occurrences = [[root, ending, ending]] };

        var text = CheckCommand.ReadingText(analysis, list => list.Select(morph => morph.Form!));

        Assert.Equal("root + ending + ending", text);
    }

    [Fact]
    public void CheckResolvesAReopenedWithdrawnProposalDraftNamedReviewSlashId()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "to-withdraw", "Gloss tweak"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, Version, "to-withdraw",
            CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "en", "reopened"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "to-withdraw", "Gloss tweak", "Checks reopened review draft.");
        var finalized = ProposalCommands.Finalize(new(path, Version, "to-withdraw"), TestActors.Person);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        var withdrawn = SIL.Motif.Commands.Catalog.ProposalLifecycleCommand.Withdraw(
            new WithdrawProposalRequest(path, proposalId), TestActors.Person);
        Assert.True(withdrawn.Succeeded, withdrawn.Refusal?.Message);
        var reopened = SIL.Motif.Commands.Catalog.ProposalLifecycleCommand.Reopen(
            new ReopenProposalRequest(path, proposalId), TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
        Assert.Equal("review/" + proposalId, reopened.Value!.DraftName);

        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "review-draft-check"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        using var queue = new MachinePanGlossQueue(["MotifCheckReviewDraftTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "review/" + proposalId, ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal("review/" + proposalId, outcome.Value!.Draft);
        Assert.Equal(TrialGateState.Green, outcome.Value.Verdict);
    }

    [Fact]
    public void CheckFlagsGainedWordInDeclaredNegativeReviewWordSetWithLossVerdict()
    {
        var path = pristine.CopyProjectFile();
        var dir = Path.GetDirectoryName(path)!;
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var wordNfc = "caf\u00e9";
        var wordNfd = wordNfc.Normalize(System.Text.NormalizationForm.FormD);
        var manifestPath = Path.Combine(dir, "never.jsonl");
        File.WriteAllText(manifestPath,
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
            "{\"caseId\":\"neg-1\",\"word\":\"" + wordNfc + "\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"negative list\"},\"expectationRefs\":[]}\n");
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(project),
            "[gate]\nword-sets = [\"bad-forms\"]\n" +
            "[[review-word-set]]\nid = \"bad-forms\"\nname = \"Bad forms\"\nrole = \"negative\"\nmanifest = \"never.jsonl\"\n");
        Assert.True(ProposalCommands.New(new(path, Version, "gained-neg", "Nothing"), TestActors.Person).Succeeded);
        var calls = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var batch = (PanGlossRequest.Batch)request;
                var dirWork = batch.WorkDirectory!;
                Directory.CreateDirectory(dirWork);
                var afterPass = ++calls > 1;
                var tsv = new System.Text.StringBuilder("idx\tword\telapsed_ms\tstatus\tsignature\twork_steps\n");
                var jsonl = new System.Text.StringBuilder();
                for (var i = 0; i < batch.Words.Count; i++)
                {
                    var w = batch.Words[i];
                    var parses = afterPass && w == wordNfd;
                    tsv.Append(i).Append('\t').Append(w).Append("\t1\tok\t")
                        .Append(parses ? "r1" : "-").Append("\t10\n");
                    var row = new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, false,
                        parses ? [new ParseAnalysis([new ParseMorph("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, null)])] : [],
                        []) { SchemaVersion = ParseMorphEvidence.SchemaVersion };
                    jsonl.Append(JsonSerializer.Serialize(row, ParseMorphEvidence.JsonOptions)).Append('\n');
                }
                File.WriteAllText(Path.Combine(dirWork, "out.tsv"), tsv.ToString());
                File.WriteAllText(Path.Combine(dirWork, "analyses.jsonl"), jsonl.ToString());
                return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
            },
        };

        var outcome = CheckCommand.Run(new CheckRequest(path, "gained-neg", [wordNfc]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(2, calls);
        var conflict = Assert.Single(outcome.Value!.NegativeSetConflicts!.Rows);
        Assert.Equal(wordNfd, conflict.Word);
        Assert.Equal(["bad-forms"], conflict.SetIds);
        Assert.Equal(TrialGateState.Loss, outcome.Value.Verdict);
    }

    [Fact]
    public void CheckStaysGreenWhenGainedWordIsNotInDeclaredNegativeReviewWordSet()
    {
        var path = pristine.CopyProjectFile();
        var dir = Path.GetDirectoryName(path)!;
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        var manifestPath = Path.Combine(dir, "never.jsonl");
        File.WriteAllText(manifestPath,
            "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
            "{\"caseId\":\"neg-1\",\"word\":\"other\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"negative list\"},\"expectationRefs\":[]}\n");
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(project),
            "[gate]\nword-sets = [\"bad-forms\"]\n" +
            "[[review-word-set]]\nid = \"bad-forms\"\nname = \"Bad forms\"\nrole = \"negative\"\nmanifest = \"never.jsonl\"\n");
        Assert.True(ProposalCommands.New(new(path, Version, "gained-clean", "Nothing"), TestActors.Person).Succeeded);
        var calls = 0;
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                var batch = (PanGlossRequest.Batch)request;
                var dirWork = batch.WorkDirectory!;
                Directory.CreateDirectory(dirWork);
                var afterPass = ++calls > 1;
                var tsv = new System.Text.StringBuilder("idx\tword\telapsed_ms\tstatus\tsignature\twork_steps\n");
                var jsonl = new System.Text.StringBuilder();
                for (var i = 0; i < batch.Words.Count; i++)
                {
                    var w = batch.Words[i];
                    var parses = afterPass && w == "sag";
                    tsv.Append(i).Append('\t').Append(w).Append("\t1\tok\t")
                        .Append(parses ? "r1" : "-").Append("\t10\n");
                    var row = new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, false,
                        parses ? [new ParseAnalysis([new ParseMorph("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, null)])] : [],
                        []) { SchemaVersion = ParseMorphEvidence.SchemaVersion };
                    jsonl.Append(JsonSerializer.Serialize(row, ParseMorphEvidence.JsonOptions)).Append('\n');
                }
                File.WriteAllText(Path.Combine(dirWork, "out.tsv"), tsv.ToString());
                File.WriteAllText(Path.Combine(dirWork, "analyses.jsonl"), jsonl.ToString());
                return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
            },
        };

        var outcome = CheckCommand.Run(new CheckRequest(path, "gained-clean", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Equal(2, calls);
        Assert.Null(outcome.Value!.NegativeSetConflicts);
        Assert.Equal(TrialGateState.Green, outcome.Value.Verdict);
    }

    [Fact]
    public void CheckSkipsMissingAndMalformedUnlistedNegativeManifests()
    {
        var path = pristine.CopyProjectFile();
        var dir = Path.GetDirectoryName(path)!;
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
        File.WriteAllText(Path.Combine(dir, "broken.jsonl"), "not valid json\n");
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(project),
            "[[review-word-set]]\nid = \"missing-neg\"\nname = \"Missing\"\nrole = \"negative\"\nmanifest = \"missing.jsonl\"\n" +
            "[[review-word-set]]\nid = \"broken-neg\"\nname = \"Broken\"\nrole = \"negative\"\nmanifest = \"broken.jsonl\"\n");
        Assert.True(ProposalCommands.New(new(path, Version, "skip-bad-neg", "Nothing"), TestActors.Person).Succeeded);
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "skip-bad-neg-check"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        using var queue = new MachinePanGlossQueue(["MotifCheckSkipBadNegTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "skip-bad-neg", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Null(outcome.Value!.NegativeSetConflicts);
        Assert.Equal(TrialGateState.Green, outcome.Value.Verdict);
    }

    [Fact]
    public void CheckWarnsOfATemplateTheDraftAddsWithoutSlots()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "slotless", "Nothing"), TestActors.Person).Succeeded);
        var category = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "slotless", "compose-author-affix-template",
            $$$"""{"category":"{{{category}}}","name":"Bare","ws":"en","prefixSlots":[],"suffixSlots":[],"final":false}"""),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "slotless-check"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        using var queue = new MachinePanGlossQueue(["MotifCheckSlotlessTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "slotless", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.Single(outcome.Value!.ParserWarnings,
            warning => warning.StartsWith(GrammarFindingCodes.TemplateHasNoSlots, StringComparison.Ordinal));
    }

    [Fact]
    public void CheckNamesTheStemsTheDraftPutsOutOfHermitCrabsReachWithoutChangingTheVerdict()
    {
        var path = pristine.CopyProjectFile();
        HermitCrabProject.Use(path, pristine.Seed.SecondEntryId);
        Assert.True(ProposalCommands.New(new(path, Version, "names", "Names"), TestActors.Person).Succeeded);
        var category = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var stem = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(SIL.LCModel.MoMorphTypeTags.kguidMorphStem).Value;
        var (vernacular, analysis) = WritingSystems(path);
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "names", "compose-author-lexical-entry",
            $$$"""{"form":"Ana","formWs":"{{{vernacular}}}","morphType":"{{{stem}}}","gloss":"Ana","analysisWs":"{{{analysis}}}","msa":{"kind":"stem","category":"{{{category}}}"}}"""),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var parser = FakeParser.CopyReportingVersion(Path.Combine(_root, "names-check"), "0.50.0");
        FakeParser.BehaveBesideExecutable(parser, new { words = Array.Empty<object>() });
        using var queue = new MachinePanGlossQueue(["MotifCheckNamesTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var outcome = CheckCommand.Run(new CheckRequest(path, "names", ["sag"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        var drops = outcome.Value!.HermitCrabDrops!;
        var introduced = Assert.Single(drops.Introduced);
        Assert.Equal(("Ana", false, "A"), (introduced.Form, introduced.Affix, introduced.Letter));
        Assert.Equal(1, drops.AlreadyThere);
        Assert.Equal(TrialGateState.Green, outcome.Value.Verdict);
    }

    [Fact]
    public void RepeatCheckReusesCheckBeforeCacheWithZeroBeforeWordsParsedAndAllSixPhases()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "repeat-check", "Nothing"), TestActors.Person).Succeeded);
        var cacheDir = Path.Combine(_root, "check-before-cache");
        var batches = new List<IReadOnlyList<string>>();
        using var rootHook = CheckBeforeCache.TestRoot.Set(cacheDir);
        using var digestHook = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:repeat-check-grammar");
        using var identityHook = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-a", "0.50.0"));
        var recording = new FakeInvoker
        {
            Respond = request =>
            {
                if (request is PanGlossRequest.Batch batch)
                {
                    batches.Add([.. batch.Words]);
                    var workDir = batch.WorkDirectory!;
                    Directory.CreateDirectory(workDir);
                    File.WriteAllText(Path.Combine(workDir, "out.tsv"), "0\tsag\t2\tok\t-\t7\n");
                    File.WriteAllText(Path.Combine(workDir, "analyses.jsonl"),
                        """{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":0,"word":"sag","elapsedMs":2,"capped":false,"timedOut":false,"invalidShape":false,"unavailable":[],"analyses":[]}""" + "\n");
                    return new PanGlossOutcome.Completed("", "", TimeSpan.FromMilliseconds(2));
                }
                return new PanGlossOutcome.Refused(1, "unexpected", "", "unexpected");
            },
        };

        var first = CheckCommand.Run(new CheckRequest(path, "repeat-check", ["sag"]), "pangloss",
            CancellationToken.None, recording);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Equal(1, first.Value!.WordsParsedBefore);
        Assert.Equal(0, first.Value.WordsReusedBefore);
        Assert.Equal(7, first.Value.ParserWork.Before);
        Assert.Equal(CheckPhaseNames.All, first.Value.Phases!.Select(p => p.Name).ToArray());
        Assert.Equal(2, batches.Count);

        // Repeat check serves before from CheckBeforeCache with ParserWork intact.
        batches.Clear();
        var second = CheckCommand.Run(new CheckRequest(path, "repeat-check", ["sag"]), "pangloss",
            CancellationToken.None, recording);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(0, second.Value!.WordsParsedBefore);
        Assert.Equal(1, second.Value.WordsReusedBefore);
        Assert.Equal(1, second.Value.BeforeFromStore);
        Assert.Equal(first.Value.ParserWork.Before, second.Value.ParserWork.Before);
        Assert.Equal(1, second.Value.ParserWork.Words);
        Assert.Null(second.Value.BeforeReuseReason);
        Assert.Equal(CheckPhaseNames.All, second.Value.Phases!.Select(p => p.Name).ToArray());
        // Only the after-side batch should have run.
        Assert.Single(batches);

        // Changing the grammar digest must fail closed and miss the cache.
        using var changedDigest = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:other-grammar");
        batches.Clear();
        var third = CheckCommand.Run(new CheckRequest(path, "repeat-check", ["sag"]), "pangloss",
            CancellationToken.None, recording);
        Assert.True(third.Succeeded, third.Refusal?.Message);
        Assert.Equal(1, third.Value!.WordsParsedBefore);
        Assert.Equal(0, third.Value.WordsReusedBefore);
        Assert.Equal(2, batches.Count);

        // Changing the parser key (e.g., refuse-listed-stem-guesses) must miss the cache.
        using var changedParser = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-b", "0.50.0"));
        batches.Clear();
        var fourth = CheckCommand.Run(new CheckRequest(path, "repeat-check", ["sag"]), "pangloss",
            CancellationToken.None, recording);
        Assert.True(fourth.Succeeded, fourth.Refusal?.Message);
        Assert.Equal(1, fourth.Value!.WordsParsedBefore);
        Assert.Equal(2, batches.Count);
    }

    [Fact]
    public void CheckBatchMemoryCappedWordIsNotCachedInCheckBeforeCache()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "memcap-check", "Nothing"), TestActors.Person).Succeeded);
        var cacheDir = Path.Combine(_root, "check-before-memcap");
        var batches = new List<IReadOnlyList<string>>();
        using var rootHook = CheckBeforeCache.TestRoot.Set(cacheDir);
        using var digestHook = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:memcap-grammar");
        using var identityHook = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-memcap", "0.50.0"));
        var invoker = new FakeInvoker
        {
            Respond = request =>
            {
                if (request is PanGlossRequest.Batch batch)
                {
                    batches.Add([.. batch.Words]);
                    var workDir = batch.WorkDirectory!;
                    Directory.CreateDirectory(workDir);
                    File.WriteAllText(Path.Combine(workDir, "out.tsv"), "0\tsag\t50\tMEMCAP\t-\t100\n");
                    File.WriteAllText(Path.Combine(workDir, "analyses.jsonl"),
                        """{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":0,"word":"sag","elapsedMs":50,"capped":true,"timedOut":false,"invalidShape":false,"unavailable":[],"analyses":[]}""" + "\n");
                    return new PanGlossOutcome.Completed("", "", TimeSpan.FromMilliseconds(50));
                }
                return new PanGlossOutcome.Refused(1, "unexpected", "", "unexpected");
            },
        };

        var first = CheckCommand.Run(new CheckRequest(path, "memcap-check", ["sag"]), "pangloss",
            CancellationToken.None, invoker);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Equal(1, first.Value!.WordsParsedBefore);

        batches.Clear();
        var second = CheckCommand.Run(new CheckRequest(path, "memcap-check", ["sag"]), "pangloss",
            CancellationToken.None, invoker);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(1, second.Value!.WordsParsedBefore);
        Assert.Equal(0, second.Value.WordsReusedBefore);
        // Pass 1 + Pass 2 run for both before and after because MEMCAP is not cached.
        Assert.Equal(4, batches.Count);
    }

    [Fact]
    public void CheckBeforeCacheFailsClosedOnSecondPassTimeoutShorteningAndMidReadDigestChange()
    {
        var cacheDir = Path.Combine(_root, "check-before-second-pass");
        var memoDir = Path.Combine(_root, "check-before-memo");
        using var rootHook = CheckBeforeCache.TestRoot.Set(cacheDir);
        using var digestHook = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:sp-grammar");
        using var identityHook = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-sp", "0.50.0"));
        var project = pristine.CopyProjectFile();
        var limits60 = new TrialLimits(TimeSpan.FromSeconds(10), ParserWorkLimit.Default)
        {
            SecondPass = new TrialLimits(TimeSpan.FromSeconds(60), new ParserWorkLimit(40_000_000)),
        };
        var limits15 = limits60 with
        {
            SecondPass = new TrialLimits(TimeSpan.FromSeconds(15), new ParserWorkLimit(40_000_000)),
        };
        var key60 = CheckBeforeCache.TryResolveKey(project, project, "pangloss", limits60, LowercasePass.None, CancellationToken.None)!;
        var key15 = CheckBeforeCache.TryResolveKey(project, project, "pangloss", limits15, LowercasePass.None, CancellationToken.None)!;
        Assert.NotEqual(key60.Path, key15.Path);

        var okEvidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "alpha", 500, false, false, false, [], []);
        CheckBeforeCache.Write(key60, [new CheckBeforeCache.Entry("alpha", okEvidence, 12, 500, 10_000, 40_000_000, 60_000)]);
        Assert.Single(CheckBeforeCache.Read(key60, ["alpha"]));
        // Shortening SecondPassTimeoutMs on Read must fail closed even on the same file path.
        Assert.Empty(CheckBeforeCache.Read(key60 with { SecondPassTimeoutMs = 15_000 }, ["alpha"]));

        // A file mutated during ReadGrammarDigest must return null (fail closed) and not memoize.
        var fakeParser = Path.Combine(_root, "fake-parser.bin");
        File.WriteAllText(fakeParser, "parser-bytes");
        var source = Path.Combine(_root, "live.fwdata");
        File.WriteAllText(source, "v1");
        var digest = CheckBeforeCache.ResolveGrammarDigest(source, fakeParser, CancellationToken.None,
            readDigest: p =>
            {
                File.WriteAllText(p, "v2-changed-mid-read");
                return ("sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true);
            },
            memoRootOverride: memoDir);
        Assert.Null(digest);
    }

    [Fact]
    public void CheckBeforeCacheFailsClosedOnNonDeterministicAndShortenedTime()
    {
        var cacheDir = Path.Combine(_root, "check-before-guards");
        using var rootHook = CheckBeforeCache.TestRoot.Set(cacheDir);
        using var digestHook = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:guard-grammar");
        using var identityHook = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-guard", "0.50.0"));
        var project = pristine.CopyProjectFile();
        var limits = new TrialLimits(TimeSpan.FromSeconds(10), ParserWorkLimit.Default);
        var key = CheckBeforeCache.TryResolveKey(project, project, "pangloss", limits, LowercasePass.None, CancellationToken.None);
        Assert.NotNull(key);

        var okEvidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "alpha", 500, false, false, false, [], []);
        var timedOut = okEvidence with { TimedOut = true };
        var memoryCapped = okEvidence with { MemoryCapped = true };
        var refused = okEvidence with { Refusal = new ParserRefusal("refused", "refused") };
        var unavailable = okEvidence with { Unavailable = ["rule-missing"] };
        Assert.True(CheckBeforeCache.IsDeterministic(okEvidence));
        Assert.False(CheckBeforeCache.IsDeterministic(timedOut));
        Assert.False(CheckBeforeCache.IsDeterministic(memoryCapped));
        Assert.False(CheckBeforeCache.IsDeterministic(refused));
        Assert.False(CheckBeforeCache.IsDeterministic(unavailable));

        CheckBeforeCache.Write(key!, [new CheckBeforeCache.Entry("alpha", okEvidence, 12, 500, 10_000, null, null)]);
        Assert.Single(CheckBeforeCache.Read(key!, ["alpha"]));
        // Shortening timeout below recorded ElapsedMs must fail closed.
        var shorterKey = key! with { TimeoutMs = 200 };
        Assert.Empty(CheckBeforeCache.Read(shorterKey, ["alpha"]));
    }

    private static (string Vernacular, string Analysis) WritingSystems(string path)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(path);
        return (cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs),
            cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs));
    }

    // Every file of the project folder and its length and time; SQLite's own index files come and go with any read.
    internal static IReadOnlyList<string> Snapshot(string folder) => Directory
        .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Where(file => !file.EndsWith("-shm", StringComparison.Ordinal) && !file.EndsWith("-wal", StringComparison.Ordinal))
        .Select(file => new FileInfo(file))
        .Select(file => $"{Path.GetRelativePath(folder, file.FullName)} {file.Length} {file.LastWriteTimeUtc.Ticks}")
        .Order(StringComparer.Ordinal).ToArray();

    internal static IReadOnlyList<string> Left(string folder) => Directory.Exists(folder)
        ? Directory.GetFileSystemEntries(folder) : [];
}
