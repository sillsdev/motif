using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>One declared replacement of an allomorph in one morph of an approved analysis.</summary>
public sealed record DeclaredRetarget(string RetiredForm, string Replacement);

/// <summary>The allomorph replacements a Proposal declares for approved analyses it changes in no other way.</summary>
/// <param name="ByAnalysis">For each analysis id, the replacement at each morph position it retargets.</param>
public sealed record DeclaredRetargets(
    IReadOnlyDictionary<string, IReadOnlyDictionary<int, DeclaredRetarget>> ByAnalysis)
{
    /// <summary>
    /// Whether the after side holds the same analysis, differing only by the declared replacements, and its parse
    /// produces that reading.
    /// </summary>
    public bool Preserves(ApprovedMorphology before, AssessedWord after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (before.SourceAnalysisId is not { } analysis || !ByAnalysis.TryGetValue(analysis, out var positions) ||
            after.Morphology is not { } parse || after.Correctness is not { } correctness)
            return false;
        return correctness.Expectations.Any(expected =>
            expected.SourceAnalysisId == analysis && expected.SourceWordformGuid == before.SourceWordformGuid &&
            expected.WritingSystem == before.WritingSystem && IsRetargetOf(expected, before, positions) &&
            parse.Analyses.Any(actual => MorphologyCorrectness.Matches(actual, expected)));
    }

    /// <summary>
    /// The approved analysis as the declared replacements leave it, or null when they do not retarget it.
    /// </summary>
    /// <param name="analysisId">The approved analysis.</param>
    /// <param name="before">Its morphology before the Proposal.</param>
    public ApprovedMorphology? Retargeted(string analysisId, ApprovedMorphology before)
    {
        ArgumentNullException.ThrowIfNull(before);
        if (!ByAnalysis.TryGetValue(analysisId, out var positions) ||
            positions.Any(pair => pair.Key < 0 || pair.Key >= before.Morphs.Count ||
                before.Morphs[pair.Key].Form != pair.Value.RetiredForm))
            return null;
        return before with
        {
            Morphs = [.. before.Morphs.Select((morph, index) =>
                positions.TryGetValue(index, out var declared) ? morph with { Form = declared.Replacement } : morph)],
        };
    }

    private static bool IsRetargetOf(ApprovedMorphology after, ApprovedMorphology before,
        IReadOnlyDictionary<int, DeclaredRetarget> positions)
    {
        if (after.Morphs.Count != before.Morphs.Count || positions.Keys.Any(index => index >= before.Morphs.Count))
            return false;
        for (var index = 0; index < before.Morphs.Count; index++)
        {
            var old = before.Morphs[index];
            var now = after.Morphs[index];
            if (now.Msa != old.Msa || now.InflType != old.InflType) return false;
            if (positions.TryGetValue(index, out var declared))
            {
                // The bundle's own form text follows the allomorph it now points to.
                if (old.Form != declared.RetiredForm || now.Form != declared.Replacement) return false;
            }
            else if (now.Form != old.Form || !now.Forms.SequenceEqual(old.Forms, StringComparer.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}
