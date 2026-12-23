using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>An approved analysis survives a retirement only through the replacements the Proposal declares.</summary>
public sealed class DeclaredRetargetTests
{
    private const string Stem = "11111111-1111-1111-1111-111111111111";
    private const string Retired = "33333333-3333-3333-3333-333333333333";
    private const string Replacement = "44444444-4444-4444-4444-444444444444";
    private const string Other = "55555555-5555-5555-5555-555555555555";
    private const string Msa = "22222222-2222-2222-2222-222222222222";

    private static readonly CanonicalId Analysis = CanonicalId.Mint();
    private static readonly CanonicalId StemBundle = CanonicalId.Mint();
    private static readonly CanonicalId SuffixBundle = CanonicalId.Mint();

    private static ApprovedMorphology Reading(string writingSystem, string stem, string suffix, string msa = Msa) =>
        new([new(stem, Msa, null, ["tub"]), new(suffix, msa, null, ["ta"])])
        {
            SourceAnalysisId = Analysis.Value,
            SourceWordformGuid = Stem,
            WritingSystem = writingSystem,
        };

    private static AssessedWord Word(ApprovedMorphology expected, params string[] parsed)
    {
        var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "tubta", 1, false, false, false,
            [new ParseAnalysis([.. parsed.Select(form => new ParseMorph(form, Msa, null, null))])], []);
        return new AssessedWord("tubta", "analysed", [])
        {
            Morphology = evidence,
            Correctness = MorphologyCorrectness.Compare(evidence, [expected]),
        };
    }

    private static OperationEnvelope Retarget(string replacement) => new(CanonicalId.Mint(),
        AllomorphRetargetOperationKinds.SetBundleMorph, target: SuffixBundle,
        after: JsonSerializer.SerializeToElement(new
        {
            retiredForm = CanonicalId.FromGuid(Guid.Parse(Retired)).Value,
            replacement = CanonicalId.FromGuid(Guid.Parse(replacement)).Value,
        }));

    private static bool Lost(string writingSystem, AssessedWord after, params OperationEnvelope[] operations)
    {
        var retargets = ProposalRetargets.From(operations, bundle => bundle == SuffixBundle
            ? new ProposalRetargets.BundlePlace(Analysis, 1, [StemBundle, SuffixBundle])
            : null);
        var before = Word(Reading(writingSystem, Stem, Retired), Stem, Retired);
        var previous = new CorrectnessAssessment("previous", "pangloss", "none", "1",
            new StoredScope.Trial("all", Array.Empty<string>(), Array.Empty<AssessmentKind>(), TimeSpan.FromSeconds(1),
                SIL.Motif.Contract.Assess.ParserWorkLimit.Default),
            Selection.Create("test", ["tubta"]), "sha256:" + new string('a', 64), [before]);
        return RegressionChecker.Check(previous, previous with { AssessmentId = "candidate", Words = [after] },
            retargets)!.LostAnalyses.Count > 0;
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("es")]
    public void ADeclaredRetargetTheParseProducesKeepsTheApprovedAnalysis(string writingSystem) =>
        Assert.False(Lost(writingSystem, Word(Reading(writingSystem, Stem, Replacement), Stem, Replacement),
            Retarget(Replacement)));

    [Theory]
    [InlineData("fr")]
    [InlineData("es")]
    public void ARetargetedReadingTheParseDoesNotProduceIsLost(string writingSystem) =>
        Assert.True(Lost(writingSystem, Word(Reading(writingSystem, Stem, Replacement), Stem, Other),
            Retarget(Replacement)));

    [Theory]
    [InlineData("fr", "sense")]
    [InlineData("es", "sense")]
    [InlineData("fr", "category")]
    [InlineData("es", "category")]
    public void AnAnalysisAnotherOperationAlsoEditsIsLost(string writingSystem, string edit)
    {
        var other = new OperationEnvelope(CanonicalId.Mint(),
            edit == "sense" ? "analysis/wfiMorphBundle/setSense" : "analysis/wfiAnalysis/setCategory",
            target: edit == "sense" ? StemBundle : Analysis,
            after: JsonSerializer.SerializeToElement(new { value = CanonicalId.Mint().Value }));

        Assert.True(Lost(writingSystem, Word(Reading(writingSystem, Stem, Replacement), Stem, Replacement),
            Retarget(Replacement), other));
    }

    [Theory]
    [InlineData("fr", Other, Msa)]
    [InlineData("es", Other, Msa)]
    [InlineData("fr", Stem, Other)]
    [InlineData("es", Stem, Other)]
    public void AnAnalysisWithAnotherMorphChangedIsLost(string writingSystem, string stem, string suffixMsa) =>
        Assert.True(Lost(writingSystem, Word(Reading(writingSystem, stem, Replacement, suffixMsa), stem, Replacement),
            Retarget(Replacement)));

    [Theory]
    [InlineData("fr")]
    [InlineData("es")]
    public void AnAllomorphChangedWithoutADeclaredRetargetIsLost(string writingSystem)
    {
        var after = Word(Reading(writingSystem, Stem, Replacement), Stem, Replacement);

        Assert.True(Lost(writingSystem, after));
        Assert.True(Lost(writingSystem, after, Retarget(Other)));
    }
}
