using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.TextEditing;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Which stored parse rows <c>guide check</c> judges the Guide's example words by.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrExampleCheckEvidenceTests(
    PristineProjectFixture pristine,
    GdrExampleCheckEvidenceTests.SharedGdrExampleEvidenceFixture shared)
    : IClassFixture<GdrExampleCheckEvidenceTests.SharedGdrExampleEvidenceFixture>
{
    public sealed class SharedGdrExampleEvidenceFixture : IDisposable
    {
        private readonly Dictionary<string, (SavedStates States, string Path, string ProposalId, string IntentDigest)> _proposals = new(StringComparer.Ordinal);

        internal (string Path, string ProposalId, string IntentDigest) RestoreProposal(PristineProjectFixture pristine, params string[] words)
        {
            var key = string.Join("|", words);
            if (!_proposals.TryGetValue(key, out var entry))
            {
                var (path, proposalId, intentDigest) = BuildProjectWithDoesNotParseAndProposal(pristine, words);
                var states = new SavedStates(Path.GetDirectoryName(path)!);
                entry = (states, path, proposalId, intentDigest);
                _proposals[key] = entry;
            }
            var restoredPath = entry.States.Restore("base", () => entry.Path);
            return (restoredPath, entry.ProposalId, entry.IntentDigest);
        }

        public void Dispose()
        {
            foreach (var entry in _proposals.Values)
                entry.States.Dispose();
        }
    }

    private const string Kept = "zzevkept";
    private const string Trialled = "zzevtrialled";
    private const string Elsewhere = "zzevelsewhere";

    [Fact]
    public void AnUnappliedTrialsRowsAnswerNothingAndTheUnmeasuredWordNamesTheCommandThatMeasuresIt()
    {
        var path = ProjectWithExamples(Kept, Trialled);
        Record(path, "current", null, Current, Row(Kept, "analysed"));
        Record(path, "trial", CanonicalId.Mint("proposal/"), Current, Row(Kept, "no-analysis"), Row(Trialled, "analysed"));

        var findings = Check(path);

        Assert.DoesNotContain(findings, finding => finding.Code == GdrSyncCodes.ExampleNotParsing);
        var unmeasured = Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal([Trialled], unmeasured.Subjects);
        Assert.Contains("not measured", unmeasured.Message, StringComparison.Ordinal);
        Assert.Contains("assess <project> --words <file>", unmeasured.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RowsOfAnotherBaselineAnswerNothingUnlessAnApplyBoundThemToThisOne()
    {
        var path = ProjectWithExamples(Kept, Elsewhere);
        BaselineToken Other(BaselineToken current) => new(current.ProjectIdentity, "sha256:" + new string('e', 64),
            current.ProjectionVersion, current.CapturedUtc, current.BundleDigest);
        Record(path, "stale", null, Other, Row(Elsewhere, "no-analysis"));
        Record(path, "bound", CanonicalId.Mint("proposal/"), Other, Row(Kept, "no-analysis"));
        InDatabase(path, (database, baseline) =>
            new BeforeAssessmentBindingRepository(database).Bind("bound", baseline.SemanticIdentity));

        var findings = Check(path);

        Assert.Equal([Kept], Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleNotParsing).Subjects);
        Assert.Equal([Elsewhere], Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified).Subjects);
    }

    [Fact]
    public void AWordWhosePhonemeTheGrammarCannotSegmentDoesNotParse()
    {
        var path = ProjectWithExamples(Kept);
        Record(path, "current", null, Current, Row(Kept, "skipped") with
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, Kept, 0, false, false, true, [], []),
        });

        var findings = Check(path);

        Assert.Equal([Kept], Assert.Single(findings, finding => finding.Code == GdrSyncCodes.ExampleNotParsing).Subjects);
        Assert.DoesNotContain(findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
    }

    [Fact]
    public void ACapitalisedExampleParsedOnlyInLowercaseParses()
    {
        var path = ProjectWithExamples("Zzevcapital");
        Record(path, "current", null, Current, Row("Zzevcapital", "no-analysis"), Row("zzevcapital", "analysed"));

        Assert.Empty(Check(path));
    }

    [Fact]
    public void GuideCheckAtProposalNoRunDoesNotReuseBaselineNoAnalysisForDoesNotParse()
    {
        var (path, proposalId, _) = ProjectWithDoesNotParseAndProposal("sac", "benimkisi");
        // Baseline recorded both as not parsing; no Trial exists for the Proposal yet.
        Record(path, "baseline-run", null, Current, Row("sac", "no-analysis"), Row("benimkisi", "no-analysis"));

        var outcome = GdrQuery.Check(
            new GdrCheckRequest(path, RunBlocks: false, At: proposalId),
            TestActors.Person, null, new ProposalAfterGrammar.TrialCopyLookup(null, _ => null));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var unverified = Assert.Single(outcome.Value!.Findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal(["benimkisi", "sac"], unverified.Subjects.Order(StringComparer.Ordinal).ToArray());
        Assert.Contains("this Proposal's grammar", unverified.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(outcome.Value.Findings, finding => finding.Code == GdrSyncCodes.ExampleNowParses);
        Assert.Equal(0, outcome.Value.Counts.ExamplesChecked);
    }

    [Fact]
    public void GuideCheckAtProposalParsesUnmeasuredDoesNotParseExamplesOnScratchBuild()
    {
        var (path, proposalId, _) = ProjectWithDoesNotParseAndProposal("sac", "benimkisi");
        Record(path, "baseline-run", null, Current, Row("sac", "no-analysis"), Row("benimkisi", "no-analysis"));
        var parsedGrammars = new List<string>();
        var parsedWords = new List<string>();

        var outcome = GdrQuery.Check(
            new GdrCheckRequest(path, RunBlocks: true, At: proposalId),
            TestActors.Person, null, new ProposalAfterGrammar.TrialCopyLookup(null, _ => null),
            (grammar, words, _) =>
            {
                parsedGrammars.Add(grammar);
                parsedWords.AddRange(words);
                return words.ToDictionary(word => word, _ => new GdrExampleReading("scratch", true, true, []),
                    StringComparer.Ordinal);
            });

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Single(parsedGrammars);
        Assert.Equal(["benimkisi", "sac"], parsedWords.Order(StringComparer.Ordinal).ToArray());
        var nowParses = Assert.Single(outcome.Value!.Findings, finding => finding.Code == GdrSyncCodes.ExampleNowParses);
        Assert.Equal(["benimkisi", "sac"], nowParses.Subjects.Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(outcome.Value.Findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal(2, outcome.Value.Counts.ExamplesChecked);
    }

    [Fact]
    public void GuideCheckAtProposalUsesCurrentTrialCandidateRowsForDoesNotParse()
    {
        var (path, proposalId, intentDigest) = ProjectWithDoesNotParseAndProposal("sac");
        BaselineToken baselineToken = null!;
        InDatabase(path, (_, current) => baselineToken = current);
        // Old Baseline says no-analysis; current Trial's candidate Assessment says analysed.
        Record(path, "baseline-run", null, Current, Row("sac", "no-analysis"));
        Record(path, "trial-candidate", CanonicalId.Parse(proposalId), Current, [Row("sac", "analysed")],
            intentDigest: intentDigest);

        var trialCopy = Path.Combine(Path.GetDirectoryName(path)!, "trial-copy.fwdata");
        File.Copy(path, trialCopy, overwrite: true);
        var trial = new TrialRecord("trial-1", proposalId, intentDigest, baselineToken, null,
            new Dictionary<string, string>(), [], false, null, JobStatus.Completed,
            DateTimeOffset.UtcNow, TrialFreshness.Current);
        var outcome = GdrQuery.Check(
            new GdrCheckRequest(path, RunBlocks: false, At: proposalId),
            TestActors.Person, null, new ProposalAfterGrammar.TrialCopyLookup(trial, _ => trialCopy));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var nowParses = Assert.Single(outcome.Value!.Findings, finding => finding.Code == GdrSyncCodes.ExampleNowParses);
        Assert.Equal(["sac"], nowParses.Subjects);
        Assert.DoesNotContain(outcome.Value.Findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal(1, outcome.Value.Counts.ExamplesChecked);
    }

    [Fact]
    public void ScratchExampleInvokerPropagatesProjectListedStemRefusalSetting()
    {
        var dir = MachineScope.Scratch("motif-gdr-invoker", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var project = Path.Combine(dir, "Test.fwdata");
            File.WriteAllText(project, "<languageproject />");
            using (var off = GdrQuery.CreateScratchExampleInvoker(null, project))
                Assert.False(off.RefusesListedStemGuesses);

            File.WriteAllText(Path.ChangeExtension(project, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");
            using (var on = GdrQuery.CreateScratchExampleInvoker(null, project))
                Assert.True(on.RefusesListedStemGuesses);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void ParseExamplesOnGrammarReadsBatchOutputAndSurfacesFailures()
    {
        var dir = MachineScope.Scratch("motif-gdr-parse-examples", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var project = Path.Combine(dir, "Test.fwdata");
            File.WriteAllText(project, "<languageproject />");
            var okInvoker = new FakeInvoker
            {
                Respond = req =>
                {
                    var batch = Assert.IsType<PanGlossRequest.Batch>(req);
                    Assert.True(batch.CollectAnalyses);
                    Assert.True(batch.ScreenFirst);
                    File.WriteAllText(Path.Combine(batch.WorkDirectory!, "out.tsv"), "0\tsac\t1\tok\tsig\n");
                    return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
                },
            };
            var ok = GdrQuery.ParseExamplesOnGrammar(project, project, ["sac"], TimeSpan.FromSeconds(5), null, okInvoker);
            Assert.Null(ok.FailureReason);
            Assert.True(ok.Readings["sac"].Parsed);

            var readInPartInvoker = new FakeInvoker
            {
                Respond = _ => new PanGlossOutcome.Completed("", "Writing-system data for FieldWorks project could not be read", TimeSpan.Zero),
            };
            var partial = GdrQuery.ParseExamplesOnGrammar(project, project, ["sac"], TimeSpan.FromSeconds(5), null, readInPartInvoker);
            Assert.Empty(partial.Readings);
            Assert.Contains("writing systems", partial.FailureReason, StringComparison.OrdinalIgnoreCase);

            var unavailableInvoker = new FakeInvoker
            {
                Respond = _ => new PanGlossOutcome.Unavailable("pangloss binary missing"),
            };
            var unavailable = GdrQuery.ParseExamplesOnGrammar(project, project, ["sac"], TimeSpan.FromSeconds(5), null, unavailableInvoker);
            Assert.Empty(unavailable.Readings);
            Assert.Contains("pangloss binary missing", unavailable.FailureReason, StringComparison.Ordinal);

            var timedOutInvoker = new FakeInvoker
            {
                Respond = _ => new PanGlossOutcome.TimedOut(TimeSpan.FromSeconds(5), "exceeded 5s limit"),
            };
            var timedOut = GdrQuery.ParseExamplesOnGrammar(project, project, ["sac"], TimeSpan.FromSeconds(5), null, timedOutInvoker);
            Assert.Empty(timedOut.Readings);
            Assert.Contains("5s", timedOut.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void GuideCheckAtProposalSurfacesScratchParseFailureInsteadOfHidingIt()
    {
        var (path, proposalId, _) = ProjectWithDoesNotParseAndProposal("sac");
        var missingParser = Path.Combine(Path.GetDirectoryName(path)!, "no-such-pangloss");

        var outcome = GdrQuery.Check(
            new GdrCheckRequest(path, RunBlocks: true, At: proposalId),
            TestActors.Person, missingParser, new ProposalAfterGrammar.TrialCopyLookup(null, _ => null));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var unverified = Assert.Single(outcome.Value!.Findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.DoesNotContain("no parse of them by this Proposal's grammar.", unverified.Message, StringComparison.Ordinal);
        Assert.Contains(outcome.Value.NotMeasured, item => item.What.Contains("Scratch parse", StringComparison.Ordinal));
    }

    [Fact]
    public void GuideCheckAtProposalIgnoresTrialRowsFromEarlierIntentDigest()
    {
        var (path, proposalId, intentDigest) = ProjectWithDoesNotParseAndProposal("sac");
        BaselineToken baselineToken = null!;
        InDatabase(path, (_, current) => baselineToken = current);
        Record(path, "earlier-trial", CanonicalId.Parse(proposalId), Current, [Row("sac", "analysed")],
            intentDigest: "sha256:" + new string('9', 64));

        var trialCopy = Path.Combine(Path.GetDirectoryName(path)!, "trial-copy-stale.fwdata");
        File.Copy(path, trialCopy, overwrite: true);
        var staleTrial = new TrialRecord("trial-old", proposalId, "sha256:" + new string('9', 64), baselineToken, null,
            new Dictionary<string, string>(), [], false, null, JobStatus.Completed,
            DateTimeOffset.UtcNow, TrialFreshness.Current);
        var outcome = GdrQuery.Check(
            new GdrCheckRequest(path, RunBlocks: false, At: proposalId),
            TestActors.Person, null, new ProposalAfterGrammar.TrialCopyLookup(staleTrial, _ => trialCopy));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Single(outcome.Value!.Findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.DoesNotContain(outcome.Value.Findings, finding => finding.Code == GdrSyncCodes.ExampleNowParses);
        InDatabase(path, (database, current) =>
        {
            var found = GdrExampleEvidenceRepository.ForProposal(database, current, CanonicalId.Parse(proposalId), intentDigest)
                .Read(["sac"]);
            Assert.Empty(found);
        });
    }

    [Fact]
    public void ProposalEvidenceRepositorySkipsCandidateRowsFromStaleParserKey()
    {
        var (path, proposalId, intentDigest) = ProjectWithDoesNotParseAndProposal("sac");
        var currentParser = EffectiveParserKey.FromDigest("sha256:" + new string('1', 64), false);
        var oldParser = EffectiveParserKey.FromDigest("sha256:" + new string('2', 64), false);
        Record(path, "stale-parser-trial", CanonicalId.Parse(proposalId), Current, [Row("sac", "analysed")],
            intentDigest: intentDigest, parserKey: oldParser.Value);

        InDatabase(path, (database, current) =>
        {
            var found = GdrExampleEvidenceRepository.ForProposal(
                database, current, CanonicalId.Parse(proposalId), intentDigest, currentParser).Read(["sac"]);
            Assert.Empty(found);
        });

        Record(path, "current-parser-trial", CanonicalId.Parse(proposalId), Current, [Row("sac", "no-analysis")],
            intentDigest: intentDigest, parserKey: currentParser.Value);
        InDatabase(path, (database, current) =>
        {
            var found = GdrExampleEvidenceRepository.ForProposal(
                database, current, CanonicalId.Parse(proposalId), intentDigest, currentParser).Read(["sac"]);
            Assert.False(found["sac"].Parsed);
            Assert.Equal("current-parser-trial", found["sac"].AssessmentId);
        });
    }

    [Fact]
    public void GuideCheckReusesFullRunAcrossGuideOnlyApplyAndNewBaseline()
    {
        var path = ProjectWithExamples("zzevone", "zzevtwo", "zzevthree");
        Record(path, "full-before", null, Current,
            Row("zzevone", "analysed"), Row("zzevtwo", "analysed"), Row("zzevthree", "analysed"));

        var before = GdrQuery.Check(new GdrCheckRequest(path, RunBlocks: false), TestActors.Person);
        Assert.True(before.Succeeded, before.Refusal?.Message);
        Assert.Equal(3, before.Value!.Counts.ExamplesChecked);
        Assert.Contains("full-before", before.Value.Counts.EvidenceAssessments);

        // Guide-only Apply + new Baseline: same SemanticSnapshotDigest, new BundleDigest.
        InDatabase(path, (database, current) =>
        {
            var newBundle = "sha256:" + new string('f', 64);
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE Baselines SET BundleDigest = $bundle;";
                command.Parameters.AddWithValue("$bundle", newBundle);
                Assert.Equal(1, command.ExecuteNonQuery());
            }
            var afterToken = new BaselineToken(current.ProjectIdentity, current.SemanticSnapshotDigest,
                current.ProjectionVersion, "2026-11-02T00:00:00Z", newBundle);
            // Newer partial run plus enough small runs to exceed AssessmentCap on the new BundleDigest.
            var repo = new AssessmentRepository(database);
            repo.Record(new NewAssessmentRecord(
                "partial-after", null, null, "pangloss", AssessmentKind.Correctness.ToStoredKind(), "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("examples", ["zzevone"]), "t", "1"),
                JsonSerializer.Serialize(afterToken, MotifJson.CreateOptions()), "o", "s", "g", "f", "p", 0,
                new AssessmentRecordMaterial.Words([Row("zzevone", "analysed")])));
            for (var i = 0; i < GdrExampleEvidenceRepository.AssessmentCap + 2; i++)
                repo.Record(new NewAssessmentRecord(
                    $"small-{i:D2}", null, null, "pangloss", AssessmentKind.Correctness.ToStoredKind(), "{}", "scope",
                    new AssessmentSubject.Words(Selection.Create("examples", [$"other-{i}"]), "t", "1"),
                    JsonSerializer.Serialize(afterToken, MotifJson.CreateOptions()), "o", "s", "g", "f", "p", 0,
                    new AssessmentRecordMaterial.Words([Row($"other-{i}", "analysed")])));

            using var lease = ProjectParseLease.TryAcquire(database)!;
            using var sweepConn = database.OpenConnection();
            using var tx = sweepConn.BeginTransaction();
            AssessmentRetention.SweepStandalone(sweepConn, tx, lease,
                AssessmentRetention.StandaloneRetainedPerKind, ["partial-after"]);
            tx.Commit();
        });

        var after = GdrQuery.Check(new GdrCheckRequest(path, RunBlocks: false), TestActors.Person);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Equal(3, after.Value!.Counts.ExamplesChecked);
        Assert.Contains("full-before", after.Value.Counts.EvidenceAssessments);
        Assert.DoesNotContain(after.Value.Findings, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
    }

    private (string Path, string ProposalId, string IntentDigest) ProjectWithDoesNotParseAndProposal(params string[] words) =>
        shared.RestoreProposal(pristine, words);

    private static (string Path, string ProposalId, string IntentDigest) BuildProjectWithDoesNotParseAndProposal(
        PristineProjectFixture pristine, params string[] words)
    {
        string path;
        string ws;
        using (var cache = pristine.NewScratch())
        {
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            SeedDoesNotParse(cache, words);
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var root = Path.Combine(Path.GetDirectoryName(path)!, "gdr-evidence-root");
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);

        var started = ProposalCommands.New(new(path, MotifProductVersion.CurrentText, "add-word", "Adds lexical item"),
            TestActors.Person);
        Assert.True(started.Succeeded, started.Refusal?.Message);
        var input = JsonSerializer.Serialize(new
        {
            title = "After", ws,
            paragraphs = new[] { new { segments = new[] { new { text = words[0] + ".", freeTranslation = "t", notes = Array.Empty<string>() } } } },
        });
        var staged = ProposalCommands.ComposeIntent(
            new ComposeIntentRequest(path, MotifProductVersion.CurrentText, "add-word", "compose-author-text", input),
            TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var finalized = DraftRationale.Write(path, MotifProductVersion.CurrentText, "add-word", "Adds the word.")
            .Succeeded
            ? DraftRationale.Finalize(new(path, MotifProductVersion.CurrentText, "add-word"))
            : throw new InvalidOperationException("Failed to write rationale.");
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposalId = finalized.Value!.ProposalId;
        string intentDigest = null!;
        InDatabase(path, (database, _) =>
        {
            var record = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record)));
        });
        return (path, proposalId, intentDigest);
    }

    private static void SeedDoesNotParse(LcmCache cache, params string[] words) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>()
                .CreateUnowned(GdrReader.ListName, cache.DefaultAnalWs);
            var record = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(record);
            record.Abbreviation.set_String(cache.DefaultAnalWs, "GDR-1");
            record.Name.set_String(cache.DefaultAnalWs, "Does not parse test");
            var stText = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            record.DiscussionOA = stText;
            var heading = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            stText.ParagraphsOS.Add(heading);
            heading.Contents = TsStringUtils.MakeString("Does not parse", cache.DefaultAnalWs);
            heading.StyleName = new MarkdownStyleNames().Heading2;
            foreach (var word in words)
            {
                var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                stText.ParagraphsOS.Add(para);
                para.Contents = TsStringUtils.MakeString(word, cache.DefaultVernWs);
                para.StyleName = "Normal";
            }
        });

    private static BaselineToken Current(BaselineToken current) => current;

    private static AssessedWord Row(string word, string outcome) => new(word, outcome, []);

    private string ProjectWithExamples(params string[] words)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.SeedExamples(cache, words);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "gdr-evidence-root");
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        return path;
    }

    private static void InDatabase(string path, Action<MotifDatabase, BaselineToken> work)
    {
        var done = ProjectStoreCommand.Run<string>(path, MotifProductVersion.CurrentText, (database, project) =>
        {
            work(database, new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(done.Succeeded, done.Refusal?.Message);
    }

    private static void Record(string path, string id, CanonicalId? proposal, Func<BaselineToken, BaselineToken> measured,
        params AssessedWord[] rows) => Record(path, id, proposal, measured, rows, intentDigest: "intent");

    private static void Record(string path, string id, CanonicalId? proposal, Func<BaselineToken, BaselineToken> measured,
        AssessedWord[] rows, string intentDigest, string? parserKey = null) => InDatabase(path, (database, current) =>
    {
        string? invocationId = null;
        if (parserKey is not null)
        {
            invocationId = "inv-" + id;
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO AssessmentInvocations (InvocationId, EvidenceJson) VALUES ($inv, $json);";
            command.Parameters.AddWithValue("$inv", invocationId);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(new { ExecutableBytesSha256 = parserKey }));
            command.ExecuteNonQuery();
        }
        if (proposal is { } trialled && !new ProposalRepository(database).ListIds().Contains(trialled))
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(trialled, intentDigest, "{}", "proposed",
                null, null, null), TestActors.Person.Identity);
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            id, proposal, proposal is null ? null : intentDigest, "pangloss", AssessmentKind.Correctness.ToStoredKind(), "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("examples", [.. rows.Select(row => row.Word)]), "t", "1"),
            JsonSerializer.Serialize(measured(current), MotifJson.CreateOptions()), "o", "s", "g", "f", "p", 0,
            new AssessmentRecordMaterial.Words(rows)));
        if (invocationId is not null)
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Assessments SET InvocationId = $inv WHERE AssessmentId = $id;";
            command.Parameters.AddWithValue("$inv", invocationId);
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
    });

    private static IReadOnlyList<GdrSyncFinding> Check(string path)
    {
        var checkedGuide = GdrQuery.Check(new GdrCheckRequest(path, RunBlocks: false), TestActors.Person);
        Assert.True(checkedGuide.Succeeded, checkedGuide.Refusal?.Message);
        return checkedGuide.Value!.Findings
            .Where(finding => finding.Code.StartsWith("guide.example-", StringComparison.Ordinal)).ToArray();
    }
}
