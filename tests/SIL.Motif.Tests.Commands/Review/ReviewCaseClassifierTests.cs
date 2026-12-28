using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class ReviewCaseClassifierTests
{
    private const string Form1 = "11111111-1111-1111-1111-111111111111";
    private const string Form2 = "22222222-2222-2222-2222-222222222222";
    private const string Msa = "33333333-3333-3333-3333-333333333333";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CanonicalReadingChangesWhenOnlyTheSenseOrFeatureValueChanges(bool changeSense)
    {
        var facts = Facts([Form1], [Form1], []);
        var firstId = CanonicalId.FromGuid(Guid.Parse(Form1)).Value;
        var secondId = CanonicalId.FromGuid(Guid.Parse(Form2)).Value;
        var msaId = CanonicalId.FromGuid(Guid.Parse(Msa)).Value;
        var feature = new ReadingFeatureValue(ReadingFeatureRole.Stem, [msaId], [firstId]);
        var morph = new ReadingMorpheme(firstId, firstId, [], ReadingSenseStatus.Resolved,
            msaId, firstId, null, true, null, [feature]);
        var changed = changeSense ? morph with { SenseId = secondId }
            : morph with { FeatureValues = [feature with { ValueIds = [secondId] }] };
        var beforeEvidence = facts.Before!;
        var afterEvidence = facts.After!;
        var before = beforeEvidence with
        {
            Analyses = [beforeEvidence.Analyses[0] with { Signature = new ReadingSignature([morph]) }],
        };
        var after = afterEvidence with
        {
            Analyses = [afterEvidence.Analyses[0] with { Signature = new ReadingSignature([changed]) }],
        };

        Assert.True(ReviewCaseClassifier.Compare(facts with { Before = before, After = after }).Changed);
        Assert.False(ReviewCaseClassifier.Compare(facts with { Before = before, After = before }).Changed);
        Assert.Null(ReviewCaseClassifier.Compare(facts with { Before = before }).Changed);
    }

    [Fact]
    public void MatchedCountUnchangedStillDetectsReplacedApprovedReading()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [Form2], [Assertion(Form1, true), Assertion(Form2, true)]));
        Assert.True(result.NewApprovedLoss);
        Assert.Contains(result.ReadingLosses, item => item.ReadingIdentity == Form1);
    }

    [Fact]
    public void KeptReadingDoesNotHideSecondApprovedLoss()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1, Form2], [Form1], [Assertion(Form1, true), Assertion(Form2, true)]));
        Assert.Single(result.ReadingLosses);
        Assert.Equal(Form2, result.ReadingLosses[0].ReadingIdentity);
    }

    [Fact]
    public void ApprovedLossLabelsBothFlagsWithoutDoubleCounting()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [], [Assertion(Form1, true)]));
        Assert.True(result.NewNoParse);
        Assert.True(result.NewApprovedLoss);
        Assert.Equal([ReviewFlagId.NewWordFailures, ReviewFlagId.ConfirmedReadingsLost], result.Flags);
        Assert.Single(result.ReadingLosses);
    }

    [Fact]
    public void ReferenceMembershipWithoutExactAssertionIsNotConfirmed()
    {
        var assertion = Assertion(Form1, false) with { Morphology = null };
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [], [assertion]));
        Assert.DoesNotContain(ReviewFlagId.ConfirmedReadingsLost, result.Flags);
        Assert.NotEmpty(result.Limitations);
    }

    [Fact]
    public void PreexistingLossIsNotNew()
    {
        var result = ReviewCaseClassifier.Compare(Facts([], [], [Assertion(Form1, true)]));
        Assert.Empty(result.Flags);
    }

    [Fact]
    public void IncompleteAbsenceIsUnknownButObservedNegativeParseIsEvidence()
    {
        var stopped = Facts([Form1], [], [Assertion(Form1, true)]) with { After = Evidence([], true) };
        Assert.Empty(ReviewCaseClassifier.Compare(stopped).Flags);
        var negative = Facts([], [Form1], [Negative()]) with { After = Evidence([Form1], true) };
        Assert.True(ReviewCaseClassifier.Compare(negative).NewlyAcceptedNegative);
    }

    [Fact]
    public void DisapprovedReadingDoesNotBanWholeWord()
    {
        var disapproved = Assertion(Form1, false) with { Eligible = false };
        Assert.False(ReviewCaseClassifier.Compare(Facts([], [Form1], [disapproved])).NewlyAcceptedNegative);
    }

    [Fact]
    public void CandidateCannotConfirmItsOwnReading()
    {
        var candidate = Assertion(Form1, false) with { Eligible = false };
        Assert.DoesNotContain(ReviewFlagId.ConfirmedReadingsLost,
            ReviewCaseClassifier.Compare(Facts([Form1], [], [candidate])).Flags);
    }

    [Fact]
    public void MissingCaseKeyCannotCreateAnEventAndStaysNotMeasured()
    {
        var facts = Facts([Form1], [], [Assertion(Form1, true)]) with { CaseKey = "", IdentityAvailable = false };
        var result = ReviewCaseClassifier.Compare(facts);
        Assert.Empty(result.Flags);
        Assert.Contains("case-identity-unavailable", result.Limitations);
        Assert.Equal(Completion.NotMeasured, result.Before.Completion);
    }

    [Fact]
    public void TypedWordWithoutProjectIdentityShowsItsRealBeforeAndAfter()
    {
        var typed = Facts([], [Form1], []) with { WritingSystemId = null, IdentityAvailable = false };
        var gain = ReviewCaseClassifier.Compare(typed);
        Assert.Equal(Completion.Complete, gain.Before.Completion);
        Assert.Equal(Completion.Complete, gain.After.Completion);
        Assert.False(gain.Before.Parsed);
        Assert.True(gain.After.Parsed);
        Assert.Contains("assertion-identity-unavailable", gain.Limitations);
        Assert.DoesNotContain("case-identity-unavailable", gain.Limitations);

        var loss = ReviewCaseClassifier.Compare(Facts([Form1], [], [Assertion(Form1, true)]) with
            { WritingSystemId = null, IdentityAvailable = false });
        Assert.True(loss.NewNoParse);
        Assert.False(loss.NewApprovedLoss);
        Assert.Empty(loss.Assertions);

        var stopped = ReviewCaseClassifier.Compare(Facts([Form1], [], []) with
            { WritingSystemId = null, IdentityAvailable = false, After = Evidence([], true) });
        Assert.Equal(Completion.Stopped, stopped.After.Completion);
        Assert.Contains("work-limit", stopped.After.StopReasons);
    }

    [Fact]
    public void ParsedTotalsCountTypedWordsAndMatchTheRows()
    {
        var accumulator = new ReviewSummaryAccumulator();
        var rows = new[]
        {
            Facts([Form1], [Form1], []),
            Typed("c2", "second", Facts([], [Form1], [])),
            Typed("c3", "third", Facts([], [], [])),
        }.Select(ReviewCaseClassifier.Compare).ToArray();
        foreach (var row in rows) accumulator.Add(row);
        var snapshot = accumulator.Snapshot();
        Assert.Equal(rows.Count(r => r.Before.Parsed == true), (int)snapshot.WordBefore.Numerator!);
        Assert.Equal(rows.Count(r => r.After.Parsed == true), (int)snapshot.WordAfter.Numerator!);
        Assert.Equal(1, snapshot.WordBefore.Numerator);
        Assert.Equal(2, snapshot.WordAfter.Numerator);
        Assert.Equal(3, snapshot.WordAfter.Denominator);
        Assert.Equal(0, snapshot.BeforeIncomplete.NotMeasured);
        Assert.Equal(1, snapshot.GeneratedGained + snapshot.AttestedGained);
    }

    [Fact]
    public void OneReadingConfirmedByTwoAuthoritiesIsOneLoss()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [], [Assertion(Form1, true), Assertion(Form1, false)]));
        var loss = Assert.Single(result.ReadingLosses);
        Assert.True(loss.Approved);
        Assert.True(loss.ReferenceConfirmed);
    }

    [Fact]
    public void UnresolvedReferenceDoesNotSuppressAnotherReferencesProvenLoss()
    {
        var known = Assertion(Form1, false);
        var unknown = Assertion(Form2, false) with { Morphology = new ApprovedMorphology([]) };
        var delta = ReviewCaseClassifier.Compare(Facts([Form1], [], [known, unknown]));
        var accumulator = new ReviewSummaryAccumulator();
        accumulator.Add(delta);
        var snapshot = accumulator.Snapshot();
        var control = Assert.Single(snapshot.Controls);
        Assert.Equal(1, snapshot.UniqueReadingLosses);
        Assert.Equal(1, control.LostReadings);
        Assert.Equal(1, control.UnresolvedExpectations);
        Assert.Null(control.ExpectedReadingCount);
        Assert.Contains(ReviewFlagId.ConfirmedReadingsLost, delta.Flags);
    }

    [Fact]
    public void ReadingChangeRequiresCompleteComparableIdentities()
    {
        Assert.False(ReviewCaseClassifier.Compare(Facts([Form1, Form2], [Form2, Form1], [], signed: true)).Changed);
        Assert.True(ReviewCaseClassifier.Compare(Facts([Form1], [Form2], [], signed: true)).Changed);
        Assert.False(ReviewCaseClassifier.Compare(Facts([Form1, Form1], [Form1], [], signed: true)).Changed);
        var incomplete = Facts([Form1], [], [], signed: true) with { After = Evidence([], true) };
        Assert.Null(ReviewCaseClassifier.Compare(incomplete).Changed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void MissingReadingSignaturesLeaveCanonicalComparisonUnknown(bool signBefore, bool signAfter)
    {
        var facts = Facts([Form1, Form1], [Form1, Form1], []);
        var result = ReviewCaseClassifier.Compare(facts with
        {
            Before = Evidence([Form1, Form1], signed: signBefore),
            After = Evidence([Form1, Form1], signed: signAfter),
        });

        Assert.Null(result.Changed);
        Assert.Contains("reading-identity-unavailable", result.Limitations);
        Assert.Equal(Completion.Complete, result.Before.Completion);
        Assert.Equal(Completion.Complete, result.After.Completion);
        Assert.True(result.Before.Parsed);
        Assert.True(result.After.Parsed);
    }

    [Fact]
    public void NegativeOnlyWordThatStopsParsingIsRejectedAndNotALoss()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [], [Negative()]));
        Assert.False(result.NewNoParse);
        Assert.True(result.NewlyRejectedNegative);
        Assert.DoesNotContain(ReviewFlagId.NewWordFailures, result.Flags);
        Assert.DoesNotContain("negative-positive-conflict", result.Limitations);
    }

    [Fact]
    public void NegativeWordWithApprovedReadingThatStopsParsingStaysALossAndFlagsConflict()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [], [Negative(), Assertion(Form1, true)]));
        Assert.True(result.NewNoParse);
        Assert.True(result.NewApprovedLoss);
        Assert.False(result.NewlyRejectedNegative);
        Assert.Contains(ReviewFlagId.NewWordFailures, result.Flags);
        Assert.Contains(ReviewFlagId.ConfirmedReadingsLost, result.Flags);
        Assert.Contains("negative-positive-conflict", result.Limitations);
    }

    [Fact]
    public void NegativeWordInGoldSetThatStopsParsingStaysALossAndFlagsConflict()
    {
        var facts = Facts([Form1], [], [Negative()]) with
        {
            Memberships =
            [
                new ReviewMembership("negative-set", "case", "negative", 1, null, null, ["negative"]),
                new ReviewMembership("gold-set", "case", "regression", 1, null, null, []),
            ],
        };
        var result = ReviewCaseClassifier.Compare(facts);
        Assert.True(result.NewNoParse);
        Assert.False(result.NewlyRejectedNegative);
        Assert.Contains(ReviewFlagId.NewWordFailures, result.Flags);
        Assert.Contains("negative-positive-conflict", result.Limitations);
    }

    [Fact]
    public void NegativeWordWithPositiveExpectationFlagsConflictEvenWithoutLoss()
    {
        var result = ReviewCaseClassifier.Compare(Facts([Form1], [Form1], [Negative(), Assertion(Form1, true)]));
        Assert.False(result.NewNoParse);
        Assert.False(result.NewlyRejectedNegative);
        Assert.Contains("negative-positive-conflict", result.Limitations);
    }

    private static ReviewCaseFacts Facts(string[] before, string[] after, ReviewAssertion[] assertions, bool signed = false) =>
        new("case", "word", "word", "ws", Evidence(before, signed: signed), Evidence(after, signed: signed), assertions,
            assertions.Where(a => !a.Approved && !a.WholeWordNegative && a.Eligible)
                .Select(a => new ReviewMembership("references", "case", "reference", 1, null, null, [a.Id]))
                .Concat(assertions.Any(a => a.WholeWordNegative)
                    ? [new ReviewMembership("negative-set", "case", "negative", 1, null, null, ["negative"])] : [])
                .ToArray()) { IdentityAvailable = true };

    private static ReviewCaseFacts Typed(string key, string word, ReviewCaseFacts facts) => facts with
    {
        CaseKey = key, Word = word, WritingSystemId = null, IdentityAvailable = false,
        Before = facts.Before! with { Word = word }, After = facts.After! with { Word = word },
    };

    private static ParseWordEvidence Evidence(string[] forms, bool capped = false, bool signed = false) =>
        new("pangloss.parse-analysis", 0, "word", 0, capped, false, false,
            forms.Select(form => new ParseAnalysis([new ParseMorph(form, Msa, null, null)])
                { Signature = signed ? Sign(form) : null }).ToArray(), []);

    private static ReadingSignature Sign(string form)
    {
        var formId = CanonicalId.FromGuid(Guid.Parse(form)).Value;
        var msaId = CanonicalId.FromGuid(Guid.Parse(Msa)).Value;
        return new ReadingSignature([new ReadingMorpheme(formId, null, [], ReadingSenseStatus.Unresolved,
            msaId, formId, null, true, null, [])]);
    }

    private static ReviewAssertion Assertion(string form, bool approved) => new(form, form,
        new ApprovedMorphology([new ApprovedMorph(form, Msa, null, [])]),
        approved ? ReferenceAuthority.Human : ReferenceAuthority.SourceValidated,
        "actor", "revision", approved, false, true, []);

    private static ReviewAssertion Negative() => new("negative", "", null, ReferenceAuthority.Human,
        "actor", "revision", false, true, true, []);
}
