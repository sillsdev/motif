using System.Collections.Immutable;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>What publishing a Trial's report does follows the words the change touched, counted at two sizes.</summary>
public sealed class ReportPublishWorkTests
{
    private readonly record struct Counted(long Rows, long Statements, long ReadingsBuilt);

    [Fact]
    public async Task ALongerWordListAddsNoRowsStatementsOrReadingIdentities()
    {
        var small = await PublishAsync(words: 500, changed: 10);
        var large = await PublishAsync(words: 2_000, changed: 10);

        Assert.True(small.Rows == large.Rows && small.Statements == large.Statements,
            $"report-publish, 10 changed words: {small.Rows} rows and {small.Statements} statements in a list of 500, " +
            $"{large.Rows} rows and {large.Statements} statements in a list of 2,000; they must be equal. " +
            "Look in ReviewReportRepository.PublishAsync.");
        Assert.True(small.ReadingsBuilt == 0 && large.ReadingsBuilt == 0,
            $"report-publish, 10 changed words: {small.ReadingsBuilt} reading identities built in a list of 500 and " +
            $"{large.ReadingsBuilt} in a list of 2,000; comparing readings must build none. Look in LostReadingPairing.");
    }

    [Fact]
    public async Task MoreChangedWordsPrepareNoMoreStatements()
    {
        var ten = await PublishAsync(words: 500, changed: 10);
        var forty = await PublishAsync(words: 500, changed: 40);

        Assert.True(forty.Rows > ten.Rows, "The changed words must write detail rows.");
        Assert.True(ten.Statements == forty.Statements,
            $"report-publish: {ten.Statements} statements prepared for 10 changed words and {forty.Statements} for 40; " +
            "they must be equal. Look in ReviewReportRepository.PublishAsync.");
    }

    // Every changed word has two readings whose one feature value the change replaces.
    private static async Task<Counted> PublishAsync(int words, int changed)
    {
        var published = await SyntheticTrialPublish.RunAsync(words,
            i => [SyntheticTrialPublish.Featured(i, 1, 0), SyntheticTrialPublish.Featured(i, 2, 0)],
            i => i < changed ? [SyntheticTrialPublish.Featured(i, 1, 1), SyntheticTrialPublish.Featured(i, 2, 1)] : null);
        return new Counted(published.Work.Rows, published.Work.Statements, published.ReadingsBuilt);
    }
}
