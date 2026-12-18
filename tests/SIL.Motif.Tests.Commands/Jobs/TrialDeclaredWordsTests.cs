using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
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
                SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget, "Stopped"));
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
                SIL.Motif.Contract.Commands.RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget, "Stopped"));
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
}
