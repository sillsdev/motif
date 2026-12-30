using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using System.Collections;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ReviewTrialCaptureTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ADefaultSelectionTrialMeasuresItsDeclaredWordsBesideTheSelection()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-declared-default-").FullName;
        try
        {
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-declared", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId)
                { ExpectedLosses = ["declaredgamma"], ExpectedGoldDoubled = ["declareddelta\treason"] };
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(request);
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var captured = ReviewTrialCapture.Capture(frozen.Value!, null, null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.Contains("declaredgamma", captured.Value!.Words!);
            Assert.Contains("declareddelta", captured.Value.Words!);
            Assert.Equal(captured.Value.Words!.Count, captured.Value.Words.Distinct(StringComparer.Ordinal).Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ChangedDraftCannotQueueCapturedInputsOrPassTheAtomicInsertCheck()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-revision-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var repository = new ProposalRepository(database);
            AddWordChange(repository, "capturealpha");
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: ["capturealpha"]);
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(request);
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var words = SIL.Motif.Commands.JobCommands.ResolveTrialWords(frozen.Value!);
            Assert.True(words.Succeeded, words.Refusal?.Message);
            Assert.Equal("capturealpha", Assert.Single(words.Value!));
            var captured = ReviewTrialCapture.Capture(frozen.Value!, words.Value, null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.NotNull(captured.Value!.ReviewInputs);

            var original = repository.GetDraft("capture-revision");
            AddWordChange(repository, "capturebeta");

            var queued = SIL.Motif.Commands.JobCommands.EnqueueTrialAdmitted(captured.Value, null, null);
            Assert.False(queued.Succeeded);
            Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.TrialReviewInputUnavailable, queued.Refusal!.Code);
            Assert.Empty(Directory.GetFiles(database.FullPath + ".review-inputs", "*.json"));
            var atomic = SIL.Motif.Commands.JobCommands.QueueTrial(new JobRepository(database), original,
                SIL.Motif.Contract.Ids.CanonicalId.Mint("job/").Value,
                SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project), "{}", null);
            Assert.False(atomic.Succeeded);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void TrialExportRetainsAnExplicitWitnessAlreadyInAConfiguredSet()
    {
        const string alpha = "ÉAlpha";
        const string beta = "Beta";
        string path;
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                foreach (var word in new[] { alpha, beta })
                    factory.Create(TsStringUtils.MakeString(word, cache.DefaultVernWs));
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-witness-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            File.WriteAllText(ProjectConfigurationReader.PathFor(project),
                "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nselection = \"Gold words\"\n");
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            new NamedSelectionRepository(database).SetDefault("Gold words", [],
                [alpha.Normalize(System.Text.NormalizationForm.FormD), beta],
                new SelectionParsingLimits(SIL.Motif.Contract.Assess.ParserWorkLimit.Default,
                    SelectionTimeLimitMode.Estimated, null), null);
            AddWordChange(new ProposalRepository(database), "unrelated");

            (string? ReportDigest, JsonElement[] Rows, string InputDigest) Run(string list)
            {
                var wordsPath = Path.Combine(root, "words.txt");
                File.WriteAllText(wordsPath, list);
                var words = SIL.Motif.Commands.Assess.WordListFile.Resolve(null, wordsPath);
                Assert.True(words.Succeeded, words.Refusal?.Message);
                var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: words.Value);
                var job = TrialBaselines.EnqueueWithBaseline(request, (_, _, _, _, _, _) =>
                    SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse>.Refused(new(
                        SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget,
                        SIL.Motif.Contract.Responses.FailureReason.StoppedByBudget, "Stopped",
                        new Dictionary<string, string> { ["wordsDone"] = "1" })));
                Assert.True(job.Succeeded, job.Refusal?.Message);
                var rowsPath = Path.Combine(root, "rows-" + Guid.NewGuid().ToString("N")[..8] + ".jsonl");
                var exported = SIL.Motif.Commands.Review.TrialReportRowsExport.Write(
                    path,
                    new ReviewReadRequest("project", draft.Value.ProposalId, job.Value!.JobId),
                    rowsPath,
                    TestActors.Person);
                Assert.True(exported.Succeeded, exported.Refusal?.Message);
                Assert.NotNull(exported.Value!.ReportDigest);
                var witnessRows = File.ReadAllLines(rowsPath)
                    .Select(line => JsonDocument.Parse(line).RootElement)
                    .Where(item => item.GetProperty("kind").GetString() == "witness")
                    .Select(item => item.GetProperty("row").Clone())
                    .ToArray();
                var saved = new JobRepository(database).Get(job.Value.JobId)!;
                var input = TrialJobInput.Parse(saved.InputJson);
                var evidence = ReviewInputArtifacts.Read(database, input.ReviewInputs!);
                return (exported.Value.ReportDigest, witnessRows, evidence.Inputs.EvidenceManifestDigest);
            }

            var first = Run("  " + alpha + "\n\n" + alpha.Normalize(System.Text.NormalizationForm.FormD) + "\n");
            var second = Run(beta + "\n");
            Assert.Equal(first.Rows.Select(row => row.GetProperty("caseKey").GetString()),
                second.Rows.Select(row => row.GetProperty("caseKey").GetString()));
            Assert.NotEqual(first.InputDigest, second.InputDigest);
            Assert.NotEqual(first.ReportDigest, second.ReportDigest);
            foreach (var (run, explicitForm) in new[] { (first, alpha), (second, beta) })
            {
                var marked = Assert.Single(run.Rows, row => row.GetProperty("explicitInput").ValueKind != JsonValueKind.Null);
                Assert.Equal(explicitForm, marked.GetProperty("explicitInput").GetProperty("submittedForm").GetString());
                Assert.Equal(1, marked.GetProperty("explicitInput").GetProperty("ordinal").GetInt32());
                Assert.Equal("gold", Assert.Single(marked.GetProperty("memberships").EnumerateArray())
                    .GetProperty("setId").GetString());
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DeclaredGateWordSetsCannotBeSuppressedByReviewSetNone()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-declared-gate-").FullName;
        try
        {
            File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"),
                "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nselection = \"Gold words\"\n");
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            new NamedSelectionRepository(database).SetDefault("Gold words", [], ["goldword"],
                new SIL.Motif.Contract.Requests.SelectionParsingLimits(SIL.Motif.Contract.Assess.ParserWorkLimit.Default,
                    SIL.Motif.Contract.Requests.SelectionTimeLimitMode.Estimated, null), null);
            AddWordChange(new ProposalRepository(database), "gatealpha");
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId)
               );
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var captured = ReviewTrialCapture.Capture(frozen.Value!, ["gatealpha"], null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var inputs = ReviewInputArtifacts.Read(database, captured.Value!.ReviewInputs!).Inputs;
            Assert.Contains(inputs.Cases, item => item.Word == "goldword" && item.Memberships.Any(member => member.SetId == "gold"));
            Assert.DoesNotContain(inputs.OmittedSetIds, item => item == "gold");
            Assert.NotNull(inputs.DeclaredGate);
            Assert.NotEmpty(inputs.DeclaredGate.ScopeDigest);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ADeclaredGateSetNamingAMissingSelectionRefusesCapture()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-missing-gate-").FullName;
        try
        {
            File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"),
                "[gate]\nword-sets = [\"gold\"]\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nselection = \"Gold words\"\n");
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            AddWordChange(new ProposalRepository(database), "gatealpha");
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId));
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);

            var captured = ReviewTrialCapture.Capture(frozen.Value!, ["gatealpha"], null);

            Assert.False(captured.Succeeded);
            Assert.Contains("names a missing Selection", captured.Refusal!.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AConfiguredGainGateIsFrozenIntoTheCapturedInputsAndSurvivesTheArtifact()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-gain-gate-").FullName;
        try
        {
            File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"),
                "[gain-gate]\nmode = \"hold\"\nmin-attested-per-object = 3\n");
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            AddWordChange(new ProposalRepository(database), "gatealpha");
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId));
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var words = SIL.Motif.Commands.JobCommands.ResolveTrialWords(frozen.Value!);
            Assert.True(words.Succeeded, words.Refusal?.Message);
            var captured = ReviewTrialCapture.Capture(frozen.Value!, words.Value, null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var policy = new SIL.Motif.Contract.Review.GainGatePolicy(SIL.Motif.Contract.Review.GainGateMode.Hold, 3);
            var stored = ReviewInputArtifacts.Read(database, captured.Value!.ReviewInputs!);
            Assert.Equal(policy, stored.Inputs.GainGate);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AWordsTrialCountsATextAttestedGainAsAttestedAndAnInventedOneAsGenerated()
    {
        const string invented = "motifinvented";
        string path;
        string attested;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            attested = SeededProject.UnanalysedWordForm;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString(invented, cache.DefaultVernWs)));
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-attested-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            AddWordChange(new ProposalRepository(database), "unrelated");
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: [attested, invented]);
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(request);
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var words = SIL.Motif.Commands.JobCommands.ResolveTrialWords(frozen.Value!);
            Assert.True(words.Succeeded, words.Refusal?.Message);
            var captured = ReviewTrialCapture.Capture(frozen.Value!, words.Value, null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var reference = captured.Value!.ReviewInputs!;
            var inputs = ReviewInputArtifacts.Read(database, reference).Inputs;
            var attestedCase = Assert.Single(inputs.Cases, item => item.Word == attested);
            var inventedCase = Assert.Single(inputs.Cases, item => item.Word == invented);
            Assert.True(attestedCase.Attested);
            Assert.False(inventedCase.Attested);

            const string job = "job/attested-words";
            new JobRepository(database).RecordInterrupted(job, inputs.ProjectKey, "trial",
                JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(database, JsonSerializer.Serialize(new { contractVersions = new Dictionary<string, string>(),
                    proposalId = draft.Value.ProposalId, operations = Array.Empty<object>() })), null, ReviewInputs: reference), MotifJson.CreateOptions()),
                "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
            const string form = "11111111-1111-1111-1111-111111111111";
            const string msa = "33333333-3333-3333-3333-333333333333";
            TrialReviewObservation Observe(string key, string word, bool parses) => new(key, word, "complete",
                new ParseWordEvidence("pangloss.parse-analysis", 0, word, 0, false, false, false,
                    parses ? [new ParseAnalysis([new ParseMorph(form, msa, null, null)])] : [], []));
            var ledger = new TrialReviewLedger(job, reference,
                [Observe(attestedCase.CaseKey, attested, false), Observe(inventedCase.CaseKey, invented, false)],
                [Observe(attestedCase.CaseKey, attested, true), Observe(inventedCase.CaseKey, invented, true)], []);

            var id = await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(job), ledger);
            var gains = Assert.IsType<GainSummary>(new ReviewReportRepository(database).ReadManifest(id)!.Summary.Summary.Gains);
            Assert.True(gains.AttestedGained >= 1);
            Assert.True(gains.GeneratedGained >= 1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ATrialReportKeepsAnApprovedAnalysisThatADeclaredRetargetCarriesToAnotherAllomorph()
    {
        string path, word, bundle, retired, replacement;
        using (var cache = pristine.NewScratch())
        {
            var text = SeededProject.SeedText(cache, pristine.Seed);
            word = SeededProject.AnalysedWordForm;
            var services = cache.ServiceLocator;
            var morph = services.GetInstance<IWfiAnalysisRepository>().GetObject(text.ApprovedAnalysisId)
                .MorphBundlesOS[0];
            var entry = (ILexEntry)morph.MorphRA.Owner;
            IMoStemAllomorph other = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                other = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(other);
                other.Form.set_String(cache.DefaultVernWs, "replacement");
            });
            bundle = CanonicalId.FromGuid(morph.Guid).Value;
            (retired, replacement) = (morph.MorphRA.Guid.ToString("D"), other.Guid.ToString("D"));
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-retarget-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "capture-revision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            AddWordChange(new ProposalRepository(database), "unrelated");
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: [word]);
            var frozen = SIL.Motif.Commands.JobCommands.FreezeTrialProposal(request);
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var words = SIL.Motif.Commands.JobCommands.ResolveTrialWords(frozen.Value!);
            var captured = ReviewTrialCapture.Capture(frozen.Value!, words.Value, null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var reference = captured.Value!.ReviewInputs!;
            var inputs = ReviewInputArtifacts.Read(database, reference).Inputs;
            var planned = Assert.Single(inputs.Cases, item => item.Word == word);
            var approved = Assert.Single(planned.Assertions, assertion => assertion.Approved).Morphology!.Morphs;

            var retarget = new
            {
                operationId = CanonicalId.Mint("operation/").Value,
                kind = SIL.Motif.Runner.Operations.AllomorphRetargetOperationKinds.SetBundleMorph,
                target = bundle,
                after = new
                {
                    retiredForm = CanonicalId.FromGuid(Guid.Parse(retired)).Value,
                    replacement = CanonicalId.FromGuid(Guid.Parse(replacement)).Value,
                },
            };
            TrialReviewObservation Observe(string form) => new(planned.CaseKey, word, "complete",
                new ParseWordEvidence("pangloss.parse-analysis", 0, word, 0, false, false, false,
                    [new ParseAnalysis([.. approved.Select((morph, index) =>
                        new ParseMorph(index == 0 ? form : morph.Form, morph.Msa, morph.InflType, null))])], []));
            async Task<IReadOnlyList<ReviewFlagId>> Publish(string job, object[] operations)
            {
                new JobRepository(database).RecordInterrupted(job, inputs.ProjectKey, "trial",
                    JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(database, JsonSerializer.Serialize(new
                    {
                        contractVersions = operations.Length == 0
                            ? new Dictionary<string, string>() : new Dictionary<string, string> { ["analysis"] = "1.0" },
                        proposalId = draft.Value.ProposalId, operations,
                    })), null, ReviewInputs: reference), MotifJson.CreateOptions()),
                    "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
                var ledger = new TrialReviewLedger(job, reference, [Observe(retired)], [Observe(replacement)], []);
                var id = await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(job), ledger);
                return [.. new ReviewReportRepository(database).ReadManifest(id)!.Summary.Summary.Flags.Select(flag => flag.Id)];
            }

            Assert.Contains(ReviewFlagId.ConfirmedReadingsLost, await Publish("job/undeclared", []));
            Assert.DoesNotContain(await Publish("job/retargeted", [retarget]),
                flag => flag is ReviewFlagId.ConfirmedReadingsLost or ReviewFlagId.NewWordFailures);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void AddWordChange(ProposalRepository repository, string word)
    {
        var id = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var draft = System.Text.Json.Nodes.JsonNode.Parse(repository.GetDraft("capture-revision").ProposalJson!)!.AsObject();
        draft["contractVersions"]!["analysis"] = "1.0";
        draft["operations"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
        {
            ["operationId"] = SIL.Motif.Contract.Ids.CanonicalId.Mint().Value,
            ["kind"] = "analysis/wfiWordform/setSpellingStatus",
            ["target"] = id,
            ["after"] = new System.Text.Json.Nodes.JsonObject { ["value"] = 2 },
            ["extensions"] = new System.Text.Json.Nodes.JsonObject
            {
                ["changeFit"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["wordformId"] = id,
                    ["wordformForm"] = word,
                    ["baselineToken"] = "captured-baseline",
                },
            },
        });
        repository.SaveDraft("capture-revision", draft.ToJsonString());
    }

    [Fact]
    public async Task SharedInputsRemainUntilTheLastTrialIsDiscarded()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-retention-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "retention", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: ["word"]);
            var first = SIL.Motif.Commands.JobCommands.EnqueueTrial(request);
            var second = SIL.Motif.Commands.JobCommands.EnqueueTrial(request);
            Assert.True(first.Succeeded, first.Refusal?.Message);
            Assert.True(second.Succeeded, second.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var directory = database.FullPath + ".review-inputs";
            var inputPath = Assert.Single(Directory.GetFiles(directory, "*.json"));
            var artifact = ReviewInputArtifacts.Read(database, new(Path.GetFileNameWithoutExtension(inputPath)));
            var jobs = new JobRepository(database);
            jobs.CancelActive(first.Value!.JobId);
            jobs.DeleteArchived(first.Value.JobId);
            ReviewInputArtifacts.Sweep(database);
            Assert.Single(Directory.GetFiles(directory, "*.json"));
            jobs.CancelActive(second.Value!.JobId);
            var discarded = SIL.Motif.Commands.ProposalCommands.DiscardDraft(new(path, "1.0", "retention"), TestActors.Person);
            Assert.True(discarded.Succeeded, discarded.Refusal?.Message);
            Assert.Empty(Directory.GetFiles(directory, "*.json"));

            using var lease = ReviewInputArtifacts.Acquire(database.FullPath);
            ReviewInputArtifacts.Store(database, artifact);
            ReviewInputArtifacts.TrySweep(database);
            Assert.Single(Directory.GetFiles(directory, "*.json"));
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var hook = ReviewInputArtifacts.WaitAttemptHook.Set(() => waiting.TrySetResult());
            var sweep = Task.Run(() => ReviewInputArtifacts.Sweep(database));
            await Wait.Bound(waiting.Task, "the sweep attempted the held lock and began waiting");
            Assert.False(sweep.IsCompleted);
            Assert.Single(Directory.GetFiles(directory, "*.json"));
            lease.Dispose();
            await Wait.Bound(sweep, "the sweep completed after the lock was released");
            Assert.Empty(Directory.GetFiles(directory, "*.json"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DecisionReleasesInputsAfterAnActiveTrialStops()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-decision-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "decision", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var queued = SIL.Motif.Commands.JobCommands.EnqueueTrial(new(path, "1.0", draft.Value!.ProposalId, Words: ["word"]));
            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var directory = database.FullPath + ".review-inputs";
            new ProposalRepository(database).SetStatus(SIL.Motif.Contract.Ids.CanonicalId.Parse(draft.Value.ProposalId),
                "rejected", null);
            Assert.Single(Directory.GetFiles(directory, "*.json"));
            var cancelled = SIL.Motif.Commands.JobCommands.Cancel(new(path, queued.Value!.JobId, "1.0"));
            Assert.True(cancelled.Succeeded, cancelled.Refusal?.Message);
            Assert.Empty(Directory.GetFiles(directory, "*.json"));
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM ReviewReports WHERE TrialJobId=$job";
            command.Parameters.AddWithValue("$job", queued.Value.JobId);
            Assert.Equal(1L, (long)command.ExecuteScalar()!);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CaptureUsesTheConfiguredManifestAndKeepsItsBytes()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-capture-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            var manifestPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "review-members.jsonl");
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
                "{\"caseId\":\"case\",\"word\":\"control\",\"writingSystemId\":\"qaa\"," +
                "\"source\":{\"citation\":\"source\"},\"expectationRefs\":[]}\n");
            File.WriteAllBytes(manifestPath, bytes);
            File.WriteAllText(ProjectConfigurationReader.PathFor(project),
                "[gate]\nword-sets = [\"control\"]\n[[review-word-set]]\nid = \"control\"\nname = \"Controls\"\nrole = \"reference\"\nmanifest = \"review-members.jsonl\"\n");

            var captured = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"]),
                ["touched"], null);

            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.Equal(new[] { "control", "touched" }, captured.Value!.Words!.Order().ToArray());
            Assert.NotNull(captured.Value.ReviewInputs);
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var artifact = ReviewInputArtifacts.Read(database, captured.Value.ReviewInputs!);
            Assert.Equal(bytes, artifact.Sources["control"]);
            File.WriteAllText(manifestPath, "changed");
            Assert.Equal(bytes, ReviewInputArtifacts.Read(database, captured.Value.ReviewInputs!).Sources["control"]);
            File.Delete(ProjectConfigurationReader.PathFor(project));
            var noSets = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"]),
                ["touched"], null);
            Assert.True(noSets.Succeeded, noSets.Refusal?.Message);
            var emptyCapture = ReviewInputArtifacts.Read(database, Assert.IsType<ReviewInputReference>(noSets.Value!.ReviewInputs));
            Assert.Empty(emptyCapture.Inputs.Sets);
            Assert.Equal("touched", Assert.Single(emptyCapture.Inputs.Cases).Word);
            var probes = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"],
                NegativeWords: ["probe"]), ["touched"], null);
            Assert.True(probes.Succeeded, probes.Refusal?.Message);
            var probeCapture = ReviewInputArtifacts.Read(database, Assert.IsType<ReviewInputReference>(probes.Value!.ReviewInputs));
            var probe = Assert.Single(probeCapture.Inputs.Cases, item => item.Word == "probe");
            Assert.Empty(probe.Assertions);
            Assert.Equal("Inline negative probes", Assert.Single(probeCapture.Inputs.Sets).Name);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AnAffectedTrialAlsoCapturesTheDeclaredGateWordsAndRecordsHowManyItAdded()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-affected-gate-").FullName;
        try
        {
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root).Succeeded);
            var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "review-members.jsonl"),
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
                "{\"caseId\":\"case-1\",\"word\":\"control\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"source\"},\"expectationRefs\":[]}\n" +
                "{\"caseId\":\"case-2\",\"word\":\"touched\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"source\"},\"expectationRefs\":[]}\n");
            File.WriteAllText(ProjectConfigurationReader.PathFor(project),
                "[gate]\nword-sets = [\"control\"]\n[[review-word-set]]\nid = \"control\"\nname = \"Controls\"\nrole = \"reference\"\nmanifest = \"review-members.jsonl\"\n");
            var affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 10, "sha256:x", null, [],
                new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("none needed", 0));

            var captured = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"]) { Affected = affected },
                ["touched"], null);

            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.Equal(new[] { "control", "touched" }, captured.Value!.Words!.Order().ToArray());
            Assert.Equal(1, captured.Value.Affected!.GateWords);
            Assert.Equal(1, captured.Value.Affected.Count);
            Assert.NotNull(captured.Value.ReviewSnapshot!.DeclaredGate);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AnAffectedTrialIgnoresReviewSetsWhenNoGateWordSetsAreDeclared()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-affected-nongate-").FullName;
        try
        {
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root).Succeeded);
            var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            File.WriteAllText(ProjectConfigurationReader.PathFor(project),
                "[[review-word-set]]\nid = \"control\"\nname = \"Controls\"\nrole = \"reference\"\nmanifest = \"missing-manifest.jsonl\"\n");
            var affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 10, "sha256:x", null, [],
                new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("none needed", 0));

            var captured = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"]) { Affected = affected },
                ["touched"], null);

            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.Equal(new[] { "touched" }, captured.Value!.Words);
            Assert.Equal(0, captured.Value.Affected!.GateWords);
            Assert.Empty(captured.Value.ReviewSnapshot!.Sets);
            Assert.Null(captured.Value.ReviewSnapshot.DeclaredGate);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AnAffectedTrialMeasuresOnlyListedGateWordSetsAndIgnoresUnlistedReviewSets()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-affected-unlisted-").FullName;
        try
        {
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root).Succeeded);
            var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            var dir = Path.GetDirectoryName(projectPath)!;
            File.WriteAllText(Path.Combine(dir, "listed-members.jsonl"),
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
                "{\"caseId\":\"case-1\",\"word\":\"listedword\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"source\"},\"expectationRefs\":[]}\n");
            File.WriteAllText(Path.Combine(dir, "unlisted-members.jsonl"),
                "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}\n" +
                "{\"caseId\":\"case-2\",\"word\":\"unlistedword\",\"writingSystemId\":\"qaa\",\"source\":{\"citation\":\"source\"},\"expectationRefs\":[],\"token\":{\"occurrenceId\":\"occ-1\",\"textId\":\"text-1\",\"position\":0,\"weight\":1}}\n");
            File.WriteAllText(ProjectConfigurationReader.PathFor(project),
                "[gate]\nword-sets = [\"listed\"]\n" +
                "[[review-word-set]]\nid = \"listed\"\nname = \"Listed\"\nrole = \"reference\"\nmanifest = \"listed-members.jsonl\"\n" +
                "[[review-word-set]]\nid = \"unlisted\"\nname = \"Unlisted\"\nrole = \"sampled-tokens\"\nmanifest = \"unlisted-members.jsonl\"\n");
            var affected = new TrialAffected("affected", TrialUniverse.Affected, 1, 10, "sha256:x", null, [],
                new TrialAffectedMarks(0, 0, 0), new TrialAffectedScreen("none needed", 0));

            var captured = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"]) { Affected = affected },
                ["touched"], null);

            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            Assert.Equal(new[] { "listedword", "touched" }, captured.Value!.Words!.Order().ToArray());
            Assert.Equal(1, captured.Value.Affected!.GateWords);
            Assert.Equal("listed", Assert.Single(captured.Value.ReviewSnapshot!.Sets).Id);
            Assert.Empty(captured.Value.ReviewSnapshot.OmittedSetIds);
            Assert.Equal(["unlisted"], captured.Value.ReviewSnapshot.UnlistedWordSets);
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            Assert.Equal(["unlisted"], ReviewInputArtifacts.Read(database, captured.Value.ReviewInputs!).Inputs.UnlistedWordSets);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SuppliedBeforeAssessmentIdsAreCarriedAsServed()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-supplied-").FullName;
        try
        {
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath), root).Succeeded);
            var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            var first = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"])
               , ["touched"], null);
            Assert.True(first.Succeeded, first.Refusal?.Message);
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var artifact = ReviewInputArtifacts.Read(database, first.Value!.ReviewInputs!);
            var beforeId = SIL.Motif.Contract.Ids.CanonicalId.Mint("assessment/").Value;
            var invocation = new BatchInvocationEvidence("supplied-before", projectPath, "sha256:source",
                BatchInvocationEvidence.DigestFile(FakeParser.ExecutablePath), "words", "sha256:words", "tsv", "sha256:tsv",
                "err", "sha256:err", null, ParserWorkLimit.Default, 1);
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                AssessmentId: beforeId, ProposalId: null, ProposalIntentDigest: null,
                Assessor: "pangloss", Kind: "Correctness",
                ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                ScopeDigest: "scope",
                Subject: new AssessmentSubject.Words(Selection.Create("test", ["touched"]), "none", "1"),
                BaselineToken: JsonSerializer.Serialize(artifact.Baseline, MotifJson.CreateOptions()),
                OutcomeDigest: "outcome", SemanticDigest: "semantic", GrammarSourceSha256: "grammar",
                ModelFingerprint: "model", Pipeline: "pipeline", DiagnosticCount: 0,
                Material: new AssessmentRecordMaterial.Words([CorrectnessFixture.Word("touched", true)])
                    { Invocation = invocation }));

            var supplied = ReviewTrialCapture.Capture(new EnqueueTrialRequest(projectPath, "1.0", "proposal", Words: ["touched"],
                BaselineAssessmentIds: [beforeId]), ["touched"], null);

            Assert.True(supplied.Succeeded, supplied.Refusal?.Message);
            var partition = Assert.Single(supplied.Value!.ReviewBaselines!);
            Assert.Equal([beforeId], partition.AssessmentIds);
            Assert.Equal([beforeId], partition.ServedAssessmentIds);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void WithReviewInputLeaseProtectsCapturedArtifactAndCatalogFromSweepAndPruneBeforeCreateTrial()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-inflight-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = SIL.Motif.Commands.ProposalCommands.New(new(path, "1.0", "inflight", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: ["word"]);
            string? capturedFile = null;
            string? catalogFile = null;
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));

            var outcome = SIL.Motif.Commands.JobCommands.WithReviewInputLease(request, (leased, onPinned) =>
            {
                var captured = ReviewTrialCapture.Capture(leased, ["word"], null, onPinned);
                Assert.True(captured.Succeeded, captured.Refusal?.Message);
                var reference = captured.Value!.ReviewInputs!;
                using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                    MotifSchema.CurrentSchema, new Version(1, 0));
                var directory = MotifDataPaths.ReviewInputs(database.FullPath);
                capturedFile = Path.Combine(directory, reference.Sha256 + ".json");
                catalogFile = Assert.Single(Directory.GetFiles(
                    ReviewInputCatalog.DirectoryFor(directory), "*" + ReviewInputCatalog.FileExtension));

                ReviewInputArtifacts.TrySweep(database);
                Assert.True(File.Exists(capturedFile));
                Assert.True(File.Exists(catalogFile));

                using (var parseLease = ProjectParseLease.TryAcquire(database)!)
                {
                    var pruned = StorePruneCommand.RunHeld(database, project, parseLease,
                        AssessmentRetention.StandaloneRetainedPerKind, root);
                    Assert.True(pruned.Succeeded, pruned.Refusal?.Message);
                }
                Assert.True(File.Exists(capturedFile));
                Assert.True(File.Exists(catalogFile));
                Assert.Equal(baseline.Value!.Token, ReviewInputArtifacts.Read(database, reference).Baseline);
                return SIL.Motif.Contract.Commands.CommandOutcome<JobEnqueuedResponse>.Refused(
                    new SIL.Motif.Contract.Commands.Refusal("test.abort", SIL.Motif.Contract.Responses.FailureReason.Refused, "abort before CreateTrial"));
            });

            Assert.False(outcome.Succeeded);
            Assert.False(File.Exists(capturedFile!));
            Assert.False(File.Exists(catalogFile!));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ZeroWordZeroCaseReviewTrialDoesNotRecordBeforeStopCode()
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-review-empty-").FullName;
        try
        {
            var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
            Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
            var draft = ProposalCommands.New(new(path, "1.0", "empty-review", null), TestActors.Person);
            Assert.True(draft.Succeeded, draft.Refusal?.Message);
            var request = new EnqueueTrialRequest(path, "1.0", draft.Value!.ProposalId, Words: []);

            var queued = TrialBaselines.EnqueueWithBaseline(request, (_, _, _, _, _, _) =>
                SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse>.Refused(
                    new("selection.default-missing", FailureReason.Refused, "No default selection.")));

            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
            using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var saved = new JobRepository(database).Get(queued.Value!.JobId)!;
            var input = TrialJobInput.Parse(saved.InputJson);
            Assert.NotNull(input.ReviewInputs);
            Assert.Null(input.ReviewBeforeStopCode);
            var ledger = TrialReviewEvidence.BuildFromStore(database, saved.JobId);
            Assert.NotNull(ledger);
            Assert.Empty(ledger!.Interruptions);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
