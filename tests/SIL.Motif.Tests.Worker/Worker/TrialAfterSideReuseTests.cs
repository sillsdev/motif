using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Worker;

/// <summary>A Trial run again after its process was killed reuses the words its changed grammar had parsed.</summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class TrialAfterSideReuseTests : IDisposable
{
    private readonly TrialJobHandlerTests _fixture;

    public TrialAfterSideReuseTests(PristineProjectFixture pristine, ITestOutputHelper output) =>
        _fixture = new TrialJobHandlerTests(pristine, output);

    public void Dispose() => _fixture.Dispose();

    [RealParserFact]
    public Task CandidatesRebuiltFromOneProposalImportToOneGrammarSnapshot() =>
        _fixture.AssertRebuiltCandidatesShareOneGrammarSnapshotAsync();

    [RealParserFact]
    public Task AKilledAfterParseResendsOnlyUnfinishedWordsWhenAnalysesArriveWithRowsAsInPanGloss1823() =>
        _fixture.AssertKilledTrialReusesCheckpointedAfterWordsAsync();
}
