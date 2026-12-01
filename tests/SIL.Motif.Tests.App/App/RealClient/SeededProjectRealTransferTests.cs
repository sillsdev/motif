using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.App.Walkthrough;
using Xunit;

namespace SIL.Motif.Tests.App.RealClient;

[Collection(LcmCacheTestCollection.Name)]
public sealed class SeededProjectRealTransferTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public async Task AssessmentRetainsItsResultWithoutChangingTheSavedProject()
    {
        using var project = new WalkthroughProject(pristine);
        var client = RealCommandClient.Create(project.ManagedRoot);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var expectedWords = new[] { SeededProject.FirstForm, SeededProject.SecondForm };
        var selection = new SelectionRequest(false, [], expectedWords, false, null);

        var assessed = await client.AssessAsync(new AssessRequest(project.FwDataPath, selection,
                PerWordLimitMs: 120_000, PerWordParserWorkLimit: new ParserWorkLimit(10_000_000_000)),
            new Progress<AssessmentProgress>(), timeout.Token);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var assessment = assessed.Value!;
        Assert.Equal(expectedWords.Order(StringComparer.Ordinal),
            assessment.Selection.Words.Order(StringComparer.Ordinal));
        Assert.Equal(expectedWords.Order(StringComparer.Ordinal),
            assessment.Words.Select(word => word.Word).Order(StringComparer.Ordinal));
        Assert.All(assessment.Words, word =>
        {
            Assert.Equal("analysed", word.Outcome);
            Assert.False(word.IsIncomplete, word.CompletionStatus);
            Assert.NotNull(word.Morphology);
            Assert.NotEmpty(word.Morphology!.Analyses);
        });
        Assert.NotEmpty(assessment.AssessmentIds);
        Assert.NotEmpty(WalkthroughStoreAssertions.ListInvocations(project.FwDataPath));

        Assert.Equal(project.SourceSha256, WalkthroughStoreAssertions.Sha256(project.FwDataPath));
    }
}
