using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class TrialRetirementEvidenceTests
{
    private const string Msa = "33333333-3333-3333-3333-333333333333";
    private const string FormA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string FormB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string FormG = "cccccccc-cccc-cccc-cccc-cccccccccccc";

    private static ParseAnalysis Reading(string form, ReadingAcceptance acceptance = ReadingAcceptance.LexiconBacked) =>
        new ReadingSignatureReader(null).Capture(new ParseAnalysis([new ParseMorph(form, Msa, null, null)]))
            with { MorphemeAcceptance = [acceptance] };

    private static ParseWordEvidence Evidence(string word, params ParseAnalysis[] readings) =>
        new("pangloss.parse-analysis", 0, word, 0, false, false, false, readings, []);

    private static ReviewCaseDelta Delta(string word, ParseWordEvidence? before, ParseWordEvidence? after,
        string caseKey = "case", IReadOnlyList<ReviewAssertion>? assertions = null)
    {
        return ReviewCaseClassifier.Compare(new ReviewCaseFacts(caseKey, "key-" + caseKey, word, "ws", before, after,
            assertions ?? [], []) { IdentityAvailable = true });
    }

    private static TrialRetirementEvidence Gather(string[] waived, params (ReviewCaseDelta Delta, ParseWordEvidence? Before, ParseWordEvidence? After)[] cases)
    {
        var evidence = new TrialRetirementEvidence(waived);
        foreach (var item in cases) evidence.Add(item.Delta, item.Before, item.After);
        return evidence;
    }

    private static (ReviewCaseDelta, ParseWordEvidence?, ParseWordEvidence?) Case(string word, ParseWordEvidence before,
        ParseWordEvidence after, string caseKey = "case", IReadOnlyList<ReviewAssertion>? assertions = null) =>
        (Delta(word, before, after, caseKey, assertions), before, after);

    private static AfterTrialLossDeclaration.Judgement Judge(string[] lines, TrialRetirementEvidence evidence) =>
        AfterTrialLossDeclaration.Judge(AfterTrialLossDeclaration.Parse(lines), evidence.Rows, evidence);

    private static IReadOnlyList<string> Excused(string[] lines, TrialRetirementEvidence evidence) => Judge(lines, evidence).Excused;

    [Fact]
    public void ABareWordDeclaredAfterTheTrialIsExcusedWhenItLostEveryReading()
    {
        var a = Reading(FormA);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a), Evidence("cat")));
        Assert.Equal(new[] { "cat" }, Excused(["cat"], evidence));
    }

    [Fact]
    public void ABareWordDeclaredAfterTheTrialIsNotExcusedWhenItStillParsesAfterLosingAReading()
    {
        var a = Reading(FormA);
        var b = Reading(FormB);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a, b), Evidence("cat", b)));
        Assert.Empty(Excused(["cat"], evidence));
    }

    [Fact]
    public void AWordAndAnalysisIdDeclaredAfterTheTrialExcusesAPartialLossOnlyWhenEveryLostReadingIsNamed()
    {
        var a = Reading(FormA);
        var b = Reading(FormB);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a, b), Evidence("cat", b)));
        Assert.Equal(new[] { "cat" }, Excused(["cat\t" + a.Signature!.Id], evidence));
        Assert.Empty(Excused(["cat\t" + b.Signature!.Id], evidence));
        Assert.Empty(Excused(["dog\t" + a.Signature!.Id], evidence));
    }

    [Fact]
    public void AfterTrialLossDeclarationsAcceptHeadersAndTrailingReasonColumns()
    {
        var a = Reading(FormA);
        var b = Reading(FormB);
        var evidence = Gather(["cat", "dog"],
            Case("cat", Evidence("cat", a, b), Evidence("cat", b)),
            Case("dog", Evidence("dog", a), Evidence("dog")));

        Assert.Equal(new[] { "cat" }, Excused(["cat\t" + a.Signature!.Id + "\tremoved affix"], evidence));
        Assert.Equal(new[] { "dog" }, Excused(["dog\t\treason only"], evidence));
        Assert.Equal(new[] { "dog" }, Excused(["word\treason", "dog\texpected loss"], evidence));
        Assert.Equal(new[] { "cat", "dog" }, Excused(["word\treadingIdentity\treason", "cat\t" + a.Signature!.Id + "\tpartial", "dog\t\tfull"], evidence));
    }

    [Fact]
    public void ATypoOrAnUnmeasuredLineRefusesOnlyItsOwnWordWithAReason()
    {
        var a = Reading(FormA);
        var evidence = Gather(["cat", "dog"], Case("cat", Evidence("cat", a), Evidence("cat")));
        var judged = Judge(["cat", "dog"], evidence);
        Assert.Equal(new[] { "cat" }, judged.Excused);
        Assert.StartsWith("dog\tnot-measured", Assert.Single(judged.Refused), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAnalysisIdThatWasNotLostIsRefusedWithItsReason()
    {
        var a = Reading(FormA);
        var b = Reading(FormB);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a, b), Evidence("cat", b)));
        var judged = Judge(["cat\t" + b.Signature!.Id], evidence);
        Assert.Empty(judged.Excused);
        Assert.Contains("analysis-id-not-lost", Assert.Single(judged.Refused), StringComparison.Ordinal);
    }

    [Fact]
    public void ABareWordIsNotExcusedWhenAnotherMeasuredCaseOfTheSpellingLostNothing()
    {
        var a = Reading(FormA);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a), Evidence("cat"), "lost"),
            Case("cat", Evidence("cat", a), Evidence("cat", a), "kept"));
        var judged = Judge(["cat"], evidence);
        Assert.Empty(judged.Excused);
        Assert.Contains("unaffected-cases", Assert.Single(judged.Refused), StringComparison.Ordinal);
        Assert.Equal(new[] { "cat" }, Excused(["cat\t" + a.Signature!.Id], evidence));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void CopiesOfAReadingOnOneSideRetireNothing(int before, int after)
    {
        var a = Reading(FormA);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", [.. Enumerable.Repeat(a, before)]),
            Evidence("cat", [.. Enumerable.Repeat(a, after)])));
        Assert.Empty(evidence.Rows);
        Assert.True(evidence.Attestation("sha256:r")!.Complete);
        Assert.Equal(0, evidence.Attestation("sha256:r")!.LostCopies);
    }

    [Fact]
    public void ALostReadingIsOneRowWithTheLexiconBackedRemainder()
    {
        var a = Reading(FormA);
        var b = Reading(FormB);
        var guessed = Reading(FormG, ReadingAcceptance.Guessed);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a, b, b), Evidence("cat", a, a, guessed)));
        var row = Assert.Single(evidence.Rows);
        Assert.Equal(b.Signature, row.Signature);
        Assert.Equal(b.Signature!.Id, row.ReadingIdentity);
        Assert.Equal("cat", row.Word);
        Assert.Equal(1, row.Count);
        Assert.Equal(1, row.RemainingReadingCount);
        Assert.Equal(1, evidence.Attestation("sha256:r")!.LostCopies);
        Assert.Equal(1, evidence.Attestation("sha256:r")!.RowCount);
    }

    [Fact]
    public void ACompleteWordLossNamesEveryLostReadingWithNothingRemaining()
    {
        var a = Reading(FormA);
        var b = Reading(FormB);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a, b), Evidence("cat")));
        Assert.Equal([0L, 0L], evidence.Rows.Select(row => row.RemainingReadingCount!.Value).ToArray());
        Assert.Equal(new[] { a.Signature!.Id, b.Signature!.Id }.Order(StringComparer.Ordinal),
            evidence.Rows.Select(row => row.ReadingIdentity));
        Assert.True(evidence.Attestation("sha256:r")!.Complete);
    }

    [Fact]
    public void OnlyWaivedWordsGetSignatureRowsAndWordsMatchByNormalizedKey()
    {
        var a = Reading(FormA);
        var evidence = Gather(["e\u0301"], Case("\u00e9", Evidence("\u00e9", a), Evidence("\u00e9")),
            Case("dog", Evidence("dog", a), Evidence("dog"), "dog-case"));
        Assert.Equal("\u00e9", Assert.Single(evidence.Rows).Word);
        Assert.Equal(["\u00e9"], evidence.Attestation("d")!.WaivedWords);
    }

    [Fact]
    public void ALostReadingMatchingAFrozenApprovalKeepsItsAssertionLinks()
    {
        var a = Reading(FormA);
        var assertion = new ReviewAssertion("assertion-1", "identity-1", new ApprovedMorphology(
            [new ApprovedMorph(FormA, Msa, null, [])]), ReferenceAuthority.Human, "actor", "rev", true, false, true, ["src"]);
        var row = Assert.Single(Gather(["cat"], Case("cat", Evidence("cat", a), Evidence("cat"), "case", [assertion])).Rows);
        Assert.True(row.Approved);
        Assert.Equal(["assertion-1"], row.AssertionIds);
    }

    [Fact]
    public void EveryMeasuredContextOfAWaivedWordContributesItsOwnRows()
    {
        var a = Reading(FormA);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a, Reading(FormB)), Evidence("cat", a), "one"),
            Case("cat", Evidence("cat", a), Evidence("cat"), "two"));
        Assert.Equal(["one", "two"], evidence.Rows.Select(row => row.CaseKey));
        var attestation = evidence.Attestation("sha256:r")!;
        Assert.Equal(2, attestation.CaseCount);
        Assert.Equal(2, attestation.LostCopies);
    }

    [Fact]
    public void AnUnfinishedSideOrAMissingWaivedWordLeavesTheAttestationIncomplete()
    {
        var a = Reading(FormA);
        var stopped = Evidence("cat", a) with { Capped = true };
        var unfinished = Gather(["cat"], Case("cat", Evidence("cat", a), stopped)).Attestation("sha256:r")!;
        Assert.False(unfinished.Complete);
        Assert.Contains("case-incomplete", unfinished.Limitations);
        var missing = Gather(["cat", "ghost"], Case("cat", Evidence("cat", a), Evidence("cat", a))).Attestation("sha256:r")!;
        Assert.False(missing.Complete);
        Assert.Contains("waived-word-not-measured", missing.Limitations);
    }

    [Fact]
    public void AnUnmeasuredDeclaredWordStaysListedWithItsReasonAndAMeasuredOneIsComplete()
    {
        var a = Reading(FormA);
        var attestation = Gather(["cat", "ghost"], Case("cat", Evidence("cat", a), Evidence("cat"))).Attestation("sha256:r")!;
        Assert.False(attestation.Complete);
        Assert.StartsWith("ghost\tnot-measured", Assert.Single(attestation.UnresolvedWords!), StringComparison.Ordinal);
        var whole = Gather(["cat"], Case("cat", Evidence("cat", a), Evidence("cat"))).Attestation("sha256:r")!;
        Assert.True(whole.Complete);
        Assert.Null(whole.UnresolvedWords);
    }

    [Fact]
    public void AReadingWithoutACapturedSignatureLeavesTheAttestationIncomplete()
    {
        var bare = new ParseAnalysis([new ParseMorph(FormA, Msa, null, null)]);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", bare), Evidence("cat")));
        Assert.Empty(evidence.Rows);
        var attestation = evidence.Attestation("sha256:r")!;
        Assert.False(attestation.Complete);
        Assert.Contains("reading-signature-unavailable", attestation.Limitations);
    }

    [Fact]
    public void NoWaivedWordsMeansNoAttestation()
    {
        var a = Reading(FormA);
        Assert.Null(Gather([], Case("cat", Evidence("cat", a), Evidence("cat"))).Attestation("sha256:r"));
    }

    [Fact]
    public void TheAttestationIsBoundToTheReportDigest()
    {
        var a = Reading(FormA);
        var evidence = Gather(["cat"], Case("cat", Evidence("cat", a), Evidence("cat")));
        Assert.Equal("sha256:one", evidence.Attestation("sha256:one")!.ReportDigest);
        Assert.Equal("sha256:two", evidence.Attestation("sha256:two")!.ReportDigest);
    }
}
