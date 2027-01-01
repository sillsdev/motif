using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>Says what a word that keeps a reading lost, from the ids of its readings.</summary>
/// <remarks>
/// Against one remaining reading with the same entries in the same order, a lost reading is a duplicate when its senses
/// and grammatical information are the same too, has other grammar when only its senses are, and has another meaning
/// when its senses differ. A lost reading that fits several takes the most serious; one that fits none is gone.
/// </remarks>
public static class LostReadingKinds
{
    /// <summary>The most serious kind among <paramref name="lost"/>.</summary>
    public static TrialChangeKind Of(IReadOnlyList<ReadingSignature> lost, IReadOnlyList<ReadingSignature> current)
    {
        var kind = TrialChangeKind.DuplicateGone;
        foreach (var reading in lost)
        {
            TrialChangeKind? fit = null;
            foreach (var other in current)
                if (Against(reading, other) is { } found && (fit is null || found < fit))
                    fit = found;
            var own = fit ?? TrialChangeKind.ReadingGone;
            if (own < kind) kind = own;
        }
        return kind;
    }

    private static TrialChangeKind? Against(ReadingSignature lost, ReadingSignature other)
    {
        if (lost.Morphemes.Length != other.Morphemes.Length) return null;
        bool senses = true, grammar = true;
        for (var index = 0; index < lost.Morphemes.Length; index++)
        {
            ReadingMorpheme a = lost.Morphemes[index], b = other.Morphemes[index];
            if (a.EntryId != b.EntryId) return null;
            senses &= a.SenseId == b.SenseId && a.SenseCandidates.SequenceEqual(b.SenseCandidates, StringComparer.Ordinal);
            grammar &= a.MsaId == b.MsaId && a.InflectionTypeId == b.InflectionTypeId && a.Derivation == b.Derivation &&
                SameFeatures(a, b);
        }
        return !senses ? TrialChangeKind.AnotherMeaning
            : grammar ? TrialChangeKind.DuplicateGone : TrialChangeKind.OtherGrammar;
    }

    private static bool SameFeatures(ReadingMorpheme left, ReadingMorpheme right)
    {
        if (left.FeatureValues.Length != right.FeatureValues.Length) return false;
        for (var index = 0; index < left.FeatureValues.Length; index++)
        {
            ReadingFeatureValue a = left.FeatureValues[index], b = right.FeatureValues[index];
            if (a.Role != b.Role || !a.FeaturePath.SequenceEqual(b.FeaturePath, StringComparer.Ordinal) ||
                !a.ValueIds.SequenceEqual(b.ValueIds, StringComparer.Ordinal))
                return false;
        }
        return true;
    }
}
