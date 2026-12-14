using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Gdr;

/// <summary>What a Trial needs of one <c>motif-claim</c> block to tell whether a changed word touches it.</summary>
/// <param name="Id">The claim's id.</param>
/// <param name="Gdr">The section number of the record holding it.</param>
/// <param name="Section">The heading it sits under.</param>
/// <param name="Pattern">The first <c>form ~ "..."</c> regex of its words block's run line; null when the block has none, so every changed word may belong to it.</param>
public sealed record GdrClaimScope(string Id, string? Gdr, string? Section, string? Pattern);

/// <summary>
/// The claims a Trial's changed words touch (ADR 0005, <c>guide check --claims</c>). A Trial holds no corpus parse, so this tests only whether a changed
/// word is one the claim's words block names; the counts per class stay with <c>guide check --claims --at</c>. Advisory: nothing here blocks a Trial.
/// </summary>
public static class GdrClaimTouches
{
    private const int ExampleLimit = 3;
    private static readonly Regex FormPattern = new("""form\s*~\s*(?:"(?<double>(?:[^"\\]|\\.)*)"|'(?<single>[^']*)')""", RegexOptions.CultureInvariant);

    /// <summary>The scope of each claim that parsed cleanly.</summary>
    public static IReadOnlyList<GdrClaimScope> Scopes(IEnumerable<GdrClaimSource> sources) =>
        [.. sources.Where(source => source.Diagnostics.Count == 0).Select(source => new GdrClaimScope(source.Claim.Id, source.Gdr, source.Section, PatternOf(source.Words?.Run)))];

    private static string? PatternOf(string? run)
    {
        if (run is null) return null;
        var match = FormPattern.Match(run);
        if (!match.Success) return null;
        var text = match.Groups["double"].Success ? match.Groups["double"].Value.Replace("\\\"", "\"", StringComparison.Ordinal) : match.Groups["single"].Value;
        return text.Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// <paramref name="response"/> with one line for each claim in <paramref name="scopes"/> that some of <paramref name="changedWords"/> matches: at most
    /// <see cref="GdrCheckResponse.ClaimTouchLimit"/> lines, then a count of the rest, each line naming at most three words. Unchanged when none is touched.
    /// </summary>
    public static GdrCheckResponse With(GdrCheckResponse response, IReadOnlyList<GdrClaimScope> scopes, IEnumerable<string> changedWords, string proposalId)
    {
        ArgumentNullException.ThrowIfNull(response);
        var words = changedWords.Select(word => word.Normalize(NormalizationForm.FormC)).Where(word => word.Length > 0).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var touched = new List<GdrClaimTouch>();
        foreach (var scope in scopes)
        {
            Regex? regex = null;
            if (scope.Pattern is { } pattern)
            {
                try { regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)); }
                catch (ArgumentException) { continue; }
            }
            var hits = new List<string>();
            long count = 0;
            try
            {
                foreach (var word in words)
                {
                    if (regex is not null && !regex.IsMatch(word)) continue;
                    count++;
                    if (hits.Count < ExampleLimit) hits.Add(word);
                }
            }
            catch (RegexMatchTimeoutException) { continue; }
            if (count == 0) continue;
            var place = string.IsNullOrEmpty(scope.Section) ? scope.Gdr : $"{scope.Gdr}, {scope.Section}";
            var line = $"Guide {place} claim {scope.Id}: {count.ToString("N0", CultureInfo.InvariantCulture)} changed word(s) match its words ({string.Join(", ", hits)}" +
                (count > hits.Count ? ", ..." : "") + $"); counts: motif guide check --claims --at {proposalId}";
            touched.Add(new GdrClaimTouch(scope.Id, scope.Gdr, scope.Section, count, hits, line));
        }
        if (touched.Count == 0) return response;
        return response with { ClaimsTouched = [.. touched.Take(GdrCheckResponse.ClaimTouchLimit)], ClaimsTouchedMore = Math.Max(0, touched.Count - GdrCheckResponse.ClaimTouchLimit) };
    }
}
