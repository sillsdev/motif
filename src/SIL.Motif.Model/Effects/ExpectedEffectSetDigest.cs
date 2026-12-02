using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Canonicalization;

namespace SIL.Motif.Model.Effects;

/// <summary>
/// Computes the effect digest: RFC 8785 canonical JSON bytes over the effect set, then SHA-256,
/// reusing the Contract kernel's canonicalizer and hash rendering exactly as
/// <see cref="IntentDigest"/> does for a Proposal's intent — the Change Set contract's "Expected
/// effects" rule 4, "hash the transition, not the destination".
/// </summary>
public static class ExpectedEffectSetDigest
{
    public static string Compute(IEnumerable<ExpectedEffect> effects)
    {
        var json = ExpectedEffectSetJsonWriter.WriteJson(Binding(effects));
        var bytes = CanonicalJson.CanonicalizeToUtf8(json);
        return IntentDigest.Sha256Of(bytes);
    }

    /// <summary>The effects the digest covers: everything except advisory warnings.</summary>
    public static IEnumerable<ExpectedEffect> Binding(IEnumerable<ExpectedEffect> effects) =>
        effects.Where(effect => !string.Equals(effect.Field, ExpectedEffect.WarningField, System.StringComparison.Ordinal));

    /// <summary>
    /// Describes the first effect, in digest order, that differs between two sets, or null when the digests agree:
    /// its field (the effect kind), its target, and the value each side holds.
    /// </summary>
    public static string? DescribeFirstDifference(IEnumerable<ExpectedEffect> dryRun, IEnumerable<ExpectedEffect> apply)
    {
        var left = EffectTupleOrdering.Sort(Binding(dryRun), includeAfter: true, includePreview: false);
        var right = EffectTupleOrdering.Sort(Binding(apply), includeAfter: true, includePreview: false);
        for (var index = 0; index < System.Math.Max(left.Count, right.Count); index++)
        {
            var l = index < left.Count ? left[index] : null;
            var r = index < right.Count ? right[index] : null;
            if (l is not null && r is not null && Render(l) == Render(r)) continue;
            var effect = l ?? r!;
            return $"first differing effect: kind '{effect.Field}' on {effect.CanonicalId.Value}; " +
                   $"Dry Run {(l is null ? "has no such effect" : Render(l))}; Apply {(r is null ? "has no such effect" : Render(r))}";
        }
        return null;
    }

    private static string Render(ExpectedEffect effect) =>
        $"{effect.CanonicalId.Value} {effect.Field} before {System.Text.Json.JsonSerializer.Serialize(effect.Before.OrderBy(i => i.Key, System.StringComparer.Ordinal).ToDictionary(i => i.Key, i => i.Value))} " +
        $"after {System.Text.Json.JsonSerializer.Serialize(effect.After.OrderBy(i => i.Key, System.StringComparer.Ordinal).ToDictionary(i => i.Key, i => i.Value))}";
}
