using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.Commands.Review;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Assess;

/// <summary>Verifies Assess and Trial memory stays bounded across batch reading, reuse, and export.</summary>
[Collection(BudgetedWorkCollection.Name)]
public sealed class AssessTrialScaleBudgetTests(PristineProjectFixture pristine, ITestOutputHelper output)
    : IClassFixture<PristineProjectFixture>, IDisposable
{
    private const int WordCount = 20_000;
    private const long HeadroomBytes = 250L << 20;
    private readonly string _root = MachineScope.UniqueScratch("motif-assess-scale-");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task TwentyThousandWordAssessAndTrialPipelineStaysWithinTightMemoryBudget()
    {
        Directory.CreateDirectory(_root);
        var projectPath = Path.Combine(_root, "project", "synthetic.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        var managedRoot = Path.Combine(_root, "managed");
        Directory.CreateDirectory(managedRoot);

        string formGuid;
        string msaGuid;
        using (var cache = pristine.NewScratch())
        {
            var seeded = pristine.Seed;
            formGuid = seeded.FirstLexemeFormId.ToString("D");
            var form = cache.ServiceLocator.GetInstance<IMoFormRepository>().GetObject(seeded.FirstLexemeFormId);
            var entry = (ILexEntry)form.Owner;
            msaGuid = entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
            File.Copy(cache.ProjectId.Path, projectPath, overwrite: true);
            var wsSource = Path.Combine(Path.GetDirectoryName(cache.ProjectId.Path)!, "WritingSystemStore");
            var wsTarget = Path.Combine(Path.GetDirectoryName(projectPath)!, "WritingSystemStore");
            if (Directory.Exists(wsSource))
            {
                Directory.CreateDirectory(wsTarget);
                foreach (var ldml in Directory.GetFiles(wsSource, "*.ldml"))
                    File.Copy(ldml, Path.Combine(wsTarget, Path.GetFileName(ldml)), overwrite: true);
            }
        }

        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath, NoBackground: true), managedRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var fakeParser = FakeParser.Copy(Path.Combine(_root, "fake-pangloss"));
        var words = Enumerable.Range(0, WordCount).Select(i => $"w{i:D5}").ToArray();

        using var database = OpenDatabase(projectPath);
        var assessments = new AssessmentRepository(database);
        var store = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(managedRoot), database.FullPath);
        var invoker = new SyntheticStreamingBatchInvoker(words, formGuid, msaGuid, fakeParser);
        var assessor = new PanGlossAssessor(store, invoker);
        var coverageId = CanonicalId.Mint("assessment/").Value;
        var correctnessId = CanonicalId.Mint("assessment/").Value;
        var jobId = CanonicalId.Mint("job/").Value;
        string? baselineFwPath = baseline.Value!.FwDataPath;
        TrialReviewLedger? ledger = null;
        ReviewReportId? reportId = null;
        ReviewInputReference? reference = null;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var startHeap = GC.GetTotalMemory(true);
        long peakBytes = startHeap;

        using var peak = new HeapPeak();
        try
        {
            using var budget = new BudgetedWork(HeadroomBytes);
            using var scope = BaselineReadScope.Begin();
            using (var read = BaselineReadScope.Open(baselineFwPath))
            {
                _ = read.Cache.LangProject.Guid;
            }

            var produced = await assessor.ProduceAsync(
                new AssessmentScope.Words(words, [AssessmentKind.Coverage, AssessmentKind.Correctness],
                    TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
                Path.GetDirectoryName(baselineFwPath)!,
                CancellationToken.None);

            Assert.Equal(2, produced.Count);
            var batch = Assert.IsType<AssessmentRaw.Batch>(produced[0].Raw).Analysis;
            Assert.Equal(WordCount, batch.Words.Count);

            var scopeJson = ScopeCodec.Write(new StoredScope.Trial("assess", words,
                [AssessmentKind.Coverage, AssessmentKind.Correctness], TimeSpan.FromSeconds(1), ParserWorkLimit.Default));
            var scopeDigest = AssessmentMaterial.Digest(scopeJson);
            var baselineJson = JsonSerializer.Serialize(baseline.Value.Token, MotifJson.CreateOptions());
            var selection = SIL.Motif.Host.Corpus.Selection.Create("scale", words);
            var coverageRecord = AssessmentMaterial.ToWordRecord(produced[0], coverageId, null, null,
                assessor.Name, scopeJson, scopeDigest, baselineJson, new AssessmentSubject.Words(selection, "none", "1"));
            var correctnessRecord = AssessmentMaterial.ToWordRecord(produced[1], correctnessId, null, null,
                assessor.Name, scopeJson, scopeDigest, baselineJson, new AssessmentSubject.Words(selection, "none", "1"),
                coverageRecord.Words);

            assessments.RecordBatch([coverageRecord, correctnessRecord]);

            var budgetMap = AffectedRunner.BaselineBudgetOf(database, baseline.Value.Token, null);
            Assert.Equal(WordCount, budgetMap.Count);

            var scopeWords = new AssessmentScope.Words(words, [AssessmentKind.Coverage, AssessmentKind.Correctness],
                TimeSpan.FromSeconds(1), ParserWorkLimit.Default);
            var reuse = BeforeAssessmentReuse.Find(database, assessments, baseline.Value.Token, selection,
                scopeWords, BaselineReadScope.Open(baselineFwPath).Cache, fakeParser, CancellationToken.None);
            Assert.Equal(coverageId, reuse.AssessmentId);
            var partialReuse = BeforeAssessmentReuse.FindPartial(database, assessments, baseline.Value.Token,
                new AssessmentScope.Words(words.Take(250).ToArray(), [AssessmentKind.Coverage, AssessmentKind.Correctness],
                    TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
                BaselineReadScope.Open(baselineFwPath).Cache, fakeParser, CancellationToken.None);
            Assert.NotNull(partialReuse);
            Assert.Contains(coverageId, partialReuse.AssessmentIds);
            Assert.Equal(250, partialReuse.ServedWords.Count);

            var proposalId = CanonicalId.Mint("proposal/");
            var cases = words.Select((w, i) => new ReviewPlannedCase($"c/{i}", $"k/{i}", w, null, null, [], [])).ToArray();
            var frozen = new FrozenReviewInputs("project", proposalId.Value, "scope", "manifest", null, [], [], cases);
            reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(frozen, new Dictionary<string, byte[]>())
            {
                Baseline = baseline.Value.Token,
                BaselineFile = baselineFwPath,
            });

            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new { lexical = "1.0" },
                proposalId = proposalId.Value,
                operations = new[]
                {
                    new
                    {
                        operationId = CanonicalId.Mint().Value,
                        kind = "lexical/lexSense/setGloss",
                        target = CanonicalId.FromGuid(Guid.NewGuid()).Value,
                        after = new { ws = "en", text = "scale" },
                    },
                },
            });
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { coverageId },
                reviewAfter = new[] { new ReviewAfterPartition(null, cases.Select(c => c.CaseKey).ToArray(), [coverageId]) },
            }, MotifJson.CreateOptions());
            var revision = FrozenProposalRevision.Create(proposalJson);
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(
                proposalId, revision.IntentDigest, revision.ProposalJson, "proposed", null, null, null), "test");
            new JobRepository(database).Create(jobId, "project", "trial",
                JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference,
                    ReviewBaselines: [new ReviewBaselinePartition(null, cases.Select(c => c.CaseKey).ToArray(), [coverageId])]), MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc=UpdatedUtc, ResultJson=$res, TrialProposalId=$pid WHERE JobId=$id;";
                cmd.Parameters.AddWithValue("$res", resultJson);
                cmd.Parameters.AddWithValue("$pid", proposalId.Value);
                cmd.Parameters.AddWithValue("$id", jobId);
                cmd.ExecuteNonQuery();
            }
            var caseKeys = cases.Select(c => c.CaseKey).ToArray();
            var observations = TrialReviewEvidence.Observe(frozen, caseKeys, coverageRecord.Words!);
            var rawLedger = new TrialReviewLedger(jobId, reference, observations, observations, []);
            ledger = TrialReviewEvidence.FreezeLedgerReadings(rawLedger, frozen, baselineFwPath, null);
        }
        finally
        {
            peakBytes = peak.Peak;
            output.WriteLine($"WordCount={WordCount}, StartHeapMB={startHeap >> 20}, PeakHeapMB={peakBytes >> 20}, DeltaMB={(peakBytes - startHeap) >> 20}");
        }

        reportId = await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger);

        Assert.True(peakBytes - startHeap < HeadroomBytes,
            $"Peak heap growth {(peakBytes - startHeap) >> 20} MB exceeded {HeadroomBytes >> 20} MB budget.");
        Assert.Equal(assessments.WordSetOwnerOf(coverageId), assessments.WordSetOwnerOf(correctnessId));

        var loadedCoverage = assessments.Get(coverageId);
        var loadedCorrectness = assessments.Get(correctnessId);
        Assert.Equal(WordCount, loadedCoverage.Words!.Count);
        Assert.Equal(WordCount, loadedCorrectness.Words!.Count);
        Assert.Equal(loadedCoverage.Words[0].Word, loadedCorrectness.Words[0].Word);
        Assert.Equal(loadedCoverage.Words[^1].Word, loadedCorrectness.Words[^1].Word);
        Assert.NotNull(loadedCoverage.Words[0].Morphology?.Analyses[0].Signature);
        Assert.NotNull(loadedCoverage.Words[0].Morphology?.Analyses[0].MorphemeAcceptance);
        Assert.Equal(ledger!.After[0].Morphology!.Analyses[0].Signature!.Id,
            loadedCoverage.Words[0].Morphology!.Analyses[0].Signature!.Id);

        var manifest = new ReviewReportRepository(database).ReadManifest(reportId!.Value);
        Assert.NotNull(manifest);
        Assert.Equal(WordCount, manifest!.Provenance!.TotalSubmitted);
        Assert.False(Directory.Exists(MotifDataPaths.TrialExports(database.FullPath)));
    }

    [Fact]
    public void AssessCommandIncludeWordRowsFalseMatchesSummaryAndStoredRows()
    {
        Directory.CreateDirectory(_root);
        var projectA = CopySyntheticProject("proj-a");
        var projectB = CopySyntheticProject("proj-b");
        var managedA = Path.Combine(_root, "managed-a");
        var managedB = Path.Combine(_root, "managed-b");
        Directory.CreateDirectory(managedA);
        Directory.CreateDirectory(managedB);
        var fakeParser = FakeParser.Copy(Path.Combine(_root, "fake-pangloss-eq"));

        string formGuid;
        string msaGuid;
        using (var cache = pristine.NewScratch())
        {
            var seeded = pristine.Seed;
            formGuid = seeded.FirstLexemeFormId.ToString("D");
            var form = cache.ServiceLocator.GetInstance<IMoFormRepository>().GetObject(seeded.FirstLexemeFormId);
            var entry = (ILexEntry)form.Owner;
            msaGuid = entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
        }

        var words = Enumerable.Range(0, 64).Select(i => $"eqword{i:D3}").ToArray();
        var selection = new SelectionRequest(false, [], words, false, null);
        var invoker = new SyntheticStreamingBatchInvoker(words, formGuid, msaGuid, fakeParser);

        var storeA = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(managedA), OpenDatabase(projectA).FullPath);
        var storeB = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(managedB), OpenDatabase(projectB).FullPath);
        var outcomeA = AssessCommand.Run(new AssessRequest(projectA, selection), managedA,
            new PanGlossAssessor(storeA, invoker), invoker, null, CancellationToken.None, includeWordRows: true);
        var outcomeB = AssessCommand.Run(new AssessRequest(projectB, selection), managedB,
            new PanGlossAssessor(storeB, invoker), invoker, null, CancellationToken.None, includeWordRows: false);

        Assert.True(outcomeA.Succeeded, outcomeA.Refusal?.Message);
        Assert.True(outcomeB.Succeeded, outcomeB.Refusal?.Message);
        var responseA = outcomeA.Value!;
        var responseB = outcomeB.Value!;
        Assert.Equal(words.Length, responseA.Words.Count);
        Assert.Empty(responseB.Words);
        Assert.Equal(responseA.CompletionSummary, responseB.CompletionSummary);
        Assert.Equal(responseA.CorrectnessStatus, responseB.CorrectnessStatus);
        Assert.Equal(responseA.Measurements.Select(m => m.Kind), responseB.Measurements.Select(m => m.Kind));

        using var dbA = OpenDatabase(projectA);
        using var dbB = OpenDatabase(projectB);
        var repoA = new AssessmentRepository(dbA);
        var repoB = new AssessmentRepository(dbB);
        var covAId = responseA.Measurements.Single(m => m.Kind == "Coverage").AssessmentId;
        var corAId = responseA.Measurements.Single(m => m.Kind == "Correctness").AssessmentId;
        var covBId = responseB.Measurements.Single(m => m.Kind == "Coverage").AssessmentId;
        var corBId = responseB.Measurements.Single(m => m.Kind == "Correctness").AssessmentId;
        Assert.Equal(repoA.WordSetOwnerOf(covAId), repoA.WordSetOwnerOf(corAId));
        Assert.Equal(repoB.WordSetOwnerOf(covBId), repoB.WordSetOwnerOf(corBId));

        var covA = repoA.Get(covAId);
        var covB = repoB.Get(covBId);
        Assert.Equal(covA.Words!.Select(w => (w.Word, w.Outcome, w.Morphology?.Analyses.Count)),
            covB.Words!.Select(w => (w.Word, w.Outcome, w.Morphology?.Analyses.Count)));
    }

    [Fact]
    public void GuessedMorphWithPopulatedAcceptanceSkipsFreezeReloadAndKeepsAcceptance()
    {
        Directory.CreateDirectory(_root);
        var projectPath = CopySyntheticProject("proj-guessed");
        var managedRoot = Path.Combine(_root, "managed-guessed");
        Directory.CreateDirectory(managedRoot);
        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath, NoBackground: true), managedRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);

        using var database = OpenDatabase(projectPath);
        var formGuid = pristine.Seed.FirstLexemeFormId.ToString("D");
        var guessedId = Guid.NewGuid().ToString("D");
        var analysis = new ParseAnalysis(
            [new ParseMorph(formGuid, guessedId, null, null), new ParseMorph(null, null, null, "guess")])
        {
            Signature = null,
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked, ReadingAcceptance.Guessed],
        };
        var morphology = new ParseWordEvidence("pangloss.parse-analysis", 1, "takx", 2, false, false, false, [analysis], []);
        var row = new AssessedWord("takx", "analysed", []) { Morphology = morphology };

        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new { lexical = "1.0" },
            proposalId = proposalId.Value,
            operations = new[]
            {
                new
                {
                    operationId = CanonicalId.Mint().Value,
                    kind = "lexical/lexSense/setGloss",
                    target = CanonicalId.FromGuid(Guid.NewGuid()).Value,
                    after = new { ws = "en", text = "guess" },
                },
            },
        });
        var cases = new[] { new ReviewPlannedCase("c/0", "k/0", "takx", null, null, [], []) };
        var frozenInputs = new FrozenReviewInputs("project", proposalId.Value, "scope", "manifest", null, [], [], cases);
        var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(frozenInputs, new Dictionary<string, byte[]>())
        {
            Baseline = baseline.Value!.Token,
            BaselineFile = baseline.Value.FwDataPath,
        });
        var jobId = CanonicalId.Mint("job/").Value;
        var beforeObs = TrialReviewEvidence.Observe(frozenInputs, ["c/0"], [row]);
        var afterObs = TrialReviewEvidence.Observe(frozenInputs, ["c/0"], [row]);
        var ledger = new TrialReviewLedger(jobId, reference, beforeObs, afterObs, []);

        var frozenLedger = TrialReviewEvidence.FreezeLedgerReadings(ledger, frozenInputs, null, null);

        Assert.Null(frozenLedger.After[0].Morphology!.Analyses[0].Signature);
        Assert.Equal([ReadingAcceptance.LexiconBacked, ReadingAcceptance.Guessed],
            frozenLedger.Before[0].Morphology!.Analyses[0].MorphemeAcceptance!);
        Assert.Equal([ReadingAcceptance.LexiconBacked, ReadingAcceptance.Guessed],
            frozenLedger.After[0].Morphology!.Analyses[0].MorphemeAcceptance!);
    }

    private string CopySyntheticProject(string name)
    {
        var projectPath = Path.Combine(_root, name, "synthetic.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        using var cache = pristine.NewScratch();
        File.Copy(cache.ProjectId.Path, projectPath, overwrite: true);
        var wsSource = Path.Combine(Path.GetDirectoryName(cache.ProjectId.Path)!, "WritingSystemStore");
        var wsTarget = Path.Combine(Path.GetDirectoryName(projectPath)!, "WritingSystemStore");
        if (Directory.Exists(wsSource))
        {
            Directory.CreateDirectory(wsTarget);
            foreach (var ldml in Directory.GetFiles(wsSource, "*.ldml"))
                File.Copy(ldml, Path.Combine(wsTarget, Path.GetFileName(ldml)), overwrite: true);
        }
        return projectPath;
    }

    private static MotifDatabase OpenDatabase(string fwDataPath)
    {
        var project = new ProjectLocator(Path.GetFullPath(fwDataPath), Path.GetFileNameWithoutExtension(fwDataPath));
        return MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0));
    }

    internal sealed class SyntheticStreamingBatchInvoker(
        IReadOnlyList<string> words, string formGuid, string msaGuid, string executablePath,
        Func<int, int>? readingsOf = null) : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            var batch = Assert.IsType<PanGlossRequest.Batch>(request);
            var dir = batch.ArtifactDirectory!;
            Directory.CreateDirectory(dir);
            var sourcePath = Path.Combine(dir, "source.fwdata");
            File.Copy(batch.ProjectFilePath, sourcePath, overwrite: true);
            var wsSource = Path.Combine(Path.GetDirectoryName(batch.ProjectFilePath)!, "WritingSystemStore");
            if (Directory.Exists(wsSource))
            {
                var wsTarget = Path.Combine(dir, "WritingSystemStore");
                Directory.CreateDirectory(wsTarget);
                foreach (var ldml in Directory.GetFiles(wsSource, "*.ldml"))
                    File.Copy(ldml, Path.Combine(wsTarget, Path.GetFileName(ldml)), overwrite: true);
            }
            var wordsPath = Path.Combine(dir, "words.txt");
            File.WriteAllLines(wordsPath, words);
            var tsvPath = Path.Combine(dir, "out.tsv");
            var analysesPath = Path.Combine(dir, "analyses.jsonl");
            var stderrPath = Path.Combine(dir, "stderr.txt");
            File.WriteAllText(stderrPath, string.Empty);

            var morphJson = $$"""{"form":"{{formGuid}}","msa":"{{msaGuid}}","inflType":null,"guessedString":null}""";
            var analysisJson = $$"""{"morphs":[{{morphJson}},{{morphJson}},{{morphJson}}]}""";
            using (var tsvWriter = new StreamWriter(tsvPath, append: false, new UTF8Encoding(false)))
            using (var jsonlWriter = new StreamWriter(analysesPath, append: false, new UTF8Encoding(false)))
            {
                for (var i = 0; i < words.Count; i++)
                {
                    tsvWriter.WriteLine($"{i}\t{words[i]}\t2\tok\tsig-{i % 50}\t120");
                    var analyses = string.Join(',', Enumerable.Repeat(analysisJson, readingsOf?.Invoke(i) ?? 2));
                    jsonlWriter.WriteLine(
                        $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"index":{{i}},"word":"{{words[i]}}","elapsedMs":2,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{{analyses}}],"unavailable":[]}""");
                }
            }

            var outcome = (PanGlossOutcome.Completed)batch.Finish(dir, string.Empty, string.Empty, TimeSpan.FromMilliseconds(10), out _);
            var evidence = new BatchInvocationEvidence(
                Path.GetFileName(dir), sourcePath, BatchInvocationEvidence.DigestSource(sourcePath),
                BatchInvocationEvidence.DigestFile(executablePath), wordsPath, BatchInvocationEvidence.DigestFile(wordsPath),
                tsvPath, BatchInvocationEvidence.DigestFile(tsvPath), stderrPath, BatchInvocationEvidence.DigestFile(stderrPath),
                (int?)batch.PerWordLimit?.TotalMilliseconds, batch.PerWordParserWorkLimit ?? ParserWorkLimit.Default, batch.ThreadCount)
            {
                GrammarExportFormat = GrammarExportFormats.FwData,
                AnalysesPath = analysesPath,
                AnalysesSha256 = BatchInvocationEvidence.DigestFile(analysesPath),
                ExecutableVersion = SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.SourceTag[1..],
                ExecutablePath = executablePath,
            };
            return Task.FromResult<PanGlossOutcome>(outcome with { BatchEvidence = evidence });
        }
    }
}
