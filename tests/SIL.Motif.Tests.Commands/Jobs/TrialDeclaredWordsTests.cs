using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A declared word (--expect-loss, --expect-gold-doubled, --expect-capped, --expect-gain) always joins the Trial's measured set (#817).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialDeclaredWordsTests : IDisposable
{
    private readonly WalkthroughProject _project;

    public TrialDeclaredWordsTests(PristineProjectFixture pristine) => _project = new WalkthroughProject(pristine);

    public void Dispose() => _project.Dispose();

    [Fact]
    public void DeclaredWordsOutsideAWordsSampleAreMeasuredOnceAndNeverTrimmed()
    {
        var proposal = SIL.Motif.Commands.ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "declared", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", proposal.Value!.ProposalId,
            Words: [SeededProject.FirstForm])
        {
            ExpectedLosses = [SeededProject.SecondForm, SeededProject.FirstForm],
            ExpectedGoldDoubled = ["gold\tallowed"],
        };
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        var measured = new List<string>();
        TrialBaselines.EnqueueWithBaseline(request, (words, _, _, _, _, _) =>
        {
            measured.AddRange(words);
            return SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse>.Refused(new(
                SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget, "Stopped",
                new Dictionary<string, string> { ["wordsDone"] = "1" }));
        });
        Assert.Equal(1, measured.Count(word => word == SeededProject.FirstForm));
        Assert.Equal(1, measured.Count(word => word == SeededProject.SecondForm));
        Assert.Equal(1, measured.Count(word => word == "gold"));
    }

    [Fact]
    public void AGainTargetOutsideAWordsSampleIsMeasuredOnceAndNeverTrimmed()
    {
        var proposal = SIL.Motif.Commands.ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "gain-target", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", proposal.Value!.ProposalId,
            Words: [SeededProject.FirstForm])
        {
            ExpectedGain = [SeededProject.SecondForm, SeededProject.FirstForm, "target"],
        };
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        var measured = new List<string>();
        TrialBaselines.EnqueueWithBaseline(request, (words, _, _, _, _, _) =>
        {
            measured.AddRange(words);
            return SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse>.Refused(new(
                SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget, "Stopped",
                new Dictionary<string, string> { ["wordsDone"] = "1" }));
        });
        Assert.Equal(1, measured.Count(word => word == SeededProject.FirstForm));
        Assert.Equal(1, measured.Count(word => word == SeededProject.SecondForm));
        Assert.Equal(1, measured.Count(word => word == "target"));
    }

    [Fact]
    public void GainTargetsJoinTheDeclaredWordsAfterTheOtherDeclarations()
    {
        Assert.Equal(["cat", "gold", "won"], TrialDeclaredWords.Of(["cat"], ["gold\treason"], null, ["won", "cat"]));
    }

    [Fact]
    public void SuppliedBaselineAssessmentsThatDoNotHoldADeclaredWordRefuseTheTrial()
    {
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", "proposal/x", Words: [SeededProject.FirstForm],
            BaselineAssessmentIds: ["missing-assessment"]) { ExpectedLosses = ["declaredgamma"] };
        var refused = TrialBaselines.UnmeasuredDeclared(request);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.JobInvalidWords, refused!.Code);
        Assert.Contains("declaredgamma", refused.Message);
        Assert.Null(TrialBaselines.UnmeasuredDeclared(request with { ExpectedLosses = null }));
    }

    [Fact]
    public void ADeclaredWordAlreadyInTheSampleIsNotCountedTwice()
    {
        Assert.Equal(["cat", "dog", "gold"], TrialDeclaredWords.Of(["cat", "dog", "cat"], ["gold\treason", "dog\treason"]));
        Assert.Equal(["a", "cat", "dog"], TrialDeclaredWords.Merge(["a", "cat"], ["cat", "dog"]));
        Assert.Equal(["é", "dog"], TrialDeclaredWords.Merge(["é"], ["é", "dog"]));
    }

    [Fact]
    public void ThePopulationReportShowsTheDeclaredPart()
    {
        var population = WordPopulation.ForTrial(TrialWordScope.ChosenWords, workingSet: true, count: 12, declared: 3);
        Assert.Contains("declared (3)", population.Source);
        Assert.DoesNotContain("declared", WordPopulation.ForTrial(TrialWordScope.ChosenWords, true, 12).Source);
        Assert.Equal("default Selection + declared (3)", WordPopulation.ForTrial(TrialWordScope.DefaultSelection, false, 40, 3).Name);
    }

    [Fact]
    public async Task TwoTrialsWithDifferentDeclarationOnlyWordsReportEqualNumeratorsAndRequested()
    {
        var proposal = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "compare-declared", null), TestActors.Person);
        Assert.True(proposal.Succeeded, proposal.Refusal?.Message);
        var proposalId = proposal.Value!.ProposalId;
        var baseWords = new[] { SeededProject.FirstForm, SeededProject.SecondForm };
        var baseRequest = new EnqueueTrialRequest(_project.FwDataPath, "1.0", proposalId, Words: baseWords);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(baseRequest, _project.ManagedRoot).Succeeded);

        var project = new ProjectLocator(_project.FwDataPath, Path.GetFileNameWithoutExtension(_project.FwDataPath));
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = new Dictionary<string, string>(),
            proposalId,
            operations = Array.Empty<object>(),
        });
        var storedProposal = StoredProposalRevision.Content(database, proposalJson);

        async Task<ReportView> CaptureAndPublishAsync(string jobId, EnqueueTrialRequest request, HashSet<string> dropAfter,
            int expectedDeclaredOnly)
        {
            var captured = ReviewTrialCapture.Capture(request, baseWords, null);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var inputs = captured.Value!.ReviewSnapshot!;
            foreach (var word in TrialDeclaredWords.Of(request.ExpectedLosses, request.ExpectedGoldDoubled,
                         request.ExpectedCapped, request.ExpectedGain, request.ExpectedOpen, request.ExpectedLostReadings))
                Assert.Contains(word, captured.Value.Words!);
            Assert.Equal(expectedDeclaredOnly, inputs.Cases.Count(item => item.DeclaredOnly));
            Assert.All(inputs.Cases.Where(item => baseWords.Contains(item.Word)), item => Assert.False(item.DeclaredOnly));

            const string form = "11111111-1111-1111-1111-111111111111";
            const string msa = "33333333-3333-3333-3333-333333333333";
            var input = new TrialJobInput(storedProposal, null, ReviewInputs: captured.Value.ReviewInputs)
            {
                ExpectedGoldDoubled = captured.Value.ExpectedGoldDoubled?.ToArray(),
            };
            new JobRepository(database).RecordInterrupted(jobId, inputs.ProjectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "{}", "2026-01-01T00:00:00Z", JobStatus.Failed);
            TrialReviewObservation Observe(ReviewPlannedCase item, bool parses) => new(item.CaseKey, item.Word,
                parses ? "complete" : "no-analysis",
                new ParseWordEvidence("pangloss.parse-analysis", 0, item.Word, 0, false, false, false,
                    parses ? [new ParseAnalysis([new ParseMorph(form, msa, null, null)])] : [], []));
            var ledger = new TrialReviewLedger(jobId, captured.Value.ReviewInputs!,
                inputs.Cases.Select(item => Observe(item, true)).ToArray(),
                inputs.Cases.Select(item => Observe(item, !dropAfter.Contains(item.Word))).ToArray(), []);
            var reportId = await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
            return new ReviewReportRepository(database).ReadManifest(reportId)!.Summary;
        }

        var first = await CaptureAndPublishAsync("job/declared-first",
            baseRequest with { ExpectedGoldDoubled = ["onlyonea\tallowed", "onlyshared\tallowed"] }, [], 2);
        var second = await CaptureAndPublishAsync("job/declared-second",
            baseRequest with { ExpectedGoldDoubled = ["onlytwob\tallowed", "onlytwoc\tallowed", "onlyshared\tallowed"] }, ["onlytwoc"], 3);

        Assert.Equal(2, first.Summary.Wordforms.Requested);
        Assert.Equal(first.Summary.Wordforms.Requested, second.Summary.Wordforms.Requested);
        Assert.Equal(first.Summary.Wordforms.Before.Numerator, second.Summary.Wordforms.Before.Numerator);
        Assert.Equal(first.Summary.Wordforms.Before.Denominator, second.Summary.Wordforms.Before.Denominator);
        Assert.Equal(first.Summary.Wordforms.After.Numerator, second.Summary.Wordforms.After.Numerator);
        Assert.Equal(first.Summary.Wordforms.After.Denominator, second.Summary.Wordforms.After.Denominator);

        Assert.Equal(new DeclaredOnlySummary(2, 2, 2), first.Summary.Wordforms.DeclaredOnly);
        Assert.Equal(new DeclaredOnlySummary(3, 3, 2), second.Summary.Wordforms.DeclaredOnly);
        Assert.Equal(["onlyonea", "onlyshared"], first.Summary.Wordforms.UntrackedDeclaredWords);
        Assert.Equal(["onlyshared", "onlytwob", "onlytwoc"], second.Summary.Wordforms.UntrackedDeclaredWords);
        Assert.Contains("onlytwoc", second.Losses!.NewNoParseWords);
        Assert.Equal(TrialGateState.Loss, second.Gate!.State);

        var firstText = TrialReviewTextRenderer.Render(new AvailableTrialResult(first));
        var secondText = TrialReviewTextRenderer.Render(new AvailableTrialResult(second));
        Assert.Contains("2 more words only this Trial's declarations name, 2 parsed.", firstText);
        Assert.Contains("Warning: 2 declared words are in no kept word set and will drop out of later Trials: onlyonea, onlyshared", firstText);
        Assert.Contains("3 more words only this Trial's declarations name, 3 before, 2 after parsed.", secondText);
        Assert.Contains("Warning: 3 declared words are in no kept word set and will drop out of later Trials: onlyshared, onlytwob, onlytwoc", secondText);
    }

    [Fact]
    public async Task ANonProjectWordInBothAGateSetAndADeclarationFileIsNotDeclaredOnly()
    {
        const string sharedWord = "gateanddeclared";
        const string onlyDeclared = "onlydeclared";
        var gateSet = new ReviewCaptureSet("gate", "Gate", "held-out", "sha256:gate",
        [
            new SIL.Motif.Host.Config.ReviewWordSetMember("case-1", sharedWord, "en", null,
                new SIL.Motif.Host.Config.ReviewWordSetSource("gate.tsv", "1"), [], null, null),
        ]);
        var inputs = await ReviewInputCapture.CaptureAsync("proj", "proposal/x", null,
            [gateSet], ["gate"], [], [], [], [],
            explicitWords: [],
            declaredOnlyWords: new HashSet<string>(StringComparer.Ordinal) { sharedWord, onlyDeclared });

        Assert.All(inputs.Cases.Where(item => item.Word == sharedWord), item => Assert.False(item.DeclaredOnly));
        Assert.Contains(inputs.Cases, item => item.Word == sharedWord && item.Memberships.Count > 0);
        Assert.True(Assert.Single(inputs.Cases, item => item.Word == onlyDeclared).DeclaredOnly);
    }
}
