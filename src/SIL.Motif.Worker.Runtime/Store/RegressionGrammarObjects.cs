using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The grammar objects one parsed word's analyses used, as the parser output names them. A kind the parser output does
/// not carry is listed in <see cref="UnavailableKinds"/> and is never guessed; the kinds the MSAs declare are derived on read by RegressionObjectResolver.
/// </summary>
public static class RegressionGrammarObjects
{
    /// <summary>
    /// The kinds of grammar object the parser does not report per analysis, so nothing records them: the rules that fired
    /// and the slot an affix actually filled in the parse (PanGloss issue sillsdev/PanGloss#672).
    /// </summary>
    public static readonly IReadOnlyList<string> UnavailableKinds = ["rule-fired", "slot-filled"];

    /// <summary>Whether the parser finished the word, so its analyses (or their absence) are a result worth recording.</summary>
    public static bool IsFinished(AssessedWord word) =>
        !word.IsIncomplete && word.Outcome is "analysed" or "no-analysis";

    /// <summary>The objects the word's analyses used, each as <c>kind:guid</c>, distinct and in ordinal order.</summary>
    public static IReadOnlyList<string> Of(AssessedWord word)
    {
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var analysis in word.Analyses)
        {
            if (analysis.CategoryGuid is { Length: > 0 } category) used.Add("category:" + category);
            foreach (var morpheme in analysis.MorphemeGuids) used.Add("morpheme:" + morpheme);
        }
        foreach (var morph in word.Morphology?.Analyses.SelectMany(analysis => analysis.Morphs) ?? [])
        {
            if (morph.Form is { Length: > 0 } form) used.Add("allomorph:" + form);
            if (morph.Msa is { Length: > 0 } msa) used.Add("msa:" + msa);
            if (morph.InflType is { Length: > 0 } inflection) used.Add("inflection-type:" + inflection);
        }
        return used.ToArray();
    }

    /// <summary>A digest of the word's analysis identities; the same analyses give the same digest, none gives a fixed one.</summary>
    public static string DigestOf(AssessedWord word)
    {
        var identities = string.Join('\n', word.Analyses.Select(analysis => analysis.IdentityDigest).Order(StringComparer.Ordinal));
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identities))).ToLowerInvariant();
    }
}
