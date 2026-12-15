using SIL.Motif.Host.Assess;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>
/// The seam itself, exercised against a fake Assessor rather than PanGloss: an Assessor declares which
/// kinds it can produce for a scope, and a request for one it did not declare is a refusal naming the kind
/// and the reason (ADR 0020 decision 1 and its amendment on Assessment kind) — pinned by
/// `AskingForAnUndeclaredKind_RefusesNamingTheKindAndTheReason`.
/// </summary>
public sealed class AssessorSeamTests
{
    private static AssessmentScope.Words Scope(params AssessmentKind[] collect) => new(
        words: ["motifa"], collect: collect, perWordLimit: TimeSpan.FromSeconds(1));

    [Fact]
    public async Task AnAssessorDeclaringTwoKinds_ProducesExactlyThose()
    {
        var assessor = new FakeAssessor("fake", [AssessmentKind.Coverage, AssessmentKind.Correctness]);

        var produced = await assessor.ProduceAsync(
            Scope(AssessmentKind.Coverage, AssessmentKind.Correctness), "unused", CancellationToken.None);

        Assert.Equal(
            new[] { AssessmentKind.Coverage, AssessmentKind.Correctness },
            produced.Select(p => p.Kind));
    }

    [Fact]
    public async Task AskingForAnUndeclaredKind_RefusesNamingTheKindAndTheReason()
    {
        var assessor = new FakeAssessor("fake", [AssessmentKind.Coverage, AssessmentKind.Correctness]);

        var failure = await Assert.ThrowsAsync<AssessorRefusalException>(() => assessor.ProduceAsync(
            Scope(AssessmentKind.Coverage, AssessmentKind.PhonologyExamples), "unused", CancellationToken.None));

        Assert.Equal(AssessmentKind.PhonologyExamples, failure.Kind);
        Assert.Contains("PhonologyExamples", failure.Message, StringComparison.Ordinal);
        Assert.Contains("not configured to declare", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusingOneKind_ProducesNoneOfTheOthers()
    {
        var assessor = new FakeAssessor("fake", [AssessmentKind.Coverage]);

        await Assert.ThrowsAsync<AssessorRefusalException>(() => assessor.ProduceAsync(
            Scope(AssessmentKind.Coverage, AssessmentKind.Correctness), "unused", CancellationToken.None));
    }

    [Fact]
    public async Task SupportedKindsAndProduceAsyncNeverDisagree()
    {
        var assessor = new FakeAssessor("fake", [AssessmentKind.Coverage, AssessmentKind.Correctness]);

        // Collecting exactly SupportedKinds must succeed, whatever a scope's Collect happens to be.
        var produced = await assessor.ProduceAsync(
            Scope(assessor.SupportedKinds.ToArray()), "unused", CancellationToken.None);
        Assert.Equal(assessor.SupportedKinds, produced.Select(p => p.Kind));

        // Collecting anything outside SupportedKinds must refuse — never silently filtered out.
        var outside = Enum.GetValues<AssessmentKind>().Except(assessor.SupportedKinds).First();
        await Assert.ThrowsAsync<AssessorRefusalException>(
            () => assessor.ProduceAsync(Scope(outside), "unused", CancellationToken.None));
    }
}
